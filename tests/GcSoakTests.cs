namespace TicTack;

// GC-behavior soak tests: Maoni's leak proof inside xUnit.
// A managed leak keeps growing even after the hardest full blocking GC;
// churn/fragmentation do not. Both tests force a full compacting GC and
// then assert bounded growth — generous margins, no external tools, so
// they run in the normal CI matrix (Linux + Windows).
//
// Process-wide GC readings, so serialize against every other collection
// (SerialPerf is defined in PerfTests.cs): concurrent allocations from a
// parallel test class would move the baselines.
[Collection("SerialPerf")]
public class GcSoakTests
{
    static string TestDir() =>
        Path.Combine(Path.GetTempPath(), "TicTackGcSoak_" + Guid.NewGuid());

    static SourceConfig MakeConfig(string src, string dst) => new()
    {
        Path = src,
        Destination = dst,
        DebounceSeconds = 0.05,
        Filter = new FilterConfig(),
        Sync = new SyncConfig { Verification = "size" }
    };

    static SyncPipeline MakePipeline(string src, string dst, EventMonitor monitor, RecordingLogger? logger = null) => new(
        MakeConfig(src, dst),
        monitor,
        new DateSizeComparer(),
        new CopyAction(new FileAccessor()),
        new RenameAction(),
        new ExponentialBackoffRetry(1, 0, 1),
        new SizeValidator(),
        new NoVersioning(),
        new MirrorDeletion(),
        logger ?? new RecordingLogger()
    );

    // Full compacting GC + finalizer drain, then measure. Callers must have
    // released everything they want collected (pipelines disposed).
    static long FullGcHeapBytes()
    {
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        return GC.GetTotalMemory(false);
    }

    // Returns false on timeout so callers can Assert: measuring a heap after
    // a sync that never happened would pass vacuously.
    static async Task<bool> WaitForFilesAsync(string dst, int n, int timeoutSeconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        bool synced;
        do
        {
            synced = true;
            for (int i = 0; i < n; i++)
            {
                if (!File.Exists(Path.Combine(dst, $"s{i}.txt"))) { synced = false; break; }
            }
            if (!synced) await Task.Delay(250);
        } while (!synced && DateTime.UtcNow < deadline);
        return synced;
    }

    // Content-based wait: destination files already exist from earlier cycles,
    // so existence alone would return immediately without proving this cycle
    // synced. The per-cycle unique prefix proves fresh content arrived.
    static async Task<bool> WaitForContentAsync(string dst, int n, string prefix, int timeoutSeconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        bool synced;
        do
        {
            synced = true;
            for (int i = 0; i < n; i++)
            {
                var p = Path.Combine(dst, $"s{i}.txt");
                if (!File.Exists(p)) { synced = false; break; }
                try
                {
                    using var s = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var r = new StreamReader(s);
                    var buf = new char[prefix.Length + 1];
                    var read = await r.ReadAsync(buf, 0, buf.Length);
                    if (read < prefix.Length || new string(buf, 0, prefix.Length) != prefix) { synced = false; break; }
                }
                catch (IOException) { synced = false; break; }
            }
            if (!synced) await Task.Delay(250);
        } while (!synced && DateTime.UtcNow < deadline);
        return synced;
    }

    // ── 1. Repeated sync cycles must not grow the post-full-GC heap ──
    [Fact]
    public async Task Pipeline_RepeatedCycles_HeapStableAfterFullGC()
    {
        var dir = TestDir();
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        try
        {
            // Warmup cycle so JIT/caches settle before the baseline.
            for (int i = 0; i < 20; i++)
                File.WriteAllText(Path.Combine(src, $"s{i}.txt"), $"warm{i}");
            var warmLog = new RecordingLogger();
            using (var warm = MakePipeline(src, dst, new EventMonitor(), warmLog))
            {
                warm.Start();
                Assert.True(await WaitForFilesAsync(dst, 20),
                    "warmup files not synced\n" + string.Join("\n", warmLog.Messages));
            }
            var baseline = FullGcHeapBytes();

            // Three measured cycles: rewrite every file, sync, dispose.
            const int cycles = 3, n = 50;
            for (int c = 0; c < cycles; c++)
            {
                for (int i = 0; i < n; i++)
                    File.WriteAllText(Path.Combine(src, $"s{i}.txt"), $"cycle{c}-content{i}-{new string('x', 200)}");
                var cycleLog = new RecordingLogger();
                using (var pipeline = MakePipeline(src, dst, new EventMonitor(), cycleLog))
                {
                    pipeline.Start();
                    Assert.True(await WaitForContentAsync(dst, n, $"cycle{c}-"),
                        $"cycle {c} content not synced\n" + string.Join("\n", cycleLog.Messages));
                }
            }
            var after = FullGcHeapBytes();

            // Generous: 150 files synced 3x through fsync must not retain
            // more than 8 MB past a full compacting GC. A real per-file
            // leak (even 64 KB/file/cycle) blows this by 2x+.
            Assert.True(after - baseline < 8 * 1024 * 1024,
                $"Heap grew {(after - baseline) / 1024} KB after full GC (baseline {baseline / 1024} KB, after {after / 1024} KB)");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ── 2. Bulk medium files must not allocate per-file LOH buffers ──
    [Fact]
    public async Task CopyAction_BulkMediumFiles_BoundedAllocations()
    {
        var dir = TestDir();
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        try
        {
            // 40 x 256 KB files: each is LOH-sized as file DATA, but the
            // copy loop must stream through sub-LOH buffers (no per-file
            // 256 KB array).
            const int n = 40;
            var rnd = new Random(7);
            for (int i = 0; i < n; i++)
            {
                var data = new byte[256 * 1024];
                rnd.NextBytes(data);
                File.WriteAllBytes(Path.Combine(src, $"m{i}.bin"), data);
            }

            var allocBefore = GC.GetTotalAllocatedBytes(true);
            var action = new CopyAction(new FileAccessor());
            for (int i = 0; i < n; i++)
            {
                var f = Path.Combine(src, $"m{i}.bin");
                var result = await action.ExecuteAsync(new FileActionArgs(
                    new FileChangedEventArgs(ChangeType.Created, f), src, dst), CancellationToken.None);
                Assert.True(result.Success);
            }
            var allocDelta = GC.GetTotalAllocatedBytes(true) - allocBefore;

            // Streaming 10 MB through 80 KB pooled buffers should allocate
            // far less than the payload; a per-file LOH buffer adds >= 10 MB.
            Assert.True(allocDelta < 8 * 1024 * 1024, $"Bulk copy allocated {allocDelta} bytes");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
