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
        private void OnChanged(object? sender, FileChangedEventArgs e)
        {
            var deadline = DateTime.UtcNow.AddSeconds(_config.DebounceSeconds);
            lock (_eventGate)
            {
                _debounce[e.FullPath] = deadline;
                _pendingEvents[e.FullPath] = e;
            }
            _drain.Signal(e.FullPath, deadline, e.ChangeType);
            // Restore fast path: a reappearing file drops its hold row by indexed key.
            if (e.ChangeType != ChangeType.Deleted)
            {
                // A failed cancel keeps the hold: the file deletes at expiry despite having reappeared.
                try { _deferred.CancelIfPending(e.FullPath); }
                catch (Exception ex) { _log.Debug("Deferred cancel failed for " + e.FullPath + ": " + ex.Message); }
            }
            _signal.Release();
        }

        private const int LiveUpsertBatchSize = 64;
        private const long IdleCheckpointWalThresholdBytes = 1024 * 1024;
        private static readonly TimeSpan IdleCheckpointInterval = TimeSpan.FromSeconds(60);
        private DateTime _lastCheckpointUtc = DateTime.UtcNow;
        private readonly List<(string path, long size, long mtime, string? fileId, long ctime, string? hash)> _pendingUpserts =
            new List<(string path, long size, long mtime, string? fileId, long ctime, string? hash)>();

        private async Task QueueStateUpsertAsync(string rel, long size, long mtime, string? fileId, long ctime, CancellationToken ct)
        {
            _pendingUpserts.Add((rel, size, mtime, fileId, ctime, null));
            if (_pendingUpserts.Count >= LiveUpsertBatchSize)
                await FlushPendingUpsertsAsync(ct);
        }

        private async Task FlushPendingUpsertsAsync(CancellationToken ct)
        {
            if (_pendingUpserts.Count == 0 || _stateDb == null)
                return;
            var dedup = new Dictionary<string, (string path, long size, long mtime, string? fileId, long ctime, string? hash)>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var item in _pendingUpserts)
                dedup[item.path] = item;
            _pendingUpserts.Clear();
            try
            {
                await _stateDb.UpsertBatchAsync(dedup.Values, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Debug("StateDb batch update skipped: " + ex.Message);
            }
        }

        private async Task<bool> MaybeCheckpointOnIdleAsync(bool needsCheckpoint, CancellationToken token)
        {
            if (!needsCheckpoint || _stateDb == null)
                return needsCheckpoint;
            if (_stateDb.GetWalSizeBytes() < IdleCheckpointWalThresholdBytes
                && (DateTime.UtcNow - _lastCheckpointUtc) < IdleCheckpointInterval)
                return needsCheckpoint;
            _lastCheckpointUtc = DateTime.UtcNow;
            try { await _stateDb.CheckpointTruncateAsync(token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.Debug("StateDb idle checkpoint skipped: " + ex.Message); }
            return false;
        }

        private async Task ProcessLoop()
        {
            var token = _cts!.Token;
            if (_initialSync != null)
            {
                try { await _initialSync; }
                catch (OperationCanceledException) { }
            }
            var needsCheckpoint = false;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    FileChangedEventArgs e;
                    if (_drain.TryTake(DateTime.UtcNow, _pendingEvents, _debounce, out e, out var wait))
                    {
                        await ProcessEvent(e, token);
                        needsCheckpoint = true;
                        // Progress = the loop is alive and working.
                        _lastProgressUtc = DateTime.UtcNow;
                        Interlocked.Increment(ref _completedItems);
                    }
                    else if (wait.HasValue)
                    {
                        await FlushPendingUpsertsAsync(token);
                        try { await Task.Delay(wait.Value, token); } catch (OperationCanceledException) { }
                    }
                    else
                    {
                        await FlushPendingUpsertsAsync(token);
                        if (_parityRequested)
                        {
                            // Runs on the processor thread so parity never races live copies (a file copied mid-scan was being seen as.
                            _parityRequested = false;
                            await WithExclusiveLockAsync(async () =>
                            {
                                await _parityScanner.EnforceAsync(token);
                                await _scrubber.RunAsync(token);
                            });
                            continue;
                        }
                        SweepDebounced();
                        var deleteWait = await _deletions.FlushIfDueAsync(token);
                        if (!deleteWait.HasValue)
                            needsCheckpoint = await MaybeCheckpointOnIdleAsync(needsCheckpoint, token);
                        await WaitForSignal(token, deleteWait);
                    }
                }
            }
            finally
            {
                try { await FlushPendingUpsertsAsync(CancellationToken.None); } catch { }
                if (needsCheckpoint && _stateDb != null)
                {
                    try { await _stateDb.CheckpointTruncateAsync(CancellationToken.None); } catch { }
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
                    var path = kv.Key;
                    lock (_eventGate)
                    {
                        if (!_debounce.TryGetValue(path, out var current) || current > now)
                            continue;
                        _debounce.TryRemove(path, out _);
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
                    }
                    _signal.Release();
                }
            }
        }

        // On-demand covering scan for monitor gap signals (watcher overflow, USN re-baseline).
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
                // Stale donor row (dest manually deleted): drop it so it cannot skew the delete-guard denominator, copy fresh.
                try { await _stateDb!.DeleteAsync(donorRel); } catch { }
                return false;
            }
            // No versioning/archive of oldDst: the bytes move with it, and the new name's history starts here.
            try
            {
                var newDir = Path.GetDirectoryName(newDst);
                if (!string.IsNullOrEmpty(newDir) && !DurableIo.EnsureDirectoryDurable(newDir, _config.Destination))
                    throw new IOException("Could not fsync destination directory" + CopyAction.DirSyncDetail());
                DurableIo.CommitTempFile(oldDst, newDst, overwrite: false);
                if (!CopyAction.FlushDirectory(newDir) || !CopyAction.FlushDirectory(Path.GetDirectoryName(oldDst)))
                {
                    _log.Warn(Clean("Move replay directory sync failed, deferring state update: " + rel + CopyAction.DirSyncDetail()));
                    return false;
                }
            }
            catch (Exception ex) { _log.Debug(Clean("Move replay failed, copying: " + rel + " (" + ex.Message + ")")); return false; }
            _deletions.SuppressPath(Path.Combine(_config.Path, donorRel));
            try
            {
                await FlushPendingUpsertsAsync(CancellationToken.None);
                await _stateDb!.DeleteAsync(donorRel);
                await QueueStateUpsertAsync(rel, snap.Length, snap.LastWriteTimeUtcTicks, fileId, ctime, CancellationToken.None);
            }
            catch (Exception ex) { _log.Debug(Clean("Move replay state update failed: " + rel + " (" + ex.Message + ")")); }
            _churn.ReportRename();
            _log.Info(Clean("Replayed move: " + donorRel + " -> " + rel + " [" + _config.Path + "]"));
            return true;
        }

        // Parity-pass hook: a moved file whose event was dropped must replay as a move, never archive its old path.
        private async Task<bool> ReplayMoveForParityAsync(string f)
        {
            if (!TryStatSource(f, out var snap)) return false;
            if (!FileIdentity.TryGet(f, out var id, out var ctime) || id == null) return false;
            return await TryReplayMoveAsync(f, PathUtil.Relative(f, _config.Path), snap, id, ctime);
        }

        private async Task<string?> FindMoveDonorAsync(string rel, FileSnapshot snap, string fileId)
        {
            await FlushPendingUpsertsAsync(CancellationToken.None);
            IReadOnlyList<(string path, long size, long mtime)> donors;
            try { donors = await _stateDb!.FindByFileIdAsync(fileId); }
            catch (Exception ex) { _log.Debug(Clean("Move lookup failed, copying: " + rel + " (" + ex.Message + ")")); return null; }
            string? donorRel = null;
            foreach (var d in donors)
            {
                if (d.size == snap.Length && d.mtime == snap.LastWriteTimeUtcTicks) { donorRel = d.path; break; }
            }
            if (donorRel == null || string.Equals(donorRel, rel, StringComparison.OrdinalIgnoreCase)) return null;
            // Old source must be gone: still-present means a hardlink or a copy sharing the ID space, not a move.
            var oldSrc = Path.Combine(_config.Path, donorRel);
            try
            {
                if (File.Exists(oldSrc) || _directoryExists(oldSrc)) return null;
            }
            catch { return null; }
            return donorRel;
        }

        private static string Clean(string? s) =>
            string.IsNullOrEmpty(s) ? string.Empty : s.Replace('\r', ' ').Replace('\n', ' ');

        // Shared copy flow for InitialSyncAsync and ProcessEvent: version the previous destination, copy, re-read the.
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

            // Pipelined mode: copy on this worker, complete (flush -> rename -> validate -> upsert) on the completer thread.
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
                // Retryable failures surface here after the retry budget is exhausted; keep the caller's original log label.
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

        // Archive the previous destination version before overwriting.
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

        // Re-read the source after copy and validate.
        private async Task<(FileSnapshot? snap, bool valid)> ValidateFreshCopyAsync(
            string src, string dst, ActionResult result, FileSnapshot? sourceSnapshot, string validationLabel)
        {
            if (!TryStatSource(src, out var freshSnapshot))
            {
                _log.Error(validationLabel + ": source disappeared: " + src);
                TicTackEventSource.Log.CopyFailed();
                return (null, false);
            }
            // Fast path: the copy loop already hashed the source bytes.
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
                // Mid-copy source race, not corruption: truncation/append converges on the next cycle, so no Error and no alert.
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

        private async Task WaitForSignal(CancellationToken token, TimeSpan? timeout = null)
        {
            try
            {
                if (timeout.HasValue)
                    await _signal.WaitAsync(timeout.Value, token);
                else
                    await _signal.WaitAsync(token);
            }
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
            // Atomic save (delete-then-create): if the source already reappeared, ignore the stale delete so
            // the upcoming Created/Modified event versions the old destination copy instead of archiving it.
            if (_sourceStat == null && (File.Exists(e.FullPath) || _directoryExists(e.FullPath)))
                return;
            var delRel = PathUtil.Relative(e.FullPath, _config.Path);
            long size = 0;
            if (_stateDb != null)
            {
                await FlushPendingUpsertsAsync(ct);
                try { size = await _stateDb.GetSizeAsync(delRel) ?? 0; }
                catch (Exception ex) { _log.Warn("StateDb size lookup failed, using destination size: " + ex.Message); }
            }
            _deletions.Add(new DeletionGuard.PendingDeletion { Path = e.FullPath, DestPath = destPath, SizeBytes = size });
            return;
        }

        private async Task HandleRenamedAsync(FileChangedEventArgs e, FileActionArgs args, CancellationToken ct)
        {
            if (e.OldFullPath != null) _deletions.CancelPath(e.OldFullPath);
            _deletions.CancelPath(e.FullPath);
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
                await FlushPendingUpsertsAsync(ct);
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
                            // Identity follows the rename: capture lazily, never fail the rename for it.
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
            return async (snap, ct) =>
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
                        await QueueStateUpsertAsync(rel, snap.Length, snap.LastWriteTimeUtcTicks, fid, fctime, ct);
                    }
                    catch (Exception ex) { _log.Debug("StateDb update skipped: " + ex.Message); }
                }
            };
        }

        private async Task UpsertFreshStateAsync(FileChangedEventArgs e, FileSnapshot freshSnapshot,
            Func<FileSnapshot, CancellationToken, Task> singleUpsert, CancellationToken ct)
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
                    await QueueStateUpsertAsync(rel, freshSnapshot.Length, freshSnapshot.LastWriteTimeUtcTicks, fid, fctime, ct);
                }
                catch (Exception ex) { _log.Debug("StateDb update skipped: " + ex.Message); }
            }
        }

        private async Task HandleCreatedOrModifiedAsync(FileChangedEventArgs e, FileActionArgs args, CancellationToken ct)
        {
            if (_sourceStat == null && !File.Exists(e.FullPath))
            {
                if (_directoryExists(e.FullPath))
                    return;
                _deletions.CancelPath(e.FullPath);
                if (File.Exists(args.DestPath))
                {
                    // Route through TrackedDeleter so the state row is removed too; a stale row inflates CountAsync and skews the.
                    await _deleter.DeleteAsync(e.FullPath, args.DestPath, PathUtil.Relative(e.FullPath, _config.Path), "Deletion failed", ct);
                }
                return;
            }
            _deletions.CancelPath(e.FullPath);
            if (!TryStatSource(e.FullPath, out var sourceSnapshot))
            {
                _log.Warn("Source unreadable, copy skipped: " + e.FullPath);
                return;
            }
            args = new FileActionArgs(e, _config.Path, _config.Destination, sourceSnapshot);
            // Event-time move replay: same create-time rule as the scan path, before the comparer burns two full reads.
            if (_sourceStat == null && _stateDb != null && !File.Exists(args.DestPath)
                && FileIdentity.TryGet(e.FullPath, out var emoveId, out var emoveCtime) && emoveId != null
                && await TryReplayMoveAsync(e.FullPath, PathUtil.Relative(e.FullPath, _config.Path), sourceSnapshot, emoveId, emoveCtime))
                return;
            if (_comparer.AreEqual(e.FullPath, args.DestPath, sourceSnapshot)) return;

            // Pipelined upsert: mirrors the single-row update below; the completer runs it after durable rename.
            var singleUpsert = BuildSingleUpsert(e);
            var fresh = await ExecuteCopyAsync(args,
                CopyWithRetryAsync,
                "Copy failed", "Validation FAILED", ct, singleUpsert);
            if (fresh == null) return;
            _churn.ReportCopy(fresh.Value.Length);
            var freshSnapshot = fresh.Value;
            await UpsertFreshStateAsync(e, freshSnapshot, singleUpsert, ct);
        }

    }
}
