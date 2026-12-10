using System.Diagnostics;

namespace TicTack;

public class SrcLockTests : IDisposable
{
    private readonly string _dir;
    private readonly string _lockPath;
    private readonly RecordingLogger _log = new();

    public SrcLockTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "TicTackTest_lock_" + Guid.NewGuid());
        Directory.CreateDirectory(_dir);
        _lockPath = Path.Combine(_dir, ".tictack.lock");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_dir, true); } catch { }
    }

    // A foreign holder's identity in the production format (host:pid),
    // guaranteed not to be this process.
    static string ForeignIdentity() =>
        Environment.MachineName + ":" + (Environment.ProcessId + 1);

    [Fact]
    public void AcquiresLock()
    {
        using var lockObj = new SrcLock(_lockPath, _log);
        Assert.True(lockObj.IsHeld);
        Assert.True(File.Exists(_lockPath));
    }

    [Fact]
    public void ReleasesLockOnDispose()
    {
        var lockObj = new SrcLock(_lockPath, _log);
        Assert.True(lockObj.IsHeld);
        lockObj.Dispose();
        Assert.False(File.Exists(_lockPath));
    }

    [Fact]
    public void NextLockWaitMs_ProgressesUpToCap()
    {
        Assert.Equal(2000, SrcLock.NextLockWaitMs(1));
        Assert.Equal(5000, SrcLock.NextLockWaitMs(2));
        Assert.Equal(15000, SrcLock.NextLockWaitMs(3));
        Assert.Equal(30000, SrcLock.NextLockWaitMs(4));
        Assert.Equal(60000, SrcLock.NextLockWaitMs(5));
        Assert.Equal(60000, SrcLock.NextLockWaitMs(99));
    }

    [Fact]
    public void FreshLock_ReturnsImmediately()
    {
        File.WriteAllText(_lockPath, ForeignIdentity());
        File.SetLastWriteTimeUtc(_lockPath, DateTime.UtcNow);

        var sw = Stopwatch.StartNew();
        var lockObj = new SrcLock(_lockPath, _log);
        sw.Stop();

        Assert.False(lockObj.IsHeld);
        // advisory lock, doesn't wait — returns < 500ms
        Assert.True(sw.ElapsedMilliseconds < 500);
        lockObj.Dispose();
        // A lock that was never held must not delete the foreign lock file.
        Assert.True(File.Exists(_lockPath));
        Assert.Contains(_log.Messages, m => m.Contains("lock acquisition failed"));
    }

    [Fact]
    public void StaleLock_JustUnderFiveMinutes_IsNotTakenOver()
    {
        File.WriteAllText(_lockPath, ForeignIdentity());
        File.SetLastWriteTimeUtc(_lockPath, DateTime.UtcNow.AddMinutes(-5).AddSeconds(1));

        using var lockObj = new SrcLock(_lockPath, _log);

        Assert.False(lockObj.IsHeld);
        Assert.True(File.Exists(_lockPath));
    }

    [Fact]
    public void StaleLock_JustOverFiveMinutes_IsTakenOver()
    {
        File.WriteAllText(_lockPath, ForeignIdentity());
        File.SetLastWriteTimeUtc(_lockPath, DateTime.UtcNow.AddMinutes(-5).AddSeconds(-1));

        using var lockObj = new SrcLock(_lockPath, _log);

        Assert.True(lockObj.IsHeld);
    }

    [Fact]
    public void ContendedLock_WithRetryTimeout_GivesUpAndWarns()
    {
        File.WriteAllText(_lockPath, ForeignIdentity());
        File.SetLastWriteTimeUtc(_lockPath, DateTime.UtcNow);

        var sw = Stopwatch.StartNew();
        var lockObj = new SrcLock(_lockPath, _log, TimeSpan.FromMilliseconds(300));
        sw.Stop();

        Assert.False(lockObj.IsHeld);
        // One progressive retry sleep must elapse (attempt 1 = 2 s):
        // a zero sleep would return at ~300 ms.
        Assert.True(sw.ElapsedMilliseconds >= 1500);
        // The wait must be visible at info level, not buried in debug.
        Assert.Contains(_log.Messages, m => m.StartsWith("INF:") && m.Contains("Waiting for lock held by"));
        Assert.Contains(_log.Messages, m => m.Contains("lock acquisition failed"));
        lockObj.Dispose();
        Assert.True(File.Exists(_lockPath));
    }

    [Fact]
    public void LockFile_IdentityWritten()
    {
        using var lockObj = new SrcLock(_lockPath, _log);
        var content = SrcLock.ReadIdentity(_lockPath);
        Assert.Contains(Environment.MachineName, content);
        Assert.Contains(Environment.ProcessId.ToString(), content);
    }

    [Fact]
    public void RefreshTimer_TouchesLockFile()
    {
        using var lockObj = new SrcLock(_lockPath, _log, refreshInterval: TimeSpan.FromMilliseconds(100));
        Assert.True(lockObj.IsHeld);
        var t0 = File.GetLastWriteTimeUtc(_lockPath);

        // Timer callbacks starve under full-suite CI load: poll for the
        // touch instead of sleep-then-assert once.
        var touched = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(100);
            if (!lockObj.IsHeld) break;
            if (File.GetLastWriteTimeUtc(_lockPath) > t0) { touched = true; break; }
        }

        Assert.True(lockObj.IsHeld);
        // Any swallowed touch failure is Debug-logged: surface it so a
        // real Windows touch bug names itself instead of flaking silent.
        Assert.True(touched, "lock refresh never advanced mtime. log: " +
            string.Join(" | ", _log.Messages));
    }
}
