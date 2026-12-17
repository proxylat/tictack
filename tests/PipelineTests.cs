namespace TicTack;

public class PipelineTests : IDisposable
{
    private readonly string _root;
    private readonly string _srcDir;
    private readonly string _dstDir;
    private readonly EventMonitor _monitor = new();
    private readonly RecordingAction _copy = new(new CopyAction(new FileAccessor()));
    private readonly RecordingAction _rename = new(new RenameAction());
    private readonly RecordingValidator _validator = new(new SizeValidator());
    private readonly RecordingDeletion _deletion = new(new MirrorDeletion());
    private readonly RecordingLogger _log = new();
    private StateDb _db = null!;
    private SyncPipeline _pipeline = null!;
    private int _syncsSeen;

    public PipelineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tictack-test-" + Guid.NewGuid().ToString("N"));
        _srcDir = Path.Combine(_root, "src");
        _dstDir = Path.Combine(_root, "dst");
        Directory.CreateDirectory(_srcDir);
        Directory.CreateDirectory(_dstDir);
        StartPipeline(null);
    }

    private void StartPipeline(Action<SourceConfig>? tweak)
    {
        var cfg = new SourceConfig { Path = _srcDir, Destination = _dstDir, DebounceSeconds = 0 };
        tweak?.Invoke(cfg);
        _db = new StateDb(Path.Combine(_root, "state.db"));
        _pipeline = new SyncPipeline(cfg, _monitor, new SizeComparer(), _copy, _rename,
            new ExponentialBackoffRetry(1, 0, 1), _validator, new NoVersioning(),
            _deletion, _log, _db);
        _pipeline.Start();
        _syncsSeen++;
        var expected = _syncsSeen;
        WaitFor(() => _log.Messages.Count(m => m.Contains("Sync complete")) >= expected, "initial sync");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _pipeline.Dispose();
        try { Directory.Delete(_root, true); } catch { }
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
    public async Task Start_Twice_OnlyStartsOnce()
    {
        // Bounded wait: without the re-entry guard the second Start blocks
        // forever in SrcLock (observed as a 600s runner hang).
        var second = Task.Run(() => _pipeline.Start());
        await second.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, _log.Messages.Count(m => m.Contains("Started:")));
        Assert.DoesNotContain(_log.Messages, m => m.Contains("Could not acquire sync lock"));
    }

    [Fact]
    public async Task Created_CopiesValidatesAndUpdatesState()
    {
        var file = Path.Combine(_srcDir, "a.txt");
        File.WriteAllText(file, "x");
        _monitor.Fire(ChangeType.Created, file);

        await WaitForAsync(async () => await _db.GetSizeAsync("a.txt") != null, "state update");

        Assert.Equal(Path.Combine(_dstDir, "a.txt"), _copy.Calls.Single().DestPath);
        Assert.Equal(1, _validator.Calls);
    }

    [Fact]
    public async Task Created_UsesFreshSnapshotAfterCopy()
    {
        var file = Path.Combine(_srcDir, "fresh.txt");
        var changed = false;
        _copy.AfterExecute = args =>
        {
            if (changed) return;
            changed = true;
            File.AppendAllText(args.ChangeEvent.FullPath, "y");
            _monitor.Fire(ChangeType.Modified, file);
        };
        File.WriteAllText(file, "x");
        _monitor.Fire(ChangeType.Created, file);

        await WaitForAsync(async () => await _db.GetSizeAsync("fresh.txt") != null, "fresh state update");

        Assert.Equal(2, _validator.LastSnapshot?.Length);
        Assert.Equal(2L, await _db.GetSizeAsync("fresh.txt"));
    }

    [Fact]
    public async Task Created_WhenComparerEqual_SkipsCopy()
    {
        var file = Path.Combine(_srcDir, "same.txt");
        File.WriteAllText(file, "x");
        File.WriteAllText(Path.Combine(_dstDir, "same.txt"), "x");
        var control = Path.Combine(_srcDir, "control.txt");
        File.WriteAllText(control, "control");
        _monitor.Fire(ChangeType.Created, file);
        _monitor.Fire(ChangeType.Created, control);

        // The control file must copy: proves the pipeline processed events promptly.
        await WaitForAsync(async () => await _db.GetSizeAsync("control.txt") != null, "control copy");

        Assert.DoesNotContain(_copy.Calls, c => c.DestPath.EndsWith("same.txt"));
        Assert.Null(await _db.GetSizeAsync("same.txt"));
    }

    [Fact]
    public async Task CopyFailure_LogsError_AndDoesNotUpdateState()
    {
        using var failingPipeline = new SyncPipeline(
            new SourceConfig { Path = _srcDir, Destination = _dstDir, DebounceSeconds = 0 },
            _monitor, new SizeComparer(), new FaultingAction("boom"), _rename,
            new ExponentialBackoffRetry(1, 0, 1), _validator, new NoVersioning(), _deletion, _log,
            _db = new StateDb(Path.Combine(_root, "failure-state.db")));
        _pipeline.Dispose();
        failingPipeline.Start();
        var file = Path.Combine(_srcDir, "bad.txt");
        File.WriteAllText(file, "x");
        _monitor.Fire(ChangeType.Created, file);

        WaitFor(() => _log.Messages.Any(m => m.StartsWith("ERR:Copy failed")), "error log");

        Assert.Equal(0L, await _db.CountAsync());
    }

    [Fact]
    public void ScanSummary_NamesFailedFiles()
    {
        // Seed before Start so the initial scan (not the event path)
        // trips over it: the summary must name the failed rel.
        File.WriteAllText(Path.Combine(_srcDir, "bad.txt"), "x");
        var before = _log.Messages.Count(m => m.Contains("Sync complete"));
        using var failingPipeline = new SyncPipeline(
            new SourceConfig { Path = _srcDir, Destination = _dstDir, DebounceSeconds = 0 },
            _monitor, new SizeComparer(), new FaultingAction("boom"), _rename,
            new ExponentialBackoffRetry(1, 0, 1), _validator, new NoVersioning(), _deletion, _log,
            new StateDb(Path.Combine(_root, "summary-state.db")));
        _pipeline.Dispose();
        failingPipeline.Start();

        WaitFor(() => _log.Messages.Count(m => m.Contains("Sync complete")) > before, "scan summary");

        Assert.Contains(_log.Messages,
            m => m.Contains("1 failed, first failures: bad.txt"));
    }

    [Fact]
    public async Task RequestRescan_SyncsNewFileAndRemovesStaleDestFile()
    {
        // Seed through the live event path so state and dest agree first.
        foreach (var name in new[] { "keep1.txt", "keep2.txt", "gone.txt" })
        {
            var p = Path.Combine(_srcDir, name);
            File.WriteAllText(p, "x");
            _monitor.Fire(ChangeType.Created, p);
        }
        await WaitForAsync(async () => await _db.CountAsync() >= 3, "seed sync");

        // The gap the Modified-only watcher rescan cannot see: a delete
        // plus a create with no events fired for either.
        File.Delete(Path.Combine(_srcDir, "gone.txt"));
        File.WriteAllText(Path.Combine(_srcDir, "fresh.txt"), "fresh");

        Assert.True(await _pipeline.RequestRescanAsync());
        Assert.True(File.Exists(Path.Combine(_dstDir, "fresh.txt")));
        Assert.False(File.Exists(Path.Combine(_dstDir, "gone.txt")));
    }

    [Fact]
    public void StandaloneGap_TriggersCoveringScan_CatchingSilentDelete()
    {
        _pipeline.Dispose();
        var monitor = new GapEventMonitor();
        var log = new RecordingLogger();
        var srcFile = Path.Combine(_srcDir, "gap.txt");
        var dstFile = Path.Combine(_dstDir, "gap.txt");
        File.WriteAllText(srcFile, "gap");
        using var pipeline = new SyncPipeline(
            new SourceConfig { Path = _srcDir, Destination = _dstDir, DebounceSeconds = 0 },
            monitor, new SizeComparer(), _copy, _rename,
            new ExponentialBackoffRetry(1, 0, 1), _validator, new NoVersioning(),
            _deletion, log, new StateDb(Path.Combine(_root, "gap-state.db")));
        pipeline.Start();
        WaitFor(() => log.Messages.Any(m => m.Contains("Sync complete")), "initial sync");
        Assert.True(File.Exists(dstFile));
        // Silent delete: no event, as if lost in an overflow window.
        File.Delete(srcFile);
        monitor.FireGap();
        WaitFor(() => !File.Exists(dstFile), "gap covering delete");
        Assert.Contains(log.Messages, m => m.StartsWith("INF:Gap-triggered rescan starting: "));
    }

    [Fact]
    public void ScanGuard_SecondClaimFailsWhileHeld()
    {
        // Deterministic coalescing proof: an empty-dir scan can finish
        // synchronously, so back-to-back RequestRescanAsync calls cannot
        // reliably observe the busy state. The guard they share can.
        Assert.True(_pipeline.TryClaimScan());
        Assert.False(_pipeline.TryClaimScan());
        _pipeline.ReleaseScan();
        Assert.True(_pipeline.TryClaimScan());
        _pipeline.ReleaseScan();
    }

    [Fact]
    public async Task Deleted_InvokesDeletionStrategy_AndRemovesState()
    {
        await _db.UpsertAsync("gone.txt", 1, 1);
        var file = Path.Combine(_srcDir, "gone.txt");
        _monitor.Fire(ChangeType.Deleted, file);

        await WaitForAsync(async () => await _db.GetSizeAsync("gone.txt") == null, "state removal");

        Assert.Equal((file, Path.Combine(_dstDir, "gone.txt")), _deletion.Calls.Single());
    }

    [Fact]
    public void Deleted_WhenSourceMissing_IsBlocked()
    {
        Directory.Delete(_srcDir, true);
        _monitor.Fire(ChangeType.Deleted, Path.Combine(_srcDir, "gone.txt"));

        WaitFor(() => _log.Messages.Any(m => m.StartsWith("WRN:Source folder missing")), "warning");

        Assert.Empty(_deletion.Calls);
    }

    [Fact]
    public async Task Created_WhenSourceVanished_RemovesDestAndStateRow()
    {
        // A Created/Modified event whose source is already gone must delete the
        // destination through TrackedDeleter, so the stale state row cannot
        // inflate CountAsync and skew the percent delete guard.
        var rel = "vanished.txt";
        var srcPath = Path.Combine(_srcDir, rel);
        var destPath = Path.Combine(_dstDir, rel);
        File.WriteAllText(destPath, "orphan");
        await _db.UpsertAsync(rel, 6, 1);

        _monitor.Fire(ChangeType.Created, srcPath);

        await WaitForAsync(async () => await _db.GetSizeAsync(rel) == null, "state row removal");

        Assert.Equal((srcPath, destPath), _deletion.Calls.Single());
        Assert.False(File.Exists(destPath));
    }

    [Fact]
    public async Task Renamed_MovesDestFile_AndUpdatesState()
    {
        var oldSrc = Path.Combine(_srcDir, "old.txt");
        var newSrc = Path.Combine(_srcDir, "new.txt");
        File.WriteAllText(newSrc, "x");
        var oldDest = Path.Combine(_dstDir, "old.txt");
        File.WriteAllText(oldDest, "x");
        await _db.UpsertAsync("old.txt", 1, 1);

        _monitor.Fire(ChangeType.Renamed, newSrc, oldSrc);

        await WaitForAsync(async () => await _db.GetSizeAsync("new.txt") != null, "state rename");

        var call = _rename.Calls.Single();
        Assert.Equal(oldDest, call.OldDestPath);
        Assert.Equal(Path.Combine(_dstDir, "new.txt"), call.DestPath);
        Assert.Null(await _db.GetSizeAsync("old.txt"));
    }

    [Fact]
    public async Task Renamed_WhenTargetDisappears_SkipsStateMetadataWithoutError()
    {
        var oldSrc = Path.Combine(_srcDir, "old.txt");
        var newSrc = Path.Combine(_srcDir, "new.txt");
        await _db.UpsertAsync("old.txt", 1, 1);

        _monitor.Fire(ChangeType.Renamed, newSrc, oldSrc);

        WaitFor(() => _log.Messages.Any(m => m.Contains("Renamed: " + oldSrc)), "rename processing");

        Assert.DoesNotContain(_log.Messages, m => m.StartsWith("ERR:Processing"));
        Assert.Null(await _db.GetSizeAsync("old.txt"));
        Assert.Null(await _db.GetSizeAsync("new.txt"));
    }

    [Fact]
    public void StartupParity_KeepsNestedMirror_WhenSourceMatches()
    {
        _pipeline.Dispose();

        Directory.CreateDirectory(Path.Combine(_srcDir, "Documents"));
        Directory.CreateDirectory(Path.Combine(_dstDir, "Documents"));
        Directory.CreateDirectory(Path.Combine(_dstDir, ".archive", "old"));
        File.WriteAllText(Path.Combine(_srcDir, "Documents", "readme.txt"), "hello");
        File.WriteAllText(Path.Combine(_dstDir, "Documents", "readme.txt"), "hello");
        File.WriteAllText(Path.Combine(_dstDir, ".archive", "old", "x.txt"), "x");

        StartPipeline(null);

        Assert.True(File.Exists(Path.Combine(_dstDir, "Documents", "readme.txt")));
        Assert.DoesNotContain(_deletion.Calls, c => c.dst.Contains("Documents") && c.dst.EndsWith("Documents"));
        Assert.DoesNotContain(_deletion.Calls, c => c.dst.Contains(".archive"));
    }

    [Fact]
    public async Task Created_ExcludedPattern_IsNotCopied()
    {
        _pipeline.Dispose();
        StartPipeline(c => c.Filter.Exclude.Add("*.tmp"));

        var file = Path.Combine(_srcDir, "skip.tmp");
        File.WriteAllText(file, "x");
        var control = Path.Combine(_srcDir, "ok.txt");
        File.WriteAllText(control, "control");
        _monitor.Fire(ChangeType.Created, file);
        _monitor.Fire(ChangeType.Created, control);

        // The control file must copy: proves the pipeline processed events promptly.
        await WaitForAsync(async () => await _db.GetSizeAsync("ok.txt") != null, "control copy");

        Assert.DoesNotContain(_copy.Calls, c => c.DestPath.EndsWith("skip.tmp"));
    }

    [Fact]
    public async Task RunOnceAsync_UsesPipelineEngineAndReleasesLock()
    {
        _pipeline.Dispose();
        var file = Path.Combine(_srcDir, "once.txt");
        File.WriteAllText(file, "once");
        using var once = new SyncPipeline(
            new SourceConfig { Path = _srcDir, Destination = _dstDir, DebounceSeconds = 0 },
            new EventMonitor(), new SizeComparer(), new CopyAction(new FileAccessor()),
            new RenameAction(), new ExponentialBackoffRetry(1, 0, 1), new SizeValidator(),
            new NoVersioning(), new MirrorDeletion(), _log,
            new StateDb(Path.Combine(_root, "once-state.db")));

        Assert.True(await once.RunOnceAsync());
        Assert.True(File.Exists(Path.Combine(_dstDir, "once.txt")));
        once.Dispose();
        Assert.False(File.Exists(Path.Combine(_dstDir, ".tictack.lock")));
    }

    [Fact]
    public async Task Dispose_CancelsInitialSyncAndReleasesLock()
    {
        _pipeline.Dispose();
        var monitor = new EventMonitor();
        var blocking = new BlockingAction();
        var cfg = new SourceConfig { Path = _srcDir, Destination = _dstDir, DebounceSeconds = 0 };
        using var pipeline = new SyncPipeline(cfg, monitor, new SizeComparer(), blocking, _rename,
            new ExponentialBackoffRetry(1, 0, 1), _validator, new NoVersioning(), _deletion, _log);

        File.WriteAllText(Path.Combine(_srcDir, "blocking.txt"), "x");
        pipeline.Start();
        await blocking.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        pipeline.Dispose();

        Assert.False(File.Exists(Path.Combine(_dstDir, ".tictack.lock")));
    }

    [Fact]
    public async Task RunOnce_FailsClosedWhenSourceEnumerationFails()
    {
        _pipeline.Dispose();
        var stale = Path.Combine(_dstDir, "stale.txt");
        File.WriteAllText(stale, "keep");
        var monitor = new EventMonitor();
        var deletion = new RecordingDeletion(new MirrorDeletion());
        using var pipeline = new SyncPipeline(
            new SourceConfig { Path = _srcDir, Destination = _dstDir, DebounceSeconds = 0 },
            monitor, new SizeComparer(), new CopyAction(new FileAccessor()), new RenameAction(),
            new ExponentialBackoffRetry(1, 0, 1), new SizeValidator(), new NoVersioning(), deletion, _log,
            enumerateFiles: (_, _) => throw new IOException("injected scan failure"));

        Assert.False(await pipeline.RunOnceAsync());
        Assert.Equal("keep", File.ReadAllText(stale));
        Assert.Empty(deletion.Calls);
    }

    [Fact]
    public async Task DestinationLoss_BlocksLiveEvent()
    {
        _pipeline.Dispose();
        var ready = true;
        var monitor = new EventMonitor();
        var copy = new RecordingAction(new CopyAction(new FileAccessor()));
        var log = new RecordingLogger();
        using var pipeline = new SyncPipeline(
            new SourceConfig { Path = _srcDir, Destination = _dstDir, DebounceSeconds = 0 },
            monitor, new SizeComparer(), copy, new RenameAction(),
            new ExponentialBackoffRetry(1, 0, 1), new SizeValidator(), new NoVersioning(), new MirrorDeletion(), log,
            driveReady: _ => ready);

        pipeline.Start();
        WaitFor(() => log.Messages.Any(m => m.Contains("Sync complete")), "initial sync");
        ready = false;
        var file = Path.Combine(_srcDir, "mount-loss.txt");
        File.WriteAllText(file, "must not copy");
        monitor.Fire(ChangeType.Created, file);

        // The block warning proves the mount-loss event was processed while down.
        WaitFor(() => log.Messages.Any(m => m.Contains("event blocked") && m.Contains("mount-loss.txt")), "drive-loss block");

        // Re-enable and prove the pipeline is still alive and prompt.
        ready = true;
        var control = Path.Combine(_srcDir, "control.txt");
        File.WriteAllText(control, "control");
        monitor.Fire(ChangeType.Created, control);
        WaitFor(() => copy.Calls.Any(c => c.DestPath.EndsWith("control.txt")), "control copy");

        Assert.DoesNotContain(copy.Calls, c => c.DestPath.EndsWith("mount-loss.txt"));
        Assert.False(File.Exists(Path.Combine(_dstDir, "mount-loss.txt")));
    }

    [Fact]
    public void DeleteThreshold_Count_BlocksBatch_AndDefers()
    {
        _pipeline.Dispose();
        // Debounce holds both deletes so they flush as one batch of 2.
        StartPipeline(c =>
        {
            c.Sync.DeleteThresholdCount = 2;
            c.DebounceSeconds = 0.5;
        });

        var destA = Path.Combine(_dstDir, "a.txt");
        var destB = Path.Combine(_dstDir, "b.txt");
        File.WriteAllText(destA, "a");
        File.WriteAllText(destB, "b");
        _monitor.Fire(ChangeType.Deleted, Path.Combine(_srcDir, "a.txt"));
        _monitor.Fire(ChangeType.Deleted, Path.Combine(_srcDir, "b.txt"));

        var dbFile = string.Empty;
        WaitFor(() =>
        {
            // The .db appears at open (possibly zero-length, rows still in
            // -wal); the commit log fires after the insert transaction, so
            // require both before asserting.
            dbFile = Directory.GetFiles(_dstDir, "tictack-deferred.db").FirstOrDefault() ?? string.Empty;
            return dbFile.Length > 0 && _log.Messages.Any(m => m.Contains("total held"));
        }, "deferred record");

        Assert.Empty(_deletion.Calls);
        Assert.True(File.Exists(destA));
        Assert.True(File.Exists(destB));
        Assert.Contains(_log.Messages, m => m.Contains("Delete guard"));
        Assert.True(File.Exists(dbFile));
    }

    [Fact]
    public async Task DeleteThreshold_Size_BlocksBatch()
    {
        _pipeline.Dispose();
        StartPipeline(c => c.Sync.DeleteThresholdSizeGb = 1);

        // Sizes come from the state DB, so no real 2 GB file is needed.
        await _db.UpsertAsync("big.bin", 2L * 1024 * 1024 * 1024, DateTime.UtcNow.Ticks);
        var dest = Path.Combine(_dstDir, "big.bin");
        File.WriteAllText(dest, "small");
        _monitor.Fire(ChangeType.Deleted, Path.Combine(_srcDir, "big.bin"));

        WaitFor(() => _log.Messages.Any(m => m.Contains("Delete guard")), "guard");

        Assert.Empty(_deletion.Calls);
        Assert.True(File.Exists(dest));
    }

    [Fact]
    public async Task DeleteThreshold_Percent_BlocksAboveFloor()
    {
        _pipeline.Dispose();
        // DeleteThresholdSizeGb keeps its 50 GB default: the percent branch
        // must still fire when the size branch does not trip.
        StartPipeline(c => c.Sync.DeleteThresholdPercent = 1);

        for (int i = 0; i < 51; i++)
            await _db.UpsertAsync($"p{i}.txt", 1, 1);
        var dest = Path.Combine(_dstDir, "p0.txt");
        File.WriteAllText(dest, "x");
        _monitor.Fire(ChangeType.Deleted, Path.Combine(_srcDir, "p0.txt"));

        WaitFor(() => _log.Messages.Any(m => m.Contains("Delete guard")), "guard");

        Assert.Empty(_deletion.Calls);
        Assert.True(File.Exists(dest));
    }

    [Fact]
    public async Task DeleteThreshold_Percent_FloorLetsSmallStateThrough()
    {
        _pipeline.Dispose();
        StartPipeline(c => c.Sync.DeleteThresholdPercent = 1);

        for (int i = 0; i < 50; i++)
            await _db.UpsertAsync($"q{i}.txt", 1, 1);
        _monitor.Fire(ChangeType.Deleted, Path.Combine(_srcDir, "q0.txt"));

        WaitFor(() => _deletion.Calls.Count == 1, "deletion");
    }

    [Fact]
    public async Task DeleteThreshold_Percent_ExactBoundaryBlocks()
    {
        _pipeline.Dispose();
        // 1/64*100 is exactly 1.5625 in binary: >= blocks, > would not.
        StartPipeline(c => c.Sync.DeleteThresholdPercent = 1.5625);

        for (int i = 0; i < 64; i++)
            await _db.UpsertAsync($"r{i}.txt", 1, 1);
        _monitor.Fire(ChangeType.Deleted, Path.Combine(_srcDir, "r0.txt"));

        WaitFor(() => _log.Messages.Any(m => m.Contains("Delete guard")), "guard");

        Assert.Empty(_deletion.Calls);
    }

    [Fact]
    public async Task DeleteThreshold_Percent_StaleBaselineFlagsSuspect()
    {
        _pipeline.Dispose();
        StartPipeline(c => c.DebounceSeconds = 0.5);

        // Baseline smaller than the batch: 70 deletes vs 60 known rows
        // (dead rows accumulate via renames/orphans). Still fails closed,
        // but the log must say the baseline is suspect, not print 116%.
        for (int i = 0; i < 60; i++)
            await _db.UpsertAsync($"s{i}.txt", 1, 1);
        for (int i = 0; i < 70; i++)
            _monitor.Fire(ChangeType.Deleted, Path.Combine(_srcDir, $"ghost{i}.txt"));

        WaitFor(() => _log.Messages.Any(m => m.Contains("dead rows")), "suspect flag");

        Assert.Empty(_deletion.Calls);
    }

    [Fact]
    public void Created_CaseDistinctNames_BothCopied()
    {
        if (OperatingSystem.IsWindows()) return; // Windows paths are case-insensitive

        _pipeline.Dispose();
        StartPipeline(c => c.DebounceSeconds = 2);

        var upper = Path.Combine(_srcDir, "Case.txt");
        var lower = Path.Combine(_srcDir, "case.txt");
        File.WriteAllText(upper, "upper");
        File.WriteAllText(lower, "lower");
        // Same debounce window: a case-folding event map would coalesce these.
        _monitor.Fire(ChangeType.Created, upper);
        _monitor.Fire(ChangeType.Created, lower);

        WaitFor(() => File.Exists(Path.Combine(_dstDir, "Case.txt")) && File.Exists(Path.Combine(_dstDir, "case.txt")),
            "both case-distinct copies");

        Assert.Equal("upper", File.ReadAllText(Path.Combine(_dstDir, "Case.txt")));
        Assert.Equal("lower", File.ReadAllText(Path.Combine(_dstDir, "case.txt")));
    }

    [Fact]
    public async Task DeleteThreshold_LocalizedBatch_ProceedsAsCleanup()
    {
        _pipeline.Dispose();
        StartPipeline(c =>
        {
            c.Sync.DeleteThresholdCount = 10;
            c.Sync.BulkCleanupPercent = 80;
            c.DebounceSeconds = 0.5;
        });

        // 12 deletes, all under one folder: trips the count wire but reads
        // as a deliberate folder cleanup, so it proceeds with a Warn.
        // State rows make the baseline trustworthy (12 <= 12).
        var sub = Path.Combine("old-stuff");
        Directory.CreateDirectory(Path.Combine(_dstDir, sub));
        for (int i = 0; i < 12; i++)
        {
            await _db.UpsertAsync(Path.Combine(sub, $"f{i}.txt"), 1, 1);
            File.WriteAllText(Path.Combine(_dstDir, sub, $"f{i}.txt"), "x");
        }
        for (int i = 0; i < 12; i++)
            _monitor.Fire(ChangeType.Deleted, Path.Combine(_srcDir, sub, $"f{i}.txt"));

        WaitFor(() => _deletion.Calls.Count == 12, "localized deletes");

        Assert.Contains(_log.Messages, m => m.Contains("folder cleanup"));
        for (int i = 0; i < 12; i++)
            Assert.False(File.Exists(Path.Combine(_dstDir, sub, $"f{i}.txt")));
    }

    [Fact]
    public async Task DeleteThreshold_ScatteredBatch_HoldsWithWarn()
    {
        _pipeline.Dispose();
        StartPipeline(c =>
        {
            c.Sync.DeleteThresholdCount = 10;
            c.DebounceSeconds = 0.5;
        });

        // 12 deletes spread over 6 folders (2 each, max share 17%): no
        // locality story, so the count wire holds the batch as before.
        // State rows keep the baseline trustworthy so scatter is what holds.
        for (int d = 0; d < 6; d++)
        {
            var sub = Path.Combine($"dir{d}");
            Directory.CreateDirectory(Path.Combine(_dstDir, sub));
            for (int i = 0; i < 2; i++)
            {
                await _db.UpsertAsync(Path.Combine(sub, $"f{i}.txt"), 1, 1);
                File.WriteAllText(Path.Combine(_dstDir, sub, $"f{i}.txt"), "x");
                _monitor.Fire(ChangeType.Deleted, Path.Combine(_srcDir, sub, $"f{i}.txt"));
            }
        }

        WaitFor(() => _log.Messages.Any(m => m.Contains("Delete guard")), "guard");

        Assert.Empty(_deletion.Calls);
        // Holds are warnings now, never errors.
        Assert.Contains(_log.Messages, m => m.StartsWith("WRN:Delete guard"));
        Assert.DoesNotContain(_log.Messages, m => m.StartsWith("ERR:Delete guard"));
    }

    [Fact]
    public async Task InitialSync_PerBatchDirSync_CopiesAndUpsertsState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tictack-batch-" + Guid.NewGuid().ToString("N"));
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        try
        {
            var buf = new byte[512];
            for (int i = 0; i < 50; i++)
                File.WriteAllBytes(Path.Combine(src, $"file{i:D5}.txt"), buf);
            var cfg = new SourceConfig { Path = src, Destination = dst, DebounceSeconds = 0.05, Sync = new SyncConfig { Verification = "size", DirSync = "per-batch" } };
            var statePath = Path.Combine(dir, "state.db");
            using (var db = new StateDb(statePath))
            using (var pipeline = new SyncPipeline(cfg, new EventMonitor(), new DateSizeComparer(),
                new CopyAction(new FileAccessor()), new RenameAction(), new ExponentialBackoffRetry(1, 0, 1),
                new SizeValidator(), new NoVersioning(), new MirrorDeletion(), new RecordingLogger(), db))
            {
                Assert.True(await pipeline.RunOnceAsync());
            }
            for (int i = 0; i < 50; i++)
                Assert.True(File.Exists(Path.Combine(dst, $"file{i:D5}.txt")));
            using (var db = new StateDb(statePath))
            {
                var s = await db.GetFullStateAsync("file00000.txt");
                Assert.True(s.HasValue);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task InitialSync_LogsProgressAndSummaryCounts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tictack-prog-" + Guid.NewGuid().ToString("N"));
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        try
        {
            var buf = new byte[64];
            for (int i = 0; i < 1000; i++)
                File.WriteAllBytes(Path.Combine(src, $"file{i:D5}.txt"), buf);
            var log = new RecordingLogger();
            var cfg = new SourceConfig { Path = src, Destination = dst, DebounceSeconds = 0.05, Sync = new SyncConfig { Verification = "size" } };
            using var pipeline = new SyncPipeline(cfg, new EventMonitor(), new DateSizeComparer(),
                new CopyAction(new FileAccessor()), new RenameAction(), new ExponentialBackoffRetry(1, 0, 1),
                new SizeValidator(), new NoVersioning(), new MirrorDeletion(), log);
            Assert.True(await pipeline.RunOnceAsync());
            Assert.Contains(log.Messages, m => m.StartsWith("DBG:") && m.Contains("Initial sync progress: 1000 scanned"));
            Assert.Contains(log.Messages, m => m.Contains("Sync complete") && m.Contains("(1000 scanned, 1000 copied"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Watcher_SingleChange_CopiesExactlyOnce()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tictack-once-" + Guid.NewGuid().ToString("N"));
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        try
        {
            var buf = new byte[512];
            for (int i = 0; i < 5; i++)
                File.WriteAllBytes(Path.Combine(src, $"file{i:D5}.txt"), buf);
            var monitor = new EventMonitor();
            var copy = new RecordingAction(new CopyAction(new FileAccessor()));
            var log = new RecordingLogger();
            var cfg = new SourceConfig { Path = src, Destination = dst, DebounceSeconds = 0.05, Sync = new SyncConfig { Verification = "size" } };
            using var pipeline = new SyncPipeline(cfg, monitor, new DateSizeComparer(), copy, new RenameAction(),
                new ExponentialBackoffRetry(1, 0, 1), new SizeValidator(), new NoVersioning(), new MirrorDeletion(), log);

            pipeline.Start();
            WaitFor(() => copy.Calls.Count >= 5 && log.Messages.Any(m => m.Contains("Sync complete")), "initial sync complete");
            var before = copy.Calls.Count;

            var target = Path.Combine(src, "file00002.txt");
            File.WriteAllText(target, "changed");
            monitor.Fire(ChangeType.Modified, target);
            WaitFor(() => copy.Calls.Count > before, "the changed file");

            var settled = copy.Calls.Count;
            var stable = 0;
            for (int i = 0; i < 30 && stable < 3; i++)
            {
                await Task.Delay(200);
                if (copy.Calls.Count != settled) { settled = copy.Calls.Count; stable = 0; }
                else stable++;
            }
            Assert.Equal(3, stable);
            Assert.Equal(before + 1, settled);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task SizeFilter_SkipsOversizedFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tictack-szf-" + Guid.NewGuid().ToString("N"));
        var src = Path.Combine(dir, "src");
        var dst = Path.Combine(dir, "dst");
        Directory.CreateDirectory(src);
        try
        {
            var smallBuf = new byte[10 * 1024];
            var bigBuf = new byte[2 * 1024 * 1024];
            for (int i = 0; i < 3; i++)
            {
                File.WriteAllBytes(Path.Combine(src, $"file{i:D5}.small"), smallBuf);
                File.WriteAllBytes(Path.Combine(src, $"file{i:D5}.big"), bigBuf);
            }
            var copy = new RecordingAction(new CopyAction(new FileAccessor()));
            var cfg = new SourceConfig
            {
                Path = src,
                Destination = dst,
                DebounceSeconds = 0.05,
                Filter = new FilterConfig { MaxFileSizeMb = "1" },
                Sync = new SyncConfig { Verification = "size" }
            };
            using var pipeline = new SyncPipeline(cfg, new EventMonitor(), new DateSizeComparer(), copy, new RenameAction(),
                new ExponentialBackoffRetry(1, 0, 1), new SizeValidator(), new NoVersioning(), new MirrorDeletion(), new RecordingLogger());

            Assert.True(await pipeline.RunOnceAsync());
            Assert.Equal(3, copy.Calls.Count);
            var copied = Directory.GetFiles(dst).Select(Path.GetFileName).ToList();
            Assert.Equal(3, copied.Count(f => f!.EndsWith(".small", StringComparison.Ordinal)));
            Assert.DoesNotContain(copied, f => f!.EndsWith(".big", StringComparison.Ordinal));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task LiveBurst_BatchesUpsertsAndPreservesDeleteOrdering()
    {
        const int count = 80;
        for (int i = 0; i < count; i++)
        {
            var p = Path.Combine(_srcDir, $"burst-{i:D3}.txt");
            File.WriteAllText(p, $"payload-{i}");
            _monitor.Fire(ChangeType.Created, p);
        }

        WaitFor(() => _copy.Calls.Count >= count, "burst copies");

        // Immediately delete one file before idle flush might have happened to prove delete ordering flushes pending upserts first.
        var victim = Path.Combine(_srcDir, "burst-010.txt");
        File.Delete(victim);
        _monitor.Fire(ChangeType.Deleted, victim);

        WaitFor(() => !File.Exists(Path.Combine(_dstDir, "burst-010.txt")), "victim deleted");

        // Give ProcessLoop a moment to flush idle batch.
        await Task.Delay(150);

        Assert.Equal(count - 1, await _db.CountAsync());
        var victimState = await _db.GetStatesAsync(new[] { "burst-010.txt" });
        Assert.Empty(victimState);
    }

    [Fact]
    public async Task LiveTrickle_ThrottlesIdleCheckpoints_AndCheckpointsOnShutdown()
    {
        for (int i = 0; i < 3; i++)
        {
            var p = Path.Combine(_srcDir, $"trickle-{i}.txt");
            File.WriteAllText(p, $"trickle-{i}");
            _monitor.Fire(ChangeType.Created, p);
            WaitFor(() => File.Exists(Path.Combine(_dstDir, $"trickle-{i}.txt")), $"trickle {i}");
            await Task.Delay(80);
        }

        // Below 1 MiB WAL and <60s elapsed: idle checkpoint stays throttled (WAL remains non-empty).
        Assert.True(_db.GetWalSizeBytes() > 0);

        // Clean shutdown flushes and truncates WAL to 0 bytes.
        _pipeline.Dispose();
        Assert.Equal(0, _db.GetWalSizeBytes());
    }

}
