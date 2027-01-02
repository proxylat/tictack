using System;
using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Corpus
{
    // Single-pass OVA writer: reserves aligned slots for .ovf and .mf upfront,
    // streams the VMDK directly into the final .ova (1x peak disk instead of 2x),
    // then seeks back to patch the .ovf XML, SHA-256 .mf, and all 3 TAR headers.
    internal static class OvaWriter
    {
        private const long MaxUstarFileBytes = 0x1_FFFF_FFFFL;
        private const int TarBlockBytes = 512;
        private const int MaxTarNameBytes = 100;
        private const int IoBufferBytes = 4 * 1024 * 1024;

        private readonly record struct OvaSlots(
            string Stem,
            string OvfName,
            string MfName,
            string VmdkName,
            long Capacity,
            long OvfSlotSize,
            int MfLength,
            long MfHeaderPos,
            long VmdkHeaderPos,
            long VmdkDataPos);

        public static OvfExportResult Export(string ovaPath, string vmName, long volumeLength, Action<Stream> writeContent, OvfVmProfile profile)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ovaPath);
            ArgumentNullException.ThrowIfNull(writeContent);
            ArgumentNullException.ThrowIfNull(profile);
            var fullOva = Path.GetFullPath(ovaPath);
            var dir = Path.GetDirectoryName(fullOva) ?? ".";
            Directory.CreateDirectory(dir);
            var stem = OvfExporter.SanitizeStem(Path.GetFileNameWithoutExtension(fullOva) is { Length: > 0 } s ? s : vmName);
            var slots = ReserveSlots(stem, OvfExporter.AlignedCapacity(volumeLength), profile);

            try
            {
                using var fs = new FileStream(fullOva, FileMode.Create, FileAccess.Write, FileShare.Read, IoBufferBytes, FileOptions.SequentialScan);
                fs.Seek(slots.VmdkDataPos, SeekOrigin.Begin);
                long vmdkBytes;
                long populatedBytes;
                string vmdkHash;
                using (var hashStream = new HashingWriteStream(fs))
                using (var vmdk = new StreamOptimizedVmdkStream(hashStream, slots.Capacity, slots.VmdkName,
                    OvfExporter.MapVmdkAdapterType(profile.StorageController), profile.VmdkVirtualHwVersion))
                {
                    writeContent(vmdk);
                    vmdk.Finish();
                    vmdkBytes = fs.Position - slots.VmdkDataPos;
                    populatedBytes = vmdk.PopulatedBytes;
                    vmdkHash = hashStream.FinishHex();
                }

                PatchMetadata(fs, slots, populatedBytes, vmdkBytes, vmdkHash, profile);
                return new OvfExportResult(slots.OvfName, slots.VmdkName, slots.MfName, slots.Capacity, populatedBytes, vmdkBytes);
            }
            catch
            {
                try { if (File.Exists(fullOva)) File.Delete(fullOva); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        private static OvaSlots ReserveSlots(string stem, long capacity, OvfVmProfile profile)
        {
            var ovfName = stem + ".ovf";
            var mfName = stem + ".mf";
            var vmdkName = stem + ".vmdk";
            EnsureTarNameFits(ovfName);
            EnsureTarNameFits(mfName);
            EnsureTarNameFits(vmdkName);

            var placeholderOvf = BuildOvfBytes(stem, vmdkName, capacity, 0, 0, profile);
            // Headroom covers both size and populatedSize growing from "0" to 19 digits.
            var ovfSlotSize = AlignUpTarBlock(checked(placeholderOvf.Length + 64));
            var mfLength = Encoding.UTF8.GetByteCount(
                OvfExporter.BuildManifest((ovfName, new string('0', 64)), (vmdkName, new string('0', 64))));
            var mfPaddedSize = AlignUpTarBlock(mfLength);
            var mfHeaderPos = (long)TarBlockBytes + ovfSlotSize;
            var vmdkHeaderPos = mfHeaderPos + TarBlockBytes + mfPaddedSize;
            return new OvaSlots(stem, ovfName, mfName, vmdkName, capacity, ovfSlotSize, mfLength, mfHeaderPos, vmdkHeaderPos, vmdkHeaderPos + TarBlockBytes);
        }

        private static void PatchMetadata(FileStream fs, OvaSlots slots, long populatedBytes, long vmdkBytes, string vmdkHash, OvfVmProfile profile)
        {
            var vmdkPad = (int)((TarBlockBytes - (vmdkBytes % TarBlockBytes)) % TarBlockBytes);
            fs.Write(new byte[vmdkPad + TarBlockBytes * 2]);

            var ovfBytes = PadOvfToSlot(BuildOvfBytes(slots.Stem, slots.VmdkName, slots.Capacity, populatedBytes, vmdkBytes, profile), slots.OvfSlotSize);
            var ovfHash = Convert.ToHexString(SHA256.HashData(ovfBytes)).ToLowerInvariant();
            var mfBytes = Encoding.UTF8.GetBytes(OvfExporter.BuildManifest((slots.OvfName, ovfHash), (slots.VmdkName, vmdkHash)));
            if (mfBytes.Length != slots.MfLength)
                throw new InvalidDataException($"OVA manifest length changed ({mfBytes.Length} != {slots.MfLength})");

            // VMware ovftool rejects PAX extended headers on large OVA members; use GNU base-256 above 8 GiB - 1.
            var format = vmdkBytes > MaxUstarFileBytes ? TarEntryFormat.Gnu : TarEntryFormat.Ustar;
            var mtimeUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            fs.Seek(0, SeekOrigin.Begin);
            fs.Write(BuildTarHeader(slots.OvfName, ovfBytes.Length, format, mtimeUnix));
            fs.Write(ovfBytes);
            fs.Seek(slots.MfHeaderPos, SeekOrigin.Begin);
            fs.Write(BuildTarHeader(slots.MfName, mfBytes.Length, format, mtimeUnix));
            fs.Write(mfBytes);
            fs.Seek(slots.VmdkHeaderPos, SeekOrigin.Begin);
            fs.Write(BuildTarHeader(slots.VmdkName, vmdkBytes, format, mtimeUnix));
            fs.Flush(true);
        }

        internal static byte[] BuildTarHeader(string name, long size, TarEntryFormat format, long mtimeUnix)
        {
            var hdr = new byte[TarBlockBytes];
            var nameBytes = Encoding.UTF8.GetBytes(name);
            if (nameBytes.Length > MaxTarNameBytes)
                throw new InvalidDataException($"OVA entry name '{name}' exceeds {MaxTarNameBytes}-byte TAR header limit");
            Buffer.BlockCopy(nameBytes, 0, hdr, 0, nameBytes.Length);
            WriteAscii(hdr.AsSpan(100, 8), "0000644\0");
            WriteAscii(hdr.AsSpan(108, 8), "0000000\0");
            WriteAscii(hdr.AsSpan(116, 8), "0000000\0");
            if (size <= MaxUstarFileBytes)
            {
                WriteOctal(hdr.AsSpan(124, 12), size);
            }
            else if (format == TarEntryFormat.Gnu)
            {
                hdr[124] = 0x80;
                BinaryPrimitives.WriteInt64BigEndian(hdr.AsSpan(128, 8), size);
            }
            else
            {
                throw new InvalidDataException($"TAR entry '{name}' size {size} exceeds ustar limit");
            }
            WriteOctal(hdr.AsSpan(136, 12), Math.Max(0, mtimeUnix));
            hdr.AsSpan(148, 8).Fill((byte)' ');
            hdr[156] = (byte)'0';
            WriteAscii(hdr.AsSpan(257, 8), format == TarEntryFormat.Gnu ? "ustar  \0" : "ustar\000");
            WriteAscii(hdr.AsSpan(329, 8), "0000000\0");
            WriteAscii(hdr.AsSpan(337, 8), "0000000\0");
            var sum = 0;
            for (var i = 0; i < hdr.Length; i++)
                sum += hdr[i];
            WriteAscii(hdr.AsSpan(148, 8), Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ");
            return hdr;
        }

        private static byte[] BuildOvfBytes(string vmName, string vmdkFileName, long capacityBytes, long populatedBytes, long vmdkFileBytes, OvfVmProfile profile) =>
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(
                OvfXmlBuilder.Build(vmName, vmdkFileName, capacityBytes, populatedBytes, vmdkFileBytes, profile));

        private static long AlignUpTarBlock(long length) =>
            checked(((length + TarBlockBytes - 1) / TarBlockBytes) * TarBlockBytes);

        private static void EnsureTarNameFits(string entryName)
        {
            if (Encoding.UTF8.GetByteCount(entryName) > MaxTarNameBytes)
                throw new InvalidDataException($"OVA entry name '{entryName}' exceeds {MaxTarNameBytes}-byte TAR header limit");
        }

        private static byte[] PadOvfToSlot(byte[] ovfRaw, long slotSize)
        {
            if (ovfRaw.Length > slotSize)
                throw new InvalidDataException($"OVF XML ({ovfRaw.Length} bytes) exceeded reserved TAR slot ({slotSize} bytes)");
            var padded = new byte[slotSize];
            Buffer.BlockCopy(ovfRaw, 0, padded, 0, ovfRaw.Length);
            padded.AsSpan(ovfRaw.Length).Fill((byte)' ');
            padded[^1] = (byte)'\n';
            return padded;
        }

        private static void WriteAscii(Span<byte> dst, string value)
        {
            for (var i = 0; i < value.Length; i++)
                dst[i] = (byte)value[i];
        }

        private static void WriteOctal(Span<byte> dst, long value) =>
            WriteAscii(dst, Convert.ToString(value, 8).PadLeft(dst.Length - 1, '0') + "\0");
    }
}
