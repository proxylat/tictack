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
    // §12.8: thrown when skip-if-unchanged finds zero new chunks. Carries the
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
    public sealed class Store : IDisposable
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
        // §12.7 seam: null = no delta codec wired (old behavior; delta reads
        // refuse loud). The winning codec plugs in here post-spike.
        private readonly IDeltaCodec? _deltaCodec;
        // Change-alarm threshold (gap 4): percent of gen churn that refuses
        // the commit unless --force-full. 0 = off (current behavior).
        private readonly double _changeAlarmPercent;
        private readonly DeltaChunkReader? _deltaReader;
        private bool _disposed;

        // §12.4 bounded parallel-encode window: collect (digest, data)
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

        // §12.10 image progress: restore-shaped % + MB/s log lines at 2 Hz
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

        // Restic-style console progress wiring (Program.CreateStore sets it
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

        // §12.8 skipIfUnchanged: --force-full wins (explicit full means full);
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

        private static IChangeSource DefaultChangeSource() => new MftDigestChangeSource();

        // Item 1-minimal guard: fingerprint mismatch proves defrag/optimize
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
            var (newChunks, totalBytes, holes) = StreamFullChunks(source, chunkBytes, excl, prevDigest, entries, progress);

            // §12.8: full re-read with zero new chunks = unchanged.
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
            IBlockSource source, int chunkBytes, IExclusionResolver? excl, string prevDigest,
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
                entries.Add(new ManifestEntry(item.Hex, chunk.Data.Length));
                totalBytes += chunk.Data.Length;
                done += chunk.Data.Length;
                reporter.Report(done);
                if (!packedThisImage.Contains(item.Hex) && !_index.TryGet(item.Digest, out _))
                {
                    PackNewFullChunk(item.Digest, item.Hex, chunk.Data, chunkBytes, window, packedThisImage, ref newChunks);
                    CorpusEventSource.Log.ChunkWritten(chunk.Data.Length, chunk.Data.Length);
                }
                else
                {
                    CorpusEventSource.Log.ChunkDeduped(chunk.Data.Length);
                }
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

            // §12.8: dirty-but-deduped (every re-read chunk already indexed) = unchanged.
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

        // §12.7 capture: try patch-from the parent-gen same-index chunk.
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
            byte codec;
            try
            {
                codec = PackReader.PeekCodec(Path.Combine(_packsDir, row.Pack), row.PackOffset);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new InvalidDataException($"snapshot {generation} chunk {chunkIndex}: indexed chunk {hex} unreadable ({ex.Message})", ex);
            }
            if (codec == Compression.CodecRaw || codec == Compression.CodecZstd)
                return new ManifestEntry(hex, length);
            if (_deltaCodec != null && codec == _deltaCodec.CodecId)
            {
                var blob = PackReader.ReadBlob(Path.Combine(_packsDir, row.Pack), row.PackOffset, (int)row.StoredBytes);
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
        public DiskLayout ImageDisk(int diskNumber, string name, DiskImageOptions opts, bool skipIfUnchanged = false)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(opts);
            var capture = DiskImager.CapturePlan?.Invoke(diskNumber, _log)
                ?? throw new InvalidOperationException($"disk {diskNumber}: no capture backend (elevated Windows GPT path not wired; Linux disk verbs exit 1)");
            try
            {
                DiskImager.RefuseIfLocked(diskNumber, capture.Partitions, _log);
            }
            catch
            {
                foreach (var part in capture.Partitions)
                    part.Source?.Dispose();
                throw;
            }
            return ImageDisk(diskNumber, name, opts, capture, skipIfUnchanged);
        }

        internal DiskLayout ImageDisk(int diskNumber, string name, DiskImageOptions opts, DiskCapturePlan plan, bool skipIfUnchanged = false)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(opts);
            ArgumentNullException.ThrowIfNull(plan);
            // §12.8 disk: skip only when EVERY partition plan is empty, else a
            // normal run (per-partition Image calls below run with skip OFF —
            // an empty single-partition plan must not abort the whole disk).
            if (skipIfUnchanged && !opts.ForceFull && DiskPlansAllEmpty(diskNumber, plan, opts, out var skipGen))
                SkipUnchanged(skipGen);
            var layout = new DiskLayout
            {
                SchemaVersion = 1,
                DiskNumber = diskNumber,
                DiskGuid = plan.DiskGuid,
                DiskSizeBytes = plan.DiskSizeBytes,
                SectorSizeBytes = plan.SectorSizeBytes,
                Style = "gpt",
            };
            var maxGen = 0;
            // §12.10 disk: one aggregated progress series across
            // partitions (no per-partition spam). Total = imagable
            // partition bytes; each partition reports local bytes shifted
            // into disk-cumulative, then snaps to its full length when
            // done (incremental partitions only re-read dirty bytes, so
            // without the snap the series could never reach 100%).
            var diskTotal = 0L;
            foreach (var part in plan.Partitions)
            {
                if (!part.Skipped && part.Source != null)
                    diskTotal += part.Source.Length;
            }
            IProgress<long>? diskProgress = null;
            if (diskTotal > 0)
                diskProgress = LiveProgress.Create(_log, ProgressOpts, "image", diskTotal, null) ?? new ImageProgress(_log, diskTotal);
            var diskDone = 0L;
            try
            {
                foreach (var part in plan.Partitions)
                    ImageDiskPartition(diskNumber, name, opts, part, layout, diskProgress, ref maxGen, ref diskDone);
            }
            finally
            {
                foreach (var part in plan.Partitions)
                    part.Source?.Dispose();
            }
            layout.Generation = maxGen;
            LayoutStore.Save(_layoutsDir, layout, _key);
            _log.Info($"imaged disk {diskNumber} '{name}': {layout.Partitions.Count} partitions, layout gen {maxGen}");
            return layout;
        }

        private void ImageDiskPartition(
            int diskNumber, string name, DiskImageOptions opts, PartitionImageInput part,
            DiskLayout layout, IProgress<long>? diskProgress, ref int maxGen, ref long diskDone)
        {
            var key = DiskImager.PartitionKey(diskNumber, part.PartitionNumber, part.UniqueGuid);
            var record = new PartitionRecord
            {
                PartitionNumber = part.PartitionNumber, Name = part.Name, TypeGuid = part.TypeGuid,
                UniqueGuid = part.UniqueGuid, FirstLba = part.FirstLba, LastLba = part.LastLba,
                AttributeFlags = part.AttributeFlags,
                OffsetBytes = part.OffsetBytes, LengthBytes = part.LengthBytes, Filesystem = part.Filesystem,
                Skipped = part.Skipped, SkipReason = part.SkipReason, SnapshotGeneration = 0, PartitionKey = key,
            };
            layout.Partitions.Add(record);
            if (part.Skipped || part.Source == null)
                return;
            var parent = ResolveDiskParent(key, part.Filesystem, part.PartitionNumber, opts);
            IExclusionResolver? excl = null;
            ILayoutFingerprintProvider? layoutFp = null;
            if (part.Source is IMftVolume mft)
            {
                layoutFp = new MftRunFingerprint(mft);
                if (opts.Exclusions is { Count: > 0 })
                    excl = SafeBuildMftExclusions(mft, opts.Exclusions, _log);
            }
            var imageOpts = parent != null
                ? new ImageOptions(ParentGeneration: parent.Generation, Incremental: !opts.Differential, Differential: opts.Differential, VerifyBlocks: opts.VerifyBlocks, ChangeSource: part.ChangeSource, Layout: layoutFp, Exclusions: excl, PartitionKey: key, DiskNumber: diskNumber, PartitionNumber: part.PartitionNumber)
                : new ImageOptions(VerifyBlocks: opts.VerifyBlocks, ChangeSource: part.ChangeSource, Layout: layoutFp, Exclusions: excl, PartitionKey: key, DiskNumber: diskNumber, PartitionNumber: part.PartitionNumber);
            var manifest = Image(part.Source, name, imageOpts,
                progress: diskProgress != null ? new OffsetProgress(diskProgress, diskDone) : null);
            record.SnapshotGeneration = manifest.Generation;
            if (manifest.Generation > maxGen)
                maxGen = manifest.Generation;
            diskDone += part.Source.Length;
            diskProgress?.Report(diskDone);
        }

        private sealed class MftRunFingerprint(IMftVolume mft) : ILayoutFingerprintProvider
        {
            public string? LayoutFingerprint() => mft.MftRuns.Count > 0 ? CapturePolicy.ComputeLayoutFingerprint(mft.MftRuns) : null;
        }

        private static IExclusionResolver? SafeBuildMftExclusions(IMftVolume mft, IReadOnlyList<string> exclusions, ILogger log)
        {
            try
            {
                return MftExclusionResolver.Build(exclusions, mft.Enumerate(), mft.GetRecordBytes, mft.BytesPerCluster, mft.BytesPerRecord, mft.MftRuns);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                log.Warn("disk partition exclusions disabled, capturing all (" + ex.Message + ")");
                return null;
            }
        }

        private static void ApplyDiskIdentity(SnapshotManifest manifest, ImageOptions opts)
        {
            if (string.IsNullOrEmpty(opts.PartitionKey)) return;
            manifest.PartitionKey = opts.PartitionKey;
            if (opts.DiskNumber.HasValue) manifest.DiskNumber = opts.DiskNumber.Value;
            if (opts.PartitionNumber.HasValue) manifest.PartitionNumber = opts.PartitionNumber.Value;
        }

        // Shared by the disk loop and the §12.8 all-empty pre-check: newest
        // manifest for this partition key (explicit --parent gen or latest),
        // ReFS forced back to full. Behavior-identical to the inline code it
        // replaces (same loads, same Warn line).
        private SnapshotManifest? ResolveDiskParent(string key, string filesystem, int partitionNumber, DiskImageOptions opts)
        {
            SnapshotManifest? parent = null;
            if (!opts.ForceFull)
            {
                if (opts.ParentLayoutGen > 0)
                {
                    // --parent: newest manifest for this key at/below the
                    // layout gen; a key the old layout never had images
                    // full for that partition.
                    foreach (var (gen, snap) in ManifestStore.List(_manifestsDir))
                    {
                        if (gen > opts.ParentLayoutGen)
                            continue;
                        var candidate = ManifestStore.Load(Path.Combine(_manifestsDir, $"{gen:D6}-{snap}.json"), _key);
                        if (string.Equals(candidate.PartitionKey, key, StringComparison.Ordinal)
                            && (parent == null || candidate.Generation > parent.Generation))
                            parent = candidate;
                    }
                }
                else if (opts.Incremental)
                {
                    parent = FindPartitionParent(key);
                }
            }
            // Item 3: ReFS is incremental-ineligible (USN/MFT path is
            // NTFS-only) → refuse loud, image full for that partition.
            if (parent != null && FsTypePolicy.DecideFilesystem(filesystem) == CaptureDecision.FullOnlyLoud)
            {
                _log.Warn($"full image: partition {partitionNumber} filesystem '{filesystem}' is incremental-ineligible (ReFS), re-reading all chunks");
                parent = null;
            }
            return parent;
        }

        // §12.8 disk gate: true only when every imagable partition has a
        // parent AND a computable empty plan. Any parent-less partition, null
        // plan (full re-read), or dirty chunk forces a normal run. skipGen =
        // latest manifest gen for the skip line. No imagable partitions, or
        // an imageless store, never skips.
        private bool DiskPlansAllEmpty(int diskNumber, DiskCapturePlan plan, DiskImageOptions opts, out int skipGen)
        {
            skipGen = 0;
            var imagable = 0;
            var latest = ManifestStore.List(_manifestsDir);
            if (latest.Count == 0)
                return false;
            skipGen = latest[latest.Count - 1].Generation;
            var chunkBytes = _chunkMib * 1024 * 1024;
            foreach (var part in plan.Partitions)
            {
                if (part.Skipped || part.Source == null)
                    continue;
                imagable++;
                var key = DiskImager.PartitionKey(diskNumber, part.PartitionNumber, part.UniqueGuid);
                var parent = ResolveDiskParent(key, part.Filesystem, part.PartitionNumber, opts);
                if (parent == null)
                    return false;
                var partPlan = (part.ChangeSource ?? DefaultChangeSource()).Plan(parent, part.Source, chunkBytes, _log);
                if (partPlan == null || partPlan.DirtyChunks.Count > 0)
                    return false;
            }
            return imagable > 0;
        }
        // corrupt → throw like Image today. Resized partitions fall back to
        // full via the existing CheckParent length gate (no code here); ESP
        // (ChangeCursor null) falls back via a null Plan (no code here).
        // Newest manifest with equal PartitionKey. Loads are HMAC-checked,
        // corrupt → throw like Image today. Resized partitions fall back to
        // full via the existing CheckParent length gate (no code here); ESP
        // (ChangeCursor null) falls back via a null Plan (no code here).
        private SnapshotManifest? FindPartitionParent(string partitionKey)
        {
            SnapshotManifest? best = null;
            foreach (var (gen, snap) in ManifestStore.List(_manifestsDir))
            {
                var candidate = ManifestStore.Load(Path.Combine(_manifestsDir, $"{gen:D6}-{snap}.json"), _key);
                if (string.Equals(candidate.PartitionKey, partitionKey, StringComparison.Ordinal)
                    && (best == null || candidate.Generation > best.Generation))
                    best = candidate;
            }
            return best;
        }

        // Landing-zone fast capture (item 16 DEFAULT ingest path): hash + land
        // raw chunk files with zero compression/dedup/index IO, seal the
        // manifest immediately. Snapshots export pre-optimize via landing
        // read-through; OptimizeLanding folds chunks into packs on idle.
        // Full-capture only (incremental+landing composes at the next rung).
        // Landing files are plaintext even for encrypted stores (same trust
        // boundary as the store dir); digests still bind the encryption key.
        // shortcut: no fsync on landing writes (speed over crash-proofing —
        // a torn chunk fails the digest check loud and re-images from source).
        // §12.8 skipIfUnchanged: digest plan up front (MFT read only, cheap);
        // empty → skip before bulk streaming. No plan (non-MFT sources) →
        // stream, then withhold when zero new chunks (index-hit every chunk).
        public SnapshotManifest ImageFast(IBlockSource source, string name, ImageOptions? opts = null, bool skipIfUnchanged = false)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(name);
            opts ??= new ImageOptions();
            if (opts.Incremental || opts.ParentGeneration > 0)
                throw new InvalidOperationException("ImageFast is full-capture only (incremental+landing is a later rung)");
            if (_chunker == "buzhash")
                throw new InvalidOperationException("ImageFast (landing ingest) is fixed-chunker only; use Image for buzhash snapshots");
            var generation = ManifestStore.NextGeneration(_manifestsDir);
            var existing = ManifestStore.List(_manifestsDir);
            var prevDigest = "";
            SnapshotManifest? skipParent = null;
            SnapshotManifest? alarmParent = null;
            if (existing.Count > 0)
            {
                var (gen, snap) = existing[existing.Count - 1];
                var latest = ManifestStore.Load(Path.Combine(_manifestsDir, $"{gen:D6}-{snap}.json"), _key);
                prevDigest = latest.Hmac;
                alarmParent = latest;
                if (skipIfUnchanged && !opts.ForceFull)
                    skipParent = latest;
            }
            var chunkBytes = _chunkMib * 1024 * 1024;
            TrySkipFastImage(skipParent, source, opts, chunkBytes);
            Directory.CreateDirectory(_landingDir);
            EnsureDestinationHeadroom(chunkBytes);
            RecoverOrphanPacks();
            var resumedHexes = BeginLandingResume(CurrentLandingFingerprint(source, opts));
            var entries = new List<ManifestEntry>(GridCount(source.Length, _chunkMib));
            var excl = ResolveExclusions(source, opts);
            var (holes, landed, newChunks, landedThisRun) = StreamFastLandingChunks(source, chunkBytes, excl, resumedHexes, skipParent != null, entries);
            if (skipParent != null && (newChunks == 0 || EntriesEqualExceptSys(entries, skipParent, source, chunkBytes)))
            {
                foreach (var path in landedThisRun)
                    File.Delete(path);
                SkipUnchanged(skipParent.Generation);
            }
            return SaveFastManifest(generation, name, prevDigest, source, opts, chunkBytes, excl, alarmParent, skipParent != null, entries, holes, landed);
        }

        private void TrySkipFastImage(SnapshotManifest? skipParent, IBlockSource source, ImageOptions opts, int chunkBytes)
        {
            if (skipParent == null)
                return;
            var skipPlan = (opts.ChangeSource ?? DefaultChangeSource()).Plan(skipParent, source, chunkBytes, _log);
            if (skipPlan != null && (PlanMatchesExceptSys(skipPlan, source, chunkBytes, _log)
                || RecordsMatchExceptSys(skipParent, skipPlan, source, _log)))
                SkipUnchanged(skipParent.Generation);
        }

        private SnapshotManifest SaveFastManifest(
            int generation, string name, string prevDigest, IBlockSource source, ImageOptions opts, int chunkBytes,
            IExclusionResolver? excl, SnapshotManifest? alarmParent, bool hasSkipParent, List<ManifestEntry> entries, int holes, int landed)
        {
            var (mftDigests, mftRecords, mftRecordBytes) = TryMftBaseline(source, chunkBytes, _log, hasSkipParent ? _log : null);
            Hardening.CheckChangeAlarm(alarmParent, entries, _changeAlarmPercent, opts.ForceFull, _log);
            var manifest = ManifestStore.Build(
                generation, name, source.Length, _chunkMib, _zstdLevel,
                ChunkId.KeyId(_key), prevDigest, entries,
                changeCursor: UsnChangeSource.TryCurrentCursor(source, _log),
                layoutFingerprint: CurrentFingerprint(source, opts),
                skippedExclusions: excl != null && excl.ExclusionNames.Count > 0 ? new List<string>(excl.ExclusionNames) : null,
                mftChunkDigests: mftDigests, mftRecordBytes: mftRecordBytes, mftRecordDigests: mftRecords,
                bitLockerState: (source as IBitLockerVolume)?.BitLockerState,
                bitLockerKeyIds: (source as IBitLockerVolume)?.BitLockerKeyIds);
            ManifestStore.Save(_manifestsDir, manifest, _key, WormMode);
            if (manifest.SkippedExclusions != null)
                _log.Warn($"excluded extents restored as zeros: {string.Join(", ", manifest.SkippedExclusions)}");
            _log.Info($"fast-imaged '{name}' gen {generation}: {entries.Count} chunks ({holes} holes), {landed} landed (optimize pending)");
            return manifest;
        }

        private (int Holes, int Landed, int NewChunks, List<string> LandedThisRun) StreamFastLandingChunks(
            IBlockSource source, int chunkBytes, IExclusionResolver? excl, IReadOnlySet<string> resumedHexes,
            bool hasSkipParent, List<ManifestEntry> entries)
        {
            var exclBpc = excl?.BytesPerCluster ?? 0;
            var exclRuns = exclBpc > 0 ? excl!.ExcludedRuns() : null;
            var holes = 0;
            var landed = 0;
            var newChunks = 0;
            var packedThisImage = new HashSet<string>(StringComparer.Ordinal);
            var landedThisRun = new List<string>();
            using var stream = source.OpenRead();
            var holeMap = source is ISparseBlockSource sparse
                ? Chunker.BuildHoleMap(sparse.GetAllocatedRuns(), sparse.BytesPerCluster, source.Length, chunkBytes)
                : null;
            var enumerable = holeMap != null
                ? Chunker.ReadSparse(stream, chunkBytes, i => i < holeMap.Length && holeMap[i])
                : Chunker.Read(stream, chunkBytes);
            var planned = PlannedDataBytes(source.Length, chunkBytes, holeMap);
            CheckImageFit(planned, hasSkipParent);
            var reporter = LiveProgress.Create(_log, ProgressOpts, "image", planned, MftOf(source)) ?? new ImageProgress(_log, planned);
            var done = 0L;
            foreach (var item in ChunkPipeline.HashBatched(enumerable, _key, exclRuns, exclBpc, Workers))
            {
                var chunk = item.Chunk;
                if (chunk.IsHole)
                {
                    entries.Add(ManifestEntry.Hole(Math.Min((long)chunkBytes, source.Length - chunk.Offset)));
                    holes++;
                    continue;
                }
                entries.Add(new ManifestEntry(item.Hex, chunk.Data.Length));
                done += chunk.Data.Length;
                reporter.Report(done);
                if (!packedThisImage.Contains(item.Hex) && !_index.TryGet(item.Digest, out _))
                {
                    packedThisImage.Add(item.Hex);
                    newChunks++;
                }
                if (!resumedHexes.Contains(item.Hex) && LandChunk(item.Hex, chunk.Data))
                {
                    landed++;
                    landedThisRun.Add(Path.Combine(_landingDir, item.Hex + ".chunk"));
                    if ((landed & 15) == 0)
                        EnsureDestinationHeadroom(chunkBytes);
                }
            }
            if (planned <= 0 || done < planned)
                reporter.Report(planned);
            return (holes, landed, newChunks, landedThisRun);
        }

        // Crash-safe loose write: skip-if-present (intra-landing dedup, no
        // index IO), else tmp + rename. Same bytes per digest, so a raced
        // overwrite is harmless.
        private bool LandChunk(string hex, byte[] data)
        {
            var path = Path.Combine(_landingDir, hex + ".chunk");
            if (File.Exists(path))
                return false;
            AtomicFile.WriteAllBytes(path, data, overwrite: true);
            return true;
        }

        // Every non-hole digest referenced by any committed manifest.
        // Null when the manifests cannot be enumerated or a manifest
        // fails its HMAC load: the caller keeps all landed chunks rather
        // than risk stranding a snapshot it cannot see.
        private HashSet<string>? ReferencedLandingHexes()
        {
            IReadOnlyList<(int Generation, string Name)> list;
            try
            {
                list = ManifestStore.List(_manifestsDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
            var refs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (gen, name) in list)
            {
                SnapshotManifest manifest;
                try
                {
                    manifest = ManifestStore.Load(Path.Combine(_manifestsDir, $"{gen:D6}-{name}.json"), _key);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    return null;
                }
                foreach (var entry in manifest.Chunks)
                {
                    if (!entry.IsHole && !string.IsNullOrEmpty(entry.DigestHex))
                        refs.Add(entry.DigestHex);
                }
            }
            return refs;
        }

        // §12.8 pre-stream gate: dirty confined to FRN<16 sys extents
        // (MFT/$MFTMirr/$LogFile churn, mapped through the CURRENT volume
        // geometry) still skips, plus the named advisory mask ($TxfLog,
        // $UsnJrnl — see MftSkipMask). Non-MFT sources and unreadable sys
        // runs stay strict. Capture plans are untouched — only the skip
        // DECISION ignores sys dirt.
        private static bool PlanMatchesExceptSys(IncrementalPlan plan, IBlockSource source, int chunkBytes, ILogger log)
        {
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(log);
            if (plan.DirtyChunks.Count == 0)
                return true;
            if (source is not IMftVolume vol)
                return false;
            var mask = MftSkipMask.Resolve(vol, log);
            if (mask == null)
                return false;
            var sysChunks = CapturePolicy.DirtyChunksForRuns(mask.Value.Runs, vol.BytesPerCluster, chunkBytes);
            var anyOutside = false;
            var firstOutside = new List<long>();
            foreach (var c in plan.DirtyChunks)
            {
                if (sysChunks.Contains(c))
                    continue;
                anyOutside = true;
                if (firstOutside.Count < 8)
                    firstOutside.Add(c);
            }
            log.Info($"skip-plan: {plan.DirtyChunks.Count} dirty, {sysChunks.Count} sys-chunks, first-outside: [{string.Join(",", firstOutside)}]");
            return !anyOutside;
        }

        // §12.8 pre-stream record gate: per-record digest diff confined to
        // sys FRNs 0..15 (EXCEPT the root, FRN 5: SI-masked, index-sensitive)
        // plus the advisory set ($TxfLog subtree + $Tops/$TxfLog.blf,
        // orphan TxF containers, $UsnJrnl host, the SVI dir + its {guid}
        // diff files) still skips. This is what fires on live NTFS, where
        // the LSN-inclusive group digest flips group 0 on any VSS touch and
        // the group expansion above unions every live file's extents (MFT
        // valid data ≪ records/group, so group 0 holds every file).
        //
        // No extent math here, deliberately: any live non-resident user
        // record's runs are user chunks, so changed-user-record ⟹ refuse
        // decides identically to an extent check; the sole divergence would
        // be a resident-only user file (extents = its record cluster, inside
        // the $MFT runs) — and a changed resident file IS a user change, so
        // refusing is the correct call, not a missed skip.
        //
        // Live-only sets: a slot sentinel-absent on EITHER side (dead/empty:
        // no restorable data, shadow-unstable) drops out of the changed-set
        // computation — not a veto, not counted. A slot live in both with
        // differing skip-digest = changed (FRN-membership rule vs advisory
        // unchanged). Growth tail stays strict: a LIVE slot past the parent
        // count is an unproven new allocation → refuse (the backstop
        // decides); a sentinel tail slot is proven empty → drops out.
        private static bool RecordsMatchExceptSys(SnapshotManifest parent, IncrementalPlan plan, IBlockSource source, ILogger log)
        {
            ArgumentNullException.ThrowIfNull(parent);
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(log);
            var parentRecords = parent.MftRecordDigests;
            var currentRecords = plan.NewMftRecordDigests;
            if (parentRecords == null || parentRecords.Count == 0
                || currentRecords == null || currentRecords.Count == 0)
                return false; // old manifest or non-MFT plan: abstain to the backstop
            if (parent.MftRecordDigestVersion != MftDigest.SkipRecordVersion)
                return false; // record-digest version drift (masking changed): refuse once to the backstop, self-heal next gen
            if (source is not IMftVolume vol)
                return false;
            if (vol.BytesPerRecord != parent.MftRecordBytes)
                return false;
            if (currentRecords.Count < parentRecords.Count)
                return false; // shrink: reformat-level surgery, like DiffGroups
            // §9 design B: the compared record lists are LIVE-view (stored by
            // TryMftBaseline, computed by PlanDirty — both live), so the
            // advisory mask resolves from the LIVE geometry too. The live
            // handle stays open through the comparison loop: when the veto
            // rests on a tiny outside-sys set it is re-read below (race
            // net), then released.
            var liveVol = source is ILiveMftVolumeProvider provider ? provider.TryOpenLiveMft(log) : null;
            try
            {
                var mask = MftSkipMask.Resolve(liveVol ?? vol, log);
                if (mask == null)
                    return false;
                var firstOutside = CompareRecordDigests(parentRecords, currentRecords, mask.Value.AdvisoryRecords, log);
                if (firstOutside.Count == 0)
                    return true;
                return RetryOutsideSys(parentRecords, liveVol, firstOutside, log);
            }
            finally
            {
                if (liveVol != null && !ReferenceEquals(liveVol, vol))
                    liveVol.Dispose();
            }
        }

        private static List<long> CompareRecordDigests(
            IReadOnlyList<string> parentRecords, IReadOnlyList<string> currentRecords,
            IReadOnlySet<long> advisoryRecords, ILogger log)
        {
            var changed = 0;
            var live = 0;
            var dead = 0;
            var empty = 0;
            var firstOutside = new List<long>();
            var common = Math.Min(parentRecords.Count, currentRecords.Count);
            for (var r = 0; r < currentRecords.Count; r++)
            {
                var cur = currentRecords[r];
                if (!MftDigest.IsLiveDigest(cur))
                {
                    if (string.Equals(cur, MftDigest.DeadRecordSentinel, StringComparison.Ordinal)) dead++;
                    else empty++;
                    continue;
                }
                live++;
                if (r >= common)
                {
                    changed++;
                    if (!IsSysMaskedRecord(r, advisoryRecords) && firstOutside.Count < 8)
                        firstOutside.Add(r);
                    continue;
                }
                if (!MftDigest.IsLiveDigest(parentRecords[r]) || string.Equals(parentRecords[r], cur, StringComparison.Ordinal))
                    continue;
                changed++;
                if (!IsSysMaskedRecord(r, advisoryRecords) && firstOutside.Count < 8)
                    firstOutside.Add(r);
            }
            log.Info($"skip-records: {changed} changed of {live} records, outside-sys: [{string.Join(",", firstOutside)}], dead:{dead} empty:{empty}");
            return firstOutside;
        }

        // §9 design-B race net (B6P/B6Q: FRN 38 = U:\big re-stamps its USN on
        // EVERY shadow create, and the live record sweep is N non-atomic
        // per-record FSCTLs issued right after our own create): the sweep can
        // catch one slot mid-rewrite and present transient bytes the
        // quiescent raw probes never show, vetoing an idle pair. When the
        // veto rests on a tiny outside-sys set, re-read JUST those slots live
        // after a short settle and re-compare: a torn read won't repeat,
        // persistent dirt will. Never wrong-skips (skip needs fresh bytes ==
        // parent bytes), never blinds (no new masking — index/content bytes
        // stay sensitive; a real child create/delete under the dir persists
        // and still vetoes), never bulk-reads (a few record FSCTLs, not the
        // volume stream). Growth-tail slots (no parent entry) keep vetoing.
        internal const int SkipRecordRetryMaxOutside = 2;
        internal const int SkipRecordRetryDelayMs = 250;
        // Settle-across-the-boundary (B6S: the single +250ms re-read still
        // lands inside the create-coupled transition — the sweep's
        // stabilization agrees µs-apart on transitional bytes, so one retry
        // cannot outlast a lazy-flush rewrite): re-read in bounded rounds
        // until every veto slot matches the parent (transient → skip) or
        // the fresh reads go byte-stable across rounds while still
        // differing (persistent → veto). Round exhaustion vetoes
        // (fail-safe). One log line, same format as before.
        internal const int SkipRecordRetryAttempts = 12;

        private static bool RetryOutsideSys(IReadOnlyList<string> parentRecords, IMftVolume? liveVol, IReadOnlyList<long> outside, ILogger log)
        {
            if (liveVol == null || outside.Count == 0 || outside.Count > SkipRecordRetryMaxOutside)
                return false;
            var still = new List<long>(outside);
            Dictionary<long, string>? prevFresh = null;
            var stableRounds = 0;
            for (var attempt = 0; attempt < SkipRecordRetryAttempts && still.Count > 0; attempt++)
            {
                Thread.Sleep(SkipRecordRetryDelayMs);
                byte[]? bitmap = null;
                try
                {
                    bitmap = liveVol.GetMftAllocationBitmap();
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    // Null → byte-fallback classification, same as the main pass.
                }
                var fresh = new Dictionary<long, string>();
                var next = new List<long>();
                foreach (var r in still)
                {
                    byte[] bytes;
                    try
                    {
                        bytes = MftDigest.ReadStableRecordBytes(liveVol, (ulong)r);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                    {
                        return false; // unreadable → veto stands, fail-safe
                    }
                    var cur = MftDigest.ClassifySkipRecord(bytes, r, MftDigest.BitmapAllocated(bitmap, r));
                    fresh[r] = cur;
                    if (r >= parentRecords.Count
                        || !MftDigest.IsLiveDigest(parentRecords[(int)r])
                        || !string.Equals(parentRecords[(int)r], cur, StringComparison.Ordinal))
                        next.Add(r);
                }
                still = next;
                if (prevFresh != null && still.Count > 0
                    && still.All(r => prevFresh.TryGetValue(r, out var p) && string.Equals(p, fresh[r], StringComparison.Ordinal)))
                    stableRounds++;
                else
                    stableRounds = 0;
                if (stableRounds >= 2)
                    break; // byte-stable across rounds yet still different: persistent dirt, stop early
                prevFresh = fresh;
            }
            log.Info($"skip-records-retry: re-read [{string.Join(",", outside)}] -> still-changed [{string.Join(",", still)}]");
            return still.Count == 0;
        }

        // FRN<16 blanket-mask EXCEPT the root (FRN 5: architectural, cf.
        // MftPathResolver.RootFileRef). The root record carries SI-timestamp
        // churn on every VSS cycle (masked in its stored digest) but index
        // changes are namespace changes — compared like any user record.
        private static bool IsSysMaskedRecord(long r, IReadOnlySet<long> advisory) =>
            (r < 16 && r != (long)MftPathResolver.RootFileRef) || advisory.Contains(r);

        // §12.8 post-stream backstop: manifests equal except within FRN<16
        // sys runs. Overlap-safe: for every differing data chunk the
        // NON-sys bytes must match the parent's exactly (masked with the
        // current sys geometry), so a user write landing in a sys-sharing
        // chunk still trips the gate. Any unreadable side (parent bytes
        // missing from index AND landing, torn landing read) refuses the
        // skip — conservative, never blind. Hole flips always count: an
        // allocation change is a real change.
        private bool EntriesEqualExceptSys(List<ManifestEntry> entries, SnapshotManifest parent, IBlockSource source, int chunkBytes)
        {
            ArgumentNullException.ThrowIfNull(entries);
            ArgumentNullException.ThrowIfNull(parent);
            ArgumentNullException.ThrowIfNull(source);
            if (entries.Count != parent.Chunks.Count)
                return false;
            List<(long StartLcn, long ClusterCount)>? sys = null;
            long bpc = 0;
            var sysResolved = false;
            for (var i = 0; i < entries.Count; i++)
            {
                var cur = entries[i];
                var prev = parent.Chunks[i];
                if (cur.IsHole || prev.IsHole)
                {
                    if (cur.IsHole != prev.IsHole || cur.Size != prev.Size)
                        return false;
                    continue;
                }
                if (cur.Size != prev.Size || string.Equals(cur.DigestHex, prev.DigestHex, StringComparison.Ordinal))
                    continue;
                if (!sysResolved)
                {
                    sysResolved = true;
                    if (source is IMftVolume vol)
                    {
                        var mask = MftSkipMask.Resolve(vol, _log);
                        if (mask != null)
                        {
                            sys = mask.Value.Runs;
                            bpc = vol.BytesPerCluster;
                        }
                    }
                }
                if (sys == null || sys.Count == 0)
                    return false;
                if (!ChunkDiffIsSysOnly(i, cur, prev, sys, bpc, chunkBytes))
                    return false;
            }
            return true;
        }

        // Mask current-sys byte ranges on both sides (digest-keyed files
        // carry the exact imaged bytes), compare the rest exactly.
        private bool ChunkDiffIsSysOnly(int index, ManifestEntry cur, ManifestEntry prev,
            List<(long StartLcn, long ClusterCount)> sys, long bpc, int chunkBytes)
        {
            var start = index * (long)chunkBytes;
            var end = start + cur.Size;
            var overlaps = false;
            foreach (var (lcn, count) in sys)
            {
                if (lcn < 0 || count <= 0)
                    continue;
                if (lcn * bpc < end && (lcn + count) * bpc > start)
                {
                    overlaps = true;
                    break;
                }
            }
            if (!overlaps)
            {
                _log.Info($"skip-compare: chunk {index} overlap=N reads=n/a masked-equal=n/a");
                return false;
            }
            var parentBytes = TryReadChunkBytes(prev);
            var currentBytes = TryReadLanding(cur.DigestHex);
            var reads = parentBytes == null || parentBytes.Length != prev.Size ? "parent-miss"
                : currentBytes == null || currentBytes.Length != cur.Size || currentBytes.Length != parentBytes.Length ? "cur-miss"
                : "ok";
            if (!string.Equals(reads, "ok", StringComparison.Ordinal) || parentBytes == null || currentBytes == null)
            {
                _log.Info($"skip-compare: chunk {index} overlap=Y reads={reads} masked-equal=n/a");
                return false;
            }
            foreach (var (lcn, count) in sys)
            {
                if (lcn < 0 || count <= 0)
                    continue;
                var s = Math.Max(lcn * bpc, start);
                var e = Math.Min((lcn + count) * bpc, end);
                if (s < e)
                {
                    Array.Clear(parentBytes, (int)(s - start), (int)(e - s));
                    Array.Clear(currentBytes, (int)(s - start), (int)(e - s));
                }
            }
            var equal = parentBytes.SequenceEqual(currentBytes);
            _log.Info($"skip-compare: chunk {index} overlap=Y reads=ok masked-equal={(equal ? "Y" : "N")}");
            return equal;
        }

        // Parent-side chunk bytes for the sys-masked compare: packs first
        // (post-optimize), landing read-through otherwise. Null when the
        // chunk lives nowhere (Bug-A-shaped hole) or fails to decode —
        // the caller then refuses the skip. Mirrors Verify's read paths.
        // Delta entries resolve through the shared reader (any failure =
        // null = cannot prove).
        private byte[]? TryReadChunkBytes(ManifestEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            byte[] digest;
            try
            {
                digest = Convert.FromHexString(entry.DigestHex);
            }
            catch (FormatException)
            {
                return null;
            }
            if (_index.TryGet(digest, out var row))
            {
                try
                {
                    var blob = PackReader.ReadBlob(Path.Combine(_packsDir, row.Pack), row.PackOffset, (int)row.StoredBytes);
                    byte[] plain;
                    if (entry.BaseDigestHex != null)
                    {
                        if (_deltaReader == null || _deltaCodec == null || blob.Codec != _deltaCodec.CodecId)
                            return null;
                        plain = _deltaReader.Resolve(entry, blob.Payload, 0, -1);
                    }
                    else
                    {
                        plain = Compression.Decode(blob.Payload, blob.Codec);
                    }
                    return plain.Length == entry.Size ? plain : null;
                }
                // Broad catch like Verify: zstd throws plain Exception on
                // corrupt frames, IO/pack faults throw their own — any of
                // them means "cannot prove", i.e. null (no skip).
                catch (Exception)
                {
                    return null;
                }
            }
            var landed = TryReadLanding(entry.DigestHex);
            return landed != null && landed.Length == entry.Size ? landed : null;
        }

        // Delta read funnel for export/verify: index → kind check → shared
        // resolve, landing read-through when the reconstructed bytes were
        // never packed. Throws InvalidDataException naming the chunk on
        // every failure — including the old-reader case (no codec wired).
        private byte[] ReadDeltaEntry(int generation, long chunkIndex, ManifestEntry entry, byte[] digest)
        {
            if (_deltaCodec == null || _deltaReader == null)
                throw new InvalidDataException($"snapshot {generation} chunk {chunkIndex}: delta entry needs codec {entry.DeltaCodec} (old reader cannot read deltas)");
            if (_index.TryGet(digest, out var row))
            {
                var blob = PackReader.ReadBlob(Path.Combine(_packsDir, row.Pack), row.PackOffset, (int)row.StoredBytes);
                if (blob.Codec != _deltaCodec.CodecId)
                    throw new InvalidDataException($"snapshot {generation} chunk {chunkIndex}: delta entry stored as codec {blob.Codec}, expected {_deltaCodec.CodecId}");
                return _deltaReader.Resolve(entry, blob.Payload, generation, chunkIndex);
            }
            if (TryReadLanding(entry.DigestHex) is byte[] landed && landed.Length == entry.Size)
                return landed;
            throw new InvalidDataException($"chunk {entry.DigestHex} of snapshot {generation} missing from index");
        }

        // §12.13 capture resume. The fingerprint binds the landed chunks
        // to the run that produced them: volume id, length, chunk grid,
        // exclusion set, plan digest. Content keys alone can't mix runs
        // (different bytes hash different), but without the fingerprint a
        // restart couldn't tell resume from stale — so stale discards
        // loud and resume logs its count. Recorded beside the chunks,
        // temp+rename like every other crash-safe write here.
        private const string LandingFingerprintName = "resume.json";

        internal sealed class LandingFingerprint
        {
            public string? VolumeId { get; set; }
            public long Length { get; set; }
            public int ChunkMib { get; set; }
            public int Grid { get; set; }
            public List<string>? Exclusions { get; set; }
            public string? PlanDigest { get; set; }
        }

        private LandingFingerprint CurrentLandingFingerprint(IBlockSource source, ImageOptions opts)
        {
            var exclusions = new List<string>(CurrentExclusionNames(opts, source));
            exclusions.Sort(StringComparer.Ordinal);
            return new LandingFingerprint
            {
                VolumeId = CurrentFingerprint(source, opts),
                Length = source.Length,
                ChunkMib = _chunkMib,
                Grid = GridCount(source.Length, _chunkMib),
                Exclusions = exclusions,
                // ImageFast is full-capture only (it throws on
                // incremental), so there is no digest plan to bind —
                // the field reserves the incremental+landing rung.
                PlanDigest = "full",
            };
        }

        // Crash wrote it, paranoia reads it: a landed chunk is trusted
        // only when its bytes re-hash to the filename digest.
        private bool VerifyLandedChunk(string path, string hex)
        {
            byte[] data;
            try
            {
                data = File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            return string.Equals(ChunkId.ToHex(ChunkId.ComputeId(data, _key)), hex, StringComparison.Ordinal);
        }

        // First difference wins — the discard line names exactly one cause.
        private static string? LandingMismatchCause(LandingFingerprint previous, LandingFingerprint current)
        {
            if (!string.Equals(previous.VolumeId, current.VolumeId, StringComparison.Ordinal))
                return $"volume id changed ({previous.VolumeId ?? "(none)"} != {current.VolumeId ?? "(none)"})";
            if (previous.Length != current.Length)
                return $"volume length changed ({previous.Length} != {current.Length} bytes)";
            if (previous.ChunkMib != current.ChunkMib)
                return $"chunk size changed ({previous.ChunkMib} MiB != {current.ChunkMib} MiB)";
            if (previous.Grid != current.Grid)
                return $"chunk grid changed ({previous.Grid} != {current.Grid} chunks)";
            if (CapturePolicy.ExclusionSetChanged(previous.Exclusions, current.Exclusions))
                return $"exclusion set changed ({JoinNames(previous.Exclusions)} != {JoinNames(current.Exclusions)})";
            if (!string.Equals(previous.PlanDigest, current.PlanDigest, StringComparison.Ordinal))
                return $"plan changed ({previous.PlanDigest ?? "(none)"} != {current.PlanDigest ?? "(none)"})";
            return null;
        }

        private static string JoinNames(List<string>? names) =>
            names != null ? string.Join(",", names) : "";

        private void WriteLandingFingerprint(LandingFingerprint fingerprint)
        {
            var path = Path.Combine(_landingDir, LandingFingerprintName);
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(fingerprint, CorpusJsonContext.Default.LandingFingerprint));
        }

        // Resume gate for ImageFast. Returns the verified already-landed
        // hexes (torn files are deleted; the loop re-lands them from
        // source). No fingerprint + empty landing = silent first run;
        // anything else stale discards + names its cause at INFO.
        private HashSet<string> BeginLandingResume(LandingFingerprint current)
        {
            var verified = new HashSet<string>(StringComparer.Ordinal);
            var fpPath = Path.Combine(_landingDir, LandingFingerprintName);
            LandingFingerprint? previous = null;
            var corrupt = false;
            if (File.Exists(fpPath))
            {
                try
                {
                    previous = JsonSerializer.Deserialize(File.ReadAllText(fpPath), CorpusJsonContext.Default.LandingFingerprint);
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    corrupt = true;
                }
                if (!corrupt && previous == null)
                    corrupt = true;
            }
            var landed = new List<string>(Directory.EnumerateFiles(_landingDir, "*.chunk"));
            landed.Sort(StringComparer.Ordinal);
            if (previous == null && !corrupt && landed.Count == 0)
            {
                WriteLandingFingerprint(current);
                return verified;
            }
            string? cause = corrupt ? "unreadable landing fingerprint"
                : previous == null ? "no landing fingerprint (re-imaging landed chunks from scratch)"
                : LandingMismatchCause(previous, current);
            if (cause != null)
            {
                // Committed-but-unsealed generations still read their
                // chunks from landing until optimize folds them
                // (Verify/Export read-through). Only drop chunks no
                // manifest references — deleting referenced ones strands
                // committed snapshots (verify `missing from index`).
                // Null = manifests unreadable → fail-safe: keep all.
                var referenced = ReferencedLandingHexes();
                foreach (var path in landed)
                {
                    if (referenced == null || referenced.Contains(Path.GetFileNameWithoutExtension(path)))
                        continue;
                    File.Delete(path);
                }
                _log.Info($"landing resume discarded ({cause}), starting fresh");
                WriteLandingFingerprint(current);
                return verified;
            }
            foreach (var path in landed)
            {
                var hex = Path.GetFileNameWithoutExtension(path);
                if (VerifyLandedChunk(path, hex))
                    verified.Add(hex);
                else
                    File.Delete(path);
            }
            _log.Info($"resuming: {verified.Count}/{current.Grid} chunks already landed");
            return verified;
        }

        // Idle optimizer: fold landing chunks into deduped packs. liveHex
        // (from GarbageCollector.LiveDigestHex) lets pruned/crashed-orphan
        // chunks drop without packing; null packs everything (the next GC
        // sweeps orphans via its mark pass).
        public (int Packed, int Deduped, int Dropped) OptimizeLanding(IReadOnlySet<string>? liveHex = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Directory.Exists(_landingDir))
                return (0, 0, 0);
            // Crash orphans first: a torn LandChunk tmp never referenced anything.
            foreach (var tmp in Directory.EnumerateFiles(_landingDir, "*.tmp"))
                File.Delete(tmp);
            var paths = new List<string>(Directory.EnumerateFiles(_landingDir, "*.chunk"));
            paths.Sort(StringComparer.Ordinal);
            var packed = 0;
            var deduped = 0;
            var dropped = 0;
            var pending = new List<ChunkRow>();
            var pendingPaths = new List<string>();
            using (var pack = new PackWriter(_packsDir, encryptHook: _encryptHook, eccOverheadPercent: _eccOverheadPercent, wormMode: WormMode,
                onPackSealed: sealedPack => FlushSealedOptimize(pending, pendingPaths, sealedPack)))
            {
                var window = new EncodeWindow(pack, pending, _zstdLevel, pendingPaths);
                foreach (var path in paths)
                    FoldLandingChunk(path, liveHex, window, ref packed, ref deduped, ref dropped);
                window.Drain();
                pack.Complete();
                FlushOptimizeBatch(pending, pendingPaths);
            }
            if (!Directory.EnumerateFiles(_landingDir, "*.chunk").Any())
            {
                var fingerprint = Path.Combine(_landingDir, LandingFingerprintName);
                if (File.Exists(fingerprint))
                    File.Delete(fingerprint);
            }
            _log.Info($"optimize: {packed} packed, {deduped} deduped, {dropped} dropped");
            return (packed, deduped, dropped);
        }

        private void FoldLandingChunk(
            string path, IReadOnlySet<string>? liveHex, EncodeWindow window,
            ref int packed, ref int deduped, ref int dropped)
        {
            var hex = Path.GetFileNameWithoutExtension(path);
            if (liveHex != null && !liveHex.Contains(hex))
            {
                File.Delete(path);
                dropped++;
                return;
            }
            var data = File.ReadAllBytes(path);
            var digest = ChunkId.ComputeId(data, _key);
            if (!string.Equals(ChunkId.ToHex(digest), hex, StringComparison.Ordinal))
                throw new InvalidDataException($"landing chunk {path} failed digest check (torn write? re-image the snapshot)");
            if (_index.TryGet(digest, out _))
            {
                File.Delete(path);
                deduped++;
                return;
            }
            window.Add(digest, data, path);
            packed++;
        }

        private void FlushSealedOptimize(List<ChunkRow> pending, List<string> paths, string sealedPack)
        {
            if (pending.Count == 0) return;
            var readyRows = new List<ChunkRow>();
            var readyPaths = new List<string>();
            var keepRows = new List<ChunkRow>();
            var keepPaths = new List<string>();
            for (var i = 0; i < pending.Count; i++)
            {
                if (string.Equals(pending[i].Pack, sealedPack, StringComparison.Ordinal))
                {
                    readyRows.Add(pending[i]);
                    if (i < paths.Count) readyPaths.Add(paths[i]);
                }
                else
                {
                    keepRows.Add(pending[i]);
                    if (i < paths.Count) keepPaths.Add(paths[i]);
                }
            }
            if (readyRows.Count > 0)
            {
                _index.UpsertBatch(readyRows);
                foreach (var p in readyPaths)
                    File.Delete(p);
            }
            pending.Clear();
            pending.AddRange(keepRows);
            paths.Clear();
            paths.AddRange(keepPaths);
        }

        private void FlushOptimizeBatch(List<ChunkRow> pending, List<string> paths)
        {
            if (pending.Count == 0) return;
            _index.UpsertBatch(pending);
            pending.Clear();
            // Delete only after the index points at the pack: a crash before
            // re-runs the fold idempotently (the index check dedups).
            foreach (var p in paths)
                File.Delete(p);
            paths.Clear();
        }

        public int PendingLandingCount()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Directory.Exists(_landingDir)) return 0;
            var n = 0;
            foreach (var _ in Directory.EnumerateFiles(_landingDir, "*.chunk"))
                n++;
            return n;
        }

        // Landing read-through: pre-optimize chunks live here as raw
        // plaintext (encryption applies at pack time). Null = not landed.
        private byte[]? TryReadLanding(string hex)
        {
            var path = Path.Combine(_landingDir, hex + ".chunk");
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }

        public void Export(int generation, string outPath)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var manifest = GetManifest(generation);
            try
            {
                using var output = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read, 4 * 1024 * 1024, FileOptions.SequentialScan);
                ExportToStream(generation, output);
                output.SetLength(manifest.VolumeLength);
            }
            catch (Exception ex)
            {
                DeletePartialExport(outPath, ex);
                throw;
            }
            _log.Info($"exported snapshot {generation} ({manifest.Chunks.Count} chunks) to {outPath}");
        }

        // Best-effort partial-output cleanup: a failed export must never
        // leave a corrupt file masquerading as a valid artifact.
        private void DeletePartialExport(string outPath, Exception ex)
        {
            try
            {
                if (File.Exists(outPath))
                {
                    File.Delete(outPath);
                    _log.Warn($"deleted partial export '{outPath}' after failure: {ex.Message}");
                }
            }
            catch (Exception cleanEx)
            {
                _log.Warn($"could not delete partial export '{outPath}': {cleanEx.Message}");
            }
        }

        // VHDX edge render: same decoded bytes as Export, written into a
        // dynamic VHDX Content stream. Zero chunks seek past (no allocation);
        // no SetLength — capacity was fixed at create, tail reads as zero.
        public void ExportVhdx(int generation, string outPath)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var manifest = GetManifest(generation);
            try
            {
                VhdxExporter.Export(outPath, manifest.VolumeLength, content => ExportToStream(generation, content));
            }
            catch (Exception ex)
            {
                DeletePartialExport(outPath, ex);
                throw;
            }
            _log.Info($"exported snapshot {generation} ({manifest.Chunks.Count} chunks) to VHDX {outPath}");
        }

        public void ExportDiskVhdx(int layoutGen, string outPath)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var layout = GetLayout(layoutGen);
            try
            {
                VhdxExporter.ExportDisk(outPath, layout, (gen, dst) => ExportToStream(gen, dst));
            }
            catch (Exception ex)
            {
                DeletePartialExport(outPath, ex);
                throw;
            }
            _log.Info($"exported disk layout {layoutGen} ({layout.Partitions.Count} partitions) to bootable VHDX {outPath}");
        }

        public void ExportVmdk(int generation, string outPath)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var manifest = GetManifest(generation);
            try
            {
                var r = OvfExporter.ExportVmdk(outPath, manifest.VolumeLength, content => ExportToStream(generation, content));
                _log.Info($"exported snapshot {generation} ({manifest.Chunks.Count} chunks) to VMDK {outPath} ({r.FileBytes} bytes, {r.PopulatedBytes} populated)");
            }
            catch (Exception ex)
            {
                DeletePartialExport(outPath, ex);
                throw;
            }
        }

        public OvfExportResult ExportOvf(int generation, string outPath, string storageController = "ahci")
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var manifest = GetManifest(generation);
            var r = OvfExporter.ExportOvf(outPath, manifest.Name, manifest.VolumeLength, content => ExportToStream(generation, content), storageController: storageController);
            _log.Info($"exported snapshot {generation} ({manifest.Chunks.Count} chunks) to OVF {r.OvfPath} (+ {Path.GetFileName(r.VmdkPath)}, {Path.GetFileName(r.ManifestPath)})");
            return r;
        }

        public OvfExportResult ExportOva(int generation, string outPath, string storageController = "ahci")
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var manifest = GetManifest(generation);
            try
            {
                var r = OvfExporter.ExportOva(outPath, manifest.Name, manifest.VolumeLength, content => ExportToStream(generation, content), storageController: storageController);
                _log.Info($"exported snapshot {generation} ({manifest.Chunks.Count} chunks) to OVA {outPath}");
                return r;
            }
            catch (Exception ex)
            {
                DeletePartialExport(outPath, ex);
                throw;
            }
        }

        public DiskLayout GetLayout(int layoutGen)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Directory.Exists(_layoutsDir))
                throw new InvalidDataException($"no layouts directory at {_layoutsDir}");
            var prefix = $"{layoutGen:D6}-";
            foreach (var path in Directory.EnumerateFiles(_layoutsDir, "*.json"))
            {
                if (Path.GetFileName(path).StartsWith(prefix, StringComparison.Ordinal))
                    return LayoutStore.Load(path, _key);
            }
            throw new InvalidDataException($"disk layout gen {layoutGen} not found in {_layoutsDir}");
        }

        public void ExportDiskVmdk(int layoutGen, string outPath, bool skipRecovery = false)
        {
            var layout = GetLayout(layoutGen);
            if (skipRecovery) DiskCapture.ApplyCaptureFilters(layout, skipRecovery: true, null, _log);
            var capacity = OvfExporter.ComputeDiskCapacity(layout);
            try
            {
                var r = OvfExporter.ExportVmdk(outPath, capacity, s => GptWriter.WriteWholeDisk(s, layout, capacity, (gen, dst) => ExportToStream(gen, dst)));
                _log.Info($"exported disk layout {layoutGen} ({layout.Partitions.Count} partitions) to VMDK {outPath} ({r.FileBytes} bytes, {r.PopulatedBytes} populated)");
            }
            catch (Exception ex) { DeletePartialExport(outPath, ex); throw; }
        }

        public OvfExportResult ExportDiskOvf(int layoutGen, string outPath, bool skipRecovery = false, string storageController = "ahci")
        {
            var layout = GetLayout(layoutGen);
            if (skipRecovery) DiskCapture.ApplyCaptureFilters(layout, skipRecovery: true, null, _log);
            var capacity = OvfExporter.ComputeDiskCapacity(layout);
            var r = OvfExporter.ExportOvf(outPath, $"disk{layout.DiskNumber}", capacity,
                s => GptWriter.WriteWholeDisk(s, layout, capacity, (gen, dst) => ExportToStream(gen, dst)), uefi: true, storageController: storageController);
            _log.Info($"exported disk layout {layoutGen} ({layout.Partitions.Count} partitions, UEFI/GPT) to OVF {r.OvfPath}");
            return r;
        }

        public OvfExportResult ExportDiskOva(int layoutGen, string outPath, bool skipRecovery = false, string storageController = "ahci")
        {
            var layout = GetLayout(layoutGen);
            if (skipRecovery) DiskCapture.ApplyCaptureFilters(layout, skipRecovery: true, null, _log);
            var capacity = OvfExporter.ComputeDiskCapacity(layout);
            try
            {
                var r = OvfExporter.ExportOva(outPath, $"disk{layout.DiskNumber}", capacity,
                    s => GptWriter.WriteWholeDisk(s, layout, capacity, (gen, dst) => ExportToStream(gen, dst)), uefi: true, storageController: storageController);
                _log.Info($"exported disk layout {layoutGen} ({layout.Partitions.Count} partitions, UEFI/GPT) to OVA {outPath}");
                return r;
            }
            catch (Exception ex) { DeletePartialExport(outPath, ex); throw; }
        }

        // Manifest read for restore preflight/verify (HMAC-checked).
        public SnapshotManifest GetManifest(int generation) => LoadGeneration(generation);

        // Streamed export for restore: the same decoded bytes as Export,
        // chunk by chunk, with cumulative logical-byte progress (holes
        // included, so the final report equals VolumeLength). Holes and
        // zero chunks are SEEKED, never written: free space is don't-care
        // (the FS never reads it expecting values), and writing 17GB of
        // zeros would balloon thin targets (dynamic VHDX allocates on
        // zero writes) for zero fidelity gain. Verify compensates:
        // data ranges hash-fail loud, stale gap bytes warn-and-pass
        // (reused targets keep old free-space bytes — cosmetic,
        // boot-safe). Fresh targets read zeros and pass strictly.
        public void ExportToStream(int generation, Stream output, IProgress<long>? progress = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(output);
            WriteSnapshotToStream(LoadGeneration(generation), output, progress);
        }

        private void WriteSnapshotToStream(SnapshotManifest manifest, Stream output, IProgress<long>? progress = null)
        {
            var reported = 0L;
            var batchLimit = Math.Clamp(Environment.ProcessorCount, 2, 8);
            var pending = new List<(string DigestHex, long Size, string? PackPath, long PackOffset, int StoredBytes)>(batchLimit);
            for (var ci = 0; ci < manifest.Chunks.Count; ci++)
            {
                var entry = manifest.Chunks[ci];
                if (entry.IsHole)
                {
                    FlushDecodeBatch(manifest, pending, output, ref reported, progress);
                    output.Seek(entry.Size, SeekOrigin.Current);
                    reported += entry.Size; progress?.Report(reported);
                    continue;
                }
                if (entry.BaseDigestHex != null)
                {
                    FlushDecodeBatch(manifest, pending, output, ref reported, progress);
                    var plain = ReadDeltaEntry(manifest.Generation, ci, entry, Convert.FromHexString(entry.DigestHex));
                    WriteOrSeekChunk(plain, output, ref reported, progress);
                    continue;
                }
                var digest = Convert.FromHexString(entry.DigestHex);
                if (_index.TryGet(digest, out var row))
                {
                    pending.Add((entry.DigestHex, entry.Size, Path.Combine(_packsDir, row.Pack), row.PackOffset, (int)row.StoredBytes));
                }
                else
                {
                    pending.Add((entry.DigestHex, entry.Size, null, 0, 0));
                }
                if (pending.Count >= batchLimit)
                    FlushDecodeBatch(manifest, pending, output, ref reported, progress);
            }
            FlushDecodeBatch(manifest, pending, output, ref reported, progress);
        }

        private void FlushDecodeBatch(
            SnapshotManifest manifest,
            List<(string DigestHex, long Size, string? PackPath, long PackOffset, int StoredBytes)> batch,
            Stream output, ref long reported, IProgress<long>? progress)
        {
            if (batch.Count == 0) return;
            var decoded = new byte[batch.Count][];
            var allZero = new bool[batch.Count];
            System.Threading.Tasks.Parallel.For(0, batch.Count, i =>
            {
                var item = batch[i];
                byte[] plain;
                if (item.PackPath != null)
                {
                    var resolvedPack = _packCache.Resolve(item.PackPath);
                    var blob = PackReader.ReadBlob(resolvedPack, item.PackOffset, item.StoredBytes);
                    plain = Compression.Decode(blob.Payload, blob.Codec);
                    if (plain.Length != item.Size || !string.Equals(ChunkId.ToHex(ChunkId.ComputeId(plain, _key)), item.DigestHex, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!PackEcc.TryRepairPack(resolvedPack))
                            throw new InvalidDataException($"chunk {item.DigestHex} of snapshot {manifest.Generation} failed digest/size verification");
                        blob = PackReader.ReadBlob(resolvedPack, item.PackOffset, item.StoredBytes);
                        plain = Compression.Decode(blob.Payload, blob.Codec);
                        if (plain.Length != item.Size || !string.Equals(ChunkId.ToHex(ChunkId.ComputeId(plain, _key)), item.DigestHex, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"chunk {item.DigestHex} of snapshot {manifest.Generation} failed digest/size verification after ECC repair");
                    }
                }
                else if (TryReadLanding(item.DigestHex) is byte[] landed)
                {
                    if (landed.Length != item.Size || !string.Equals(ChunkId.ToHex(ChunkId.ComputeId(landed, _key)), item.DigestHex, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"chunk {item.DigestHex} of snapshot {manifest.Generation} landing digest/size mismatch");
                    plain = landed;
                }
                else
                {
                    throw new InvalidDataException($"chunk {item.DigestHex} of snapshot {manifest.Generation} missing from index");
                }
                decoded[i] = plain;
                allZero[i] = IsAllZero(plain);
            });
            for (var i = 0; i < batch.Count; i++)
            {
                var plain = decoded[i];
                if (allZero[i]) output.Seek(plain.Length, SeekOrigin.Current);
                else output.Write(plain, 0, plain.Length);
                reported += plain.Length;
                progress?.Report(reported);
            }
            batch.Clear();
        }

        private static void WriteOrSeekChunk(byte[] plain, Stream output, ref long reported, IProgress<long>? progress)
        {
            if (IsAllZero(plain)) output.Seek(plain.Length, SeekOrigin.Current);
            else output.Write(plain, 0, plain.Length);
            reported += plain.Length;
            progress?.Report(reported);
        }

        // Full re-read: index → pack → decode → id compare. Never throws;
        // every failure path logs and returns false for CLI exit codes.
        // chain=true additionally walks ParentGeneration links to genesis
        // (HMAC loads + PrevDigest linkage; chunk bytes re-read for the
        // target alone — ancestors are provenance, not data).
        public bool Verify(int generation, bool chain = false)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                var manifest = LoadGeneration(generation);
                var failed = false;
                var logged = 0;
                for (var i = 0; i < manifest.Chunks.Count; i++)
                {
                    if (!VerifyManifestEntry(generation, manifest.ChunkMib, i, manifest.Chunks[i], ref logged))
                        failed = true;
                }
                var total = 0L;
                foreach (var e in manifest.Chunks) total += e.Size;
                if (total != manifest.VolumeLength)
                {
                    failed = true;
                    _log.Error($"snapshot {generation} verify failed: size sum {total} != volume length {manifest.VolumeLength}");
                }
                if (chain && !VerifyChainLinks(generation))
                    failed = true;
                if (!failed)
                    _log.Info($"snapshot {generation} verified: {manifest.Chunks.Count} chunks OK");
                return !failed;
            }
            catch (Exception ex)
            {
                _log.Error($"snapshot {generation} verify failed", ex);
                return false;
            }
        }

        private bool VerifyManifestEntry(int generation, int chunkMib, int index, ManifestEntry entry, ref int logged)
        {
            if (entry.IsHole)
            {
                if (entry.DigestHex != "" || entry.Size <= 0 || entry.Size > chunkMib * 1024 * 1024)
                {
                    if (logged++ < 5) _log.Error($"snapshot {generation} chunk {index}: corrupt hole entry");
                    return false;
                }
                return true;
            }
            var digest = Convert.FromHexString(entry.DigestHex);
            if (entry.BaseDigestHex != null)
            {
                try
                {
                    var deltaPlain = ReadDeltaEntry(generation, index, entry, digest);
                    if (deltaPlain.Length != entry.Size || !CryptographicOperations.FixedTimeEquals(ChunkId.ComputeId(deltaPlain, _key), digest))
                    {
                        if (logged++ < 5) _log.Error($"snapshot {generation} chunk {index}: content mismatch");
                        return false;
                    }
                    return true;
                }
                catch (InvalidDataException ex)
                {
                    if (logged++ < 5) _log.Error(ex.Message);
                    return false;
                }
            }
            if (!_index.TryGet(digest, out var row))
            {
                var landed = TryReadLanding(entry.DigestHex);
                if (landed != null && landed.Length == entry.Size && CryptographicOperations.FixedTimeEquals(ChunkId.ComputeId(landed, _key), digest))
                    return true;
                if (logged++ < 5) _log.Error($"snapshot {generation} chunk {index}: missing from index");
                return false;
            }
            return VerifyPackedChunk(generation, index, entry, digest, row, ref logged);
        }

        // ECC second chance: repairable pack bitflips throw on read/decode or fail digest;
        // attempt one sidecar repair + re-read before reporting unreadable/mismatch.
        private bool VerifyPackedChunk(int generation, int index, ManifestEntry entry, byte[] digest, ChunkRow row, ref int logged)
        {
            byte[] plain;
            try
            {
                var blob = PackReader.ReadBlob(_packCache.Resolve(Path.Combine(_packsDir, row.Pack)), row.PackOffset, (int)row.StoredBytes);
                plain = Compression.Decode(blob.Payload, blob.Codec);
            }
            catch (Exception ex)
            {
                var revived = TryEccSecondChance(row, entry, digest);
                if (revived == null)
                {
                    if (logged++ < 5) _log.Error($"snapshot {generation} chunk {index}: unreadable ({ex.Message})");
                    return false;
                }
                plain = revived;
            }
            var verified = plain.Length == entry.Size && CryptographicOperations.FixedTimeEquals(ChunkId.ComputeId(plain, _key), digest);
            if (!verified && TryEccSecondChance(row, entry, digest) != null)
                verified = true;
            if (!verified && logged++ < 5)
                _log.Error($"snapshot {generation} chunk {index}: content mismatch");
            return verified;
        }

        // ECC second chance for Verify: repair the pack (sidecar-gated,
        // no sidecar = null) then re-read + decode + digest-check. Null =
        // unrecoverable; the caller keeps its own error. Never throws.
        private byte[]? TryEccSecondChance(ChunkRow row, ManifestEntry entry, byte[] digest)
        {
            var packPath = Path.Combine(_packsDir, row.Pack);
            if (!PackEcc.TryRepairPack(packPath))
                return null;
            try
            {
                var blob = PackReader.ReadBlob(packPath, row.PackOffset, (int)row.StoredBytes);
                var plain = Compression.Decode(blob.Payload, blob.Codec);
                if (plain.Length != entry.Size
                    || !CryptographicOperations.FixedTimeEquals(ChunkId.ComputeId(plain, _key), digest))
                    return null;
                return plain;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public IReadOnlyList<(int Generation, string Name)> ListSnapshots()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ManifestStore.List(_manifestsDir);
        }

        // Chain provenance: walk ParentGeneration to genesis, HMAC-loading
        // each link and checking PrevDigest linkage. A gap fails loud
        // (provenance is unverifiable); the target's standalone result is
        // unaffected — it was computed from the target manifest alone.
        private bool VerifyChainLinks(int generation)
        {
            var known = new HashSet<int>();
            foreach (var (gen, _) in ManifestStore.List(_manifestsDir))
                known.Add(gen);
            var current = LoadGeneration(generation);
            while (current.ParentGeneration > 0)
            {
                var parentGen = current.ParentGeneration;
                if (!known.Contains(parentGen))
                {
                    _log.Error($"snapshot {generation} chain: provenance gap (parent gen {parentGen} of gen {current.Generation} missing; standalone verify of the target still passes)");
                    return false;
                }
                SnapshotManifest parent;
                try
                {
                    parent = LoadGeneration(parentGen);
                }
                catch (InvalidDataException ex)
                {
                    _log.Error($"snapshot {generation} chain: gen {parentGen} unreadable ({ex.Message})");
                    return false;
                }
                // PrevDigest seals ADJACENT generations (each manifest carries the
                // previous HMAC); an explicit older --parent skips gens, so
                // linkage is enforced only across adjacent links. Every
                // visited manifest is still HMAC-authenticated by the load.
                if (current.Generation == parentGen + 1 && current.PrevDigest != parent.Hmac)
                {
                    _log.Error($"snapshot {generation} chain: gen {current.Generation} PrevDigest does not match parent gen {parentGen} HMAC");
                    return false;
                }
                current = parent;
            }
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _index.Dispose();
            _packCache.Dispose();
        }

        private SnapshotManifest LoadGeneration(int generation)
        {
            foreach (var (gen, name) in ManifestStore.List(_manifestsDir))
            {
                if (gen == generation)
                    return ManifestStore.Load(Path.Combine(_manifestsDir, $"{gen:D6}-{name}.json"), _key);
            }
            throw new InvalidDataException($"snapshot generation {generation} not found in {_manifestsDir}");
        }

        private static bool IsAllZero(byte[] data)
        {
            foreach (var b in data)
            {
                if (b != 0) return false;
            }
            return true;
        }
    }
}
