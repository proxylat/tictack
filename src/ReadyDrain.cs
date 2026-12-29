using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace TicTack
{
    // Expiry-heap accelerator for drain_strategy=ready_queue: a take is
    // O(log n) instead of an O(pending) scan. Best-effort hints only —
    // _pendingEvents.TryRemove stays the exactly-once claim, so duplicates
    // and stale entries are skipped, never double-processed. Pure logic over
    // caller-owned dictionaries: no pipeline references, directly testable.
    public sealed class ReadyDrain
    {
        private readonly PriorityQueue<string, (DateTime Until, int Rank)> _readyQueue = new();
        private readonly Dictionary<string, (DateTime Until, int Rank)> _latest = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly object _readyLock = new object();
        private readonly bool _enabled;

        public ReadyDrain(bool enabled)
        {
            _enabled = enabled;
        }

        internal int QueuedCount
        {
            get { lock (_readyLock) return _readyQueue.Count; }
        }

        public void Signal(string path, DateTime until) => Signal(path, until, ChangeType.Modified);

        internal void Signal(string path, DateTime until, ChangeType changeType)
        {
            if (!_enabled) return;
            var priority = (until, changeType == ChangeType.Deleted ? 1 : 0);
            lock (_readyLock)
            {
                _latest[path] = priority;
                _readyQueue.Enqueue(path, priority);
                int cap = Math.Max(1024, _latest.Count * 2);
                if (_readyQueue.Count > cap)
                {
                    _readyQueue.Clear();
                    foreach (var kv in _latest)
                        _readyQueue.Enqueue(kv.Key, kv.Value);
                }
            }
        }

        public bool TryTake(
            DateTime now,
            ConcurrentDictionary<string, FileChangedEventArgs> pendingEvents,
            ConcurrentDictionary<string, DateTime> debounce,
            out FileChangedEventArgs result,
            out TimeSpan? wait)
        {
            result = null!;
            wait = null;
            DateTime? next = null;
            if (_enabled && TryTakeQueued(now, pendingEvents, debounce, out result, out wait))
                return true;
            string? readyDeleteKey = null;
            foreach (var item in pendingEvents)
            {
                if (!debounce.TryGetValue(item.Key, out var until) || until <= now)
                {
                    if (item.Value.ChangeType == ChangeType.Deleted)
                        readyDeleteKey ??= item.Key;
                    else if (TryClaimReady(item.Key, now, pendingEvents, debounce, out result))
                        return true;
                }
                else if (!next.HasValue || until < next.Value)
                {
                    next = until;
                }
            }
            if (readyDeleteKey != null && TryClaimReady(readyDeleteKey, now, pendingEvents, debounce, out result))
                return true;
            if (next.HasValue)
                wait = next.Value - now;
            return false;
        }

        private static bool TryClaimReady(
            string key,
            DateTime now,
            ConcurrentDictionary<string, FileChangedEventArgs> pendingEvents,
            ConcurrentDictionary<string, DateTime> debounce,
            out FileChangedEventArgs result)
        {
            result = null!;
            if (debounce.TryGetValue(key, out var until) && until > now)
                return false;
            if (!pendingEvents.TryRemove(key, out var candidate))
                return false;
            debounce.TryRemove(key, out _);
            result = candidate;
            return true;
        }

        // Heap-first take for drain_strategy=ready_queue. Pops the earliest
        // expiry; stale entries (already claimed, or re-signalled with a newer
        // debounce) are skipped or re-queued, never processed twice. Returns
        // false when the heap is empty or nothing in it is expired yet — the
        // caller falls back to the scan, which also covers entries
        // SweepDebounced re-drives straight into _pendingEvents.
        private bool TryTakeQueued(
            DateTime now,
            ConcurrentDictionary<string, FileChangedEventArgs> pendingEvents,
            ConcurrentDictionary<string, DateTime> debounce,
            out FileChangedEventArgs result,
            out TimeSpan? wait)
        {
            result = null!;
            wait = null;
            while (TryPopExpired(now, out var key, out wait, out var superseded))
            {
                if (superseded || !pendingEvents.TryRemove(key, out var candidate))
                    continue;
                if (debounce.TryGetValue(key, out var current) && current > now)
                {
                    pendingEvents.TryAdd(key, candidate);
                    var rank = candidate.ChangeType == ChangeType.Deleted ? 1 : 0;
                    lock (_readyLock)
                        _readyQueue.Enqueue(key, (current, rank));
                    wait = current - now;
                    return false;
                }
                debounce.TryRemove(key, out _);
                result = candidate;
                return true;
            }
            return false;
        }

        private bool TryPopExpired(DateTime now, out string key, out TimeSpan? wait, out bool superseded)
        {
            key = string.Empty;
            wait = null;
            superseded = false;
            lock (_readyLock)
            {
                if (_readyQueue.Count == 0)
                    return false;
                _readyQueue.TryPeek(out key!, out var priority);
                if (priority.Until > now)
                {
                    wait = priority.Until - now;
                    return false;
                }
                _readyQueue.Dequeue();
                if (_latest.TryGetValue(key, out var latestPriority))
                {
                    if (latestPriority != priority)
                        superseded = true;
                    else
                        _latest.Remove(key);
                }
                return true;
            }
        }
    }
}
