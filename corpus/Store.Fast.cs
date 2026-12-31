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
    public sealed partial class Store : IDisposable
    {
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
            if (_encryptHook != null)
                throw new InvalidOperationException("ImageFast (landing ingest) is refused when encrypt hook is configured because landing chunks are unencrypted; use Image instead");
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
            var (holes, landed, newChunks, landedThisRun) = StreamFastLandingChunks(source, generation, chunkBytes, excl, resumedHexes, skipParent != null, entries);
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
            IBlockSource source, int generation, int chunkBytes, IExclusionResolver? excl, HashSet<string> resumedHexes,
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
                if (!packedThisImage.Contains(item.Hex) && _index.TryGet(item.Digest, out var existingRow))
                {
                    entries.Add(ReuseIndexedEntry(item.Digest, existingRow, item.Hex, chunk.Data.Length, entries.Count, generation));
                }
                else
                {
                    entries.Add(new ManifestEntry(item.Hex, chunk.Data.Length));
                    if (!packedThisImage.Contains(item.Hex))
                    {
                        packedThisImage.Add(item.Hex);
                        newChunks++;
                    }
                }
                done += chunk.Data.Length;
                reporter.Report(done);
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

        // pre-stream gate: dirty confined to FRN<16 sys extents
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

        // pre-stream record gate: per-record digest diff confined to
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

        private static bool RetryOutsideSys(IReadOnlyList<string> parentRecords, IMftVolume? liveVol, List<long> outside, ILogger log)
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

        // post-stream backstop: manifests equal except within FRN<16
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
                    var packPath = PackPathGuard.ResolveContained(_packsDir, row.Pack);
                    var storedBytes = PackPathGuard.CheckedStoredBytes(row.StoredBytes);
                    var blob = PackReader.ReadBlob(packPath, row.PackOffset, storedBytes);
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
                var packPath = PackPathGuard.ResolveContained(_packsDir, row.Pack);
                var storedBytes = PackPathGuard.CheckedStoredBytes(row.StoredBytes);
                var blob = PackReader.ReadBlob(packPath, row.PackOffset, storedBytes);
                if (blob.Codec != _deltaCodec.CodecId)
                    throw new InvalidDataException($"snapshot {generation} chunk {chunkIndex}: delta entry stored as codec {blob.Codec}, expected {_deltaCodec.CodecId}");
                return _deltaReader.Resolve(entry, blob.Payload, generation, chunkIndex);
            }
            if (TryReadLanding(entry.DigestHex) is byte[] landed && landed.Length == entry.Size)
                return landed;
            throw new InvalidDataException($"chunk {entry.DigestHex} of snapshot {generation} missing from index");
        }

        // capture resume. The fingerprint binds the landed chunks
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

    }
}
