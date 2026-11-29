using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Threading;

namespace TicTack
{
    // In-process performance counters, consumed out-of-proc with zero new tools:
    //   dotnet-counters monitor -p <pid> --counters TicTack
    //   dotnet-counters collect -p <pid> --counters TicTack --format json -o counters.json
    // (add the TicTack provider to the benchmarks/diag.sh p1 counters line for a
    // permanent record). Always-on updates are a few Interlocked ops per file;
    // Stopwatch timing only runs while a listener is attached (IsEnabled), so
    // unobserved sync stays at zero overhead.
    [EventSource(Name = "TicTack")]
    public sealed class TicTackEventSource : EventSource
    {
        public static readonly TicTackEventSource Log = new TicTackEventSource();

        private long _filesCopied;
        private long _bytesCopied;
        private long _copyErrors;
        private long _lockWaits;
        private long _lockTimeouts;
        private readonly IncrementingPollingCounter _filesCopiedCounter;
        private readonly IncrementingPollingCounter _bytesCopiedCounter;
        private readonly IncrementingPollingCounter _copyErrorsCounter;
        private readonly IncrementingPollingCounter _lockWaitsCounter;
        private readonly IncrementingPollingCounter _lockTimeoutsCounter;
        private readonly EventCounter _copyTime;
        private readonly EventCounter _fsyncTime;
        private readonly EventCounter _dirWalkTime;
        private readonly EventCounter _usnReadTime;
        private readonly EventCounter _stateDbBatchTime;
        private readonly EventCounter _hashTime;
        private readonly EventCounter _versioningTime;
        private readonly EventCounter _deletionTime;
        private readonly EventCounter _scrubTime;
        private readonly List<DiagnosticCounter> _queueCounters = new List<DiagnosticCounter>();
        private readonly object _lock = new object();

        private TicTackEventSource()
        {
            // All counters are field-rooted: an EventSource does not keep its
            // counters alive, and a collected counter silently stops reporting.
            _filesCopiedCounter = new IncrementingPollingCounter("files-copied", this, () => Interlocked.Read(ref _filesCopied))
            {
                DisplayName = "Files copied",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };
            _bytesCopiedCounter = new IncrementingPollingCounter("bytes-copied", this, () => Interlocked.Read(ref _bytesCopied))
            {
                DisplayName = "Bytes copied",
                DisplayUnits = "B",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };
            _copyErrorsCounter = new IncrementingPollingCounter("copy-errors", this, () => Interlocked.Read(ref _copyErrors))
            {
                DisplayName = "Copy errors",
                DisplayUnits = "count",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };
            _lockWaitsCounter = new IncrementingPollingCounter("lock-waits", this, () => Interlocked.Read(ref _lockWaits))
            {
                DisplayName = "Lock waits",
                DisplayUnits = "count",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };
            _lockTimeoutsCounter = new IncrementingPollingCounter("lock-timeouts", this, () => Interlocked.Read(ref _lockTimeouts))
            {
                DisplayName = "Lock timeouts",
                DisplayUnits = "count",
                DisplayRateTimeScale = TimeSpan.FromSeconds(1)
            };
            _copyTime = new EventCounter("copy-time-ms", this)
            {
                DisplayName = "Copy time",
                DisplayUnits = "ms"
            };
            _fsyncTime = new EventCounter("fsync-time-ms", this)
            {
                DisplayName = "Fsync time",
                DisplayUnits = "ms"
            };
            _dirWalkTime = new EventCounter("dir-walk-ms", this) { DisplayName = "Directory walk", DisplayUnits = "ms" };
            _usnReadTime = new EventCounter("usn-read-ms", this) { DisplayName = "USN journal read", DisplayUnits = "ms" };
            _stateDbBatchTime = new EventCounter("statedb-batch-ms", this) { DisplayName = "StateDb batch", DisplayUnits = "ms" };
            _hashTime = new EventCounter("hash-time-ms", this) { DisplayName = "Hash verify", DisplayUnits = "ms" };
            _versioningTime = new EventCounter("versioning-ms", this) { DisplayName = "Versioning", DisplayUnits = "ms" };
            _deletionTime = new EventCounter("deletion-ms", this) { DisplayName = "Deletion", DisplayUnits = "ms" };
            _scrubTime = new EventCounter("scrub-ms", this) { DisplayName = "Scrub", DisplayUnits = "ms" };
        }

