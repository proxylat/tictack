namespace TicTack;

// Crash-durability contracts: each test forces one barrier to fail and asserts the data survives.
public class DurabilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TicTackTest_dur_" + Guid.NewGuid());

    public DurabilityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_root, true); } catch { }
    }

    // A directory without read permission cannot be opened for fsync, so FlushDirectory fails on demand.
    // Root bypasses permission checks, and Windows has no unix mode bits.
    private static bool CanDenyDirectoryRead => OperatingSystem.IsLinux() && !Environment.IsPrivilegedProcess;

    private sealed class ReadDenied : IDisposable
    {
        private readonly string _dir;

        public ReadDenied(string dir)
        {
            _dir = dir;
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(dir, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose()
        {
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private string Make(params string[] parts)
    {
        var path = Path.Combine(parts.Prepend(_root).ToArray());
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public async Task ArchiveDeletion_KeepsSource_WhenArchiveDirectorySyncFails()
    {
        if (!CanDenyDirectoryRead) return;
        var dst = Make("sync", "Desktop");
        var archiveBase = Make("sync", ".archive");
        var archiveSub = Make("sync", ".archive", "Desktop");
        var file = Path.Combine(dst, "keep.txt");
        File.WriteAllText(file, "precious");

        ActionResult result;
        using (new ReadDenied(archiveSub))
            result = await new ArchiveDeletion(archiveBase, dst).HandleDeletionAsync(null, file, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("precious", File.ReadAllText(file));
    }

    [Fact]
    public async Task TimestampVersioning_Fails_WhenVersionDirectorySyncFails()
    {
        if (!CanDenyDirectoryRead) return;
        var dst = Make("sync", "Desktop");
        var versionBase = Make("sync", ".versions");
        var versionSub = Make("sync", ".versions", "Desktop");
        var file = Path.Combine(dst, "doc.txt");
        File.WriteAllText(file, "old-body");

        ActionResult result;
        using (new ReadDenied(versionSub))
            result = await new TimestampVersioning(versionBase, dst, 5).ArchivePreviousVersionAsync(file, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("old-body", File.ReadAllText(file));
    }

    [Fact]
    public async Task CopyAction_Fails_WhenNewDirectoryParentSyncFails()
    {
        if (!CanDenyDirectoryRead) return;
        var srcRoot = Make("src");
        var dstRoot = Make("dst");
        Make("src", "lock", "n1");
        var guarded = Make("dst", "lock");
        var src = Path.Combine(srcRoot, "lock", "n1", "f.txt");
        File.WriteAllText(src, "payload");
        var args = new FileActionArgs(new FileChangedEventArgs(ChangeType.Created, src), srcRoot, dstRoot);

        ActionResult result;
        using (new ReadDenied(guarded))
            result = await new CopyAction(new FileAccessor()).ExecuteAsync(args, CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(File.Exists(Path.Combine(guarded, "n1", "f.txt")));
    }

    [Fact]
    public async Task CopyAction_PurgesTempAndResume_WhenFlushStageFails()
    {
        var srcRoot = Make("src");
        var dstRoot = Make("dst");
        var src = Path.Combine(srcRoot, "f.txt");
        File.WriteAllText(src, "payload");
        var dst = Path.Combine(dstRoot, "f.txt");
        var tmp = dst + ".tictack.tmp";
        var action = new CopyAction(new FileAccessor(), FileDurability.Full, cp =>
        {
            if (cp != CopyCheckpoint.DataFlushed) return;
            File.WriteAllText(tmp + ".resume", "1|1|1");
            throw new IOException("injected flush failure");
        });
        var args = new FileActionArgs(new FileChangedEventArgs(ChangeType.Created, src), srcRoot, dstRoot);

        var result = await action.ExecuteAsync(args, CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.Retryable);
        Assert.False(File.Exists(tmp));
        Assert.False(File.Exists(tmp + ".resume"));
        Assert.False(File.Exists(dst));
    }

    private static (string[] Mounts, string SysRoot) FakeDisk(string root, string cacheMode)
    {
        var sysRoot = Path.Combine(root, "sys");
        Directory.CreateDirectory(Path.Combine(sysRoot, "sdz", "queue"));
        File.WriteAllText(Path.Combine(sysRoot, "sdz", "queue", "write_cache"), cacheMode + "\n");
        return (["36 35 98:0 / / rw - ext4 /dev/sdz1 rw"], sysRoot);
    }

    [Fact]
    public void DiskCacheGuard_WarnsOncePerDrive_WithoutWriteThroughAdvice()
    {
        var (mounts, sysRoot) = FakeDisk(_root, "write back");
        var log = new RecordingLogger();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        DiskCacheGuard.CheckLinuxDrive("/data/dst", "Destination", mounts, seen, log, sysRoot);
        DiskCacheGuard.CheckLinuxDrive("/data/src", "Source", mounts, seen, log, sysRoot);

        var warns = log.Messages.Where(m => m.StartsWith("WRN:", StringComparison.Ordinal)).ToList();
        Assert.Single(warns);
        Assert.Contains("volatile write-back", warns[0]);
        Assert.DoesNotContain(log.Messages, m => m.Contains("write-through", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DiskCacheGuard_LogsInfoLine_WhenNoVolatileCache()
    {
        var (mounts, sysRoot) = FakeDisk(_root, "write through");
        var log = new RecordingLogger();

        DiskCacheGuard.CheckLinuxDrive("/data/dst", "Destination", mounts, new HashSet<string>(StringComparer.Ordinal), log, sysRoot);

        Assert.DoesNotContain(log.Messages, m => m.StartsWith("WRN:", StringComparison.Ordinal));
        var info = Assert.Single(log.Messages);
        Assert.StartsWith("INF:Destination device /dev/sdz", info, StringComparison.Ordinal);
        Assert.Contains("FLUSH CACHE", info);
    }

    [Fact]
    public void PowerGuard_KeepsTemp_WhenPreCommitFlushFails()
    {
        if (!OperatingSystem.IsWindows() && !CanDenyDirectoryRead) return;
        var srcDir = Make("pg-src");
        var dstDir = Make("pg-dst");
        var src = Path.Combine(srcDir, "recover.bin");
        var dst = Path.Combine(dstDir, "recover.bin");
        var tmp = dst + ".tictack.tmp";
        File.WriteAllText(src, "same-bytes");
        File.WriteAllText(tmp, "same-bytes");
        if (OperatingSystem.IsWindows())
            File.SetAttributes(tmp, FileAttributes.ReadOnly);
        else if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead);
        try
        {
            var log = new RecordingLogger();
            var cfg = new TicTackConfig { Sources = [new SourceConfig { Path = srcDir, Destination = dstDir }] };
            PowerGuard.Cleanup(cfg, log);
            Assert.True(File.Exists(tmp));
            Assert.False(File.Exists(dst));
            Assert.Contains(log.Messages, m => m.StartsWith("WRN:", StringComparison.Ordinal) && m.Contains("could not recover", StringComparison.Ordinal));
        }
        finally
        {
            if (OperatingSystem.IsWindows() && File.Exists(tmp))
                File.SetAttributes(tmp, FileAttributes.Normal);
            else if (OperatingSystem.IsLinux() && File.Exists(tmp))
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task RenameAction_Fails_WhenTargetParentSyncFails()
    {
        if (!CanDenyDirectoryRead) return;
        var srcRoot = Make("rn-src");
        var dstRoot = Make("rn-dst");
        var oldDst = Path.Combine(dstRoot, "a.txt");
        File.WriteAllText(oldDst, "body");
        var ev = new FileChangedEventArgs(ChangeType.Renamed, Path.Combine(srcRoot, "b.txt"), Path.Combine(srcRoot, "a.txt"));
        var args = new FileActionArgs(ev, srcRoot, dstRoot);

        ActionResult result;
        using (new ReadDenied(dstRoot))
            result = await new RenameAction().ExecuteAsync(args, CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.Retryable);
    }

    [Fact]
    public void ReadyDrain_QueuedHeap_PrefersCreatedOverDeletedAtSameDeadline()
    {
        var drain = new ReadyDrain(enabled: true);
        var pending = new System.Collections.Concurrent.ConcurrentDictionary<string, FileChangedEventArgs>();
        var debounce = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>();
        var now = DateTime.UtcNow;
        var delPath = Path.Combine(_root, "old.txt");
        var addPath = Path.Combine(_root, "new.txt");

        pending[delPath] = new FileChangedEventArgs(ChangeType.Deleted, delPath);
        debounce[delPath] = now;
        drain.Signal(delPath, now, ChangeType.Deleted);

        pending[addPath] = new FileChangedEventArgs(ChangeType.Created, addPath);
        debounce[addPath] = now;
        drain.Signal(addPath, now, ChangeType.Created);

        Assert.True(drain.TryTake(now, pending, debounce, out var first, out _));
        Assert.Equal(ChangeType.Created, first.ChangeType);
        Assert.True(drain.TryTake(now, pending, debounce, out var second, out _));
        Assert.Equal(ChangeType.Deleted, second.ChangeType);
    }
}
