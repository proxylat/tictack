using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;

namespace TicTack.Benchmarks;

[MemoryDiagnoser]
public class FilterBenchmarks
{
    private static readonly string[] Patterns =
    {
        ".dotnet/*", ".cache/*", "node_modules/*", ".venv/*", "venv/*", "__pycache__/*",
        "bin/*", "obj/*", "*.tmp", "*.db-wal", "*.db-shm", "*.lock", ".git/*", "dist/*",
        "coverage/*"
    };

    private PatternFilter _filter = null!;
    private string[] _paths = null!;

    [GlobalSetup]
    public void Setup()
    {
        _filter = new PatternFilter(Patterns);
        var paths = new List<string>(7000);
        const string root = "/data/repo";
        for (var i = 0; i < 1000; i++)
        {
            paths.Add($"{root}/src/File{i:D4}.cs");
            paths.Add($"{root}/docs/note{i:D4}.md");
            paths.Add($"{root}/bin/out{i:D4}.dll");
            paths.Add($"{root}/.git/objects/ab/cdef{i:D4}");
            paths.Add($"{root}/obj/Debug/net11.0/file{i:D4}.cs");
            paths.Add($"{root}/Pictures/photo{i:D4}.jpg");
            paths.Add($"{root}/cache/temp{i:D4}.tmp");
        }
        _paths = paths.ToArray();
    }

    [Benchmark]
    public int ShouldProcess()
    {
        var kept = 0;
        foreach (var path in _paths)
        {
            if (_filter.ShouldProcess(path)) kept++;
        }
        return kept;
    }
}

[MemoryDiagnoser]
public class FileActionArgsBenchmarks
{
    private const string SourceBase = "/data/src";
    private const string DestBase = "/data/dst";
    private FileChangedEventArgs[] _events = null!;

    [GlobalSetup]
    public void Setup()
    {
        var events = new List<FileChangedEventArgs>(1000);
        for (var i = 0; i < 1000; i++)
        {
            events.Add(new FileChangedEventArgs(
                ChangeType.Created,
                $"/data/src/docs/note{i:D4}.md"));
        }
        _events = events.ToArray();
    }

    [Benchmark]
    public int Construct()
    {
        var n = 0;
        foreach (var e in _events)
        {
            var args = new FileActionArgs(e, SourceBase, DestBase);
            if (args.DestPath.Length > 0) n++;
        }
        return n;
    }
}

[MemoryDiagnoser]
public class StateDbBenchmarks : IDisposable
{
    private const int Rows = 151_000;
    private string _dir = null!;
    private StateDb _db = null!;
    private List<(string path, long size, long mtime)> _batch = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "tictack-bench-" + Guid.NewGuid().ToString("N"));
        _db = new StateDb(Path.Combine(_dir, "state.db"));

        var seed = new List<(string path, long size, long mtime)>(Rows);
        for (var i = 0; i < Rows; i++)
        {
            seed.Add(($"/data/file{i:D6}.txt", i * 1024L, 637000000000000000L + i));
        }
        await _db.UpsertBatchAsync(seed);

        _batch = new List<(string path, long size, long mtime)>(1000);
        for (var i = 0; i < 1000; i++)
        {
            _batch.Add(($"/data/file{i:D6}.txt", i * 2048L, 637000000000000001L + i));
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _db.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    public void Dispose()
    {
        _db?.Dispose();
        GC.SuppressFinalize(this);
    }

    [Benchmark]
    public async Task UpsertBatch1000() => await _db.UpsertBatchAsync(_batch);

    [Benchmark(OperationsPerInvoke = 1000)]
    public async Task<int> GetFullHit1000()
    {
        var n = 0;
        for (var i = 0; i < 1000; i++)
        {
            var key = i % 10 == 9 ? $"/data/missing{i:D6}.txt" : $"/data/file{i:D6}.txt";
            if (await _db.GetFullStateAsync(key).ConfigureAwait(false) != null) n++;
        }
        return n;
    }
}

