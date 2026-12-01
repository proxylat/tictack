using System.Globalization;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;


namespace TicTack
{
    public sealed class SyncPipeline : IDisposable
    {
        private readonly SourceConfig _config;
        private readonly IFileMonitor _monitor;
        private readonly IFileComparer _comparer;
        private readonly IFileAction _copyAction;
        private readonly IFileAction _renameAction;
        private readonly ExponentialBackoffRetry _retry;
        private readonly IValidator _validator;
        private readonly IVersioningStrategy _versioning;
        private readonly IDeletionStrategy _deletion;
        private readonly ILogger _log;
        private IFileFilter? _filter;
        private IDisposable? _queueCounter;
        private readonly IDisposable? _holdCounter;

        private static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private readonly ConcurrentDictionary<string, FileChangedEventArgs> _pendingEvents = new ConcurrentDictionary<string, FileChangedEventArgs>(PathComparer);
        private readonly ConcurrentDictionary<string, DateTime> _debounce = new ConcurrentDictionary<string, DateTime>(PathComparer);
        private readonly ReadyDrain _drain;
        private readonly SemaphoreSlim _signal = new SemaphoreSlim(0);
        private CancellationTokenSource? _cts;
        private bool _started;
        private Task? _processor;
        private Task<bool>? _initialSync;
        // Coalesces concurrent on-demand covering scans to one run.
        private int _scanRunning;
        // Gap-storm gate: single gaps are routine self-heal (Info only);
        // 3+ within 10 min means the event stream keeps losing coverage
        // (journal wrapping?) and earns one Warn per window.
        private readonly List<DateTime> _gapStarts = new List<DateTime>();
        private DateTime _gapStormWarnedUtc = DateTime.MinValue;
        private readonly List<Task> _deferredTasks = new List<Task>();
        private readonly object _taskLock = new object();
        // Re-arm floor when a deferred-check attempt made no progress: without
        // it a held exclusive lock plus a past-due deadline spins the timer.
        private static readonly TimeSpan DeferredRetryBackoff = TimeSpan.FromSeconds(60);
        private Timer? _startRetryTimer;
        private Timer? _deferredCheckTimer;
        private SrcLock? _lock;
        private TimeSpan? _lockTimeout;
        private Timer? _lockReacquireTimer;
        private int _welRunning;
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _sweepGates = new(PathComparer);
        private static string SweepGateKey(string dest)
        {
            try { return Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { return dest; }
        }
        private ChurnMonitor _churn = null!; // assigned in InitSyncState before use
        private bool _churnArmed;
        private readonly StateDb? _stateDb;
        private readonly DeferredDeletion _deferred;
        private TrackedDeleter _deleter = null!; // assigned in InitCompleter before use
        private ParityScanner _parityScanner = null!; // assigned in InitCompleter before use
        private Scrubber _scrubber = null!; // assigned in InitSyncState before use
        private readonly Func<string, bool> _directoryExists;
        private readonly Func<string, SearchOption, IEnumerable<string>> _enumerateFiles;
        private readonly Func<string, SearchOption, IEnumerable<string>> _enumerateDirectories;
        private readonly Func<string, bool> _driveReady;
        private readonly ISourceStat? _sourceStat;
        private DeletionGuard _deletions = null!; // assigned in InitSyncState before use
        private FileCompleter? _completer;
        private Timer? _parityTimer;
        private EventHandler<MonitorErrorEventArgs>? _monitorErrorHandler;
        private EventHandler? _monitorGapHandler;
        private volatile bool _parityRequested;
        private long _completedItems;
        private DateTime _lastProgressUtc;
        private bool _disposed;
        // Full routine-check cadence store (own JobRunStore, own file): last
        // date a full content re-verify completed. Null when
        // FullRoutineCheckDays <= 0.
        private JobRunStore? _verifyStore;
        private string _verifyKey = null!; // assigned in InitVerifyStore before use
        private string _restoreKey = null!; // assigned in InitVerifyStore before use
        public SyncPipeline(
            SourceConfig config,
            IFileMonitor monitor,
            IFileComparer comparer,
            IFileAction copyAction,
            IFileAction renameAction,
            ExponentialBackoffRetry retry,
            IValidator validator,
            IVersioningStrategy versioning,
            IDeletionStrategy deletion,
            ILogger log,
            StateDb? stateDb = null,
            string[]? autoExcludePrefixes = null,
            string? deferredDir = null,
            string? deferredFilePrefix = null,
            Func<string, bool>? directoryExists = null,
            Func<string, SearchOption, IEnumerable<string>>? enumerateFiles = null,
            Func<string, SearchOption, IEnumerable<string>>? enumerateDirectories = null,
            Func<string, bool>? driveReady = null,
            ISourceStat? sourceStat = null)
        {
            _config = config;
            _monitor = monitor;
            _comparer = comparer;
            _copyAction = copyAction;
            _renameAction = renameAction;
            _retry = retry;
            _validator = validator;
            _versioning = versioning;
            _deletion = deletion;
            _log = log;
            _stateDb = stateDb;
            _directoryExists = directoryExists ?? (p => _config.RemoteEndpoint != null && string.Equals(p, _config.Path, StringComparison.Ordinal) || Directory.Exists(p));
            _enumerateFiles = enumerateFiles ?? ((path, option) => Directory.EnumerateFiles(path, "*", option));
            _enumerateDirectories = enumerateDirectories ?? ((path, option) => Directory.EnumerateDirectories(path, "*", option));
            _driveReady = driveReady ?? (path => DriveGuard.IsReady(path));
            _sourceStat = sourceStat;
            _drain = new ReadyDrain(_config.Sync != null
                && string.Equals(_config.Sync.DrainStrategy, "ready_queue", StringComparison.OrdinalIgnoreCase));
            // Hash-during-copy: only the real CopyAction paired with a HashValidator
            // can produce a trusted copy-time hash. Test wrappers (RecordingAction)
            // leave the flag off and take the classic double-read fallback below.
            InitCompleter(copyAction, validator, log);

            var holdDays = _config.Sync != null && _config.Sync.DeleteHoldDays > 0 ? _config.Sync.DeleteHoldDays : SyncConfig.DefaultDeleteHoldDays;
            _deferred = new DeferredDeletion(
                deferredDir ?? _config.Destination,
                deferredFilePrefix ?? "tictack-deferred",
                holdDays, _log);
            // Capture the counter delegate only, not `this` (same leak rule
            // as the queue counter above).
            var deferred = _deferred;
            _holdCounter = TicTackEventSource.Log.RegisterHoldCounter(() => (double)deferred.PendingCount);

            InitSyncState(autoExcludePrefixes, deferredDir, deferredFilePrefix, log);
            // Own cadence file, not the scheduler's jobs.db: keyed per source
            // like the state DB name. Carries the full-verify stamp and the
            // scrub shard index. Failures fall back to always-verify.
            // Always created (not gated on FullRoutineCheckDays): the scrub shard
            // rotation persists here too, and FullVerifyDue still returns
            // false when days <= 0, so behavior is unchanged.
            InitVerifyStore(log);
        }

        public void Start()
        {
            Start(true);
        }

        private void Start(bool startWorkers)
        {
            if (_started) return;
            _cts = new CancellationTokenSource();
            _lastProgressUtc = DateTime.UtcNow;
            if (!_directoryExists(_config.Path))
            {
                _log.Warn("Source directory not found, will retry: " + _config.Path);
                _startRetryTimer = new Timer(_ => RetryStart(), null, 10000, 10000);
                return;
            }
            if (!_driveReady(_config.Destination))
            {
                _log.Warn("Destination drive not ready: " + _config.Destination + ", will retry");
                _startRetryTimer = new Timer(_ => RetryStart(), null, 10000, 10000);
                return;
            }
            DoStart(startWorkers);
        }

        void DoStart(bool startWorkers = true)
        {
            // Start is not re-entrant: a second call would replace the CTS,
            // double-subscribe the monitor, and launch duplicate workers.
            // Worse, the duplicate DoStart would block in SrcLock acquisition.
            if (_started) return;
            _started = true;
            var lockTimeout = _config.Sync != null && _config.Sync.LockHandling == "retry"
                ? (TimeSpan?)TimeSpan.FromSeconds(_config.Sync.LockWaitSeconds > 0 ? _config.Sync.LockWaitSeconds : 60)
                : null;
            try { Directory.CreateDirectory(_config.Destination); }
            catch (Exception ex) { _log.Debug("Destination create failed: " + ex.Message); }
            _lockTimeout = lockTimeout;
            var lockPath = Path.Combine(_config.Destination, ".tictack.lock");
            // Boot takeover: a provably-dead holder's files go now, so a
            // fresh boot never sits out the 60s budget behind a corpse.
            SrcLock.TakeOverDead(lockPath, _log);
            _lock = new SrcLock(lockPath, _log, lockTimeout, mode: LockMode.Shared);
            if (!_lock.IsHeld)
            {
                _log.Error("Could not acquire sync lock; pipeline will not start: " + _config.Destination);
                _lock.Dispose();
                _lock = null;
                _startRetryTimer = new Timer(_ => RetryStart(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
                return;
            }
            _monitor.Changed += OnChanged;
            _monitorErrorHandler = (s, e) => _log.Error("Monitor error [" + _config.Path + "]", e.Exception);
            _monitor.Error += _monitorErrorHandler;
            // Standalone gap cover: watcher overflows and USN re-baselines
            // fire GapDetected; the covering scan picks up deletes the
            // Modified-only monitor rescan cannot see. (Composite members
            // are wired by the factory; CompositeMonitor itself is not a
            // gap source, so this never double-subscribes.)
            if (_monitor is IGapSource gap)
            {
                _monitorGapHandler = (s, e) => { try { _ = RequestRescanAsync(); } catch { } };
                gap.GapDetected += _monitorGapHandler;
            }
            _monitor.Start();
            if (startWorkers) StartWorkers();
            _log.Debug("Started: " + _config.Path + " -> " + _config.Destination);
        }

        private void StartWorkers()
        {
            // Completer first: it must be listening before any copy
            // worker can enqueue.
            _completer?.Start(_cts!.Token);
            _initialSync = Task.Run(() => InitialSyncAsync());
            _processor = Task.Run(() => ProcessLoop());
            // Arm the deadline deferred-deletion recheck only when something
            // is actually pending (e.g. persisted from a previous run).
            // Recording new pending deletions arms it too; the timer fires
            // once at the next expiry/warning deadline, never periodically.
            if (_deferred.HasPending) ArmDeferredCheckTimer();
            _parityTimer = new Timer(_ => QueueParityCheck(), null, TimeSpan.FromHours(6), TimeSpan.FromHours(6));
        }

        public async Task<bool> RunOnceAsync(Func<Task>? prepare = null)
        {
            Start(false);
            if (_lock == null || !_lock.IsHeld)
            {
                await StopAsync();
                return false;
            }

            try
            {
                if (prepare != null) await prepare();
                StartWorkers();
                return await _initialSync!;
            }
            finally
            {
                await StopAsync();
            }
        }

        public void ResetState()
        {
            _stateDb?.Clear();
            // The post-reset full scan replays every file as new: keep the
            // brake disarmed until it completes, or it trips instantly.
            _churn.Reset();
            _churnArmed = false;
        }

        // Rebuild path: drop every hold through the open store instead of
        // deleting the .db around it — Windows refuses to delete a file
        // another handle (ours) has open.
        public void ClearDeferredHolds() => _deferred.ClearStore();

        void RetryStart()
        {
            if (_cts!.IsCancellationRequested) return;
            if (!_directoryExists(_config.Path)) return;
            if (!_driveReady(_config.Destination))
            {
                _log.Debug("Destination drive still not ready: " + _config.Destination);
                return;
            }
            if (_startRetryTimer != null)
            {
                _startRetryTimer.Dispose();
                _startRetryTimer = null;
            }
            DoStart();
        }

        private void OnChanged(object? sender, FileChangedEventArgs e)
        {
            var deadline = DateTime.UtcNow.AddSeconds(_config.DebounceSeconds);
            _debounce[e.FullPath] = deadline;
            _pendingEvents[e.FullPath] = e;
            _drain.Signal(e.FullPath, deadline);
            // Restore fast path: a reappearing file drops its hold row by
            // indexed key. CancelIfPending is a no-op without I/O unless
            // holds exist, so the steady-state hot path stays untouched.
            if (e.ChangeType != ChangeType.Deleted)
            {
                // A failed cancel keeps the hold: the file deletes at expiry
                // despite having reappeared. Loud at Debug, silent otherwise —
                // the hot path must not pay for logging when nothing is held.
                try { _deferred.CancelIfPending(e.FullPath); }
                catch (Exception ex) { _log.Debug("Deferred cancel failed for " + e.FullPath + ": " + ex.Message); }
            }
            _signal.Release();
        }

        private async Task ProcessLoop()
        {
            var token = _cts!.Token;
            if (_initialSync != null)
            {
                try { await _initialSync; }
                catch (OperationCanceledException) { }
            }
            while (!token.IsCancellationRequested)
            {
                FileChangedEventArgs e;
                if (_drain.TryTake(DateTime.UtcNow, _pendingEvents, _debounce, out e, out var wait))
                {
                    await ProcessEvent(e, token);
                    // Progress = the loop is alive and working. Updated even
                    // when the event failed: failure still flows through
                    // retry/logging, so movement here means not wedged.
                    _lastProgressUtc = DateTime.UtcNow;
                    Interlocked.Increment(ref _completedItems);
                }
                else if (wait.HasValue)
                {
                    try { await Task.Delay(wait.Value, token); } catch (OperationCanceledException) { }
                }
                else
                {
                    if (_parityRequested)
                    {
                        // Runs on the processor thread so parity never races
                        // live copies (a file copied mid-scan was being seen
                        // as destination-only and deleted).
                        _parityRequested = false;
                        await WithExclusiveLockAsync(async () =>
                        {
                            await _parityScanner.EnforceAsync(token);
                            await _scrubber.RunAsync(token);
                        });
                        continue;
                    }
                    SweepDebounced();
                    await _deletions.FlushAsync(token);
                    await WaitForSignal(token);
                }
            }
        }

        private void SweepDebounced()
        {
            var now = DateTime.UtcNow;
            foreach (var kv in _debounce)
            {
                if (kv.Value <= now)
                {
                    DateTime removed;
                    _debounce.TryRemove(kv.Key, out removed);
                    var path = kv.Key;
                    if (_config.RemoteEndpoint != null)
                    {
                        if (!_pendingEvents.ContainsKey(path))
                            _pendingEvents[path] = new FileChangedEventArgs(ChangeType.Modified, path);
                    }
                    else if (File.Exists(path))
                        _pendingEvents[path] = new FileChangedEventArgs(ChangeType.Modified, path);
                    else if (_directoryExists(Path.GetDirectoryName(path)!))
                        _pendingEvents[path] = new FileChangedEventArgs(ChangeType.Deleted, path);
                    else
                        continue;
                    _signal.Release();
                }
            }
        }

        // On-demand covering scan for monitor gap signals (watcher
        // overflow, USN re-baseline). Reuses the bounded chunked scan +
        // trailing parity of initial sync, so creates, modifies AND
        // deletes are covered with nothing retained after. Concurrent
        // requests coalesce to one scan; requests while the startup
        // scan is still running are dropped (it covers everything).
        public Task<bool> RequestRescanAsync()
        {
            if (!_started) return Task.FromResult(false);
            if (_initialSync != null && !_initialSync.IsCompleted) return Task.FromResult(false);
            if (!TryClaimScan()) return Task.FromResult(false);
            return RescanAsync();
        }

        // Testable coalescing mechanism: only one covering scan runs at a
        // time; concurrent RequestRescanAsync calls drop to false.
        internal bool TryClaimScan() => Interlocked.Exchange(ref _scanRunning, 1) == 0;
        internal void ReleaseScan() => Interlocked.Exchange(ref _scanRunning, 0);

        private async Task<bool> RescanAsync()
        {
            try
            {
                // Routine self-heal, not an incident: a gap means the event
                // stream lost coverage (overflow, re-baseline) and the
                // covering scan below restores it. Info only — the "Sync
                // complete" line is the proof of work. Warn + desktop alert
                // only on storms (repeated gaps = journal wrapping faster
                // than we keep up; consider larger watcher_buffer_kb).
                var now = DateTime.UtcNow;
                var recent = 0;
                lock (_gapStarts)
                {
                    _gapStarts.Add(now);
                    _gapStarts.RemoveAll(t => (now - t).TotalMinutes >= 10);
                    recent = _gapStarts.Count;
                }
                _log.Info("Gap-triggered rescan starting: " + _config.Path);
                if (recent >= 3 && (now - _gapStormWarnedUtc).TotalMinutes >= 10)
                {
                    _gapStormWarnedUtc = now;
                    _log.Warn(recent + " gap-rescans in 10 min for " + _config.Path
                        + " — event stream keeps losing coverage (journal wrapping?); consider larger watcher_buffer_kb");
                }
                return await ScanAndSyncAsync("Gap rescan");
            }
            finally { ReleaseScan(); }
        }

        private Task<bool> InitialSyncAsync() => ScanAndSyncAsync("Initial sync");

        private async Task<bool> ScanAndSyncAsync(string reason)
        {
            if (!_directoryExists(_config.Path)) return false;
            // No snapshot: batched point lookups via GetStatesAsync keep
            // startup memory flat no matter how large the state table grows.
            // dir_sync=per-batch: one dir fsync per distinct parent per
            // 500-file checkpoint instead of per file. Wired onto the shared
            // CopyAction (cast: wrappers like RecordingAction keep per-file,
            // the safe default) and cleared in finally below so the trickle
            // event path never inherits it.
            var dirBatch = _config.Sync != null
                && string.Equals(_config.Sync.DirSync, "per-batch", StringComparison.OrdinalIgnoreCase)
                ? new DirSyncBatcher() : null;
            if (_copyAction is CopyAction batchCopy) batchCopy.DirBatch = dirBatch;
            var scanStart = DateTime.UtcNow;
            // Debug only: the matching "Sync complete" line is the proof of
            // work. Gap rescans already log their own Warn above; logging
            // every scan start at Info doubles that line and spams startup.
            _log.Debug(reason + " scan starting: " + _config.Path);

            var st = new ScanScope(this, reason, scanStart);
            st.DirBatch = dirBatch;
            try
            {
                var (files, options) = PrepareScanFiles();
                await DrainScanFilesAsync(st, files, options);
                if (!await FinishScanAsync(st)) return false;
            }
            catch (UnauthorizedAccessException) { _log.Warn("Access denied scanning " + _config.Path); return false; }
            catch (PathTooLongException) { _log.Warn("Path too long scanning " + _config.Path); return false; }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex) { _log.Warn("Source scan incomplete, parity cleanup blocked: " + ex.Message); return false; }
            finally { if (_copyAction is CopyAction doneCopy) doneCopy.DirBatch = null; }
            // Sub-10s scans keep one decimal (a no-op scan rounds to "0s"
            // at F0, which reads as broken); longer ones stay integral.
            var elapsedSecs = (DateTime.UtcNow - st.ScanStart).TotalSeconds;
            var dur = elapsedSecs < 10
                ? elapsedSecs.ToString("F1", CultureInfo.InvariantCulture)
                : elapsedSecs.ToString("F0", CultureInfo.InvariantCulture);
            string failList;
            lock (st.StateLock) { failList = st.FailedRels.Count > 0 ? ", first failures: " + string.Join("; ", st.FailedRels) : ""; }
            _log.Info($"Sync complete: {_config.Path} ({st.Scanned} scanned, {st.Copied} copied, {st.Moved} moved, {st.Skipped} skipped, {st.Scanned - st.Copied - st.Skipped - st.Moved} failed{failList}, {dur}s)");
            return true;
        }

        // Local leaf derivation, mirroring Program.SourceName: Pipeline.cs
        // is also linked into CrashWorker, which excludes TicTack.cs, so it
        // cannot reference Program. Same rule, same results.
        private static string SourceLeaf(SourceConfig cfg)
        {
            var name = Path.GetFileName(cfg.Path.TrimEnd('\\', '/'));
            return string.IsNullOrEmpty(name) ? "default" : name;
        }

        // Test hook: backdate or clear the full-verify stamp without
        // waiting out the cadence. Production never calls this.
        internal void StampFullVerify(DateTime date)
        {
            if (_verifyStore == null) return;
            try { _verifyStore.SetLastRun(_verifyKey, date); } catch { }
        }

        // Same for the proof-by-restore stamp. Production never calls this.
        internal void StampRestoreVerify(DateTime date)
        {
            if (_verifyStore == null) return;
            try { _verifyStore.SetLastRun(_restoreKey, date); } catch { }
        }

        // Proof-by-restore: hash-compare a bounded random sample of the
        // destination against the source. Read-only — mismatches log Error
        // and re-alert on the next run (no stamp), repair is the scrub's
        // job. Skips are silent per-file; only the summary is logged.
        private async Task RunRestoreVerifyAsync(CancellationToken ct)
        {
            var days = _config.Sync != null ? _config.Sync.RoutineCheckDays : 0;
            var count = _config.Sync != null && _config.Sync.RoutineCheckFiles > 0 ? _config.Sync.RoutineCheckFiles : 10;
            if (days <= 0 || _stateDb == null || _verifyStore == null) return;
            try
            {
                var last = _verifyStore.GetLastRun(_restoreKey);
                if (last != null && (DateTime.UtcNow.Date - last.Value).TotalDays < days) return;
            }
            catch { }
            if (!_directoryExists(_config.Destination))
            {
                _log.Error("Routine check: destination unavailable, backups unverifiable: " + _config.Destination);
                return;
            }
            IReadOnlyList<string> sample;
            try { sample = await _stateDb.GetRandomPathsAsync(count); }
            catch (Exception ex) { _log.Debug("Routine check sample failed: " + ex.Message); return; }
            if (sample.Count == 0) return;
            int ok = 0, failed = 0, skipped = 0;
            foreach (var rel in sample)
            {
                if (ct.IsCancellationRequested) return;
                var r = VerifyOneSample(rel);
                if (r == 0) ok++;
                else if (r == 1) failed++;
                else skipped++;
            }
            if (failed > 0)
            {
                // No stamp: re-alerts on the next run until fixed.
                _log.Error("Routine check: " + failed + " of " + sample.Count + " sampled files differ — reruns next scan until clean [" + _config.Path + "]");
                return;
            }
            _log.Info("Routine check: " + ok + "/" + sample.Count + " sampled files match (" + skipped + " skipped) [" + _config.Path + "]");
            try { _verifyStore.SetLastRun(_restoreKey, DateTime.UtcNow); }
            catch (Exception ex) { _log.Debug("Routine-check stamp failed, rechecking next scan: " + ex.Message); }
        }

        // Single sampled file: 0 = match, 1 = differs, 2 = skipped.
        private int VerifyOneSample(string rel)
        {
            FileInfo srcInfo = null!, dstInfo = null!;
            // Cheap gate first: differing sizes already prove a mismatch,
            // so neither side is hashed. Equal sizes still hash both —
            // bitrot preserves stat metadata, so size/mtime agreement
            // cannot stand in for content comparison.
            try
            {
                srcInfo = new FileInfo(PathUtil.EnsureExtended(Path.Combine(_config.Path, rel)));
                dstInfo = new FileInfo(PathUtil.EnsureExtended(Path.Combine(_config.Destination, rel)));
            }
            catch { return 2; }
            if (!srcInfo.Exists || !dstInfo.Exists) { return 2; }
            if (srcInfo.Length != dstInfo.Length)
            {
                _log.Error("Routine check FAILED (destination differs from source): " + rel + " [" + _config.Path + "]");
                return 1;
            }
            string hs, hd;
            try { hs = FileHasher.ComputeHex(PathUtil.EnsureExtended(Path.Combine(_config.Path, rel)), null); }
            catch { return 2; }
            try { hd = FileHasher.ComputeHex(PathUtil.EnsureExtended(Path.Combine(_config.Destination, rel)), null); }
            catch { return 2; }
            if (hs == hd) return 0;
            _log.Error("Routine check FAILED (destination differs from source): " + rel + " [" + _config.Path + "]"); return 1;
        }

        // Full routine-check cadence: due when enabled and never stamped, or
        // the stamp is at least FullRoutineCheckDays old (date granularity).
        // Store failures fail open toward verifying rather than skipping.
        private bool FullVerifyDue()
        {
            var days = _config.Sync != null ? _config.Sync.FullRoutineCheckDays : 0;
            if (days <= 0 || _verifyStore == null) return false;
            try
            {
                var last = _verifyStore.GetLastRun(_verifyKey);
                if (last == null) return true;
                return (DateTime.UtcNow.Date - last.Value).TotalDays >= days;
            }
            catch { return true; }
        }

        // Streaming byte comparison for full-verify under metadata
        // comparers: constant memory regardless of file size, early exit on
        // first differing block. Exceptions fail open (return false) so the
        // caller copies rather than trusting unreadable bytes.
        private static bool ContentEqual(string a, string b)
        {
            const int bufSize = 81920;
            try
            {
                using var fa = new FileStream(PathUtil.EnsureExtended(a), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufSize, FileOptions.SequentialScan);
                using var fb = new FileStream(PathUtil.EnsureExtended(b), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufSize, FileOptions.SequentialScan);
                if (fa.Length != fb.Length) return false;
                var ba = ArrayPool<byte>.Shared.Rent(bufSize);
                var bb = ArrayPool<byte>.Shared.Rent(bufSize);
                try
                {
                    int ra;
                    while ((ra = fa.Read(ba, 0, bufSize)) > 0)
                    {
                        var rb = 0;
                        while (rb < ra)
                        {
                            var n = fb.Read(bb, rb, ra - rb);
                            if (n == 0) return false;
                            rb += n;
                        }
                        for (var i = 0; i < ra; i++)
                            if (ba[i] != bb[i]) return false;
                    }
                    return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bb);
                    ArrayPool<byte>.Shared.Return(ba);
                }
            }
            catch { return false; }
        }

        // Create-time move replay: an untracked source path whose file ID
        // matches exactly one tracked row (same size+mtime, old source gone)
        // is a rename, not a new file. Replay as a destination File.Move plus
        // a state Delete+Upsert so a big rename costs one move instead of
        // delete+recopy (and instead of tripping the delete threshold).
        // Ambiguous or unsafe cases return false and the caller copies fresh.
        private async Task<bool> TryReplayMoveAsync(string f, string rel, FileSnapshot snap, string fileId, long ctime)
        {
            string? donorRel = await FindMoveDonorAsync(rel, snap, fileId);
            if (donorRel is null || donorRel == rel)
                return false;
        var oldDst = Path.Combine(_config.Destination, donorRel);
        var newDst = Path.Combine(_config.Destination, rel);
        bool oldDstExists;
        try
        {
            oldDstExists = File.Exists(PathUtil.EnsureExtended(oldDst));
            if (File.Exists(PathUtil.EnsureExtended(newDst))) return false;
        }
        catch { return false; }
        if (!oldDstExists)
        {
            // Stale donor row (dest manually deleted): drop it so it
            // cannot skew the delete-guard denominator, copy fresh.
            try { await _stateDb!.DeleteAsync(donorRel); } catch { }
            return false;
        }
        // No versioning/archive of oldDst: the bytes move with it, and
        // the new name's history starts here.
        try
        {
            var newDir = Path.GetDirectoryName(newDst);
            if (!string.IsNullOrEmpty(newDir) && !Directory.Exists(newDir))
                Directory.CreateDirectory(PathUtil.EnsureExtended(newDir));
            File.Move(PathUtil.EnsureExtended(oldDst), PathUtil.EnsureExtended(newDst));
        }
        catch (Exception ex) { _log.Debug("Move replay failed, copying: " + rel + " (" + ex.Message + ")"); return false; }
        try
        {
            await _stateDb!.DeleteAsync(donorRel);
            await _stateDb.UpsertAsync(rel, snap.Length, snap.LastWriteTimeUtcTicks, fileId, ctime);
        }
        catch (Exception ex) { _log.Debug("Move replay state update failed: " + rel + " (" + ex.Message + ")"); }
        _churn.ReportRename();
        _log.Info("Replayed move: " + donorRel + " -> " + rel + " [" + _config.Path + "]");
        return true;
        }

        private async Task<string?> FindMoveDonorAsync(string rel, FileSnapshot snap, string fileId)
        {
            IReadOnlyList<(string path, long size, long mtime)> donors;
            try { donors = await _stateDb!.FindByFileIdAsync(fileId); }
            catch (Exception ex) { _log.Debug("Move lookup failed, copying: " + rel + " (" + ex.Message + ")"); return null; }
            string? donorRel = null;
            foreach (var d in donors)
            {
                if (d.size == snap.Length && d.mtime == snap.LastWriteTimeUtcTicks) { donorRel = d.path; break; }
            }
            if (donorRel == null || string.Equals(donorRel, rel, StringComparison.OrdinalIgnoreCase)) return null;
            // Old source must be gone: still-present means a hardlink or a
            // copy sharing the ID space, not a move. Directories checked too:
            // a renamed-away file never leaves a directory behind.
            var oldSrc = Path.Combine(_config.Path, donorRel);
            try
            {
                if (File.Exists(oldSrc) || _directoryExists(oldSrc)) return null;
            }
            catch { return null; }
                return donorRel;
        }

        // Shared copy flow for InitialSyncAsync and ProcessEvent: version the
        // previous destination, copy, re-read the source, validate. Returns the
        // fresh snapshot on success, null on any failure (already logged with
        // the caller's labels, so log strings are unchanged by the sharing).
        private async Task<FileSnapshot?> ExecuteCopyAsync(
            FileActionArgs args,
            Func<FileActionArgs, CancellationToken, Task<ActionResult>> copy,
            string failLabel,
            string validationLabel,
            CancellationToken ct,
            Func<FileSnapshot, CancellationToken, Task>? pipelinedUpsert = null)
        {
            if (_churn.IsHeld())
            {
                _log.Debug("Spike hold active, skipping copy: " + args.ChangeEvent.FullPath);
                return null;
            }
            var src = args.ChangeEvent.FullPath;
            var dst = args.DestPath;
            if (!await ArchiveForCopyAsync(dst, ct))
                return null;

            // Pipelined mode: copy on this worker, complete (flush -> rename
            // -> validate -> upsert) on the completer thread. The upsert
            // delegate already ran when fresh returns non-null, so callers
            // skip their own upsert via UsePipelined below.
            if (UsePipelined(pipelinedUpsert))
                return await ExecutePipelinedAsync(args, pipelinedUpsert!, failLabel, validationLabel, ct);

            ActionResult result;
            try
            {
                result = await copy(args, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // Retryable failures surface here after the retry budget is
                // exhausted; keep the caller's original log label.
                _log.Error(failLabel + ": " + src + ": " + ex.Message);
                TicTackEventSource.Log.CopyFailed();
                return null;
            }
            if (!result.Success)
            {
                _log.Error(failLabel + ": " + src + ": " + result.ErrorMessage);
                TicTackEventSource.Log.CopyFailed();
                return null;
            }

            var (snap, valid) = await ValidateFreshCopyAsync(src, dst, result, args.SourceSnapshot, validationLabel);
            if (!valid)
                return null;
            return snap;
        }

        // Archive the previous destination version before overwriting. False = already logged.
        private async Task<bool> ArchiveForCopyAsync(string dst, CancellationToken ct)
        {
        try
        {
            var archiveResult = await _versioning.ArchivePreviousVersionAsync(dst, ct);
            if (!archiveResult.Success)
            {
                _log.Error("Versioning failed: " + dst + ": " + archiveResult.ErrorMessage);
                TicTackEventSource.Log.CopyFailed();
                return false;
            }
        }
        catch (Exception ex)
        {
            _log.Error("Versioning failed: " + dst, ex);
            TicTackEventSource.Log.CopyFailed();
            return false;
        }
            return true;
        }

        private bool TryStatSource(string path, out FileSnapshot snap) =>
            _sourceStat != null ? _sourceStat.TryStat(path, out snap) : FileSnapshot.TryRead(path, out snap);

        // Re-read the source after copy and validate. Null snap = already logged.
        private async Task<(FileSnapshot? snap, bool valid)> ValidateFreshCopyAsync(
            string src, string dst, ActionResult result, FileSnapshot? sourceSnapshot, string validationLabel)
        {
        if (!TryStatSource(src, out var freshSnapshot))
        {
            _log.Error(validationLabel + ": source disappeared: " + src);
            TicTackEventSource.Log.CopyFailed();
            return (null, false);
        }
        // Fast path: the copy loop already hashed the source bytes. Trusted only
        // when the source is byte-identical to the pre-copy snapshot (mid-copy
        // changes force fresh != pre and fall back to the double-read below).
        bool valid;
        if (result.SourceHash != null && sourceSnapshot.HasValue
            && freshSnapshot.Equals(sourceSnapshot.Value)
            && _validator is HashValidator hashValidator)
        {
            valid = await hashValidator.ValidateWithSourceHashAsync(dst, result.SourceHash, freshSnapshot);
        }
        else
        {
            valid = await _validator.ValidateAsync(src, dst, freshSnapshot);
        }
        if (!valid)
        {
            // Mid-copy source race, not corruption: truncation/append
            // converges on the next cycle, so no Error and no alert.
            var benign = ValidationAppendProof.Classify(src, dst, result.BytesCopied, freshSnapshot.Length);
            if (benign != null)
            {
                _log.Debug(validationLabel + " skipped (" + benign + ", will converge next cycle): " + src + " -> " + dst);
                return (null, false);
            }
            _log.Error(validationLabel + ": " + src + " -> " + dst);
            TicTackEventSource.Log.CopyFailed();
            return (null, false);
        }
        return (freshSnapshot, true);
        }

        private Task<ActionResult> CopyWithRetryAsync(FileActionArgs args, CancellationToken ct) =>
            _retry.ExecuteAsync(async () =>
            {
                var copyResult = await _copyAction.ExecuteAsync(args, ct);
                if (!copyResult.Success && copyResult.Retryable)
                    throw new IOException(copyResult.ErrorMessage);
                return copyResult;
            }, ct);

        private bool UsePipelined(Func<FileSnapshot, CancellationToken, Task>? upsert) =>
            upsert != null && _completer != null && _copyAction is CopyAction;

        private async Task<FileSnapshot?> ExecutePipelinedAsync(
            FileActionArgs args,
            Func<FileSnapshot, CancellationToken, Task> upsert,
            string failLabel,
            string validationLabel,
            CancellationToken ct)
        {
            var src = args.ChangeEvent.FullPath;
            TempCopyResult tmp;
            try
            {
                tmp = await CopyTempWithRetryAsync(args, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Error(failLabel + ": " + src + ": " + ex.Message);
                TicTackEventSource.Log.CopyFailed();
                return null;
            }
            if (!tmp.Success)
            {
                _log.Error(failLabel + ": " + src + ": " + tmp.ErrorMessage);
                TicTackEventSource.Log.CopyFailed();
                return null;
            }
            try
            {
                return await _completer!.EnqueueAsync(args, tmp, failLabel, validationLabel, upsert, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Error(failLabel + ": " + src + ": " + ex.Message);
                TicTackEventSource.Log.CopyFailed();
                return null;
            }
        }

        private Task<TempCopyResult> CopyTempWithRetryAsync(FileActionArgs args, CancellationToken ct) =>
            _retry.ExecuteAsync(async () =>
            {
                var tmp = await ((CopyAction)_copyAction).CopyToTempAsync(args, ct);
                if (!tmp.Success && tmp.Retryable)
                    throw new IOException(tmp.ErrorMessage);
                return tmp;
            }, ct);

        private async Task WaitForSignal(CancellationToken token)
        {
            try { await _signal.WaitAsync(token); }
            catch (OperationCanceledException) { }
        }

        private async Task ProcessEvent(FileChangedEventArgs e, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                if (_filter != null && !_filter.ShouldProcess(e.FullPath)) return;
                if (!_driveReady(_config.Destination))
                {
                    _log.Warn("Destination drive is not ready, event blocked: " + e.FullPath);
                    return;
                }

                var args = new FileActionArgs(e, _config.Path, _config.Destination);

                switch (e.ChangeType)
                {
                    case ChangeType.Deleted:
                        await HandleDeletedAsync(e, args.DestPath, ct);
                        break;

                    case ChangeType.Renamed:
                        await HandleRenamedAsync(e, args, ct);
                        break;

                    case ChangeType.Created:
                    case ChangeType.Modified:
                        await HandleCreatedOrModifiedAsync(e, args, ct);
                        break;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.Error("Processing " + e.FullPath, ex);
            }
        }

        private async Task HandleDeletedAsync(FileChangedEventArgs e, string destPath, CancellationToken ct)
        {
                    if (!_directoryExists(_config.Path))
                    {
                        _log.Warn("Source folder missing, deletion blocked: " + e.FullPath);
                        return;
                    }
                    var delRel = PathUtil.Relative(e.FullPath, _config.Path);
                    long size = 0;
                    if (_stateDb != null)
                    {
                        try { size = await _stateDb.GetSizeAsync(delRel) ?? 0; }
                        catch (Exception ex) { _log.Warn("StateDb size lookup failed, using destination size: " + ex.Message); }
                    }
                    _deletions.Add(new DeletionGuard.PendingDeletion { Path = e.FullPath, DestPath = destPath, SizeBytes = size });
            return;
        }

        private async Task HandleRenamedAsync(FileChangedEventArgs e, FileActionArgs args, CancellationToken ct)
        {
                    await _deletions.FlushAsync(ct);
                    if (args.OldDestPath != null && (File.Exists(args.OldDestPath) || _directoryExists(args.OldDestPath)))
                    {
                        await _retry.ExecuteAsync(async () =>
                        {
                            var renameResult = await _renameAction.ExecuteAsync(args, ct);
                            if (!renameResult.Success && renameResult.Retryable)
                                throw new IOException(renameResult.ErrorMessage);
                            return renameResult;
                        }, ct);
                    }
                    if (_stateDb != null)
                    {
                        var oldRel = PathUtil.Relative(e.OldFullPath!, _config.Path);
                        var newRel = PathUtil.Relative(e.FullPath, _config.Path);
                        if (_directoryExists(e.FullPath))
                        {
                            await _stateDb.DeleteAsync(oldRel);
                            await _stateDb.UpdatePrefixAsync(oldRel, newRel);
                        }
                        else
                        {
                            await _stateDb.DeleteAsync(oldRel);
                            try
                            {
                                if (TryStatSource(e.FullPath, out var rSnap))
                                {
                                    await _stateDb.UpsertAsync(newRel, rSnap.Length, rSnap.LastWriteTimeUtcTicks);
                                    // Identity follows the rename: capture
                                    // lazily, never fail the rename for it.
                                    try
                                    {
                                        if (_sourceStat == null && FileIdentity.TryGet(e.FullPath, out var rid, out var rctime) && rid != null)
                                            await _stateDb.UpdateIdentityAsync(newRel, rid, rctime);
                                    }
                                    catch (Exception ex) { _log.Debug("Rename identity capture skipped: " + ex.Message); }
                                }
                            }
                            catch (FileNotFoundException) { }
                            catch (DirectoryNotFoundException) { }
                        }
                    }
                    _log.Debug("Renamed: " + e.OldFullPath + " -> " + e.FullPath);
        }

        private Func<FileSnapshot, CancellationToken, Task> BuildSingleUpsert(FileChangedEventArgs e)
        {
            return async (snap, _) =>
            {
                    if (_stateDb != null)
                    {
                        try
                            {
                                var rel = PathUtil.Relative(e.FullPath, _config.Path);
                                string? fid = null;
                                long fctime = 0;
                                try
                                {
                                    if (FileIdentity.TryGet(e.FullPath, out var sid, out var sct)) { fid = sid; fctime = sct; }
                                }
                                catch { }
                                await _stateDb.UpsertAsync(rel, snap.Length, snap.LastWriteTimeUtcTicks, fid, fctime);
                            }
                            catch (Exception ex) { _log.Debug("StateDb update skipped: " + ex.Message); }
                        }
            };
        }

        private async Task UpsertFreshStateAsync(FileChangedEventArgs e, FileSnapshot freshSnapshot, CancellationToken ct,
            Func<FileSnapshot, CancellationToken, Task> singleUpsert)
        {
                    if (!UsePipelined(singleUpsert) && _stateDb != null)
                    {
                        try
                        {
                            var rel = PathUtil.Relative(e.FullPath, _config.Path);
                            string? fid = null;
                            long fctime = 0;
                            try
                            {
                                if (FileIdentity.TryGet(e.FullPath, out var eid, out var ect)) { fid = eid; fctime = ect; }
                            }
                            catch { }
                            await _stateDb.UpsertAsync(rel, freshSnapshot.Length, freshSnapshot.LastWriteTimeUtcTicks, fid, fctime);
                        }
                        catch (Exception ex) { _log.Debug("StateDb update skipped: " + ex.Message); }
                    }
        }

        private async Task HandleCreatedOrModifiedAsync(FileChangedEventArgs e, FileActionArgs args, CancellationToken ct)
        {
                    await _deletions.FlushAsync(ct);
                    if (_sourceStat == null && !File.Exists(e.FullPath))
                    {
                        if (_directoryExists(e.FullPath))
                            return;
                        if (File.Exists(args.DestPath))
                        {
                            // Route through TrackedDeleter so the state row is
                            // removed too; a stale row inflates CountAsync and
                            // skews the percent delete guard's denominator.
                            await _deleter.DeleteAsync(e.FullPath, args.DestPath, PathUtil.Relative(e.FullPath, _config.Path), "Deletion failed", ct);
                        }
                        return;
                    }
                    if (!TryStatSource(e.FullPath, out var sourceSnapshot))
                    {
                        _log.Warn("Source unreadable, copy skipped: " + e.FullPath);
                        return;
                    }
                    args = new FileActionArgs(e, _config.Path, _config.Destination, sourceSnapshot);
                    // Event-time move replay: same create-time rule as the
                    // scan path, before the comparer burns two full reads.
                    if (_sourceStat == null && _stateDb != null && !File.Exists(args.DestPath)
                        && FileIdentity.TryGet(e.FullPath, out var emoveId, out var emoveCtime) && emoveId != null
                        && await TryReplayMoveAsync(e.FullPath, PathUtil.Relative(e.FullPath, _config.Path), sourceSnapshot, emoveId, emoveCtime))
                        return;
                    if (_comparer.AreEqual(e.FullPath, args.DestPath, sourceSnapshot)) return;

                    // Pipelined upsert: mirrors the single-row update
                    // below; the completer runs it after durable rename.
            var singleUpsert = BuildSingleUpsert(e);
                    var fresh = await ExecuteCopyAsync(args,
                        CopyWithRetryAsync,
                        "Copy failed", "Validation FAILED", ct, singleUpsert);
                    if (fresh == null) return;
                    _churn.ReportCopy(fresh.Value.Length);
                    var freshSnapshot = fresh.Value;
            await UpsertFreshStateAsync(e, freshSnapshot, ct, singleUpsert);
        }

        public async Task StopAsync()
        {
            if (_disposed) return;
            _started = false;
            if (_cts != null) _cts.Cancel();
            _monitor.Changed -= OnChanged;
            if (_monitorErrorHandler != null)
            {
                _monitor.Error -= _monitorErrorHandler;
                _monitorErrorHandler = null;
            }
            if (_monitorGapHandler != null && _monitor is IGapSource gap)
            {
                gap.GapDetected -= _monitorGapHandler;
                _monitorGapHandler = null;
            }
            _monitor.Stop();
            _startRetryTimer?.Dispose();
            DisarmLockReacquireTimer();
            _deferredCheckTimer?.Dispose();
            _parityTimer?.Dispose();

            var tasks = new List<Task>();
            if (_processor != null) tasks.Add(_processor);
            if (_initialSync != null) tasks.Add(_initialSync);
            // Abandon queued completions first: orphan tmps go to PowerGuard,
            // and outstanding funnels release via the cancellation above.
            // Completed-then-upserted items keep the crash invariant even here.
            _completer?.Complete();
            if (_completer != null) tasks.Add(_completer.LoopTask);
            lock (_taskLock) tasks.AddRange(_deferredTasks);
            try { await Task.WhenAll(tasks); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log.Error("Pipeline shutdown worker failed [" + _config.Path + "]", ex); }
        }

        public void Stop()
        {
            StopAsync().GetAwaiter().GetResult();
        }

        public string SourcePath => _config.Path;

        // Watchdog probe (stall-while-alive): null = healthy, otherwise a
        // one-line fault for the log + alert_path. Idle (empty queue) is
        // healthy — zero-CPU idle means silence, not stall. Debounced-only
        // backlog is healthy too: nothing is overdue until its time comes.
        // Pure logic lives in EvaluateHealth (directly testable); this
        // gathers live state.
        public string? CheckHealth(TimeSpan stallAfter)
        {
            if (_disposed || _cts == null) return null;
            Exception? processorError = null;
            if (_processor != null && _processor.IsFaulted)
                processorError = _processor.Exception;
            return EvaluateHealth(_pendingEvents.Count, _lastProgressUtc,
                DateTime.UtcNow, stallAfter, processorError);
        }

        internal static string? EvaluateHealth(int pendingCount, DateTime lastProgressUtc,
            DateTime now, TimeSpan stallAfter, Exception? processorError)
        {
            if (processorError != null)
                return "processor task faulted: " + processorError.GetBaseException().Message;
            if (pendingCount > 0 && now - lastProgressUtc > stallAfter)
                return "no progress for " + (now - lastProgressUtc).TotalMinutes.ToString("F0", CultureInfo.InvariantCulture)
                    + " min with " + pendingCount + " queued events";
            return null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            Stop();
            _disposed = true;
            if (_startRetryTimer != null) _startRetryTimer.Dispose();
            DisarmLockReacquireTimer();
            if (_deferredCheckTimer != null) _deferredCheckTimer.Dispose();
            if (_parityTimer != null) _parityTimer.Dispose();
            if (_cts != null) _cts.Dispose();
            _signal.Dispose();
            _queueCounter?.Dispose();
            _holdCounter?.Dispose();
            _monitor.Dispose();
            if (_stateDb != null) _stateDb.Dispose();
            if (_verifyStore != null) _verifyStore.Dispose();
            _deferred.Dispose();
            if (_lock != null) _lock.Dispose();
        }

        private void QueueParityCheck()
        {
            if (_disposed || _cts == null || _cts.IsCancellationRequested) return;
            _parityRequested = true;
            _signal.Release();
        }

        // One-shot deadline timer: fires once at the next hold expiry or
        // due daily warning, then re-arms. Nothing pending means disarmed —
        // zero wake-ups, zero scans, zero disk writes while waiting.
        // minDelay floors the re-arm so a failed attempt (e.g. the exclusive
        // sweep could not get the lock) cannot re-arm at zero and spin.
        private void ArmDeferredCheckTimer(TimeSpan minDelay = default)
        {
            lock (_taskLock)
            {
                if (_disposed || _cts == null || _cts.IsCancellationRequested) return;
                DateTime? due;
                try { due = _deferred.NextDueUtc(); }
                catch { return; }
                if (due == null)
                {
                    try { _deferredCheckTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                    return;
                }
                var delay = ClampReArmDelay(due.Value, DateTime.UtcNow, minDelay);
                if (_deferredCheckTimer == null)
                    _deferredCheckTimer = new Timer(_ => CheckDeferredDeletions(), null, delay, Timeout.InfiniteTimeSpan);
                else
                {
                    try { _deferredCheckTimer.Change(delay, Timeout.InfiniteTimeSpan); } catch { }
                }
            }
        }

        // Re-arm floor: a past-due deadline with no progress (minDelay > 0)
        // must not return zero, or the timer fires immediately in a loop.
        internal static TimeSpan ClampReArmDelay(DateTime due, DateTime now, TimeSpan minDelay)
        {
            var delay = due - now;
            if (delay < minDelay) delay = minDelay;
            return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
        }

        private void CheckDeferredDeletions()
        {
            lock (_taskLock)
            {
                if (_disposed || _cts == null || _cts.IsCancellationRequested) return;
                var task = Task.Run(async () =>
                {
                    var progressed = true;
                    try { progressed = await CheckDeferredDeletionsAsync(); }
                    catch (Exception ex) { _log.Error("Deferred deletion check failed [" + _config.Path + "]", ex); }
                    // No progress (lock held elsewhere / churn hold) must not
                    // re-arm at zero: the due deadline is still in the past and
                    // would fire again immediately, spinning this timer.
                    finally { ArmDeferredCheckTimer(progressed ? TimeSpan.Zero : DeferredRetryBackoff); }
                });
                _deferredTasks.Add(task);
            }
        }

        // Destructive sweeps (parity deletes, deferred flush) run under a
        // brief exclusive lock: drop our shared roster, take exclusive
        // fail-fast (no retry — the next cycle retries), work, then fall
        // back to shared. Skips the sweep when exclusivity is unavailable.
        private async Task WithExclusiveLockAsync(Func<Task> work)
        {
            // Re-entrancy guard: the 3 sweep call sites share one _lock
            // field, so a second entry would crossed-dispose the in-flight
            // exclusive. Best-effort skip; the next cycle retries.
            if (Interlocked.Exchange(ref _welRunning, 1) != 0)
            {
                _log.Debug("Exclusive sweep already running, skipping re-entrant entry");
                return;
            }
            try
            {
                var gate = _sweepGates.GetOrAdd(SweepGateKey(_config.Destination), _ => new SemaphoreSlim(1, 1));
                if (!await gate.WaitAsync(0).ConfigureAwait(false))
                {
                    _log.Debug("Exclusive sweep already running for destination, skipping: " + _config.Destination);
                    return;
                }
                try { await WithExclusiveLockCoreAsync(work); }
                finally { try { gate.Release(); } catch { } }
            }
            finally
            {
                Interlocked.Exchange(ref _welRunning, 0);
            }
        }

        private async Task WithExclusiveLockCoreAsync(Func<Task> work)
        {
            var path = Path.Combine(_config.Destination, ".tictack.lock");
            try
            {
                _lock?.Dispose();
                _lock = null;
                _lock = new SrcLock(path, _log, null, mode: LockMode.Exclusive, quietFailure: true);
                if (!_lock.IsHeld)
                {
                    var who = _lock.BlockerSummary.Length > 0 ? _lock.BlockerSummary : "unknown";
                    if (_lock.AllBlockersSelf())
                        _log.Debug("Exclusive lock held by sibling pipeline (same process), skipping destructive sweep: " + who);
                    else
                        _log.Warn("Exclusive lock unavailable (held by: " + who + "), skipping destructive sweep");
                    return;
                }
                await work();
            }
            finally
            {
                _lock?.Dispose();
                _lock = null;
                _lock = new SrcLock(path, _log, _lockTimeout, mode: LockMode.Shared);
                if (!_lock.IsHeld)
                {
                    _log.Error("Shared lock re-acquire failed after exclusive sweep");
                    _lock.Dispose();
                    _lock = null;
                    ArmLockReacquireTimer();
                }
                else DisarmLockReacquireTimer();
            }
        }

        // Degraded mode: the exclusive sweep dropped our shared roster and
        // could not get it back. Retry on a timer with a standing Warn
        // until held, instead of running silent lockless after one Error.
        private void ArmLockReacquireTimer()
        {
            lock (_taskLock)
            {
                if (_disposed || _cts == null || _cts.IsCancellationRequested) return;
                if (_lockReacquireTimer != null) return;
                _lockReacquireTimer = new Timer(_ => TryReacquireSharedLock(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
            }
        }

        private void TryReacquireSharedLock()
        {
            if (_disposed || _cts == null || _cts.IsCancellationRequested) return;
            if (_lock != null) { DisarmLockReacquireTimer(); return; }
            var path = Path.Combine(_config.Destination, ".tictack.lock");
            SrcLock? candidate = null;
            try { candidate = new SrcLock(path, _log, _lockTimeout, mode: LockMode.Shared); }
            catch (Exception ex) { _log.Debug("Shared lock re-acquire attempt failed: " + ex.Message); return; }
            if (candidate.IsHeld)
            {
                _lock = candidate;
                DisarmLockReacquireTimer();
                _log.Warn("Shared lock re-acquired after exclusive sweep");
            }
            else
            {
                var who = candidate.BlockerSummary.Length > 0 ? candidate.BlockerSummary : "unknown";
                candidate.Dispose();
                _log.Warn("Shared lock still unavailable (held by: " + who + "), running unprotected; will retry");
            }
        }

        private void DisarmLockReacquireTimer()
        {
            lock (_taskLock)
            {
                try { _lockReacquireTimer?.Dispose(); } catch { }
                _lockReacquireTimer = null;
            }
        }

        // Expiry drains in bounded 500-path chunks so a 2M-file hold never
        // materializes a second in-memory list; warnings are metadata-only.
        // Returns false when nothing could be done (exclusive lock held, or a
        // churn hold is active) so the caller can back off instead of hot-loop.
        private async Task<bool> CheckDeferredDeletionsAsync()
        {
            _deferred.CheckWarnings();
            if (_churn.IsHeld())
            {
                _log.Debug("Spike hold active, deferred drain paused");
                return false;
            }
            var (ran, total, cancelled) = await DrainExpiredAsync();
            if (!ran) return false;
            if (total > 0)
                _log.Warn("Deferred deletion: proceeding with " + total + " files");
            else if (cancelled > 0)
                _log.Info("Deferred deletion: cancelled, files reappeared");
            return true;
        }

        // On-demand expiry drain for --deferred-approve: same bounded
        // 500-path chunks as the timer path, minus warnings. Returns
        // whether the exclusive sweep ran (false = lock held elsewhere).
        // Two-phase: TakeExpiredChunk claims, dest deletes run, then
        // ConfirmClaimed sweeps only successes. Failed deletes stay claimed
        // for the next drain to retry (also fixes the old behavior where a
        // failed delete was already forgotten by the hold store).
        internal async Task<(bool ran, int proceeded, int cancelled)> DrainExpiredAsync()
        {
            var total = 0;
            var cancelled = 0;
            var ran = false;
            await WithExclusiveLockAsync(async () =>
            {
                ran = true;
                while (true)
                {
                    var chunk = _deferred.TakeExpiredChunk(500);
                    cancelled += chunk.Cancelled;
                    if (chunk.Files.Count == 0 && chunk.Cancelled == 0) break;
                    var confirmed = new List<string>(chunk.Files.Count + chunk.CancelledPaths.Count);
                    confirmed.AddRange(chunk.CancelledPaths);
                    var failed = false;
                    foreach (var f in chunk.Files)
                    {
                        var rel = PathUtil.Relative(f, _config.Path);
                        var destPath = Path.Combine(_config.Destination, rel);
                        if (await _deleter.DeleteAsync(f, destPath, rel, "Deferred deletion failed", CancellationToken.None))
                        {
                            confirmed.Add(f);
                            total++;
                        }
                        else
                        {
                            failed = true;
                        }
                    }
                    if (confirmed.Count > 0)
                        _deferred.ConfirmClaimed(confirmed);
                    // A failed delete stays claimed for the next drain.
                    // Break instead of re-claiming in this pass: re-taking
                    // would return the same failed rows immediately and spin.
                    if (failed) break;
                    if (chunk.Files.Count == 0) break;
                }
            });
            return (ran, total, cancelled);
        }

        private sealed class ScanScope
        {
            private readonly SyncPipeline _p;
            internal readonly string Reason;
            internal readonly DateTime ScanStart;
            internal DirSyncBatcher? DirBatch;
            internal readonly ConcurrentDictionary<string, byte> SourcePaths = new(StringComparer.OrdinalIgnoreCase);
            internal readonly object StateLock = new();
            internal readonly List<(string path, long size, long mtime, string? fileId, long ctime, string? hash)> Pending = new();
            internal long Scanned, Copied, Moved, Skipped;
            internal int ScanFailed;
            // Bounded: first few failed rels for the summary line. The
            // full paths already sit on the per-file Error lines above
            // it; this is the at-a-glance list. Reuses StateLock (same
            // contention domain as Pending, no new lock object).
            internal readonly List<string> FailedRels = new();
            internal void RecordFailed(string rel)
            {
                lock (StateLock) { if (FailedRels.Count < 5) FailedRels.Add(rel); }
            }
            internal ScanScope(SyncPipeline p, string reason, DateTime scanStart) { _p = p; Reason = reason; ScanStart = scanStart; }

            internal async Task FlushStateAsync()
            {
                if (_p._stateDb == null || Pending.Count == 0) return;
                List<(string path, long size, long mtime, string? fileId, long ctime, string? hash)> snap;
                lock (StateLock)
                {
                    try
                    {
                        // Crash invariant: directory entries durable BEFORE
                        // state claims the files copied. A failed dir fsync
                        // drops the batch (next run re-copies, safe) instead
                        // of upserting ahead of durability (divergence).
                        if (DirBatch != null && !DirBatch.FlushAll(_p._log))
                        {
                            Interlocked.Exchange(ref ScanFailed, 1);
                            _p._log.Warn("Directory fsync failed, state batch dropped (will re-copy): " + _p._config.Path);
                            Pending.Clear();
                            return;
                        }
                        snap = Pending.ToList();
                        Pending.Clear();
                    }
                    catch (Exception ex) { _p._log.Debug("StateDb batch upsert failed: " + ex.Message); return; }
                }
                try { await _p._stateDb.UpsertBatchAsync(snap).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    _p._log.Debug("StateDb batch upsert failed: " + ex.Message);
                    lock (StateLock) { Pending.InsertRange(0, snap); }
                }
            }

            internal bool TryBeginFile(string f, string rel, out FileSnapshot snap, out string dst)
            {
                var n = Interlocked.Increment(ref Scanned);
                if (n % 1000 == 0)
                    _p._log.Debug($"{Reason} progress: {n} scanned, {Interlocked.Read(ref Copied)} copied, {Interlocked.Read(ref Skipped)} skipped ({(DateTime.UtcNow - ScanStart).TotalSeconds:F0}s): " + _p._config.Path);
                if (!_p.TryStatSource(f, out var s))
                {
                    Interlocked.Exchange(ref ScanFailed, 1);
                    RecordFailed(rel);
                    snap = default;
                    dst = "";
                    return false;
                }
                SourcePaths.TryAdd(rel, 0);
                dst = Path.Combine(_p._config.Destination, rel);
                if (!_p._driveReady(_p._config.Destination))
                {
                    _p._log.Warn("Destination drive is not ready, initial copy blocked: " + f);
                    RecordFailed(rel);
                    snap = default;
                    dst = "";
                    return false;
                }
                snap = s;
                return true;
            }

            internal bool ShouldSkipFile(string f, string rel, string dst, FileSnapshot snap, IDictionary<string, (long size, long mtime)> states, out bool verifyFailed, out bool unchanged)
            {
                unchanged = states.TryGetValue(rel, out var s)
                    && s.size == snap.Length
                    && s.mtime == snap.LastWriteTimeUtcTicks;
                if (unchanged && _p._comparer.RequiresContentRead && File.Exists(dst) && !_p.FullVerifyDue())
                {
                    // State hit under a content comparer: skip without
                    // re-hashing (comparer would re-read both files).
                    Interlocked.Increment(ref Skipped);
                    verifyFailed = false;
                    return true;
                }
                // Full-verify run under a metadata comparer: byte-compare
                // once; a mismatch copies below WITHOUT consulting the
                // comparer (it would size-match and hide the corruption).
                verifyFailed = unchanged && _p.FullVerifyDue() && File.Exists(dst) && !SyncPipeline.ContentEqual(f, dst);
                if (unchanged && _p.FullVerifyDue() && File.Exists(dst) && !verifyFailed)
                {
                    Interlocked.Increment(ref Skipped);
                    return true;
                }
                return false;
            }

            internal async Task CopyScanFileAsync(string f, string rel, string dst, FileSnapshot snap, bool verifyFailed, CancellationToken token)
            {
                if (!verifyFailed && _p._comparer.AreEqual(f, dst, snap))
                {
                    Interlocked.Increment(ref Skipped);
                    return;
                }
                var e = new FileChangedEventArgs(ChangeType.Created, f);
                var args = new FileActionArgs(e, _p._config.Path, _p._config.Destination, snap);
                // Pipelined upsert: the completer owns the batch add
                // (plus the 500-file FlushState) under the same lock,
                // so the checkpoint cadence is unchanged.
                Func<FileSnapshot, CancellationToken, Task> batchUpsert = async (s, _) =>
                {
                    if (_p._stateDb == null) return;
                    // Lazy identity: captured after the durable rename
                    // the completer just performed, outside the gate.
                    string? fid = null;
                    long fctime = 0;
                    try
                    {
                        if (FileIdentity.TryGet(f, out var bid, out var bct)) { fid = bid; fctime = bct; }
                    }
                    catch { }
                    bool needFlushA;
                    lock (StateLock)
                    {
                        Pending.Add((rel, s.Length, s.LastWriteTimeUtcTicks, fid, fctime, null));
                        needFlushA = Pending.Count >= 500;
                    }
                    if (needFlushA)
                        await FlushStateAsync().ConfigureAwait(false);
                };
                var fresh = await _p.ExecuteCopyAsync(args,
                    _p.CopyWithRetryAsync,
                    Reason + " failed", Reason + " validation FAILED", token, batchUpsert);
                if (fresh == null) { RecordFailed(rel); return; }
                _p._churn.ReportCopy(fresh.Value.Length);
                if (!_p.UsePipelined(batchUpsert) && _p._stateDb != null)
                {
                    string? nfid = null;
                    long nfctime = 0;
                    try
                    {
                        if (FileIdentity.TryGet(f, out var nid, out var nct)) { nfid = nid; nfctime = nct; }
                    }
                    catch { }
                    bool needFlushB;
                    lock (StateLock)
                    {
                        Pending.Add((rel, fresh.Value.Length, fresh.Value.LastWriteTimeUtcTicks, nfid, nfctime, null));
                        needFlushB = Pending.Count >= 500;
                    }
                    if (needFlushB)
                        await FlushStateAsync().ConfigureAwait(false);
                }
                Interlocked.Increment(ref Copied);
            }

            internal async Task ProcessChunkAsync(List<(string f, string rel)> batch, ParallelOptions options)
            {
                _p._cts!.Token.ThrowIfCancellationRequested();
                IDictionary<string, (long size, long mtime)> states = new Dictionary<string, (long size, long mtime)>(StringComparer.OrdinalIgnoreCase);
                if (_p._stateDb != null)
                {
                    try { states = await _p._stateDb.GetStatesAsync(batch.Select(x => x.rel)); }
                    catch (Exception ex) { _p._log.Debug("StateDb bulk lookup failed, copying: " + ex.Message); }
                }
                await Parallel.ForEachAsync(batch, options, async (item, token) => await ProcessFileAsync(item, states, token));
            }

            internal async Task ProcessFileAsync((string f, string rel) item, IDictionary<string, (long size, long mtime)> states, CancellationToken token)
            {
                var (f, rel) = item;
                try
                {
                    if (!TryBeginFile(f, rel, out var snap, out var dst)) return;
                    if (ShouldSkipFile(f, rel, dst, snap, states, out var verifyFailed, out var unchanged)) return;
                    // Create-time move replay: an untracked path whose file ID
                    // matches one tracked row is a rename, not a new file.
                    if (!unchanged && _p._stateDb != null && FileIdentity.TryGet(f, out var moveId, out var moveCtime)
                        && moveId != null
                        && await _p.TryReplayMoveAsync(f, rel, snap, moveId, moveCtime))
                    {
                        Interlocked.Increment(ref Moved);
                        return;
                    }
                    await CopyScanFileAsync(f, rel, dst, snap, verifyFailed, token);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Interlocked.Exchange(ref ScanFailed, 1);
                    RecordFailed(rel);
                    _p._log.Error(Reason + " failed: " + f, ex);
                }
            }
        }

        private (IEnumerable<string> files, ParallelOptions options) PrepareScanFiles()
        {
            var files = _enumerateFiles(_config.Path, SearchOption.AllDirectories)
                .Where(f => _filter == null || _filter.ShouldProcess(f));
            var options = new ParallelOptions
            {
                CancellationToken = _cts!.Token,
                MaxDegreeOfParallelism = Math.Max(1, _config.Sync != null ? _config.Sync.InitialSyncWorkers : 2)
            };
            return (files, options);
        }

        private async Task DrainScanFilesAsync(ScanScope st, IEnumerable<string> files, ParallelOptions options)
        {
            // Chunked bulk-fetch: state rows for a bounded file chunk are
            // read with a few IN-queries under one gate hold instead of one
            // point lookup per file. Memory stays bounded (chunk-sized list
            // plus dict); a failed fetch degrades to copy-everything.
            var chunk = new List<(string f, string rel)>(2000);
            foreach (var path in files)
            {
                chunk.Add((path, PathUtil.Relative(path, _config.Path)));
                if (chunk.Count < 2000) continue;
                if (!CheckBatchFit(st, chunk)) return;
                await st.ProcessChunkAsync(chunk, options);
                chunk.Clear();
            }
            if (chunk.Count > 0 && CheckBatchFit(st, chunk))
                await st.ProcessChunkAsync(chunk, options);
        }

        private bool CheckBatchFit(ScanScope st, List<(string f, string rel)> batch)
        {
            long minFree = DiskSpaceGuard.GbToBytes(_config.Sync?.MinFreeGb);
            bool strict = _config.Sync?.StrictFitCheck ?? false;
            if (!DiskSpaceGuard.TryGetAvailableBytes(_config.Destination, out var avail)) return true;

            long delta = 0;
            foreach (var (f, rel) in batch)
            {
                if (_filter != null && !_filter.ShouldProcess(f)) continue;
                if (!TryStatSource(f, out var snap)) continue;
                var dst = Path.Combine(_config.Destination, rel);
                long dstLen = 0;
                try { if (File.Exists(dst)) dstLen = new FileInfo(dst).Length; } catch { }
                if (snap.Length > dstLen)
                    delta += snap.Length - dstLen;
            }
            if (avail >= delta + minFree) return true;

            var msg = $"Destination '{_config.Destination}' has {avail / (1024.0 * 1024 * 1024):F2} GiB free, insufficient for {delta / (1024.0 * 1024 * 1024):F2} GiB batch delta.";
            if (strict)
            {
                _log.Error(msg + " Aborting scan under strict_fit_check.");
                Interlocked.Exchange(ref st.ScanFailed, 1);
                return false;
            }
            _log.Warn(msg);
            return true;
        }

        private async Task<bool> FinishScanAsync(ScanScope st)
        {
            await st.FlushStateAsync().ConfigureAwait(false);
            if (st.ScanFailed != 0)
            {
                _log.Warn("Initial source scan incomplete, parity cleanup blocked: " + _config.Path);
                return false;
            }
            await WithExclusiveLockAsync(async () =>
            {
                await _parityScanner.EnforceAsync(new HashSet<string>(st.SourcePaths.Keys, StringComparer.OrdinalIgnoreCase), _cts!.Token);
                await _scrubber.RunAsync(_cts!.Token);
            });
            // A full scan just completed: arm the anomaly brake (and
            // re-arm after a ResetState disarm).
            _churnArmed = true;
            // Successful scan + parity: stamp the full-verify cadence.
            // Never fails the sync if the store is unavailable — but a
            // failed stamp re-runs the full check every scan, so say so.
            if (_verifyStore != null)
            {
                try { _verifyStore.SetLastRun(_verifyKey, DateTime.UtcNow); }
                catch (Exception ex) { _log.Debug("Full-verify stamp failed, rechecking next scan: " + ex.Message); }
            }
            await RunRestoreVerifyAsync(_cts!.Token);
            return true;
        }

        private void InitCompleter(IFileAction copyAction, IValidator validator, ILogger log)
        {
        if (copyAction is CopyAction copy && validator is HashValidator) copy.ComputeSourceHash = true;
        // Pipelined completion: the completer owns flush -> rename ->
        // validate -> upsert on one thread; workers only copy. Capacity
        // is derived from the worker count (2x) for backpressure. Test
        // wrappers (RecordingAction) stay inline — same fallback shape
        // as the hash flag above.
        _completer = _config.Sync != null
            && string.Equals(_config.Sync.CompleteMode, "pipelined", StringComparison.OrdinalIgnoreCase)
            && copyAction is CopyAction realCopy
            ? new FileCompleter(realCopy, validator, log, 2 * Math.Max(1, _config.Sync.InitialSyncWorkers))
            : null;
        // Capture the queue itself, not `this`: a constructor that throws
        // after this point would otherwise leak the whole pipeline through
        // the static EventSource's counter callback.
        var pendingEvents = _pendingEvents;
        _queueCounter = TicTackEventSource.Log.RegisterQueueCounter(_config.Path, () => pendingEvents.Count);
        }

        private void InitSyncState(string[]? autoExcludePrefixes, string? deferredDir, string? deferredFilePrefix, ILogger log)
        {
        var filters = new List<IFileFilter>();
        if (_config.Filter != null && _config.Filter.Exclude != null && _config.Filter.Exclude.Count > 0)
            filters.Add(new PatternFilter(_config.Filter.Exclude.ToArray()));
        if (autoExcludePrefixes != null && autoExcludePrefixes.Length > 0)
            filters.Add(new PathPrefixFilter(autoExcludePrefixes));
        long? maxSize = _config.Filter != null ? Config.ParseFileSizeLimit(_config.Filter.MaxFileSizeMb) : null;
        if (maxSize.HasValue && maxSize.Value > 0)
            filters.Add(new SizeFilter(maxSize.Value));
        _filter = filters.Count > 0 ? new CompositeFilter(filters) : null;
        _deleter = new TrackedDeleter(_deletion, _stateDb, _log);
        _parityScanner = new ParityScanner(_config, _filter, _directoryExists, _enumerateFiles, _enumerateDirectories, _deleter, _log);
        // Anomaly brake: feeds on copies/deletes/renames, freezes all
        // three funnels on trip. Disarmed until the first full scan
        // completes (ResetState disarms again); the marker file is the
        // human clear switch. Exempt while disarmed or initial sync runs.
        var syncCfg = _config.Sync;
        _churnArmed = false;
        _churn = new ChurnMonitor(Path.Combine(_config.Destination, ".tictack-churn-hold"),
            TimeSpan.FromMinutes(syncCfg != null && syncCfg.SpikeWindowMinutes > 0 ? syncCfg.SpikeWindowMinutes : 60),
            (long)((syncCfg != null && syncCfg.SpikeBytesGb > 0 ? syncCfg.SpikeBytesGb : 100) * 1024L * 1024L * 1024L),
            syncCfg != null && syncCfg.SpikeFiles > 0 ? syncCfg.SpikeFiles : 50000,
            syncCfg != null && syncCfg.SpikeRenames > 0 ? syncCfg.SpikeRenames : 10000,
            _log, null,
            () => !_churnArmed || (_initialSync != null && !_initialSync.IsCompleted));
        _deletions = new DeletionGuard(_config, _stateDb, _deleter, _deferred, log, () => ArmDeferredCheckTimer(), _churn);
        }

        private void InitVerifyStore(ILogger log)
        {
        var syncCfg = _config.Sync;
        _verifyKey = "fullverify-" + SourceLeaf(_config).ToLowerInvariant() + "-" + DeferredDeletion.StableHash(_config.Path);
        _restoreKey = "restore-" + SourceLeaf(_config).ToLowerInvariant() + "-" + DeferredDeletion.StableHash(_config.Path);
        try
        {
            var dir = !string.IsNullOrEmpty(_config.StateDbPath) ? _config.StateDbPath
                : OperatingSystem.IsWindows()
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TicTack")
                    : "/var/lib/tictack";
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            _verifyStore = new JobRunStore(Path.Combine(dir, "verify.db"));
        }
        catch (Exception ex) { _log.Debug("Verify cadence store unavailable, verifying every run: " + ex.Message); }
        _scrubber = new Scrubber(_config, _filter, _stateDb, _deleter.DeleteAsync, _verifyStore, log, _directoryExists, _enumerateFiles);
        // Opt-in vault mode: harden the destination root at startup.
        // Service mode only — a CLI run as the user locks itself out.
        if (syncCfg != null && syncCfg.DestinationProtect)
            DestinationGuard.Enforce(_config.Destination, log);
    }
    }
}
