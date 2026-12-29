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
            // disk: skip only when EVERY partition plan is empty, else a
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
                StorageController = plan.StorageController,
            };
            var maxGen = 0;
            // disk: one aggregated progress series across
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
                PartitionNumber = part.PartitionNumber,
                Name = part.Name,
                TypeGuid = part.TypeGuid,
                UniqueGuid = part.UniqueGuid,
                FirstLba = part.FirstLba,
                LastLba = part.LastLba,
                AttributeFlags = part.AttributeFlags,
                OffsetBytes = part.OffsetBytes,
                LengthBytes = part.LengthBytes,
                Filesystem = part.Filesystem,
                Skipped = part.Skipped,
                SkipReason = part.SkipReason,
                SnapshotGeneration = 0,
                PartitionKey = key,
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

        private static MftExclusionResolver? SafeBuildMftExclusions(IMftVolume mft, IReadOnlyList<string> exclusions, ILogger log)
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

        // Shared by the disk loop and the all-empty pre-check: newest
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
            // ReFS is incremental-ineligible (USN/MFT path is
            // NTFS-only) → refuse loud, image full for that partition.
            if (parent != null && FsTypePolicy.DecideFilesystem(filesystem) == CaptureDecision.FullOnlyLoud)
            {
                _log.Warn($"full image: partition {partitionNumber} filesystem '{filesystem}' is incremental-ineligible (ReFS), re-reading all chunks");
                parent = null;
            }
            return parent;
        }

        // disk gate: true only when every imagable partition has a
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

        // Landing-zone fast capture (DEFAULT ingest path): hash + land
        // raw chunk files with zero compression/dedup/index IO, seal the
        // manifest immediately. Snapshots export pre-optimize via landing
        // read-through; OptimizeLanding folds chunks into packs on idle.
        // Full-capture only (incremental+landing composes at the next rung).
        // Landing files are plaintext even for encrypted stores (same trust
        // boundary as the store dir); digests still bind the encryption key.
        // shortcut: no fsync on landing writes (speed over crash-proofing —
        // a torn chunk fails the digest check loud and re-images from source).
        // skipIfUnchanged: digest plan up front (MFT read only, cheap);
        // empty → skip before bulk streaming. No plan (non-MFT sources) →
        // stream, then withhold when zero new chunks (index-hit every chunk).
    }
}
