using System;
using System.IO;
using DiscUtils.Streams;
using DiscUtils.Vhdx;

namespace Corpus
{
    // VHDX edge exporter: dynamic VHDX via
    // LTRData.DiscUtils (MIT, pure C# — zero ship cost, no GPL shell-out).
    // The chunk store stays canonical; VHDX is rendered once at the edge
    // from decoded chunk plaintext, like any other export. Only DiscUtils
    // coupling lives here — Store passes a content writer, never names Disk.
    public static class VhdxExporter
    {
        private const long Align = 1024 * 1024;

        // VHDX virtual size is 1 MiB-aligned; the tail past VolumeLength is
        // never written and reads back as zero. Empty volumes fail loudly —
        // DiscUtils would throw its own less obvious error.
        public static long AlignedCapacity(long volumeLength)
        {
            if (volumeLength <= 0 || volumeLength > long.MaxValue - (Align - 1))
                throw new InvalidDataException($"cannot export snapshot with invalid length {volumeLength} to VHDX");
            return checked(((volumeLength + Align - 1) / Align) * Align);
        }

        public static void Export(string vhdxPath, long volumeLength, Action<Stream> writeContent)
        {
            ArgumentNullException.ThrowIfNull(vhdxPath);
            ArgumentNullException.ThrowIfNull(writeContent);
            var sw = CorpusEventSource.Log.IsEnabled() ? System.Diagnostics.Stopwatch.StartNew() : null;
            using var file = new FileStream(vhdxPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 4 * 1024 * 1024, FileOptions.SequentialScan);
            using var disk = Disk.InitializeDynamic(file, Ownership.None, AlignedCapacity(volumeLength));
            writeContent(disk.Content);
            if (sw != null) CorpusEventSource.Log.ExportCompleted(sw.Elapsed.TotalMilliseconds);
        }

        // Whole-disk bootable dynamic VHDX: synthesizes Protective MBR + Primary GPT
        // + every captured partition at its recorded offset + Backup GPT.
        public static void ExportDisk(string vhdxPath, DiskLayout layout, Action<int, Stream> writeSnapshot)
        {
            ArgumentNullException.ThrowIfNull(vhdxPath);
            ArgumentNullException.ThrowIfNull(layout);
            ArgumentNullException.ThrowIfNull(writeSnapshot);
            var capacity = AlignedCapacity(layout.DiskSizeBytes);
            try
            {
                using var file = new FileStream(vhdxPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 4 * 1024 * 1024, FileOptions.SequentialScan);
                using var disk = Disk.InitializeDynamic(file, Ownership.None, capacity);
                GptWriter.WriteWholeDisk(disk.Content, layout, capacity, writeSnapshot);
            }
            catch
            {
                try { if (File.Exists(vhdxPath)) File.Delete(vhdxPath); } catch { }
                throw;
            }
        }
    }
}
