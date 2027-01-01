using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Corpus.Tests;

[CollectionDefinition("CorpusSerialPerf", DisableParallelization = true)]
public sealed class CorpusSerialPerfGroup { }

// Mirrors TicTack's GcSoakTests: forces a full compacting GC before/after
// repeated Full -> Incremental -> Export -> GC cycles to catch managed leaks
// and LOH buffer churn in Corpus.
[Collection("CorpusSerialPerf")]
public sealed class CorpusGcSoakTests : IDisposable
{
    private readonly string _dir;

    public CorpusGcSoakTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "CorpusGcSoak_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static long FullGcHeapBytes()
    {
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        return GC.GetTotalMemory(false);
    }

    private static void WriteVolume(string path, int sizeMb, byte seed)
    {
        var buf = new byte[1024 * 1024];
        var pattern = Encoding.ASCII.GetBytes($"CorpusGcSoak-pattern-{seed:D2}-0123456789ABCDEF\n");
        for (int i = 0; i < buf.Length; i++)
            buf[i] = pattern[i % pattern.Length];
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        for (int m = 0; m < sizeMb; m++)
            fs.Write(buf, 0, buf.Length);
    }

    private static void PrewarmCompressionPool()
    {
        // ArrayPool<byte>.Shared retains 1 MiB (Decode) and 2 MiB (Encode) buffers across full GCs;
        // rent once for Store's worker counts so bucket fill lands in baseline, not the leak delta.
        const int chunkBytes = 1024 * 1024;
        var encodeCount = ChunkPipeline.ResolveWorkers(0);
        var decodeCount = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var encodeBound = checked((int)ZstandardEncoder.GetMaxCompressedLength(chunkBytes));
        var rented = new List<byte[]>(encodeCount + decodeCount);
        for (int i = 0; i < encodeCount; i++)
            rented.Add(ArrayPool<byte>.Shared.Rent(encodeBound));
        for (int i = 0; i < decodeCount; i++)
            rented.Add(ArrayPool<byte>.Shared.Rent(chunkBytes));
        foreach (var buf in rented)
            ArrayPool<byte>.Shared.Return(buf);
    }

    [Fact]
    public void StoreCycles_HeapStableAfterFullGC()
    {
        var storeDir = Path.Combine(_dir, "store");
        var dbPath = Path.Combine(_dir, "chunks.db");
        var volPath = Path.Combine(_dir, "vol.raw");
        var outRaw = Path.Combine(_dir, "out.raw");
        var log = new TestLogger();

        PrewarmCompressionPool();
        WriteVolume(volPath, 8, 0);
        using (var warmStore = new Store(storeDir, dbPath, 1, 3, log))
        using (var src = new FileBlockSource(volPath))
        {
            warmStore.Image(src, "warm");
            warmStore.Export(1, outRaw);
            Assert.True(warmStore.Verify(1));
        }

        var baseline = FullGcHeapBytes();

        for (int c = 1; c <= 6; c++)
        {
            WriteVolume(volPath, 8, (byte)c);
            using var store = new Store(storeDir, dbPath, 1, 3, log);
            using var src = new FileBlockSource(volPath);
            var manifest = store.Image(src, $"cycle-{c}");
            store.Export(manifest.Generation, outRaw);
            Assert.True(store.Verify(manifest.Generation));
        }

        var after = FullGcHeapBytes();
        Assert.True(after - baseline < 8 * 1024 * 1024,
            $"Corpus heap grew {(after - baseline) / 1024} KB after full GC (baseline {baseline / 1024} KB, after {after / 1024} KB)");
    }
}
