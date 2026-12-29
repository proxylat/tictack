using System.Globalization;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;


namespace TicTack
{
    public sealed partial class SyncPipeline : IDisposable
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
        private CompositeFilter? _filter;
        private IDisposable? _queueCounter;
        private readonly IDisposable? _holdCounter;

        private static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private readonly ConcurrentDictionary<string, FileChangedEventArgs> _pendingEvents = new ConcurrentDictionary<string, FileChangedEventArgs>(PathComparer);
        private readonly ConcurrentDictionary<string, DateTime> _debounce = new ConcurrentDictionary<string, DateTime>(PathComparer);
        private readonly object _eventGate = new object();
        private readonly ReadyDrain _drain;
        private readonly SemaphoreSlim _signal = new SemaphoreSlim(0);
        private CancellationTokenSource? _cts;
        private bool _started;
        private Task? _processor;
        private Task<bool>? _initialSync;
        // Coalesces concurrent on-demand covering scans to one run.
        private int _scanRunning;
        // Gap-storm gate: single gaps are routine self-heal (Info only); 3+ within 10 min means the event stream keeps.
        private readonly List<DateTime> _gapStarts = new List<DateTime>();
        private DateTime _gapStormWarnedUtc = DateTime.MinValue;
        private readonly List<Task> _deferredTasks = new List<Task>();
        private readonly object _taskLock = new object();
        // Re-arm floor when a deferred-check attempt made no progress: without it a held exclusive lock plus a past-due.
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
        private ChurnMonitor _churn;
        private bool _churnArmed;
        private readonly StateDb? _stateDb;
        private readonly DeferredDeletion _deferred;
        private TrackedDeleter _deleter;
        private ParityScanner _parityScanner;
        private Scrubber _scrubber;
        private readonly Func<string, bool> _directoryExists;
        private readonly Func<string, SearchOption, IEnumerable<string>> _enumerateFiles;
        private readonly Func<string, SearchOption, IEnumerable<string>> _enumerateDirectories;
        private readonly Func<string, bool> _driveReady;
        private readonly ISourceStat? _sourceStat;
        private DeletionGuard _deletions;
        private FileCompleter? _completer;
        private Timer? _parityTimer;
        private EventHandler<MonitorErrorEventArgs>? _monitorErrorHandler;
        private EventHandler? _monitorGapHandler;
        private volatile bool _parityRequested;
        private long _completedItems;
        private DateTime _lastProgressUtc;
        private bool _disposed;
        // Full routine-check cadence store (own JobRunStore, own file): last date a full content re-verify completed.
        private JobRunStore? _verifyStore;
        private string _verifyKey = null!; // assigned in InitVerifyStore before use
        private string _restoreKey = null!; // assigned in InitVerifyStore before use
        private static EnumerationOptions SafeEnumOptions(SearchOption option) => new EnumerationOptions
        {
            RecurseSubdirectories = option == SearchOption.AllDirectories,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };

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
            _enumerateFiles = enumerateFiles ?? ((path, option) => Directory.EnumerateFiles(path, "*", SafeEnumOptions(option)));
            _enumerateDirectories = enumerateDirectories ?? ((path, option) => Directory.EnumerateDirectories(path, "*", SafeEnumOptions(option)));
            _driveReady = driveReady ?? (path => DriveGuard.IsReady(path));
            _sourceStat = sourceStat;
            _drain = new ReadyDrain(_config.Sync != null
                && string.Equals(_config.Sync.DrainStrategy, "ready_queue", StringComparison.OrdinalIgnoreCase));
            // Hash-during-copy: only the real CopyAction paired with a HashValidator can produce a trusted copy-time hash.
            InitCompleter(copyAction, validator, log);

            var holdDays = _config.Sync != null && _config.Sync.DeleteHoldDays > 0 ? _config.Sync.DeleteHoldDays : SyncConfig.DefaultDeleteHoldDays;
            _deferred = new DeferredDeletion(
                deferredDir ?? _config.Destination,
                deferredFilePrefix ?? "tictack-deferred",
                holdDays, _log);
            // Capture the counter delegate only, not `this` (same leak rule as the queue counter above).
            var deferred = _deferred;
            _holdCounter = TicTackEventSource.Log.RegisterHoldCounter(() => (double)deferred.PendingCount);

