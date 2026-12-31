using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using TicTack;

namespace Corpus
{
    // thrown when skip-if-unchanged finds zero new chunks. Carries the
    // gen the skip line names. Store already logs the exact line
    // (`unchanged since gen N, skipping`) at INFO before throwing, so the CLI
    // maps this to exit 0 WITHOUT logging again (else the line appears twice).
    public sealed class StoredSkippedException : Exception
    {
        public int Generation { get; }

        public StoredSkippedException(int generation)
            : base($"unchanged since gen {generation}, skipping")
        {
            Generation = generation;
        }
    }

    // Store orchestrator: chunk → id → dedup → pack → index → manifest.
    // One PackWriter per Image call; the ChunkIndex stays open for the
    // Store lifetime so repeated images share one connection.
    public sealed partial class Store : IDisposable
    {
        private readonly string _packsDir;
        private readonly string _manifestsDir;
        private readonly string _layoutsDir;
        private readonly string _landingDir;
        private readonly int _chunkMib;
        private readonly int _zstdLevel;
        private readonly ILogger _log;
        private readonly byte[] _key;
        private readonly string? _encryptHook;
        private readonly PackReadCache _packCache;
        private readonly int _eccOverheadPercent;
        private readonly ChunkIndex _index;
        // seam: null = no delta codec wired (old behavior; delta reads
        // refuse loud). The winning codec plugs in here post-spike.
        private readonly IDeltaCodec? _deltaCodec;
        // Change-alarm threshold (gap 4): percent of gen churn that refuses
        // the commit unless --force-full. 0 = off (current behavior).
        private readonly double _changeAlarmPercent;
        private readonly DeltaChunkReader? _deltaReader;
        private bool _disposed;

        // bounded parallel-encode window: collect (digest, data)
        // pairs, Drain parallel-encodes (order-preserving) and pack-adds
        // sequentially. Auto-drains at ~core count / 64 MiB so in-flight
        // RAM never grows with volume size; the caller's 500-row index
        // flush cadence is unchanged (Drain BEFORE Upsert+Clear — the
        // clear must never strand un-packed chunks uncovered by the
        // intra-image dedup set).
        private sealed class EncodeWindow
        {
            private readonly PackWriter _pack;
            private readonly List<ChunkRow> _pending;
            private readonly List<string>? _paths;
            private readonly int _level;
            private readonly int _maxCount;
            private readonly List<(byte[] Digest, byte[] Data, string? Path)> _work = new();
            private long _bytes;

            public EncodeWindow(PackWriter pack, List<ChunkRow> pending, int level, List<string>? paths = null, int workers = 0)
            {
                _pack = pack;
                _pending = pending;
                _paths = paths;
                _level = level;
                _maxCount = ChunkPipeline.ResolveWorkers(workers);
            }

            public void Add(byte[] digest, byte[] data, string? path = null)
            {
                _work.Add((digest, data, path));
                _bytes += data.Length;
                if (_work.Count >= _maxCount || _bytes >= 64L * 1024 * 1024)
                    Drain();
            }

            public void Drain()
            {
                if (_work.Count == 0)
                    return;
                var plains = new List<byte[]>(_work.Count);
                foreach (var w in _work)
                    plains.Add(w.Data);
                var encoded = Compression.EncodeBatch(plains, _level);
                for (var i = 0; i < _work.Count; i++)
                {
                    var (packName, offset) = _pack.Add(_work[i].Digest, encoded[i].Payload, _work[i].Data.Length, encoded[i].Codec);
                    _pending.Add(new ChunkRow(_work[i].Digest, _work[i].Data.Length, encoded[i].Payload.Length, packName, offset));
                    if (_paths != null)
                        _paths.Add(_work[i].Path!);
                }
                _work.Clear();
                _bytes = 0;
            }
        }

        // image progress: restore-shaped % + MB/s log lines at 2 Hz
        // (`image 42% (156.3 MB/s)`). Mirrors RestoreOrchestrator's
        // private reporter (same throttle, same math, image-worded) — no
        // shared abstraction fell out. No \r/TTY bars ever: logs are the
        // surface (file logs + service context). Synchronous delivery
        // keeps progress monotonic.
        private sealed class ImageProgress : IProgress<long>
        {
            private readonly ILogger _log;
            private readonly long _total;
            private readonly Stopwatch _sw;
            private long _lastMs = -1000;

            public ImageProgress(ILogger log, long total)
            {
                _log = log;
                _total = total;
                _sw = Stopwatch.StartNew();
            }

            public void Report(long bytes)
            {
                var ms = _sw.ElapsedMilliseconds;
                if (ms - _lastMs < 500 && bytes < _total)
                    return;
                _lastMs = ms;
                var pct = _total <= 0 ? 100 : bytes * 100 / _total;
                var mbps = _sw.Elapsed.TotalSeconds > 0 ? bytes / _sw.Elapsed.TotalSeconds / (1024 * 1024) : 0;
                _log.Info($"image {pct}% ({mbps:F1} MB/s)");
            }
        }

        // Disk aggregate: per-partition local bytes shifted into
        // disk-cumulative, so N partitions emit one monotonic series
        // (mirrors RestoreOrchestrator.OffsetForwarder).
        private sealed class OffsetProgress : IProgress<long>
        {
            private readonly IProgress<long> _inner;
            private readonly long _base;

            public OffsetProgress(IProgress<long> inner, long completedBefore)
            {
                _inner = inner;
                _base = completedBefore;
            }

            public void Report(long bytes) => _inner.Report(_base + bytes);
        }

