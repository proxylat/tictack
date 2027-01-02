namespace TicTack;

public class MoveReplayTests : IDisposable
{
    private readonly string _root;
    private readonly string _srcDir;
    private readonly string _dstDir;
    private readonly EventMonitor _monitor = new();
    private readonly RecordingAction _copy;
    private readonly RecordingAction _rename;
    private readonly RecordingValidator _validator;
    private readonly RecordingDeletion _deletion;
    private readonly RecordingLogger _log = new();

    public MoveReplayTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tictack-mover-" + Guid.NewGuid().ToString("N"));
        _srcDir = Path.Combine(_root, "src");
        _dstDir = Path.Combine(_root, "dst");
        Directory.CreateDirectory(_srcDir);
        Directory.CreateDirectory(_dstDir);
        _copy = new RecordingAction(new CopyAction(new FileAccessor()));
        _rename = new RecordingAction(new RenameAction());
        _validator = new RecordingValidator(new SizeValidator());
        _deletion = new RecordingDeletion(new MirrorDeletion());
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_root, true); } catch { }
    }

    private SourceConfig BaseCfg(Action<SourceConfig>? tweak = null)
    {
        var cfg = new SourceConfig { Path = _srcDir, Destination = _dstDir, DebounceSeconds = 0 };
        tweak?.Invoke(cfg);
        return cfg;
    }

    private SyncPipeline StartTestPipeline(string dbName, IDeletionStrategy deletion, IVersioningStrategy versioning, Action<SourceConfig>? tweak, out StateDb db)
    {
        db = new StateDb(Path.Combine(_root, dbName));
        var retry = new ExponentialBackoffRetry(1, 0, 1);
        var p = new SyncPipeline(BaseCfg(tweak), _monitor, new SizeComparer(), _copy, _rename,
            retry, _validator, versioning, deletion, _log, db);
        p.Start();
        WaitFor(() => _log.Messages.Any(m => m.Contains("Sync complete")), "initial sync");
        return p;
    }

    private async Task AssertMovedAsync(StateDb db, string fromRel, string toRel, string payload, Func<string, string, Task> triggerMove)
    {
        var a = await SeedFileAsync(db, fromRel, payload);
        var b = Path.Combine(_srcDir, toRel);
        File.Move(a, b);
        await triggerMove(a, b);
        WaitFor(() => File.Exists(Path.Combine(_dstDir, toRel)), "moved dest");
        Assert.Equal(payload, File.ReadAllText(Path.Combine(_dstDir, toRel)));
        Assert.False(File.Exists(Path.Combine(_dstDir, fromRel)));
    }

    private async Task<string> SeedFileAsync(StateDb db, string relPath, string content)
    {
        var src = Path.Combine(_srcDir, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        File.WriteAllText(src, content);
        _monitor.Fire(ChangeType.Created, src);
        await WaitForAsync(async () => await db.GetSizeAsync(relPath) != null, "state update");
        WaitFor(() => File.Exists(Path.Combine(_dstDir, relPath)), "dest copy");
        return src;
    }

    private static void WaitFor(Func<bool> cond, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!cond())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what);
            Thread.Sleep(20);
        }
    }

    private static async Task WaitForAsync(Func<Task<bool>> cond, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await cond())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task ScanMoveReplay_MovesInsteadOfCopying()
    {
        using var pipeline = StartTestPipeline("move-state.db", _deletion, new NoVersioning(), null, out var db);
        await AssertMovedAsync(db, "a.txt", "b.txt", "move-me", async (_, _) =>
        {
            _copy.Calls.Clear();
            await pipeline.RequestRescanAsync();
        });
        Assert.Empty(_copy.Calls);
        Assert.Contains(_log.Messages, m => m.Contains("Replayed move"));
        pipeline.Dispose();
        db.Dispose();
    }

    [Fact]
    public async Task IdentityCapture_EventCopyStoresFileId()
    {
        using var pipeline = StartTestPipeline("ident-state.db", _deletion, new NoVersioning(), null, out var db);
        using var dbScope = db;
        await SeedFileAsync(db, "id.txt", "identify-me");

        var row = await db.GetFullStateAsync("id.txt");
        Assert.NotNull(row);
        Assert.False(string.IsNullOrEmpty(row.Value.fileId));
    }

    [Fact]
    public async Task FullVerify_Disabled_SkipsTamperedDest()
    {
        // Isolate the scrub shard counter (default is an OS-global
        // verify.db shared with every other test) and park it far from
        // v.txt's shard. Only two scrub runs happen here (initial sync +
        // rescan — the event path never scrubs), so +5 clears both with
        // margin. Without this the rescan's scrub samples the tampered
        // file, deletes it, and the assert races the recopy.
        var stateDir = Path.Combine(_root, "vstateA");
        Directory.CreateDirectory(stateDir);
        using (var seed = new JobRunStore(Path.Combine(stateDir, "verify.db")))
            seed.SetCounter(Scrubber.ShardKey, (Scrubber.ShardOf("v.txt") + 5) % Scrubber.ShardCount);
        using var pipeline = StartTestPipeline("verifyA-state.db", _deletion, new NoVersioning(),
            cfg => { cfg.Sync = new SyncConfig { FullRoutineCheckDays = 0 }; cfg.StateDbPath = stateDir; }, out var db);
        var src = await SeedFileAsync(db, "v.txt", "0123456789");
        var dst = Path.Combine(_dstDir, "v.txt");

        File.WriteAllText(dst, "XXXXXXXXXX");
        File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
        await pipeline.RequestRescanAsync();

        Assert.Equal("XXXXXXXXXX", File.ReadAllText(dst));
        pipeline.Dispose();
        db.Dispose();
    }

    [Fact]
    public async Task FullVerify_Due_RestoresTamperedDest()
    {
        var stateDir = Path.Combine(_root, "vstate");
        Directory.CreateDirectory(stateDir);
        using var pipeline = StartTestPipeline("verifyB-state.db", _deletion, new NoVersioning(),
            cfg => { cfg.Sync = new SyncConfig { FullRoutineCheckDays = 14 }; cfg.StateDbPath = stateDir; }, out var db);
        var src = await SeedFileAsync(db, "v.txt", "0123456789");
        var dst = Path.Combine(_dstDir, "v.txt");

        // The initial sync stamped the cadence today; backdate past the
        // 14-day window so the rescan below is actually due.
        pipeline.StampFullVerify(DateTime.UtcNow.AddDays(-15));
        File.WriteAllText(dst, "XXXXXXXXXX");
        File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
        await pipeline.RequestRescanAsync();
        WaitFor(() => File.ReadAllText(dst) == "0123456789", "tamper restore");

        Assert.Equal("0123456789", File.ReadAllText(dst));
        pipeline.Dispose();
        db.Dispose();
    }

    private static string[] ListFiles(string dir) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories) : [];

    [Fact]
    public async Task EventMove_DeleteThenCreate_ReplaysWithoutArchiving()
    {
        var archiveDir = Path.Combine(_dstDir, ".archive");
        using var pipeline = StartTestPipeline("event-move.db", new ArchiveDeletion(archiveDir, _dstDir), new NoVersioning(), null, out var db);
        var dirA = Path.Combine(_srcDir, "dirA");
        var dirB = Path.Combine(_srcDir, "dirB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        var srcA = await SeedFileAsync(db, Path.Combine("dirA", "big.bin"), "big-payload");

        _copy.Calls.Clear();
        var srcB = Path.Combine(dirB, "big.bin");
        File.Move(srcA, srcB);
        _monitor.Fire(ChangeType.Deleted, srcA);
        // Pause so ProcessLoop hits idle between split Deleted/Created events; the grace window must hold srcA.
        await Task.Delay(50);
        _monitor.Fire(ChangeType.Created, srcB);

        var dstB = Path.Combine(_dstDir, "dirB", "big.bin");
        WaitFor(() => File.Exists(dstB), "replayed move");
        await WaitForAsync(async () => await db.GetSizeAsync(Path.Combine("dirB", "big.bin")) != null, "moved state");
        await Task.Delay(350);

        Assert.Equal("big-payload", File.ReadAllText(dstB));
        Assert.False(File.Exists(Path.Combine(_dstDir, "dirA", "big.bin")));
        Assert.Empty(_copy.Calls);
        Assert.Empty(ListFiles(archiveDir));
        pipeline.Dispose();
        db.Dispose();
    }

    [Fact]
    public async Task EventMove_FolderBatchWithNewFile_ReplaysAllWithoutArchiving()
    {
        var archiveDir = Path.Combine(_dstDir, ".archive");
        using var pipeline = StartTestPipeline("batch-move.db", new ArchiveDeletion(archiveDir, _dstDir), new NoVersioning(),
            cfg => cfg.Sync = new SyncConfig { DeleteThresholdCount = 5 }, out var db);
        var dirA = Path.Combine(_srcDir, "batchA");
        var dirB = Path.Combine(_srcDir, "batchB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        for (var i = 0; i < 10; i++)
        {
            var p = Path.Combine(dirA, $"f{i}.txt");
            File.WriteAllText(p, $"content-{i}-payload");
            _monitor.Fire(ChangeType.Created, p);
        }
        await WaitForAsync(async () => await db.CountAsync() == 10, "initial 10 files");
        WaitFor(() => File.Exists(Path.Combine(_dstDir, "batchA", "f9.txt")), "initial dest files");

        _copy.Calls.Clear();
        var extra = Path.Combine(_srcDir, "extra.txt");
        File.WriteAllText(extra, "brand-new");
        for (var i = 0; i < 10; i++)
            File.Move(Path.Combine(dirA, $"f{i}.txt"), Path.Combine(dirB, $"f{i}.txt"));

        for (var i = 0; i < 10; i++)
            _monitor.Fire(ChangeType.Deleted, Path.Combine(dirA, $"f{i}.txt"));
        _monitor.Fire(ChangeType.Created, extra);
        for (var i = 0; i < 10; i++)
            _monitor.Fire(ChangeType.Created, Path.Combine(dirB, $"f{i}.txt"));

        WaitFor(() => File.Exists(Path.Combine(_dstDir, "extra.txt"))
            && Enumerable.Range(0, 10).All(i => File.Exists(Path.Combine(_dstDir, "batchB", $"f{i}.txt"))), "batch replay");
        await Task.Delay(150);

        Assert.Empty(ListFiles(archiveDir));
        Assert.DoesNotContain(_log.Messages, m => m.Contains("Delete guard"));
        Assert.Single(_copy.Calls);
        pipeline.Dispose();
        db.Dispose();
    }

    [Fact]
    public async Task EventAtomicSave_DeleteThenCreateSamePath_RoutesToVersionsNotArchive()
    {
        var archiveDir = Path.Combine(_dstDir, ".archive");
        var versionsDir = Path.Combine(_dstDir, ".versions");
        var versioning = new TimestampVersioning(versionsDir, _dstDir, keepLast: 5);
        using var pipeline = StartTestPipeline("atomic-save.db", new ArchiveDeletion(archiveDir, _dstDir), versioning, null, out var db);
        var src = await SeedFileAsync(db, "doc.txt", "version-1");
        var dst = Path.Combine(_dstDir, "doc.txt");

        File.WriteAllText(src, "version-2-updated");
        _monitor.Fire(ChangeType.Deleted, src);
        _monitor.Fire(ChangeType.Created, src);

        WaitFor(() => File.ReadAllText(dst) == "version-2-updated", "updated doc copy");
        await Task.Delay(100);

        Assert.Empty(ListFiles(archiveDir));
        var versions = ListFiles(versionsDir);
        Assert.Single(versions);
        Assert.Equal("version-1", File.ReadAllText(versions[0]));
        pipeline.Dispose();
        db.Dispose();
    }

    [Fact]
    public async Task EventRename_PairedEvent_MovesDestWithoutArchiving()
    {
        var archiveDir = Path.Combine(_dstDir, ".archive");
        using var pipeline = StartTestPipeline("rename-event.db", new ArchiveDeletion(archiveDir, _dstDir), new NoVersioning(), null, out var db);
        await AssertMovedAsync(db, "a.txt", "b.txt", "rename-payload", async (a, b) =>
        {
            _monitor.Fire(ChangeType.Renamed, b, a);
            await WaitForAsync(async () => await db.GetSizeAsync("b.txt") != null, "renamed state");
        });
        Assert.Empty(ListFiles(archiveDir));
        pipeline.Dispose();
        db.Dispose();
    }

    [Fact]
    public async Task ParityPass_MovedFileWithDroppedEvent_ReplaysWithoutArchiving()
    {
        var archiveDir = Path.Combine(_dstDir, ".archive");
        using var pipeline = StartTestPipeline("parity-move.db", new ArchiveDeletion(archiveDir, _dstDir), new NoVersioning(), null, out var db);
        var from = await SeedFileAsync(db, Path.Combine("x", "f.bin"), "parity-payload");
        Directory.CreateDirectory(Path.Combine(_srcDir, "y"));

        _copy.Calls.Clear();
        File.Move(from, Path.Combine(_srcDir, "y", "f.bin"));
        pipeline.QueueParityCheck();

        var moved = Path.Combine(_dstDir, "y", "f.bin");
        WaitFor(() => File.Exists(moved) && _log.Messages.Any(m => m.Contains("Replayed move")), "parity move replay");

        Assert.Equal("parity-payload", File.ReadAllText(moved));
        Assert.False(File.Exists(Path.Combine(_dstDir, "x", "f.bin")));
        Assert.Empty(_copy.Calls);
        Assert.Empty(ListFiles(archiveDir));
        Assert.Contains(_log.Messages, m => m.Contains("Replayed move"));
        pipeline.Dispose();
        db.Dispose();
    }
}
