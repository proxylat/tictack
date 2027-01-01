using System.Globalization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TicTack
{
    // Delete-threshold guard batching, moved verbatim out of SyncPipeline.
    // Collects source-deleted paths via Add; FlushAsync evaluates the
    // count/size/percent guards and either defers (records + arms the
    // deadline recheck through onDefer) or deletes through TrackedDeleter.
    internal sealed class DeletionGuard
    {
        private readonly SourceConfig _config;
        private readonly StateDb? _stateDb;
        private readonly TrackedDeleter _deleter;
        private readonly DeferredDeletion _deferred;
        private readonly ILogger _log;
        private readonly Action _onDefer;
        private readonly ChurnMonitor? _churn;
        private static readonly StringComparison PathComparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        private readonly long _graceMs;
        private const long MovePairMaxWaitMs = 2000;
        private readonly List<PendingDeletion> _pendingDeletions = new List<PendingDeletion>();
        private readonly HashSet<string> _suppressedPaths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private long _batchStartMs;
        private long _lastAddMs;

        public DeletionGuard(
            SourceConfig config,
            StateDb? stateDb,
            TrackedDeleter deleter,
            DeferredDeletion deferred,
            ILogger log,
            Action onDefer,
            ChurnMonitor? churn = null)
        {
            _config = config;
            _stateDb = stateDb;
            _deleter = deleter;
            _deferred = deferred;
            _log = log;
            _onDefer = onDefer;
            _churn = churn;
            _graceMs = Math.Max(0, config.Sync?.DeleteGraceMs ?? 250);
        }

        public void Add(PendingDeletion deletion)
        {
            if (_suppressedPaths.Remove(deletion.Path))
                return;
            var nowMs = Environment.TickCount64;
            if (_pendingDeletions.Count == 0)
                _batchStartMs = nowMs;
            _lastAddMs = nowMs;
            _pendingDeletions.Add(deletion);
        }

        public bool CancelPath(string sourcePath)
        {
            return _pendingDeletions.RemoveAll(d => string.Equals(d.Path, sourcePath, PathComparison)) > 0;
        }

        // Cancels a queued deletion or suppresses a trailing Deleted event for a path already replayed as a move.
        public void SuppressPath(string sourcePath)
        {
            if (!CancelPath(sourcePath))
                _suppressedPaths.Add(sourcePath);
        }

        // Holds deletions briefly so split Deleted+Created move events can pair before archiving or dropping donor state.
        public async Task<TimeSpan?> FlushIfDueAsync(CancellationToken ct)
        {
            if (_pendingDeletions.Count == 0)
            {
                _suppressedPaths.Clear();
                return null;
            }
            if (_churn != null && _churn.IsHeld())
            {
                _log.Debug("Spike hold active, keeping deletion batch queued.");
                return null;
            }
            var nowMs = Environment.TickCount64;
            var idleLeftMs = _graceMs - (nowMs - _lastAddMs);
            var capLeftMs = MovePairMaxWaitMs - (nowMs - _batchStartMs);
            if (_graceMs > 0 && idleLeftMs > 0 && capLeftMs > 0)
                return TimeSpan.FromMilliseconds(Math.Min(idleLeftMs, capLeftMs));
            await FlushAsync(ct);
            return null;
        }

        public async Task FlushAsync(CancellationToken ct)
        {
            _suppressedPaths.Clear();
            if (_pendingDeletions.Count == 0) return;

            // Churn freeze: leave items queued, retry on the next flush.
            if (_churn != null && _churn.IsHeld())
            {
                _log.Debug("Spike hold active, keeping deletion batch queued.");
                return;
            }

            var batch = new List<PendingDeletion>(_pendingDeletions);
            _pendingDeletions.Clear();

            var (totalCount, totalSize) = ProbeBatch(batch);
            var (stateCount, countKnown) = await BaselineAsync();

            if (TryGetBlockReason(totalCount, totalSize, stateCount, countKnown, out var reason))
            {
                if (await TryBulkCleanupAsync(batch, reason, totalSize, totalCount, stateCount, countKnown, ct))
                    return;
                _log.Warn("Delete guard: " + reason + ". Deferring.");
                _churn?.ReportBulkDelete(totalSize, totalCount);
                var files = batch.ConvertAll(d => d.Path);
                _deferred.RecordPending(files, _config.Path);
                _onDefer();
                return;
            }

            await RunDeletesAsync(batch, totalSize, "Deleted: " + batch.Count + " files", ct);
        }

        // Adds up what the batch wants to remove. A zero SizeBytes falls back
        // to the destination file since the state lookup can be unavailable.
        private (int TotalCount, long TotalSize) ProbeBatch(List<PendingDeletion> batch)
        {
            long totalSize = 0;
            foreach (var d in batch)
            {
                // The state lookup can be unavailable; the destination file
                // still has the size the guard needs.
                if (d.SizeBytes == 0)
                {
                    try
                    {
                        var fi = new FileInfo(PathUtil.EnsureExtended(d.DestPath));
                        if (fi.Exists) d.SizeBytes = fi.Length;
                    }
                    catch (Exception ex) { _log.Debug("Delete size probe failed for " + d.DestPath + ": " + ex.Message); }
                }
                totalSize += d.SizeBytes;
            }
            return (batch.Count, totalSize);
        }

        // Best-effort baseline. A dead StateDb fails the percent guard closed;
        // when StateDb is unconfigured, warn once and skip only the percent check.
        private async Task<(long StateCount, bool CountKnown)> BaselineAsync()
        {
            if (_stateDb == null)
            {
                if (_config.Sync != null && _config.Sync.DeleteThresholdPercent > 0)
                    _log.Warn("Delete guard: StateDb is not configured; percent delete threshold cannot be evaluated.");
                return (0, true);
            }
            try { return (await _stateDb.CountAsync(), true); }
            catch (Exception ex)
            {
                _log.Error("StateDb count failed, percent delete guard cannot be evaluated: " + ex.Message);
                return (0, false);
            }
        }

        // Count/size/percent guards. Returns true with a reason when held.
        private bool TryGetBlockReason(int totalCount, long totalSize, long stateCount, bool countKnown, out string? reason)
        {
            reason = null;
            if (_config.Sync != null && _config.Sync.DeleteThresholdCount > 0 && totalCount >= _config.Sync.DeleteThresholdCount)
            {
                reason = totalCount + " deletions >= threshold " + _config.Sync.DeleteThresholdCount;
            }
            else if (_config.Sync != null && _config.Sync.DeleteThresholdSizeGb.HasValue && _config.Sync.DeleteThresholdSizeGb.Value > 0
                && totalSize >= _config.Sync.DeleteThresholdSizeGb.Value * 1024L * 1024L * 1024L)
            {
                reason = (totalSize / (1024L * 1024L)) + " MB deleted >= threshold " + _config.Sync.DeleteThresholdSizeGb.Value + " GB";
            }
            else if (_config.Sync != null && _config.Sync.DeleteThresholdPercent > 0 && !countKnown)
            {
                // Fail closed: without a baseline the percent guard cannot be
                // evaluated, so the batch is held instead of deleted.
                reason = "StateDb count unavailable, percent guard cannot be evaluated";
            }
            else if (_config.Sync != null && _config.Sync.DeleteThresholdPercent > 0 && stateCount > 50
                && (double)totalCount / stateCount * 100 >= _config.Sync.DeleteThresholdPercent)
            {
                var percent = (double)totalCount / stateCount * 100;
                reason = percent.ToString("F1", CultureInfo.InvariantCulture) + "% of " + stateCount + " files >= " + _config.Sync.DeleteThresholdPercent + "%";
                if (totalCount > stateCount)
                    reason += " (batch exceeds baseline — StateDb holds dead rows, treated as suspect, failing closed)";
            }
            return reason != null;
        }

        // Bulk-cleanup shortcut: a batch concentrated in one folder is a
        // cleanup, not a catastrophe — proceed loudly instead of holding.
        // Returns true when it deleted and the caller is done.
        private async Task<bool> TryBulkCleanupAsync(List<PendingDeletion> batch, string? reason, long totalSize, int totalCount, long stateCount, bool countKnown, CancellationToken ct)
        {
            // Needs two preconditions: statistical weight (tiny batches carry
            // no signal) and a trustworthy baseline (a batch bigger than the
            // known state means dead rows — fail closed, cleanup reasoning
            // cannot apply). Otherwise the batch falls through to the hold.
            var localityPct = _config.Sync != null ? _config.Sync.BulkCleanupPercent : 0;
            // Never bypass DeleteThresholdSizeGb via bulk-cleanup locality.
            bool exceedsSizeCap = _config.Sync?.DeleteThresholdSizeGb is > 0
                && totalSize >= _config.Sync.DeleteThresholdSizeGb.Value * 1024L * 1024L * 1024L;
            if (!exceedsSizeCap && localityPct > 0 && countKnown && totalCount <= stateCount && totalCount >= 10)
            {
                var locality = LocalityShare(batch);
                if (locality.Share * 100 >= localityPct)
                {
                    var safeDir = (locality.Dir ?? string.Empty).Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
                    _log.Warn("Delete guard: " + reason + " — but "
                        + (locality.Share * 100).ToString("F0", CultureInfo.InvariantCulture) + "% of the batch is under '" + safeDir
                        + "', treating as folder cleanup, proceeding.");
                    await RunDeletesAsync(batch, totalSize, null, ct);
                    return true;
                }
            }
            return false;
        }

        private async Task RunDeletesAsync(List<PendingDeletion> batch, long totalSize, string? tailLog, CancellationToken ct)
        {
            foreach (var d in batch)
            {
                await _deleter.DeleteAsync(d.Path, d.DestPath, PathUtil.Relative(d.Path, _config.Path), "Deletion failed", ct);
            }
            _churn?.ReportBulkDelete(totalSize, batch.Count);
            if (tailLog != null)
                _log.Debug(tailLog);
        }

        // Largest single-parent-directory share of the batch. Source paths
        // decide: the user acts on the source side, dest mirrors it.
        private static (string Dir, double Share) LocalityShare(List<PendingDeletion> batch)
        {
            var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var counts = new Dictionary<string, int>(cmp);
            foreach (var d in batch)
            {
                var dir = Path.GetDirectoryName(d.Path) ?? string.Empty;
                counts.TryGetValue(dir, out var n);
                counts[dir] = n + 1;
            }
            var top = string.Empty;
            var topCount = 0;
            foreach (var kv in counts)
                if (kv.Value > topCount) { top = kv.Key; topCount = kv.Value; }
            return (top, batch.Count == 0 ? 0 : (double)topCount / batch.Count);
        }

        public sealed class PendingDeletion
        {
            public string Path { get; set; } = string.Empty;
            public string DestPath { get; set; } = string.Empty;
            public long SizeBytes { get; set; }
        }
    }
}