        // Planned data bytes for full/landing captures: volume length
        // minus hole bytes (sparse sources report data bytes only, so
        // the denominator must exclude holes to end at 100%).
        private static long PlannedDataBytes(long volumeLength, int chunkBytes, bool[]? holeMap)
        {
            if (holeMap == null)
                return volumeLength;
            var holes = 0L;
            for (var i = 0; i < holeMap.Length; i++)
            {
                if (holeMap[i])
                    holes += Math.Min((long)chunkBytes, volumeLength - i * (long)chunkBytes);
            }
            return volumeLength - holes;
        }

        // BuzHash CDC chunker for this store (gap 2): "fixed" (ChunkMib
        // blocks, default, old snapshots read unchanged) or "buzhash"
        // (content-defined, avg ~ChunkMib). Recorded per snapshot, so
        // mixed repos work; cross-chunker parents fall back to full.
        private readonly string _chunker;

        // Live console progress wiring (Program.CreateStore sets it
        // from cfg). Null = classic 2 Hz % lines everywhere.
        internal LiveProgressOptions? ProgressOpts { get; set; }

        // The MFT view is borrowed for filename display, never disposed here.
        private static Func<IMftVolume?>? MftOf(IBlockSource source)
            => source is IMftVolume vol ? () => vol : null;

        public bool WormMode { get; set; }
        public int Workers { get; set; }
        public long MinFreeBytes { get; set; }
        public bool StrictFitCheck { get; set; }
        internal Func<string, long>? FreeSpaceOverride { get; set; }

        private void EnsureDestinationHeadroom(long requiredBytes = 0)
        {
            if (MinFreeBytes <= 0) return;
            if (!DiskSpaceGuard.HasHeadroom(_packsDir, requiredBytes, MinFreeBytes, out var avail, FreeSpaceOverride))
                throw new IOException($"Destination store '{_packsDir}' low on free space ({avail / (1024 * 1024)} MiB free, min_free_gb requires {MinFreeBytes / (1024 * 1024)} MiB headroom).");
        }

        private void CheckImageFit(long plannedBytes, bool hasParent)
        {
            if (hasParent || plannedBytes <= 0) return;
            long avail;
            if (FreeSpaceOverride != null)
                avail = FreeSpaceOverride(_packsDir);
            else if (!DiskSpaceGuard.TryGetAvailableBytes(_packsDir, out avail))
                return;

            long fullNeeded = plannedBytes + MinFreeBytes;
            if (avail >= fullNeeded) return;

            long minExpected = (plannedBytes / 2) + MinFreeBytes;
            if (StrictFitCheck || avail < minExpected)
                throw new IOException($"Destination store '{_packsDir}' has {avail / (1024.0 * 1024 * 1024):F2} GiB free, insufficient for planned {plannedBytes / (1024.0 * 1024 * 1024):F2} GiB image.");
            _log.Warn($"Destination store '{_packsDir}' has {avail / (1024.0 * 1024 * 1024):F2} GiB free vs {plannedBytes / (1024.0 * 1024 * 1024):F2} GiB planned (relying on compression).");
        }

        // Re-indexes any sealed CPK1 packs whose chunks weren't committed to
        // ChunkIndex before a crash, and sweeps orphaned packs/*.tmp files.
        public int RecoverOrphanPacks()
        {
            if (!Directory.Exists(_packsDir)) return 0;
            foreach (var tmp in Directory.EnumerateFiles(_packsDir, "*.tmp"))
            {
                try { File.Delete(tmp); _log.Warn("Cleaned orphaned pack temp: " + Path.GetFileName(tmp)); }
                catch { }
            }

            int recovered = 0;
            foreach (var packPath in Directory.EnumerateFiles(_packsDir, "pack-*.pack"))
            {
                IReadOnlyList<(byte[] Digest, long Offset, int Stored, int Plain)> rows;
                try { rows = PackReader.ReadIndex(packPath); }
                catch { continue; }
                if (rows.Count == 0) continue;

                var missing = new List<ChunkRow>();
                var packName = Path.GetFileName(packPath);
                foreach (var r in rows)
                {
                    if (!_index.TryGet(r.Digest, out _))
                        missing.Add(new ChunkRow(r.Digest, r.Plain, r.Stored, packName, r.Offset));
                }
                if (missing.Count > 0)
                {
                    _index.UpsertBatch(missing);
                    recovered += missing.Count;
                    _log.Warn($"Recovered {missing.Count} chunk(s) from orphan sealed pack {packName}.");
                }
            }
            return recovered;
        }

