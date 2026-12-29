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

        public OvfExportResult ExportOvf(int generation, string outPath, string storageController = "ahci") =>
            ExportOvf(generation, outPath, OvfVmProfile.Resolve(uefi: false, controller: storageController));

        public OvfExportResult ExportOvf(int generation, string outPath, OvfVmProfile profile)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var manifest = GetManifest(generation);
            var r = OvfExporter.ExportOvf(outPath, manifest.Name, manifest.VolumeLength, content => ExportToStream(generation, content), profile);
            _log.Info($"exported snapshot {generation} ({manifest.Chunks.Count} chunks) to OVF {r.OvfPath} (+ {Path.GetFileName(r.VmdkPath)}, {Path.GetFileName(r.ManifestPath)})");
            return r;
        }

        public OvfExportResult ExportOva(int generation, string outPath, string storageController = "ahci") =>
            ExportOva(generation, outPath, OvfVmProfile.Resolve(uefi: false, controller: storageController));

        public OvfExportResult ExportOva(int generation, string outPath, OvfVmProfile profile)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var manifest = GetManifest(generation);
            return RunCleanupExport(outPath, () =>
            {
                var r = OvfExporter.ExportOva(outPath, manifest.Name, manifest.VolumeLength, content => ExportToStream(generation, content), profile);
                _log.Info($"exported snapshot {generation} ({manifest.Chunks.Count} chunks) to OVA {outPath}");
                return r;
            });
        }

        private T RunCleanupExport<T>(string outPath, Func<T> work)
        {
            try { return work(); }
            catch (Exception ex) { DeletePartialExport(outPath, ex); throw; }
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

        public OvfExportResult ExportDiskOvf(int layoutGen, string outPath, bool skipRecovery = false, string? storageController = null)
        {
            var layout = GetLayout(layoutGen);
            return ExportDiskOvf(layoutGen, outPath, skipRecovery, OvfVmProfile.Resolve(uefi: true, controller: storageController, detectedController: layout.StorageController));
        }

        public OvfExportResult ExportDiskOvf(int layoutGen, string outPath, bool skipRecovery, OvfVmProfile profile)
        {
            var layout = GetLayout(layoutGen);
            if (skipRecovery) DiskCapture.ApplyCaptureFilters(layout, skipRecovery: true, null, _log);
            var capacity = OvfExporter.ComputeDiskCapacity(layout);
            var r = OvfExporter.ExportOvf(outPath, $"disk{layout.DiskNumber}", capacity,
                s => GptWriter.WriteWholeDisk(s, layout, capacity, (gen, dst) => ExportToStream(gen, dst)), profile);
            _log.Info($"exported disk layout {layoutGen} ({layout.Partitions.Count} partitions, UEFI/GPT, hw={profile.HardwareVersion}, controller={profile.StorageController}) to OVF {r.OvfPath}");
            return r;
        }

        public OvfExportResult ExportDiskOva(int layoutGen, string outPath, bool skipRecovery = false, string? storageController = null)
        {
            var layout = GetLayout(layoutGen);
            return ExportDiskOva(layoutGen, outPath, skipRecovery, OvfVmProfile.Resolve(uefi: true, controller: storageController, detectedController: layout.StorageController));
        }

        public OvfExportResult ExportDiskOva(int layoutGen, string outPath, bool skipRecovery, OvfVmProfile profile)
        {
            var layout = GetLayout(layoutGen);
            if (skipRecovery) DiskCapture.ApplyCaptureFilters(layout, skipRecovery: true, null, _log);
            var capacity = OvfExporter.ComputeDiskCapacity(layout);
            try
            {
                var r = OvfExporter.ExportOva(outPath, $"disk{layout.DiskNumber}", capacity,
                    s => GptWriter.WriteWholeDisk(s, layout, capacity, (gen, dst) => ExportToStream(gen, dst)), profile);
                _log.Info($"exported disk layout {layoutGen} ({layout.Partitions.Count} partitions, UEFI/GPT, hw={profile.HardwareVersion}, controller={profile.StorageController}) to OVA {outPath}");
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
                    var packPath = PackPathGuard.ResolveContained(_packsDir, row.Pack);
                    var storedBytes = PackPathGuard.CheckedStoredBytes(row.StoredBytes);
                    pending.Add((entry.DigestHex, entry.Size, packPath, row.PackOffset, storedBytes));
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

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> RepairLocks = new(StringComparer.OrdinalIgnoreCase);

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
                        bool repaired;
                        lock (RepairLocks.GetOrAdd(Path.GetFullPath(resolvedPack), _ => new object()))
                            repaired = PackEcc.TryRepairPack(resolvedPack);
                        if (!repaired)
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
                var packPath = PackPathGuard.ResolveContained(_packsDir, row.Pack);
                var storedBytes = PackPathGuard.CheckedStoredBytes(row.StoredBytes);
                var blob = PackReader.ReadBlob(_packCache.Resolve(packPath), row.PackOffset, storedBytes);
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
            string packPath;
            int storedBytes;
            try
            {
                packPath = PackPathGuard.ResolveContained(_packsDir, row.Pack);
                storedBytes = PackPathGuard.CheckedStoredBytes(row.StoredBytes);
            }
            catch { return null; }
            if (!PackEcc.TryRepairPack(packPath))
                return null;
            try
            {
                var blob = PackReader.ReadBlob(packPath, row.PackOffset, storedBytes);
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
            var visited = new HashSet<int> { generation };
            var current = LoadGeneration(generation);
            while (current.ParentGeneration > 0)
            {
                var parentGen = current.ParentGeneration;
                if (!visited.Add(parentGen))
                {
                    _log.Error($"snapshot {generation} chain: cyclic ParentGeneration detected at gen {parentGen}");
                    return false;
                }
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
