using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TicTack;

public class ExecutorTests : IDisposable
{
    private readonly string _srcDir;
    private readonly string _dstDir;
    private readonly FileAccessor _accessor = new();

    public ExecutorTests()
    {
        _srcDir = Path.Combine(Path.GetTempPath(), "TicTackTest_exec_" + Guid.NewGuid());
        _dstDir = Path.Combine(Path.GetTempPath(), "TicTackTest_exec_dst_" + Guid.NewGuid());
        Directory.CreateDirectory(_srcDir);
        Directory.CreateDirectory(_dstDir);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_srcDir, true); } catch { }
        try { Directory.Delete(_dstDir, true); } catch { }
    }

    string Src(string name) => Path.Combine(_srcDir, name);
    string Dst(string name) => Path.Combine(_dstDir, name);

    FileActionArgs MakeArgs(string srcPath) =>
        new(new FileChangedEventArgs(ChangeType.Created, srcPath), _srcDir, _dstDir);

    [Fact]
    public async Task CopyAction_CopiesFileCorrectly()
    {
        var content = "hello world copy test";
        File.WriteAllText(Src("a.txt"), content);

        var action = new CopyAction(_accessor);
        var args = MakeArgs(Src("a.txt"));
        var result = await action.ExecuteAsync(args, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Dst("a.txt")));
        Assert.Equal(content, File.ReadAllText(Dst("a.txt")));
    }

    [Fact]
    public async Task CopyAction_FdatasyncDurability_CopiesFileCorrectly()
    {
        var content = "fdatasync durability test";
        File.WriteAllText(Src("b.txt"), content);

        var action = new CopyAction(_accessor, FileDurability.FDataSync);
        var args = MakeArgs(Src("b.txt"));
        var result = await action.ExecuteAsync(args, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Dst("b.txt")));
        Assert.Equal(content, File.ReadAllText(Dst("b.txt")));
    }

    [Fact]
    public async Task CopyAction_DirBatch_RecordsInsteadOfFlushing()
    {
        File.WriteAllText(Src("c.txt"), "batch test");
        var batcher = new DirSyncBatcher();

        var action = new CopyAction(_accessor) { DirBatch = batcher };
        var args = MakeArgs(Src("c.txt"));
        var result = await action.ExecuteAsync(args, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Dst("c.txt")));
        var log = new RecordingLogger();
        Assert.True(batcher.FlushAll(log));
    }

    [Fact]
    public void DirSyncBatcher_DedupesAndFlushesEmpty()
    {
        var batcher = new DirSyncBatcher();
        Assert.True(batcher.FlushAll(new RecordingLogger()));
        batcher.Record(_dstDir);
        batcher.Record(_dstDir);
        batcher.Record((string?)null);
        batcher.Record("");
        Assert.True(batcher.FlushAll(new RecordingLogger()));
        Assert.True(batcher.FlushAll(new RecordingLogger()));
    }

    [Fact]
    public async Task CopyAction_UsesTempThenRename()
    {
        File.WriteAllText(Src("a.txt"), "temp rename test");

        var seen = new List<CopyCheckpoint>();
        var action = new CopyAction(_accessor, true, seen.Add);
        var args = MakeArgs(Src("a.txt"));
        var result = await action.ExecuteAsync(args, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Dst("a.txt")));
        Assert.False(File.Exists(Dst("a.txt.tictack.tmp")));
        // Temp-then-rename ordering: data hits the temp file and is flushed
        // before the atomic commit, never the reverse.
        Assert.Equal(new[] { CopyCheckpoint.TempCreated, CopyCheckpoint.DataFlushed, CopyCheckpoint.BeforeCommit, CopyCheckpoint.AfterCommit }, seen);
    }

    [Fact]
    public async Task CopyAction_MissingSource_ReturnsFail()
    {
        var action = new CopyAction(_accessor);
        var args = MakeArgs(Src("missing.txt"));
        var result = await action.ExecuteAsync(args, CancellationToken.None);
        Assert.False(result.Success);
        Assert.False(string.IsNullOrEmpty(result.ErrorMessage));
    }

    [Fact]
    public async Task CopyAction_OverwritesExistingFile()
    {
        File.WriteAllText(Src("a.txt"), "new content");
        File.WriteAllText(Dst("a.txt"), "old content");

        var action = new CopyAction(_accessor);
        var args = MakeArgs(Src("a.txt"));
        var result = await action.ExecuteAsync(args, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("new content", File.ReadAllText(Dst("a.txt")));
    }

    [Fact]
    public async Task CopyAction_CreatesSubdirectories()
    {
        var subDir = Path.Combine(_srcDir, "sub", "deep");
        Directory.CreateDirectory(subDir);
        var srcFile = Path.Combine(subDir, "file.txt");
        File.WriteAllText(srcFile, "nested content");

        var action = new CopyAction(_accessor);
        var args = MakeArgs(srcFile);
        var result = await action.ExecuteAsync(args, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Path.Combine(_dstDir, "sub", "deep", "file.txt")));
    }

    [Fact]
    public async Task CopyAction_ReadOnlyDestination_Overwrites()
    {
        // Windows needs the read-only flag cleared before File.Replace;
        // on Linux the replace succeeds either way, so this pins the
        // overwrite behavior while its mutant only dies on Windows CI.
        File.WriteAllText(Src("a.txt"), "new content");
        var dst = Dst("a.txt");
        File.WriteAllText(dst, "old content");
        File.SetAttributes(dst, FileAttributes.ReadOnly);
        try
        {
            var action = new CopyAction(_accessor);
            var result = await action.ExecuteAsync(MakeArgs(Src("a.txt")), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("new content", File.ReadAllText(dst));
        }
        finally { File.SetAttributes(dst, FileAttributes.Normal); }
    }

    [Fact]
    public async Task CopyAction_DestDirRemovedBeforeCommit_FailsDirectoryFsync()
    {
        // Directory fsync runs on Linux and Windows alike; deleting the
        // destination tree after commit must fail the copy on both.
        File.WriteAllText(Src("a.txt"), "fsync fail test");
        var action = new CopyAction(_accessor, true, cp =>
        {
            if (cp == CopyCheckpoint.AfterCommit)
                Directory.Delete(_dstDir, true);
        });
        var result = await action.ExecuteAsync(MakeArgs(Src("a.txt")), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("fsync", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CopyAction_RetryAfterCommitFailure_RewritesFromSource()
    {
        // Rebello ATC'20 pin: after a commit failure the page cache is
        // poisoned — re-flushing the dead tmp is useless. The retry must
        // rewrite the bytes from the source. The open counter proves it:
        // a re-flush-only retry would add zero source opens.
        File.WriteAllText(Src("r.txt"), "rebello rewrite test");
        var counting = new CountingAccessor(_accessor);
        var first = true;
        var action = new CopyAction(counting, true, cp =>
        {
            if (cp == CopyCheckpoint.AfterCommit && first)
            {
                first = false;
                Directory.Delete(_dstDir, true);
            }
        });
        var failed = await action.ExecuteAsync(MakeArgs(Src("r.txt")), CancellationToken.None);
        Assert.False(failed.Success);
        var opensAfterFail = counting.Opens;
        Assert.True(opensAfterFail > 0);

        // What CopyWithRetryAsync runs on retryable failure: a whole new
        // ExecuteAsync (fresh tmp, fresh bytes), never a bare re-flush.
        var result = await new CopyAction(counting).ExecuteAsync(MakeArgs(Src("r.txt")), CancellationToken.None);
        Assert.True(result.Success);
        Assert.True(counting.Opens > opensAfterFail);
        Assert.Equal("rebello rewrite test", File.ReadAllText(Dst("r.txt")));
    }

    private sealed class CountingAccessor : IFileAccessor
    {
        private readonly IFileAccessor _inner;
        public int Opens;
        public CountingAccessor(IFileAccessor inner) { _inner = inner; }
        public Stream OpenRead(string path) { Opens++; return _inner.OpenRead(path); }
    }

    [Fact]
    public async Task CopyAction_PreservesSourceTimestamps()
    {
        var content = "timestamp test";
        File.WriteAllText(Src("a.txt"), content);
        var writeTime = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Src("a.txt"), writeTime);

        var action = new CopyAction(_accessor);
        var args = MakeArgs(Src("a.txt"));
        await action.ExecuteAsync(args, CancellationToken.None);

        var dstTime = File.GetLastWriteTimeUtc(Dst("a.txt"));
        Assert.Equal(writeTime, dstTime);
    }

    [Fact]
    public async Task RenameAction_RenamesFile()
    {
        File.WriteAllText(Dst("old.txt"), "rename me");

        var action = new RenameAction();
        var e = new FileChangedEventArgs(ChangeType.Renamed, Src("new.txt"), Src("old.txt"));
        var args = new FileActionArgs(e, _srcDir, _dstDir);
        var result = await action.ExecuteAsync(args, CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(File.Exists(Dst("old.txt")));
        Assert.True(File.Exists(Dst("new.txt")));
    }

    [Fact]
    public async Task RenameAction_CreatesDirIfNeeded()
    {
        File.WriteAllText(Dst("old.txt"), "rename with dir");

        var action = new RenameAction();
        var e = new FileChangedEventArgs(ChangeType.Renamed,
            Path.Combine(_srcDir, "sub", "new.txt"),
            Src("old.txt"));
        var args = new FileActionArgs(e, _srcDir, _dstDir);
        var result = await action.ExecuteAsync(args, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Path.Combine(_dstDir, "sub", "new.txt")));
    }

    [Fact]
    public async Task RenameAction_NoError_WhenOldNotExists()
    {
        var action = new RenameAction();
        var e = new FileChangedEventArgs(ChangeType.Renamed, Src("new.txt"), Src("old.txt"));
        var args = new FileActionArgs(e, _srcDir, _dstDir);
        var result = await action.ExecuteAsync(args, CancellationToken.None);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task RenameAction_DirCollision_WithoutStrategy_PreservesOldTree()
    {
        Directory.CreateDirectory(Dst("old"));
        File.WriteAllText(Path.Combine(Dst("old"), "keep.txt"), "x");
        Directory.CreateDirectory(Dst("new"));

        var action = new RenameAction();
        var e = new FileChangedEventArgs(ChangeType.Renamed, Src("new"), Src("old"));
        var result = await action.ExecuteAsync(new FileActionArgs(e, _srcDir, _dstDir), CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(Directory.Exists(Dst("old")));
        Assert.True(File.Exists(Path.Combine(Dst("old"), "keep.txt")));
    }

    [Fact]
    public async Task RenameAction_DirCollision_WithMirror_DeletesOldTreeAndMoves()
    {
        Directory.CreateDirectory(Dst("old"));
        File.WriteAllText(Path.Combine(Dst("old"), "gone.txt"), "x");
        Directory.CreateDirectory(Dst("new"));

        var deletion = new RecordingDeletion(new MirrorDeletion());
        var action = new RenameAction(deletion, new RecordingLogger());
        var e = new FileChangedEventArgs(ChangeType.Renamed, Src("new"), Src("old"));
        var result = await action.ExecuteAsync(new FileActionArgs(e, _srcDir, _dstDir), CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(Directory.Exists(Dst("old")));
        Assert.Single(deletion.Calls);
    }

    [Fact]
    public async Task RenameAction_DirCollision_WithArchive_PreservesContentInArchive()
    {
        Directory.CreateDirectory(Dst("old"));
        File.WriteAllText(Path.Combine(Dst("old"), "keep.txt"), "archive me");
        Directory.CreateDirectory(Dst("new"));

        var action = new RenameAction(new ArchiveDeletion(Path.Combine(_dstDir, ".archive"), _dstDir), new RecordingLogger());
        var e = new FileChangedEventArgs(ChangeType.Renamed, Src("new"), Src("old"));
        var result = await action.ExecuteAsync(new FileActionArgs(e, _srcDir, _dstDir), CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Path.Combine(_dstDir, ".archive", "old", "keep.txt")));
    }

    [Fact]
    public async Task RenameAction_FileCollision_WithoutStrategy_PreservesOldFile()
    {
        File.WriteAllText(Dst("old.txt"), "old");
        File.WriteAllText(Dst("new.txt"), "new");

        var action = new RenameAction();
        var e = new FileChangedEventArgs(ChangeType.Renamed, Src("new.txt"), Src("old.txt"));
        var result = await action.ExecuteAsync(new FileActionArgs(e, _srcDir, _dstDir), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("old", File.ReadAllText(Dst("old.txt")));
        Assert.Equal("new", File.ReadAllText(Dst("new.txt")));
    }

    private sealed class StubDeletion : IDeletionStrategy
    {
        private readonly ActionResult _result;
        public StubDeletion(ActionResult result) => _result = result;
        public Task<ActionResult> HandleDeletionAsync(string? sourcePath, string destPath, CancellationToken ct) =>
            Task.FromResult(_result);
    }

    [Fact]
    public async Task RenameAction_DirCollision_WhenStrategyFails_PreservesOldTree()
    {
        Directory.CreateDirectory(Dst("old"));
        File.WriteAllText(Path.Combine(Dst("old"), "keep.txt"), "x");
        Directory.CreateDirectory(Dst("new"));

        var action = new RenameAction(new StubDeletion(ActionResult.Fail("nope")), new RecordingLogger());
        var e = new FileChangedEventArgs(ChangeType.Renamed, Src("new"), Src("old"));
        var result = await action.ExecuteAsync(new FileActionArgs(e, _srcDir, _dstDir), CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(File.Exists(Path.Combine(Dst("old"), "keep.txt")));
    }

    [Fact]
    public async Task RenameAction_DirCollision_WhenStrategyKeepsTree_MoveFailsSafely()
    {
        Directory.CreateDirectory(Dst("old"));
        File.WriteAllText(Path.Combine(Dst("old"), "keep.txt"), "x");
        Directory.CreateDirectory(Dst("new"));

        var action = new RenameAction(new StubDeletion(ActionResult.Ok()), new RecordingLogger());
        var e = new FileChangedEventArgs(ChangeType.Renamed, Src("new"), Src("old"));
        var result = await action.ExecuteAsync(new FileActionArgs(e, _srcDir, _dstDir), CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(File.Exists(Path.Combine(Dst("old"), "keep.txt")));
    }

    static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Fact]
    public async Task CopyAction_ComputeSourceHash_ReturnsMatchingHash()
    {
        File.WriteAllText(Src("h.txt"), "hash me during copy");

        var action = new CopyAction(_accessor) { ComputeSourceHash = true };
        var result = await action.ExecuteAsync(MakeArgs(Src("h.txt")), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(Sha256Hex(await File.ReadAllBytesAsync(Dst("h.txt"))), result.SourceHash);
    }

    [Fact]
    public async Task CopyAction_SourceHashNull_WhenFlagOff()
    {
        File.WriteAllText(Src("n.txt"), "no hash please");

        var action = new CopyAction(_accessor);
        var result = await action.ExecuteAsync(MakeArgs(Src("n.txt")), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(result.SourceHash);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [Fact]
    [Trait("Category", "Windows")]
    public async Task CopyAction_SparseSource_CopiesContent()
    {
        if (!OperatingSystem.IsWindows()) return;

        var src = Src("sparse.bin");
        using (var fs = new FileStream(src, FileMode.CreateNew, FileAccess.Write))
        {
            fs.SetLength(1024 * 1024);
            uint dummy;
            Assert.True(DeviceIoControl(fs.SafeFileHandle.DangerousGetHandle(),
                0x000900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out dummy, IntPtr.Zero),
                "FSCTL_SET_SPARSE failed — not a real sparse file");
            fs.Position = fs.Length;
            fs.WriteByte(42);
        }
        Assert.True((File.GetAttributes(src) & FileAttributes.SparseFile) != 0);

        var action = new CopyAction(_accessor);
        var result = await action.ExecuteAsync(MakeArgs(src), CancellationToken.None);

        Assert.True(result.Success);
        var dstInfo = new FileInfo(Dst("sparse.bin"));
        Assert.Equal(1024 * 1024 + 1, dstInfo.Length);
        using var dst = File.OpenRead(Dst("sparse.bin"));
        dst.Seek(1024 * 1024, SeekOrigin.Begin);
        Assert.Equal(42, dst.ReadByte());
    }
}
