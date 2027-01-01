using System.Globalization;
using Xunit.Abstractions;

namespace TicTack;

[CollectionDefinition("SerialPerf", DisableParallelization = true)]
public sealed class SerialPerfGroup { }

[Collection("SerialPerf")]
[Trait("Category", "Perf")]
public sealed class PerfTests
{
    private readonly ITestOutputHelper _output;

    public PerfTests(ITestOutputHelper output) => _output = output;

    private void EmitMetric(string name, string unit, double value) =>
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[PERF_METRIC] {{\"suite\":\"tictack-unit-perf\",\"name\":\"{name}\",\"unit\":\"{unit}\",\"value\":{value:F2}}}"));

    static string TestDir() => Path.Combine(Path.GetTempPath(), "TicTackPerf_" + Guid.NewGuid().ToString("N"));

    static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    static SourceConfig MakeConfig(string src, string dst, string maxFileSizeMb = "no-limit") => new()
    {
        Path = src,
        Destination = dst,
        DebounceSeconds = 0.05,
        Filter = new FilterConfig { MaxFileSizeMb = maxFileSizeMb },
        Sync = new SyncConfig { Verification = "size" }
    };

    static SyncPipeline MakePipeline(SourceConfig cfg, EventMonitor monitor, IFileComparer comparer,
        IValidator validator, IFileAction copy, RecordingLogger log, StateDb? stateDb = null) =>
        new(cfg, monitor, comparer, copy, new RenameAction(), new ExponentialBackoffRetry(1, 0, 1),
            validator, new NoVersioning(), new MirrorDeletion(), log, stateDb);

    static void WriteFiles(string dir, int count, int size, string ext = ".bin")
    {
        Directory.CreateDirectory(dir);
        var buffer = new byte[size];
        for (int i = 0; i < count; i++)
            File.WriteAllBytes(Path.Combine(dir, $"file{i:D5}{ext}"), buffer);
    }

    static void WriteZeroFile(string path, long bytes)
    {
        var buffer = new byte[1024 * 1024];
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        for (long written = 0; written < bytes; written += buffer.Length)
            fs.Write(buffer, 0, buffer.Length);
    }