        public Store(string storeRoot, string dbPath, int chunkMib, int zstdLevel, ILogger log, string? encryptHook = null, IDeltaCodec? deltaCodec = null, double changeAlarmPercent = 0, string chunker = "fixed", int eccOverheadPercent = 0, string? decryptHook = null)
        {
            ArgumentNullException.ThrowIfNull(storeRoot);
            ArgumentNullException.ThrowIfNull(dbPath);
            ArgumentNullException.ThrowIfNull(log);
            ArgumentNullException.ThrowIfNull(chunker);
            if (changeAlarmPercent < 0 || changeAlarmPercent > 100)
                throw new ArgumentOutOfRangeException(nameof(changeAlarmPercent), "change alarm percent must be 0..100");
            if (!string.Equals(chunker, "fixed", StringComparison.OrdinalIgnoreCase) && !string.Equals(chunker, "buzhash", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("chunker must be fixed or buzhash (got: " + chunker + ")", nameof(chunker));
            if (deltaCodec != null && (deltaCodec.CodecId == Compression.CodecRaw || deltaCodec.CodecId == Compression.CodecZstd))
                throw new ArgumentException("delta codec id must not collide with 0 (raw) or 1 (zstd)", nameof(deltaCodec));
            _packsDir = Path.Combine(storeRoot, "packs");
            _manifestsDir = Path.Combine(storeRoot, "manifests");
            _layoutsDir = Path.Combine(storeRoot, "layouts");
            _landingDir = Path.Combine(storeRoot, "landing");
            Directory.CreateDirectory(_packsDir);
            Directory.CreateDirectory(_manifestsDir);
            _chunkMib = chunkMib;
            _zstdLevel = zstdLevel;
            _log = log;
            _key = ChunkId.EnsureKey(storeRoot);
            _encryptHook = string.IsNullOrWhiteSpace(encryptHook) ? null : encryptHook;
            _packCache = new PackReadCache(decryptHook);
            _deltaCodec = deltaCodec;
            _changeAlarmPercent = changeAlarmPercent;
            _chunker = string.Equals(chunker, "buzhash", StringComparison.OrdinalIgnoreCase) ? "buzhash" : "fixed";
            _eccOverheadPercent = eccOverheadPercent;
            _index = new ChunkIndex(dbPath);
            _deltaReader = deltaCodec != null ? new DeltaChunkReader(_index, _packsDir, _landingDir, _key, deltaCodec) : null;
        }

        public SnapshotManifest Image(IBlockSource source, string name) =>
            Image(source, name, new ImageOptions());

        // skipIfUnchanged: --force-full wins (explicit full means full);
        // no parent gen never skips (first image always runs). Empty plan →
        // skip before ANY bulk read; non-empty plan → read+hash, zero new
        // chunks → the manifest write is withheld. Throws
        // StoredSkippedException (exit 0 at the CLI) instead of returning.
        public SnapshotManifest Image(IBlockSource source, string name, ImageOptions opts, bool skipIfUnchanged = false, IProgress<long>? progress = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(opts);
            var generation = ManifestStore.NextGeneration(_manifestsDir);
            var existing = ManifestStore.List(_manifestsDir);
            SnapshotManifest? latest = null;
            if (existing.Count > 0)
            {
                var (gen, snap) = existing[existing.Count - 1];
                latest = ManifestStore.Load(Path.Combine(_manifestsDir, $"{gen:D6}-{snap}.json"), _key);
            }
            var prevDigest = latest?.Hmac ?? "";
            // BuzHash snapshots are always full images: content-defined
            // boundaries have no stable grid, so index-based incrementals
            // cannot address them — content-hash dedup still packs only
            // new bytes, so the steady-state cost matches incremental.
            if (_chunker == "buzhash" || opts.VerifyBlocks)
                return ImageFull(source, name, generation, prevDigest, opts,
                    skipIfUnchanged && !opts.ForceFull && existing.Count > 0 ? existing[existing.Count - 1].Generation : null, progress);
            var parent = (!opts.ForceFull && (opts.Incremental || opts.Differential || opts.ParentGeneration > 0))
                ? ResolveParentManifest(existing, latest, source, name, generation, opts)
                : null;
            if (parent != null)
            {
                parent = CheckRelocation(parent, source, opts);
                parent = parent != null ? CheckExclusionSet(parent, opts, source) : null;
            }
            if (parent != null)
            {
                var plan = (opts.ChangeSource ?? DefaultChangeSource()).Plan(parent, source, _chunkMib * 1024 * 1024, _log);
                if (plan != null)
                {
                    if (skipIfUnchanged && !opts.ForceFull && plan.DirtyChunks.Count == 0)
                        SkipUnchanged(parent.Generation);
                    return ImageIncremental(source, name, generation, prevDigest, parent, plan, opts, skipIfUnchanged && !opts.ForceFull, progress);
                }
            }
            return ImageFull(source, name, generation, prevDigest, opts,
                skipIfUnchanged && !opts.ForceFull && existing.Count > 0 ? existing[existing.Count - 1].Generation : null, progress);
        }

        private SnapshotManifest? ResolveParentManifest(
            IReadOnlyList<(int Generation, string Name)> existing,
            SnapshotManifest? latest,
            IBlockSource source,
            string name,
            int generation,
            ImageOptions opts)
        {
            int? wantGen = opts.ParentGeneration > 0 ? opts.ParentGeneration : latest?.Generation;
            if (opts.Differential && opts.ParentGeneration <= 0)
            {
                for (var i = existing.Count - 1; i >= 0; i--)
                {
                    var (gen, snap) = existing[i];
                    var candidate = ManifestStore.Load(Path.Combine(_manifestsDir, $"{gen:D6}-{snap}.json"), _key);
                    if (candidate.ParentGeneration == 0)
                        return CheckParent(candidate, source);
                }
                _log.Info($"no full base snapshot for differential, full image ('{name}' will be gen {generation})");
                return null;
            }
            if (wantGen == null)
            {
                _log.Info($"no parent snapshot, full image ('{name}' will be gen {generation})");
                return null;
            }
            if (latest != null && wantGen.Value == latest.Generation)
                return CheckParent(latest, source);
            string? parentName = null;
            foreach (var (gen, snap) in existing)
            {
                if (gen == wantGen.Value) { parentName = snap; break; }
            }
            if (parentName == null)
            {
                if (opts.ParentGeneration > 0)
                    throw new InvalidDataException($"--parent gen {wantGen.Value} not found in {_manifestsDir}");
                _log.Info($"parent gen {wantGen.Value} missing, full image");
                return null;
            }
            return CheckParent(ManifestStore.Load(Path.Combine(_manifestsDir, $"{wantGen.Value:D6}-{parentName}.json"), _key), source);
        }

        private static MftDigestChangeSource DefaultChangeSource() => new MftDigestChangeSource();

        // minimal guard: fingerprint mismatch proves defrag/optimize
        // relocated data without USN entries → reused digests would point at
        // stale locations. Fall back to full re-read (loud), never wrong data.
        private SnapshotManifest? CheckRelocation(SnapshotManifest parent, IBlockSource source, ImageOptions opts)
        {
            if (CapturePolicy.FingerprintMismatch(parent.LayoutFingerprint, CurrentFingerprint(source, opts)))
            {
                _log.Warn($"full image: layout fingerprint changed since gen {parent.Generation} (defrag/relocation?), re-reading all chunks");
                return null;
            }
            return parent;
        }

        // Exclusion-set change → full: clean chunks still carry the old set's
        // bytes, so reuse would contradict the child's skip record.
        private SnapshotManifest? CheckExclusionSet(SnapshotManifest parent, ImageOptions opts, IBlockSource source)
        {
            var current = CurrentExclusionNames(opts, source);
            if (CapturePolicy.ExclusionSetChanged(parent.SkippedExclusions, current.Count > 0 ? current : null))
            {
                _log.Info($"full image: exclusion set changed since gen {parent.Generation}, re-reading all chunks");
                return null;
            }
            return parent;
        }

        private static IExclusionResolver? ResolveExclusions(IBlockSource source, ImageOptions opts) =>
            opts.Exclusions ?? source as IExclusionResolver;

        private static IReadOnlyList<string> CurrentExclusionNames(ImageOptions opts, IBlockSource source) =>
            ResolveExclusions(source, opts)?.ExclusionNames ?? (IReadOnlyList<string>)Array.Empty<string>();

        // CLI --exclude (repeatable) merges over the config policy:
        // config-effective names ∪ CLI names, $LogFile stripped again,
        // case-insensitive dedup. Explicit config never regains defaults
        // through the union.
        internal static IReadOnlyList<string> MergeExclusionNames(IEnumerable<string>? configured, IEnumerable<string> cli)
        {
            ArgumentNullException.ThrowIfNull(cli);
            var merged = new List<string>(CapturePolicy.EffectiveSkip(configured));
            var seen = new HashSet<string>(merged, StringComparer.OrdinalIgnoreCase);
            foreach (var e in CapturePolicy.EffectiveSkip(cli))
            {
                if (seen.Add(e))
                    merged.Add(e);
            }
            return merged;
        }

        // --parent gate input: EXPLICIT exclusions only (config key present
        // plus CLI flags, $LogFile-stripped, deduped) — never the
        // CapturePolicy defaults an absent key restores. An absent key and
        // an explicit `exclude: []` both gate empty (identical); explicit
        // names on either side refuse --parent. Rationale: the diff is a
        // block compare that takes no exclusions, so only user-specified
        // intent conflicts with it; refusing on defaults the user never
        // typed (Windows) while passing them elsewhere (Linux, where the
        // resolver comes back null) was platform-divergent.
        internal static IReadOnlyList<string> ExplicitExclusionNames(IEnumerable<string>? configured, IEnumerable<string> cli)
        {
            ArgumentNullException.ThrowIfNull(cli);
            var merged = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (configured != null)
            {
                foreach (var e in CapturePolicy.EffectiveSkip(configured))
                {
                    if (seen.Add(e))
                        merged.Add(e);
                }
            }
            foreach (var e in CapturePolicy.EffectiveSkip(cli))
            {
                if (seen.Add(e))
                    merged.Add(e);
            }
            return merged;
        }

        private static string? CurrentFingerprint(IBlockSource source, ImageOptions opts) =>
            opts.Layout?.LayoutFingerprint() ?? (source as ILayoutFingerprintProvider)?.LayoutFingerprint();

        // MFT baseline for future digest incrementals (item 13): best-effort
        // group digests over the source's $MFT. Non-MFT sources (files, most
        // tests) yield nulls → the manifest omits the fields and the next
        // incremental uses the USN hint instead. Never throws.
        private static (List<string>? Digests, List<string>? Records, int RecordBytes) TryMftBaseline(IBlockSource source, int chunkBytes, ILogger log, ILogger? bitmapLog = null)
        {
            if (source is not IMftVolume vol)
                return (null, null, 0);
            // §9 design B: stored record digests are LIVE-view (see the
            // TOCTOU note in MftDigestPlanner.PlanDirty — a gap write is
            // picked up by the next run, never lost).
            var live = source is ILiveMftVolumeProvider provider ? provider.TryOpenLiveMft(bitmapLog ?? log) : null;
            try
            {
                try
                {
                    var both = MftDigest.ComputeGroupsAndRecords(vol, live ?? vol, chunkBytes, bitmapLog);
                    return (both.Groups, both.Records, vol.BytesPerRecord);
                }
                catch (InvalidDataException ex)
                {
                    log.Info($"full image recorded without MFT digests ({ex.Message})");
                    return (null, null, 0);
                }
            }
            finally
            {
                if (live != null && !ReferenceEquals(live, vol))
                    live.Dispose();
            }
        }

        // Parent usability gate: resize / re-chunk / grid drift → log the
        // reason and return null (caller falls back to full re-read).
        private SnapshotManifest? CheckParent(SnapshotManifest parent, IBlockSource source)
        {
            if (parent.VolumeLength != source.Length)
            {
                _log.Info($"full image: parent gen {parent.Generation} volume length {parent.VolumeLength} != source length {source.Length}");
                return null;
            }
            if (parent.ChunkMib != _chunkMib)
            {
                _log.Info($"full image: parent gen {parent.Generation} chunk {parent.ChunkMib} MiB != current {_chunkMib} MiB");
                return null;
            }
            if (!string.Equals(parent.Chunker ?? "fixed", _chunker, StringComparison.Ordinal))
            {
                _log.Info($"full image: parent gen {parent.Generation} chunker {parent.Chunker ?? "fixed"} != current {_chunker}");
                return null;
            }
            var grid = GridCount(source.Length, _chunkMib);
            if (parent.Chunks.Count != grid)
            {
                _log.Info($"full image: parent gen {parent.Generation} has {parent.Chunks.Count} chunks, current grid is {grid}");
                return null;
            }
            return parent;
        }

        private static int GridCount(long volumeLength, int chunkMib)
        {
            var chunkBytes = (long)chunkMib * 1024 * 1024;
            return (int)((volumeLength + chunkBytes - 1) / chunkBytes);
        }

        private void SkipUnchanged(int generation)
        {
            _log.Info($"unchanged since gen {generation}, skipping");
            throw new StoredSkippedException(generation);
        }

        private SnapshotManifest ImageFull(IBlockSource source, string name, int generation, string prevDigest, ImageOptions opts, int? skipSince, IProgress<long>? progress = null)
        {
            var entries = new List<ManifestEntry>(GridCount(source.Length, _chunkMib));
            var chunkBytes = _chunkMib * 1024 * 1024;
            EnsureDestinationHeadroom(chunkBytes);
            RecoverOrphanPacks();
            var excl = ResolveExclusions(source, opts);
            var (newChunks, totalBytes, holes) = StreamFullChunks(source, generation, chunkBytes, excl, prevDigest, entries, progress);

            // full re-read with zero new chunks = unchanged.
            if (skipSince != null && newChunks == 0)
                SkipUnchanged(skipSince.Value);

            var (mftDigests, mftRecords, mftRecordBytes) = TryMftBaseline(source, chunkBytes, _log, skipSince != null ? _log : null);
            CheckChangeAlarmAgainstLatest(entries, opts.ForceFull);
            var manifest = ManifestStore.Build(
                generation, name, source.Length, _chunkMib, _zstdLevel,
                ChunkId.KeyId(_key), prevDigest, entries,
                changeCursor: UsnChangeSource.TryCurrentCursor(source, _log),
                layoutFingerprint: CurrentFingerprint(source, opts),
                skippedExclusions: excl != null && excl.ExclusionNames.Count > 0 ? new List<string>(excl.ExclusionNames) : null,
                mftChunkDigests: mftDigests, mftRecordBytes: mftRecordBytes, mftRecordDigests: mftRecords,
                bitLockerState: (source as IBitLockerVolume)?.BitLockerState,
                bitLockerKeyIds: (source as IBitLockerVolume)?.BitLockerKeyIds,
                chunker: _chunker == "buzhash" ? "buzhash" : null);
            ApplyDiskIdentity(manifest, opts);
            ManifestStore.Save(_manifestsDir, manifest, _key, WormMode);
            (source as ICompletableBlockSource)?.MarkCompleted();
            if (manifest.SkippedExclusions != null)
                _log.Warn($"excluded extents restored as zeros: {string.Join(", ", manifest.SkippedExclusions)}");
            _log.Info($"imaged '{name}' gen {generation}: {entries.Count} chunks ({holes} holes), {newChunks} new, {totalBytes} bytes");
            return manifest;
        }

        private (int NewChunks, long TotalBytes, int Holes) StreamFullChunks(
            IBlockSource source, int generation, int chunkBytes, IExclusionResolver? excl, string prevDigest,
            List<ManifestEntry> entries, IProgress<long>? progress)
        {
            var pending = new List<ChunkRow>();
            var packedThisImage = new HashSet<string>(StringComparer.Ordinal);
            var newChunks = 0;
            var totalBytes = 0L;
            var holes = 0;
            var exclBpc = excl?.BytesPerCluster ?? 0;
            var exclRuns = exclBpc > 0 ? excl!.ExcludedRuns() : null;
            using var pack = new PackWriter(_packsDir, encryptHook: _encryptHook, eccOverheadPercent: _eccOverheadPercent, wormMode: WormMode,
                onPackSealed: sealedPack => FlushSealedRows(pending, sealedPack, packedThisImage));
            using var stream = source.OpenRead();
            var enumerable = BuildChunkEnumerable(stream, source, chunkBytes, out var holeMap);
            var planned = PlannedDataBytes(source.Length, chunkBytes, holeMap);
            CheckImageFit(planned, !string.IsNullOrEmpty(prevDigest));
            var reporter = progress ?? LiveProgress.Create(_log, ProgressOpts, "image", planned, MftOf(source), progress) ?? new ImageProgress(_log, planned);
            var done = 0L;
            var window = new EncodeWindow(pack, pending, _zstdLevel, workers: Workers);
            foreach (var item in ChunkPipeline.HashBatched(enumerable, _key, exclRuns, exclBpc, Workers))
            {
                var chunk = item.Chunk;
                if (chunk.IsHole)
                {
                    var holeSize = Math.Min((long)chunkBytes, source.Length - chunk.Offset);
                    entries.Add(ManifestEntry.Hole(holeSize));
                    totalBytes += holeSize;
                    holes++;
                    continue;
                }
                RecordFullChunk(item, generation, chunkBytes, window, packedThisImage, entries, ref totalBytes, ref done, ref newChunks, reporter);
            }
            window.Drain();
            pack.Complete();
            if (pending.Count > 0)
            {
                _index.UpsertBatch(pending);
                pending.Clear();
            }
            if (planned <= 0 || done < planned)
                reporter.Report(planned);
            return (newChunks, totalBytes, holes);
        }

        private void RecordFullChunk(
            HashedChunk item, int generation, int chunkBytes, EncodeWindow window,
            HashSet<string> packedThisImage, List<ManifestEntry> entries,
            ref long totalBytes, ref long done, ref int newChunks, IProgress<long> reporter)
        {
            var chunk = item.Chunk;
            var packed = packedThisImage.Contains(item.Hex);
            var indexed = false;
            if (!packed && _index.TryGet(item.Digest, out var existingRow))
            {
                indexed = true;
                entries.Add(ReuseIndexedEntry(item.Digest, existingRow, item.Hex, chunk.Data.Length, entries.Count, generation));
            }
            else
            {
                entries.Add(new ManifestEntry(item.Hex, chunk.Data.Length));
            }
            totalBytes += chunk.Data.Length;
            done += chunk.Data.Length;
            reporter.Report(done);
            if (!packed && !indexed)
            {
                PackNewFullChunk(item.Digest, item.Hex, chunk.Data, chunkBytes, window, packedThisImage, ref newChunks);
                CorpusEventSource.Log.ChunkWritten(chunk.Data.Length, chunk.Data.Length);
            }
            else
            {
                CorpusEventSource.Log.ChunkDeduped(chunk.Data.Length);
            }
        }

        private void FlushSealedRows(List<ChunkRow> pending, string sealedPack, HashSet<string> packedThisImage)
        {
            if (pending.Count == 0) return;
            var ready = new List<ChunkRow>();
            var keep = new List<ChunkRow>();
            foreach (var row in pending)
            {
                if (string.Equals(row.Pack, sealedPack, StringComparison.Ordinal))
                {
                    ready.Add(row);
                    packedThisImage.Remove(ChunkId.ToHex(row.Digest));
                }
                else
                {
                    keep.Add(row);
                }
            }
            if (ready.Count > 0)
                _index.UpsertBatch(ready);
            pending.Clear();
            pending.AddRange(keep);
        }

        private void PackNewFullChunk(
            byte[] digest, string hex, byte[] data, int chunkBytes, EncodeWindow window,
            HashSet<string> packedThisImage, ref int newChunks)
        {
            packedThisImage.Add(hex);
            window.Add(digest, data);
            newChunks++;
            if ((newChunks & 15) == 0)
                EnsureDestinationHeadroom(chunkBytes);
        }

        // shortcut: sparse hole-skipping is fixed-grid only — buzhash streams dense (deduped by content hash).
        private IEnumerable<Chunk> BuildChunkEnumerable(Stream stream, IBlockSource source, int chunkBytes, out bool[]? holeMap)
        {
            holeMap = null;
            if (_chunker == "buzhash")
            {
                var (minBytes, maxBytes) = Chunker.BuzHashBounds(chunkBytes);
                return Chunker.ReadVariable(stream, chunkBytes, minBytes, maxBytes);
            }
            if (source is ISparseBlockSource sparse)
                holeMap = Chunker.BuildHoleMap(sparse.GetAllocatedRuns(), sparse.BytesPerCluster, source.Length, chunkBytes);
            var map = holeMap;
            return map != null
                ? Chunker.ReadSparse(stream, chunkBytes, i => i < map.Length && map[i])
                : Chunker.Read(stream, chunkBytes);
        }

        private void CheckChangeAlarmAgainstLatest(List<ManifestEntry> entries, bool forceFull)
        {
            if (_changeAlarmPercent <= 0)
                return;
            SnapshotManifest? alarmParent = null;
            var alarmListed = ManifestStore.List(_manifestsDir);
            if (alarmListed.Count > 0)
            {
                var (alarmGen, alarmSnap) = alarmListed[alarmListed.Count - 1];
                alarmParent = ManifestStore.Load(Path.Combine(_manifestsDir, $"{alarmGen:D6}-{alarmSnap}.json"), _key);
            }
            Hardening.CheckChangeAlarm(alarmParent, entries, _changeAlarmPercent, forceFull, _log);
        }

        // Incremental capture: clean chunks reuse the parent's digests with
        // ZERO reads; only dirty chunks are seek-read, hashed, and packed.
        // The child manifest is self-contained (full chunk list) — export
        // and standalone verify never touch the parent.
        private SnapshotManifest ImageIncremental(IBlockSource source, string name, int generation, string prevDigest, SnapshotManifest parent, IncrementalPlan plan, ImageOptions opts, bool skip, IProgress<long>? progress = null)
        {
            var chunkBytes = _chunkMib * 1024 * 1024;
            var grid = GridCount(source.Length, _chunkMib);
            var entries = new List<ManifestEntry>(parent.Chunks.Count);
            var excl = ResolveExclusions(source, opts);
            var (reread, newChunks) = StreamIncrementalChunks(source, generation, parent, plan, chunkBytes, grid, excl, entries, progress);

            // dirty-but-deduped (every re-read chunk already indexed) = unchanged.
            if (skip && newChunks == 0)
                SkipUnchanged(parent.Generation);

            Hardening.CheckChangeAlarm(parent, entries, _changeAlarmPercent, opts.ForceFull, _log);
            var manifest = ManifestStore.Build(
                generation, name, source.Length, _chunkMib, _zstdLevel,
                ChunkId.KeyId(_key), prevDigest, entries, parent.Generation, plan.NewCursor,
                layoutFingerprint: CurrentFingerprint(source, opts),
                skippedExclusions: excl != null && excl.ExclusionNames.Count > 0 ? new List<string>(excl.ExclusionNames) : null,
                mftChunkDigests: plan.NewMftDigests, mftRecordBytes: plan.NewMftRecordBytes,
                mftRecordDigests: plan.NewMftRecordDigests,
                bitLockerState: (source as IBitLockerVolume)?.BitLockerState,
                bitLockerKeyIds: (source as IBitLockerVolume)?.BitLockerKeyIds);
            ApplyDiskIdentity(manifest, opts);
            ManifestStore.Save(_manifestsDir, manifest, _key, WormMode);
            (source as ICompletableBlockSource)?.MarkCompleted();
            _log.Info($"incremental gen {generation} from parent {parent.Generation}: {reread}/{grid} chunks re-read, {newChunks} new");
            return manifest;
        }

        private (int Reread, int NewChunks) StreamIncrementalChunks(
            IBlockSource source, int generation, SnapshotManifest parent, IncrementalPlan plan,
            int chunkBytes, int grid, IExclusionResolver? excl, List<ManifestEntry> entries, IProgress<long>? progress)
        {
            var pending = new List<ChunkRow>();
            var packedThisImage = new Dictionary<string, ManifestEntry>(StringComparer.Ordinal);
            var exclBpc = excl?.BytesPerCluster ?? 0;
            var exclRuns = exclBpc > 0 ? excl!.ExcludedRuns() : null;
            var reread = 0;
            var newChunks = 0;
            using var pack = new PackWriter(_packsDir, encryptHook: _encryptHook, eccOverheadPercent: _eccOverheadPercent, wormMode: WormMode,
                onPackSealed: sealedPack => FlushSealedIncrementalRows(pending, sealedPack, packedThisImage));
            using var stream = source.OpenRead();
            var holeMap = source is ISparseBlockSource sparse
                ? Chunker.BuildHoleMap(sparse.GetAllocatedRuns(), sparse.BytesPerCluster, source.Length, chunkBytes)
                : null;
            var planned = ComputeIncrementalPlannedBytes(source.Length, grid, chunkBytes, holeMap, plan.DirtyChunks);
            var reporter = progress ?? LiveProgress.Create(_log, ProgressOpts, "image", planned, MftOf(source), progress) ?? new ImageProgress(_log, planned);
            var done = 0L;
            var window = new EncodeWindow(pack, pending, _zstdLevel);
            for (var i = 0; i < grid; i++)
            {
                if (holeMap != null && i < holeMap.Length && holeMap[i])
                {
                    entries.Add(ManifestEntry.Hole(Math.Min((long)chunkBytes, source.Length - i * (long)chunkBytes)));
                    continue;
                }
                if (!plan.DirtyChunks.Contains(i))
                {
                    entries.Add(parent.Chunks[i]);
                    continue;
                }
                var data = ReadChunkAt(stream, i, chunkBytes, source.Length);
                reread++;
                if (exclRuns != null && exclRuns.Count > 0)
                    CapturePolicy.ZeroExcludedRanges(data, i * (long)chunkBytes, exclRuns, exclBpc);
                var entry = PackOrReuseIncrementalChunk(parent, i, generation, data, pack, window, pending, packedThisImage, ref newChunks);
                entries.Add(entry);
                done += data.Length;
                reporter.Report(done);
            }
            window.Drain();
            pack.Complete();
            if (pending.Count > 0)
            {
                _index.UpsertBatch(pending);
                pending.Clear();
            }
            if (planned <= 0 || done < planned)
                reporter.Report(planned);
            return (reread, newChunks);
        }

        private void FlushSealedIncrementalRows(List<ChunkRow> pending, string sealedPack, Dictionary<string, ManifestEntry> packedThisImage)
        {
            if (pending.Count == 0) return;
            var ready = new List<ChunkRow>();
            var keep = new List<ChunkRow>();
            foreach (var row in pending)
            {
                if (string.Equals(row.Pack, sealedPack, StringComparison.Ordinal))
                {
                    ready.Add(row);
                    packedThisImage.Remove(ChunkId.ToHex(row.Digest));
                }
                else
                {
                    keep.Add(row);
                }
            }
            if (ready.Count > 0)
                _index.UpsertBatch(ready);
            pending.Clear();
            pending.AddRange(keep);
        }

        private static long ComputeIncrementalPlannedBytes(long sourceLength, int grid, int chunkBytes, bool[]? holeMap, IReadOnlySet<long> dirtyChunks)
        {
            var planned = 0L;
            for (var i = 0; i < grid; i++)
            {
                if (!dirtyChunks.Contains(i)) continue;
                if (holeMap != null && i < holeMap.Length && holeMap[i]) continue;
                planned += Math.Min((long)chunkBytes, sourceLength - i * (long)chunkBytes);
            }
            return planned;
        }

        private ManifestEntry PackOrReuseIncrementalChunk(
            SnapshotManifest parent, int index, int generation, byte[] data,
            PackWriter pack, EncodeWindow window, List<ChunkRow> pending,
            Dictionary<string, ManifestEntry> packedThisImage, ref int newChunks)
        {
            var digest = ChunkId.ComputeId(data, _key);
            var hex = ChunkId.ToHex(digest);
            if (packedThisImage.TryGetValue(hex, out var proto))
                return proto;
            if (_index.TryGet(digest, out var row))
                return ReuseIndexedEntry(digest, row, hex, data.Length, index, generation);
            if (TryPackDelta(parent, index, data, hex, digest, pack, pending, packedThisImage))
            {
                var entry = packedThisImage[hex];
                newChunks++;
                return entry;
            }
            var whole = new ManifestEntry(hex, data.Length);
            packedThisImage[hex] = whole;
            window.Add(digest, data);
            newChunks++;
            return whole;
        }

        // capture: try patch-from the parent-gen same-index chunk.
        // Smaller-wins per chunk (delta payload incl. 32B base digest must
        // beat whole-compressed, mirroring the raw-if-larger rule), depth-1
        // enforced by SELECTION (parent must be entry-marked whole — a delta
        // is never a base, so chains are unproducible). False = caller stores
        // whole; every fallback here is data-safe (bytes come from source),
        // so unresolvable bases fall back instead of failing the image —
        // the read path has no fallback and fails loud instead.
        private bool TryPackDelta(SnapshotManifest parent, long index, byte[] data, string hex, byte[] digest,
            PackWriter pack, List<ChunkRow> pending, Dictionary<string, ManifestEntry> packedThisImage)
        {
            if (_deltaCodec == null)
                return false;
            if (index < 0 || index >= parent.Chunks.Count)
                return false;
            var prev = parent.Chunks[(int)index];
            if (prev.IsHole || prev.BaseDigestHex != null)
                return false;
            var baseBytes = TryReadChunkBytes(new ManifestEntry(prev.DigestHex, prev.Size));
            if (baseBytes == null)
                return false;
            if (!_deltaCodec.TryCreatePatch(baseBytes, data, out var patch))
                return false;
            var whole = Compression.Encode(data, _zstdLevel);
            if ((long)patch.Length + DeltaFormat.BaseBytes >= whole.Payload.Length)
                return false;
            byte[] baseDigest;
            try
            {
                baseDigest = Convert.FromHexString(prev.DigestHex);
            }
            catch (FormatException)
            {
                return false;
            }
            var payload = new byte[DeltaFormat.BaseBytes + patch.Length];
            Buffer.BlockCopy(baseDigest, 0, payload, 0, DeltaFormat.BaseBytes);
            Buffer.BlockCopy(patch, 0, payload, DeltaFormat.BaseBytes, patch.Length);
            var (packName, offset) = pack.Add(digest, payload, data.Length, _deltaCodec.CodecId);
            pending.Add(new ChunkRow(digest, data.Length, payload.Length, packName, offset));
            packedThisImage[hex] = new ManifestEntry(hex, data.Length, BaseDigestHex: prev.DigestHex, DeltaCodec: _deltaCodec.CodecId);
            return true;
        }

        // A dirty chunk whose bytes already live in the store reuses the
        // stored kind: entry marking must match the blob or readers decode
        // wrong. Header peek only (no decode on the capture path). A foreign
        // codec byte fails loud — never a silent whole.
        private ManifestEntry ReuseIndexedEntry(byte[] digest, ChunkRow row, string hex, int length, long chunkIndex, int generation)
        {
            var packPath = PackPathGuard.ResolveContained(_packsDir, row.Pack);
            byte codec;
            try
            {
                codec = PackReader.PeekCodec(packPath, row.PackOffset);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new InvalidDataException($"snapshot {generation} chunk {chunkIndex}: indexed chunk {hex} unreadable ({ex.Message})", ex);
            }
            if (codec == Compression.CodecRaw || codec == Compression.CodecZstd)
                return new ManifestEntry(hex, length);
            if (_deltaCodec != null && codec == _deltaCodec.CodecId)
            {
                var blob = PackReader.ReadBlob(packPath, row.PackOffset, PackPathGuard.CheckedStoredBytes(row.StoredBytes));
                if (blob.Payload.Length < DeltaFormat.BaseBytes)
                    throw new InvalidDataException($"snapshot {generation} chunk {chunkIndex}: delta entry truncated");
                return new ManifestEntry(hex, length,
                    BaseDigestHex: ChunkId.ToHex(blob.Payload[..DeltaFormat.BaseBytes]),
                    DeltaCodec: codec);
            }
            throw new InvalidDataException($"snapshot {generation} chunk {chunkIndex}: indexed chunk {hex} has unknown codec {codec} (old reader cannot read it)");
        }

        private static byte[] ReadChunkAt(Stream stream, long index, int chunkBytes, long volumeLength)
        {
            stream.Seek(index * (long)chunkBytes, SeekOrigin.Begin);
            var want = (int)Math.Min((long)chunkBytes, volumeLength - index * (long)chunkBytes);
            var data = new byte[want];
            var filled = 0;
            int n;
            while (filled < want && (n = stream.Read(data, filled, want - filled)) > 0)
                filled += n;
            if (filled != want)
                throw new IOException($"short read at chunk {index}: {filled} of {want}");
            return data;
        }

        // Whole-disk image (spec §1.2/§5): one ordinary manifest per
        // non-skipped partition (own generation, own ParentGeneration chain
        // via the existing Image path with an explicit per-partition parent)
        // plus one sealed layout sidecar in layouts/. Real-disk enumeration
        // (GPT+VSS+ESP) arrives via DiskImager.CapturePlan; without it there
        // is nothing to enumerate — fail loud, never an empty layout.
    }
}