            InitSyncState(autoExcludePrefixes, deferredDir, deferredFilePrefix, log);
            // Own cadence file, not the scheduler's jobs.db: keyed per source like the state DB name.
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
            // Start is not re-entrant: a second call would replace the CTS, double-subscribe the monitor, and launch.
            if (_started) return;
            _started = true;
            var lockTimeout = _config.Sync != null && _config.Sync.LockHandling == "retry"
                ? (TimeSpan?)TimeSpan.FromSeconds(_config.Sync.LockWaitSeconds > 0 ? _config.Sync.LockWaitSeconds : 60)
                : null;
            try { Directory.CreateDirectory(_config.Destination); }
            catch (Exception ex) { _log.Debug("Destination create failed: " + ex.Message); }
            _lockTimeout = lockTimeout;
            var lockPath = Path.Combine(_config.Destination, ".tictack.lock");
            // Boot takeover: a provably-dead holder's files go now, so a fresh boot never sits out the 60s budget behind a.
            SrcLock.TakeOverDead(lockPath, _log);
            _lock = new SrcLock(lockPath, _log, lockTimeout, mode: LockMode.Shared);
            if (!_lock.IsHeld)
            {
                _log.Error("Could not acquire sync lock; pipeline will not start: " + _config.Destination);
                _lock.Dispose();
                _lock = null;
                _started = false;
                _startRetryTimer = new Timer(_ => RetryStart(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
                return;
            }
            _monitor.Changed += OnChanged;
            _monitorErrorHandler = (s, e) => _log.Error("Monitor error [" + _config.Path + "]", e.Exception);
            _monitor.Error += _monitorErrorHandler;
            // Standalone gap cover: watcher overflows and USN re-baselines fire GapDetected; the covering scan picks up.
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
            // Completer first: it must be listening before any copy worker can enqueue.
            _completer?.Start(_cts!.Token);
            _initialSync = Task.Run(() => InitialSyncAsync());
            _processor = Task.Run(() => ProcessLoop());
            // Arm the deadline deferred-deletion recheck only when something is actually pending (e.g.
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
            // The post-reset full scan replays every file as new: keep the brake disarmed until it completes, or it trips.
            _churn.Reset();
            _churnArmed = false;
        }

        // Rebuild path: drop every hold through the open store instead of deleting the .db around it — Windows refuses to.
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
            // Abandon queued completions first: orphan tmps go to PowerGuard, and outstanding funnels release via the.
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

        // Watchdog probe (stall-while-alive): null = healthy, otherwise a one-line fault for the log + alert_path.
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

        private void InitCompleter(IFileAction copyAction, IValidator validator, ILogger log)
        {
            if (copyAction is CopyAction copy && validator is HashValidator) copy.ComputeSourceHash = true;
            // Pipelined completion: the completer owns flush -> rename -> validate -> upsert on one thread; workers only copy.
            _completer = _config.Sync != null
                && string.Equals(_config.Sync.CompleteMode, "pipelined", StringComparison.OrdinalIgnoreCase)
                && copyAction is CopyAction realCopy
                ? new FileCompleter(realCopy, validator, log, 2 * Math.Max(1, _config.Sync.InitialSyncWorkers))
                : null;
            // Capture the queue itself, not `this`: a constructor that throws after this point would otherwise leak the whole.
            var pendingEvents = _pendingEvents;
            _queueCounter = TicTackEventSource.Log.RegisterQueueCounter(_config.Path, () => pendingEvents.Count);
        }

        [MemberNotNull(nameof(_deleter), nameof(_parityScanner), nameof(_churn), nameof(_deletions))]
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
            _parityScanner = new ParityScanner(_config, _filter, _directoryExists, _enumerateFiles, _enumerateDirectories, _deleter, _log,
                _stateDb != null && _sourceStat == null ? ReplayMoveForParityAsync : null);
            // Anomaly brake: feeds on copies/deletes/renames, freezes all three funnels on trip.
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

        [MemberNotNull(nameof(_scrubber))]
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
            if (syncCfg != null && syncCfg.DestinationProtect)
                DestinationGuard.Enforce(_config.Destination, log);
        }
    }
}