    [Fact]
    public async Task WarmResync_CopiesNothing()
    {
        var dir = TestDir();
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        try
        {
            WriteFiles(src, 200, 512, ".txt");
            var copy = new RecordingAction(new CopyAction(new FileAccessor()));
            var comparer = new CountingComparer(new DateSizeComparer());
            var statePath = Path.Combine(dir, "state.db");

            using (var db = new StateDb(statePath))
            using (var pipeline = MakePipeline(MakeConfig(src, dst), new EventMonitor(),
                comparer, new SizeValidator(), copy, new RecordingLogger(), db))
            {
                Assert.True(await pipeline.RunOnceAsync());
                Assert.Equal(200, copy.Calls.Count);
            }
            var coldComparerCalls = comparer.Calls;

            var allocBefore = GC.GetTotalAllocatedBytes(true);
            using (var db = new StateDb(statePath))
            using (var pipeline = MakePipeline(MakeConfig(src, dst), new EventMonitor(),
                comparer, new SizeValidator(), copy, new RecordingLogger(), db))
            {
                Assert.True(await pipeline.RunOnceAsync());
            }
            var alloc = GC.GetTotalAllocatedBytes(true) - allocBefore;

            EmitMetric("warm_resync_200_alloc_bytes", "bytes", alloc);
            Assert.Equal(200, copy.Calls.Count);
            Assert.InRange(comparer.Calls, coldComparerCalls + 200 - 5, coldComparerCalls + 200);
            Assert.True(alloc < 12 * 1024 * 1024, $"Warm resync allocated {alloc} bytes");
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task InitialSync_ManySmallFiles_AllocationPerFileBounded()
    {
        var dir = TestDir();
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        try
        {
            WriteFiles(src, 1000, 1024);
            var log = new RecordingLogger();
            var copy = new RecordingAction(new CopyAction(new FileAccessor()));
            using var pipeline = MakePipeline(MakeConfig(src, dst), new EventMonitor(),
                new DateSizeComparer(), new SizeValidator(), copy, log);

            var allocBefore = GC.GetTotalAllocatedBytes(true);
            Assert.True(await pipeline.RunOnceAsync());
            var perFile = (GC.GetTotalAllocatedBytes(true) - allocBefore) / 1000.0;

            EmitMetric("initial_sync_1k_alloc_per_file_bytes", "bytes", perFile);
            Assert.Equal(1000, copy.Calls.Count);
            Assert.True(perFile < 64 * 1024, $"{perFile:F0} bytes allocated per file");
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task LargeFile_AllocationStaysBuffered()
    {
        var dir = TestDir();
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        try
        {
            Directory.CreateDirectory(src);
            WriteZeroFile(Path.Combine(src, "big.bin"), 64L * 1024 * 1024);
            var log = new RecordingLogger();
            var copy = new RecordingAction(new CopyAction(new FileAccessor()));
            using var pipeline = MakePipeline(MakeConfig(src, dst), new EventMonitor(),
                new DateSizeComparer(), new SizeValidator(), copy, log);

            var allocBefore = GC.GetTotalAllocatedBytes(true);
            Assert.True(await pipeline.RunOnceAsync());
            var alloc = GC.GetTotalAllocatedBytes(true) - allocBefore;

            EmitMetric("large_file_64mb_alloc_bytes", "bytes", alloc);
            Assert.Single(copy.Calls);
            Assert.True(alloc < 8 * 1024 * 1024, $"64 MB copy allocated {alloc} bytes");
        }
        finally { TryDelete(dir); }
    }

    static async Task<long> SyncAllocAsync(int fileCount, int fileSize, bool hash)
    {
        var dir = TestDir();
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        try
        {
            WriteFiles(src, fileCount, fileSize);
            var accessor = new FileAccessor();
            var log = new RecordingLogger();
            var copy = new RecordingAction(new CopyAction(accessor));
            IFileComparer comparer = hash ? new HashComparer(accessor) : new DateSizeComparer();
            IValidator validator = hash ? new HashValidator() : new SizeValidator();
            using var pipeline = MakePipeline(MakeConfig(src, dst), new EventMonitor(),
                comparer, validator, copy, log);

            var allocBefore = GC.GetTotalAllocatedBytes(true);
            Assert.True(await pipeline.RunOnceAsync());
            Assert.Equal(fileCount, copy.Calls.Count);
            return GC.GetTotalAllocatedBytes(true) - allocBefore;
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task HashVerification_AllocationStaysNearSizeMode()
    {
        // Warm both modes before sampling so one-time JIT/static init does not skew hash vs size.
        await SyncAllocAsync(1, 4096, hash: false);
        await SyncAllocAsync(1, 4096, hash: true);

        const int rounds = 3;
        var sizeSamples = new long[rounds];
        var hashSamples = new long[rounds];
        var diffSamples = new long[rounds];
        for (int i = 0; i < rounds; i++)
        {
            sizeSamples[i] = await SyncAllocAsync(4, 8 * 1024 * 1024, hash: false);
            hashSamples[i] = await SyncAllocAsync(4, 8 * 1024 * 1024, hash: true);
            diffSamples[i] = hashSamples[i] - sizeSamples[i];
        }
        Array.Sort(sizeSamples);
        Array.Sort(hashSamples);
        Array.Sort(diffSamples);

        var sizeAlloc = sizeSamples[rounds / 2];
        var hashAlloc = hashSamples[rounds / 2];
        var extraAlloc = Math.Max(0, diffSamples[rounds / 2]);
        EmitMetric("hash_vs_size_extra_alloc_bytes", "bytes", extraAlloc);
        Assert.True(hashAlloc <= sizeAlloc + 16 * 1024 * 1024,
            $"hash mode allocated {hashAlloc} bytes vs size mode {sizeAlloc}");
    }

    [Fact]
    public async Task StateDb_GetStates151kRows_AllocationPerRowBounded()
    {
        var dir = TestDir();
        try
        {
            using var db = new StateDb(Path.Combine(dir, "state.db"));
            var rows = new List<(string path, long size, long mtime)>(151_000);
            var keys = new List<string>(151_000);
            for (int i = 0; i < 151_000; i++)
            {
                var p = $"/p/file{i:D6}.txt";
                rows.Add((p, i * 1024L, 637000000000000000L + i));
                keys.Add(p);
            }
            await db.UpsertBatchAsync(rows);

            var allocBefore = GC.GetTotalAllocatedBytes(true);
            var all = await db.GetStatesAsync(keys);
            var alloc = GC.GetTotalAllocatedBytes(true) - allocBefore;

            EmitMetric("statedb_getstates_151k_alloc_bytes", "bytes", alloc);
            Assert.Equal(151_000, all.Count);
            Assert.Equal(5 * 1024L, await db.GetSizeAsync("/p/file000005.txt"));
            Assert.True(alloc < 96 * 1024 * 1024, $"GetStates allocated {alloc} bytes");
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public void FileAccessor_OpenRead_AllocationPerOpenBounded()
    {
        var dir = TestDir();
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "data.bin");
            WriteZeroFile(path, 4L * 1024 * 1024);
            var accessor = new FileAccessor();
            using (var warm = accessor.OpenRead(path)) warm.ReadByte();

            var allocBefore = GC.GetTotalAllocatedBytes(true);
            for (int i = 0; i < 200; i++)
            {
                using var stream = accessor.OpenRead(path);
                Assert.NotEqual(-1, stream.ReadByte());
            }
            var perOpen = (GC.GetTotalAllocatedBytes(true) - allocBefore) / 200.0;
            EmitMetric("file_accessor_openread_alloc_bytes", "bytes", perOpen);
            Assert.True(perOpen < 32 * 1024, $"{perOpen:F0} bytes allocated per OpenRead");
        }
        finally { TryDelete(dir); }
    }

    sealed class CountingAccessor : IFileAccessor
    {
        public int SrcOpens;
        readonly string _srcPrefix;
        public CountingAccessor(string srcPrefix) => _srcPrefix = srcPrefix;
        public Stream OpenRead(string path)
        {
            if (path.StartsWith(_srcPrefix, StringComparison.Ordinal))
                Interlocked.Increment(ref SrcOpens);
            return File.OpenRead(path);
        }
    }

    [Fact]
    public async Task InitialSync_HashFastPath_SkipsSourceRehash()
    {
        var dir = TestDir();
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        const int files = 10;
        try
        {
            WriteFiles(src, files, 512, ".txt");
            var accessor = new CountingAccessor(src);
            using var db = new StateDb(Path.Combine(dir, "state.db"));
            using var pipeline = MakePipeline(MakeConfig(src, dst), new EventMonitor(),
                new HashComparer(accessor), new HashValidator(accessor),
                new CopyAction(accessor), new RecordingLogger(), db);

            Assert.True(await pipeline.RunOnceAsync());

            for (int i = 0; i < files; i++)
                Assert.True(File.Exists(Path.Combine(dst, $"file{i:D5}.txt")),
                    $"file{i:D5}.txt was not copied");
            EmitMetric("hash_fastpath_src_opens", "opens", accessor.SrcOpens);
            Assert.Equal(2 * files, accessor.SrcOpens);
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task InitialSync_HashFallback_WhenCopyWrapped_CopiesAndRehashes()
    {
        var dir = TestDir();
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        const int files = 10;
        try
        {
            WriteFiles(src, files, 512, ".txt");
            var accessor = new CountingAccessor(src);
            var copy = new RecordingAction(new CopyAction(accessor));
            using var db = new StateDb(Path.Combine(dir, "state.db"));
            using var pipeline = MakePipeline(MakeConfig(src, dst), new EventMonitor(),
                new HashComparer(accessor), new HashValidator(accessor),
                copy, new RecordingLogger(), db);

            Assert.True(await pipeline.RunOnceAsync());

            for (int i = 0; i < files; i++)
                Assert.True(File.Exists(Path.Combine(dst, $"file{i:D5}.txt")),
                    $"file{i:D5}.txt was not copied");
            EmitMetric("hash_fallback_src_opens", "opens", accessor.SrcOpens);
            Assert.Equal(files, copy.Calls.Count);
            Assert.True(accessor.SrcOpens <= 3 * files,
                $"expected at most {3 * files} source opens, saw {accessor.SrcOpens}");
        }
        finally { TryDelete(dir); }
    }
}