        // NOTE: every public helper below is [NonEvent]. Without it, EventSource
        // inspects public methods during initialization, and a method like
        // RegisterQueueCounter(string, Func<double>) silently disables ALL
        // counter emission from the source — with ConstructionException left
        // null, so there is no error to find. Verified by probe test, do not
        // remove.
        [NonEvent]
        public void FileCopied(long bytes)
        {
            Interlocked.Increment(ref _filesCopied);
            Interlocked.Add(ref _bytesCopied, bytes);
        }

        [NonEvent]
        public void CopyCompleted(double milliseconds) => _copyTime.WriteMetric((float)milliseconds);

        [NonEvent]
        public void FsyncCompleted(double milliseconds) => _fsyncTime.WriteMetric((float)milliseconds);

        [NonEvent] public void DirWalkCompleted(double milliseconds) => _dirWalkTime.WriteMetric((float)milliseconds);
        [NonEvent] public void UsnReadCompleted(double milliseconds) => _usnReadTime.WriteMetric((float)milliseconds);
        [NonEvent] public void StateDbBatchCompleted(double milliseconds) => _stateDbBatchTime.WriteMetric((float)milliseconds);
        [NonEvent] public void HashCompleted(double milliseconds) => _hashTime.WriteMetric((float)milliseconds);
        [NonEvent] public void VersioningCompleted(double milliseconds) => _versioningTime.WriteMetric((float)milliseconds);
        [NonEvent] public void DeletionCompleted(double milliseconds) => _deletionTime.WriteMetric((float)milliseconds);
        [NonEvent] public void ScrubCompleted(double milliseconds) => _scrubTime.WriteMetric((float)milliseconds);

        [NonEvent]
        public void CopyFailed() => Interlocked.Increment(ref _copyErrors);

        [NonEvent]
        public void LockWaited() => Interlocked.Increment(ref _lockWaits);

        [NonEvent]
        public void LockTimedOut() => Interlocked.Increment(ref _lockTimeouts);

        // One pending-events gauge per pipeline, named with the source path so
        // multi-source setups get distinct rows instead of collapsing onto one
        // counter. The returned token MUST be disposed by the owner: until then
        // the counter is rooted by this static source, and the counter roots
        // whatever its callback captures (capture only the queue, not the
        // pipeline, so a constructor that throws after registering leaks a
        // dictionary instead of the whole object).
        [NonEvent]
        public IDisposable RegisterQueueCounter(string instance, Func<double> readPending)
        {
            var name = string.IsNullOrEmpty(instance) ? "pending-events" : "pending-events:" + instance;
            var counter = new PollingCounter(name, this, readPending)
            {
                DisplayName = "Pending events"
            };
            lock (_lock)
                _queueCounters.Add(counter);
            return new QueueCounter(this, counter);
        }

        // Deferred-hold depth gauge. Same shape as RegisterQueueCounter:
        // caller captures only the count delegate, dispose token shared.
        [NonEvent]
        public IDisposable RegisterHoldCounter(Func<double> readHolds)
        {
            var counter = new PollingCounter("deferred-holds", this, readHolds)
            {
                DisplayName = "Deferred holds",
                DisplayUnits = "count"
            };
            lock (_lock)
                _queueCounters.Add(counter);
            return new QueueCounter(this, counter);
        }

        private sealed class QueueCounter : IDisposable
        {
            private readonly TicTackEventSource _source;
            private DiagnosticCounter? _counter;

            public QueueCounter(TicTackEventSource source, DiagnosticCounter counter)
            {
                _source = source;
                _counter = counter;
            }

            public void Dispose()
            {
                var counter = Interlocked.Exchange(ref _counter, null);
                if (counter == null) return;
                lock (_source._lock)
                    _source._queueCounters.Remove(counter);
                counter.Dispose();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _filesCopiedCounter.Dispose();
                _bytesCopiedCounter.Dispose();
                _copyErrorsCounter.Dispose();
                _lockWaitsCounter.Dispose();
                _lockTimeoutsCounter.Dispose();
                _copyTime.Dispose();
                _fsyncTime.Dispose();
                _dirWalkTime.Dispose();
                _usnReadTime.Dispose();
                _stateDbBatchTime.Dispose();
                _hashTime.Dispose();
                _versioningTime.Dispose();
                _deletionTime.Dispose();
                _scrubTime.Dispose();
                lock (_lock)
                {
                    foreach (var c in _queueCounters) c.Dispose();
                    _queueCounters.Clear();
                }
            }
            base.Dispose(disposing);
        }
    }
}