[MemoryDiagnoser]
public class WarmPathBenchmarks : IDisposable
{
    private const int N = 1000;
    private string _dir = null!;
    private StateDb _db = null!;
    private List<(string Src, string Dst, FileSnapshot Snap)> _files = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "tictack-warm-" + Guid.NewGuid().ToString("N"));
        var src = Path.Combine(_dir, "src");
        var dst = Path.Combine(_dir, "dst");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);
        var buf = new byte[512];
        var batch = new List<(string, long, long)>(N);
        _files = new List<(string, string, FileSnapshot)>(N);
        for (var i = 0; i < N; i++)
        {
            var s = Path.Combine(src, $"f{i:D5}.bin");
            var d = Path.Combine(dst, $"f{i:D5}.bin");
            File.WriteAllBytes(s, buf);
            File.Copy(s, d);
            FileSnapshot.TryRead(s, out var snap);
            batch.Add((s, snap.Length, snap.LastWriteTimeUtcTicks));
            _files.Add((s, d, snap));
        }
        _db = new StateDb(Path.Combine(_dir, "state.db"));
        await _db.UpsertBatchAsync(batch);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _db?.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    public void Dispose()
    {
        _db?.Dispose();
        GC.SuppressFinalize(this);
    }

    [Benchmark(OperationsPerInvoke = N)]
    public int TryReadLoop()
    {
        var n = 0;
        foreach (var (s, _, _) in _files)
            if (FileSnapshot.TryRead(s, out _)) n++;
        return n;
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> GetFullLoop()
    {
        var n = 0;
        foreach (var (s, _, _) in _files)
            if (await _db.GetFullStateAsync(s).ConfigureAwait(false) != null) n++;
        return n;
    }

    [Benchmark(OperationsPerInvoke = N)]
    public int AreEqualLoop()
    {
        var c = new DateSizeComparer();
        var n = 0;
        foreach (var (s, d, snap) in _files)
            if (c.AreEqual(s, d, snap)) n++;
        return n;
    }

    [Benchmark(OperationsPerInvoke = N)]
    public async Task<int> GetStatesBatch()
    {
        var dict = await _db.GetStatesAsync(_files.Select(x => x.Src)).ConfigureAwait(false);
        return dict.Count;
    }
}

[MemoryDiagnoser]
public class DriveGuardBenchmarks
{
    private List<(string Root, bool Ready)> _mounts = null!;
    private string _path = null!;
    private Func<DriveInfo[]> _probe = null!;

    [GlobalSetup]
    public void Setup()
    {
        _mounts = new List<(string, bool)>(41) { ("/", true) };
        for (var i = 0; i < 40; i++) _mounts.Add(("/mnt/drive" + i, true));
        _path = "/mnt/drive17/folder/file.txt";
        _probe = static () => DriveInfo.GetDrives();
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = 10_000)]
    public int SelectOnly()
    {
        var n = 0;
        for (var i = 0; i < 10_000; i++) { if (DriveGuard.SelectReady(_path, _mounts)) n++; }
        return n;
    }

    [Benchmark(OperationsPerInvoke = 10_000)]
    public int CachedIsReady()
    {
        var n = 0;
        for (var i = 0; i < 10_000; i++) { if (DriveGuard.IsReady(_path, _probe)) n++; }
        return n;
    }
}

[MemoryDiagnoser]
public class ReadyQueueBenchmarks
{
    private ReadyDrain _drain = null!;
    private ConcurrentDictionary<string, FileChangedEventArgs> _pending = null!;
    private ConcurrentDictionary<string, DateTime> _debounce = null!;

    [Params(1_000, 100_000)]
    public int Count { get; set; }

    [IterationSetup]
    public void Setup()
    {
        _drain = new ReadyDrain(enabled: true);
        _pending = new ConcurrentDictionary<string, FileChangedEventArgs>();
        _debounce = new ConcurrentDictionary<string, DateTime>();
        var due = DateTime.UtcNow.AddSeconds(-1);
        for (var i = 0; i < Count; i++)
        {
            var key = "/data/file" + i.ToString("D6");
            var ev = new FileChangedEventArgs(ChangeType.Modified, key);
            _pending[key] = ev;
            _debounce[key] = due;
            _drain.Signal(key, due);
        }
    }

    [Benchmark(OperationsPerInvoke = 100)]
    public int Drain100()
    {
        var n = 0;
        var now = DateTime.UtcNow;
        for (var i = 0; i < 100; i++)
        {
            if (!_drain.TryTake(now, _pending, _debounce, out _, out _)) break;
            n++;
        }
        return n;
    }
}
