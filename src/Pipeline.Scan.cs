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
        public Task<bool> RequestRescanAsync()
        {
            if (!_started) return Task.FromResult(false);
            if (_initialSync != null && !_initialSync.IsCompleted) return Task.FromResult(false);
            if (!TryClaimScan()) return Task.FromResult(false);
            return RescanAsync();
        }

        // Testable coalescing mechanism: only one covering scan runs at a time; concurrent RequestRescanAsync calls drop.
        internal bool TryClaimScan() => Interlocked.Exchange(ref _scanRunning, 1) == 0;
        internal void ReleaseScan() => Interlocked.Exchange(ref _scanRunning, 0);

        private async Task<bool> RescanAsync()
        {
            try
            {
                // Routine self-heal, not an incident: a gap means the event stream lost coverage (overflow, re-baseline) and the.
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
            // No snapshot: batched point lookups via GetStatesAsync keep startup memory flat no matter how large the state.
            var dirBatch = _config.Sync != null
                && string.Equals(_config.Sync.DirSync, "per-batch", StringComparison.OrdinalIgnoreCase)
                ? new DirSyncBatcher() : null;
            if (_copyAction is CopyAction batchCopy) batchCopy.DirBatch = dirBatch;
            var scanStart = DateTime.UtcNow;
            // Debug only: the matching "Sync complete" line is the proof of work.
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
            // Sub-10s scans keep one decimal (a no-op scan rounds to "0s" at F0, which reads as broken); longer ones stay.
            var elapsedSecs = (DateTime.UtcNow - st.ScanStart).TotalSeconds;
            var dur = elapsedSecs < 10
                ? elapsedSecs.ToString("F1", CultureInfo.InvariantCulture)
                : elapsedSecs.ToString("F0", CultureInfo.InvariantCulture);
            string failList;
            lock (st.StateLock) { failList = st.FailedRels.Count > 0 ? ", first failures: " + string.Join("; ", st.FailedRels) : ""; }
            _log.Info($"Sync complete: {_config.Path} ({st.Scanned} scanned, {st.Copied} copied, {st.Moved} moved, {st.Skipped} skipped, {st.Scanned - st.Copied - st.Skipped - st.Moved} failed{failList}, {dur}s)");
            return true;
        }

        // Local leaf derivation, mirroring Program.SourceName: Pipeline.cs is also linked into CrashWorker, which.
        private static string SourceLeaf(SourceConfig cfg)
        {
            var name = Path.GetFileName(cfg.Path.TrimEnd('\\', '/'));
            return string.IsNullOrEmpty(name) ? "default" : name;
        }

        // Test hook: backdate or clear the full-verify stamp without waiting out the cadence.
        internal void StampFullVerify(DateTime date)
        {
            if (_verifyStore == null) return;
            try { _verifyStore.SetLastRun(_verifyKey, date); } catch { }
        }

        // Same for the proof-by-restore stamp.
        internal void StampRestoreVerify(DateTime date)
        {
            if (_verifyStore == null) return;
            try { _verifyStore.SetLastRun(_restoreKey, date); } catch { }
        }

        // Proof-by-restore: hash-compare a bounded random sample of the destination against the source.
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
            // Cheap gate first: differing sizes already prove a mismatch, so neither side is hashed.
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

        // Full routine-check cadence: due when enabled and never stamped, or the stamp is at least FullRoutineCheckDays.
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

        // Streaming byte comparison for full-verify under metadata comparers: constant memory regardless of file size.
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

        // Create-time move replay: an untracked source path whose file ID matches exactly one tracked row (same.
        internal void QueueParityCheck()
        {
            if (_disposed || _cts == null || _cts.IsCancellationRequested) return;
            _parityRequested = true;
            _signal.Release();
        }

        // One-shot deadline timer: fires once at the next hold expiry or due daily warning, then re-arms.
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

        // Re-arm floor: a past-due deadline with no progress (minDelay > 0) must not return zero, or the timer fires.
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
                    // No progress (lock held elsewhere / churn hold) must not re-arm at zero: the due deadline is still in the past.
                    finally { ArmDeferredCheckTimer(progressed ? TimeSpan.Zero : DeferredRetryBackoff); }
                });
                _deferredTasks.Add(task);
            }
        }

        // Destructive sweeps (parity deletes, deferred flush) run under a brief exclusive lock: drop our shared roster.
        private async Task WithExclusiveLockAsync(Func<Task> work)
        {
            // Re-entrancy guard: the 3 sweep call sites share one _lock field, so a second entry would crossed-dispose the.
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

        // Degraded mode: the exclusive sweep dropped our shared roster and could not get it back.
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

        // Expiry drains in bounded 500-path chunks so a 2M-file hold never materializes a second in-memory list; warnings.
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

        // On-demand expiry drain for --deferred-approve: same bounded 500-path chunks as the timer path, minus warnings.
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
            // Bounded: first few failed rels for the summary line.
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
                        // Crash invariant: directory entries durable BEFORE state claims the files copied.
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
                if ((s.Attributes & FileAttributes.ReparsePoint) != FileAttributes.None)
                {
                    _p._log.Warn("Skipping symlink/reparse point: " + f);
                    Interlocked.Increment(ref Skipped);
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
                    // State hit under a content comparer: skip without re-hashing (comparer would re-read both files).
                    Interlocked.Increment(ref Skipped);
                    verifyFailed = false;
                    return true;
                }
                // Full-verify run under a metadata comparer: byte-compare once; a mismatch copies below WITHOUT consulting the.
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
                // Pipelined upsert: the completer owns the batch add (plus the 500-file FlushState) under the same lock, so the.
                Func<FileSnapshot, CancellationToken, Task> batchUpsert = async (s, _) =>
                {
                    if (_p._stateDb == null) return;
                    // Lazy identity: captured after the durable rename the completer just performed, outside the gate.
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
                    // Create-time move replay: an untracked path whose file ID matches one tracked row is a rename, not a new file.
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
            // Chunked bulk-fetch: state rows for a bounded file chunk are read with a few IN-queries under one gate hold.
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
            // A full scan just completed: arm the anomaly brake (and re-arm after a ResetState disarm).
            _churnArmed = true;
            // Successful scan + parity: stamp the full-verify cadence.
            if (_verifyStore != null)
            {
                try { _verifyStore.SetLastRun(_verifyKey, DateTime.UtcNow); }
                catch (Exception ex) { _log.Debug("Full-verify stamp failed, rechecking next scan: " + ex.Message); }
            }
            await RunRestoreVerifyAsync(_cts!.Token);
            return true;
        }

    }
}
