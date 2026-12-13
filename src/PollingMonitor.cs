using System.Globalization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TicTack
{
    public sealed class PollingMonitor : IFileMonitor
    {
        private readonly string _path;
        private readonly int _intervalSec;
        private Timer? _timer;
        private Dictionary<string, FileSnapshot>? _snapshot;
        // Scratch dictionary reused across scans so periodic polling does not allocate (and later discard) two full.
        private Dictionary<string, FileSnapshot>? _scratch;
        private readonly string _prefix;
        private int _scanning;

        public event EventHandler<FileChangedEventArgs>? Changed;
        public event EventHandler<MonitorErrorEventArgs>? Error;

        public PollingMonitor(string path, int intervalSec = 300)
        {
            _path = path;
            _intervalSec = Math.Max(10, intervalSec);
            _prefix = _path.EndsWith(Path.DirectorySeparatorChar) ? _path : _path + Path.DirectorySeparatorChar;
        }

        public void Start()
        {
            Stop();
            _timer = new Timer(_ => Poll(), null, _intervalSec * 1000, _intervalSec * 1000);
        }

        internal void PollNow() => Poll();

        private void Poll()
        {
            // Timer callbacks can overlap when a scan outruns the interval; skip the tick instead of mutating the shared.
            if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
            try
            {
                if (_snapshot == null) { _snapshot = new Dictionary<string, FileSnapshot>(StringComparer.Ordinal); ScanInto(_snapshot, null); return; }
                _scratch ??= new Dictionary<string, FileSnapshot>(_snapshot.Count, StringComparer.Ordinal);
                _scratch.Clear();
                var prev = _snapshot;
                ScanInto(_scratch, prev);
                var current = _scratch;

                foreach (var kv in current)
                {
                    if (!prev.TryGetValue(kv.Key, out var oldSnap))
                        FireChanged(ChangeType.Created, _prefix + kv.Key);
                    else if (!oldSnap.Equals(kv.Value))
                        FireChanged(ChangeType.Modified, _prefix + kv.Key);
                }
                foreach (var kv in prev)
                {
                    if (!current.ContainsKey(kv.Key))
                        FireChanged(ChangeType.Deleted, _prefix + kv.Key);
                }

                _snapshot = current;
                _scratch = prev;
                // Release the stale tree between polls: prev still holds a full set of path strings.
                _scratch.Clear();
            }
            catch (Exception ex) { FireError(ex); }
            finally { Interlocked.Exchange(ref _scanning, 0); }
        }

        private void FireChanged(ChangeType type, string path)
        {
            var handler = Changed;
            if (handler == null) return;
            try { handler(this, new FileChangedEventArgs(type, path)); }
            catch (Exception ex) { FireError(ex); }
        }

        private void FireError(Exception ex)
        {
            var handler = Error;
            if (handler == null) return;
            try { handler(this, new MonitorErrorEventArgs(ex)); }
            catch { }
        }

        private void ScanInto(Dictionary<string, FileSnapshot> result, Dictionary<string, FileSnapshot>? previous)
        {
            if (!Directory.Exists(_path)) return;
            foreach (var f in Directory.EnumerateFiles(_path, "*", SearchOption.AllDirectories))
            {
                var key = f.Substring(_prefix.Length);
                try
                {
                    var info = new FileInfo(f);
                    result[key] = new FileSnapshot(info.Length, info.LastWriteTimeUtc.Ticks, info.Attributes);
                }
                catch
                {
                    // A failed stat must not look like a deletion: carry the previous snapshot forward so no spurious Deleted event.
                    if (previous != null && previous.TryGetValue(key, out var prev))
                        result[key] = prev;
                }
            }
        }

        public void Stop()
        {
            if (_timer != null)
            {
                _timer.Dispose();
                _timer = null;
            }
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            Stop();
        }

    }

    public sealed class CompositeMonitor : IFileMonitor
    {
        private readonly IFileMonitor[] _monitors;
        private readonly List<(IFileMonitor Monitor, EventHandler<FileChangedEventArgs> Changed, EventHandler<MonitorErrorEventArgs> Error)> _wired = new();

        public CompositeMonitor(params IFileMonitor[] monitors)
        {
            _monitors = monitors ?? Array.Empty<IFileMonitor>();
        }

        public event EventHandler<FileChangedEventArgs>? Changed;
        public event EventHandler<MonitorErrorEventArgs>? Error;

        public void Start()
        {
            // Idempotent: re-subscribing forwarding lambdas on a second Start would double-deliver every child event.
            Stop();
            foreach (var m in _monitors)
            {
                EventHandler<FileChangedEventArgs> changed = (s, e) => Changed?.Invoke(s, e);
                EventHandler<MonitorErrorEventArgs> error = (s, e) => Error?.Invoke(s, e);
                m.Changed += changed;
                m.Error += error;
                _wired.Add((m, changed, error));
                m.Start();
            }
        }

        public void Stop()
        {
            foreach (var (m, changed, error) in _wired)
            {
                m.Changed -= changed;
                m.Error -= error;
            }
            _wired.Clear();
            foreach (var m in _monitors) m.Stop();
        }

        public void Dispose()
        {
            foreach (var m in _monitors) m.Dispose();
        }
    }

    // Cross-platform watcher (System.IO.FileSystemWatcher) — used on non-Windows where FileWatcherMonitor's.
    public class FsWatchMonitor : IFileMonitor, IGapSource
    {
        private readonly string _path;
        private readonly int _bufferSize;
        private readonly int _restartDelaySec;
        private FileSystemWatcher? _watcher;
        private volatile bool _stopping;
        private readonly object _gate = new();

        public event EventHandler<FileChangedEventArgs>? Changed;
        public event EventHandler<MonitorErrorEventArgs>? Error;
        public event EventHandler? GapDetected;

        public FsWatchMonitor(string path, int bufferKb = 256, int restartDelaySec = 10)
        {
            _path = path;
            _bufferSize = Math.Max(32, bufferKb) * 1024;
            _restartDelaySec = Math.Max(1, restartDelaySec);
        }

        public void Start()
        {
            lock (_gate) { _stopping = false; }
            StartWatcher();
        }

        private void StartWatcher()
        {
            lock (_gate)
            {
                // Stop() may have won the race while the restart thread slept.
                if (_stopping) return;
                var watcher = new FileSystemWatcher(_path)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = _bufferSize,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
                };
                watcher.Created += (s, e) => FireChanged(ChangeType.Created, e.FullPath);
                watcher.Changed += (s, e) => FireChanged(ChangeType.Modified, e.FullPath);
                watcher.Deleted += (s, e) => FireChanged(ChangeType.Deleted, e.FullPath);
                watcher.Renamed += (s, e) => FireChanged(ChangeType.Renamed, e.FullPath, e.OldFullPath);
                watcher.Error += (s, e) =>
                {
                    FireError(e.GetException());
                    if (!_stopping)
                    {
                        var t = new Thread(() =>
                        {
                            try { watcher.Dispose(); } catch { }
                            Rescan();
                            SignalGap();
                            while (!_stopping)
                            {
                                Thread.Sleep(_restartDelaySec * 1000);
                                if (_stopping) return;
                                try { StartWatcher(); return; }
                                catch (Exception ex) { FireError(ex); }
                            }
                        });
                        t.IsBackground = true;
                        t.Start();
                    }
                };
                _watcher = watcher;
                watcher.EnableRaisingEvents = true;
            }
        }

        internal void RescanNow() => Rescan();

        private void Rescan() =>
            MonitorRescan.FireModifiedFiles(_path, FireError, (t, p) => FireChanged(t, p));

        // Coverage-gap signal: a watcher error/restart may have hidden changes (including deletes the Modified-only.
        internal void SignalGap()
        {
            try { GapDetected?.Invoke(this, EventArgs.Empty); }
            catch { }
        }

        private void FireChanged(ChangeType type, string path, string? oldPath = null)
        {
            if (_stopping) return;
            var handler = Changed;
            if (handler != null)
            {
                // Contain a throwing subscriber the same way FileWatcherMonitor does, so one bad handler cannot abort dispatch.
                try { handler(this, new FileChangedEventArgs(type, path, oldPath)); }
                catch (Exception ex) { FireError(ex); }
            }
        }

        private void FireError(Exception ex)
        {
            var handler = Error;
            if (handler != null)
            {
                try { handler(this, new MonitorErrorEventArgs(ex)); }
                catch { }
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                _stopping = true;
                try { _watcher?.EnableRaisingEvents = false; } catch { }
                try { _watcher?.Dispose(); } catch { }
                _watcher = null;
            }
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            Stop();
        }
    }

    // USN-journal monitor (Windows/NTFS only): reads the volume's update sequence number journal instead of watching.
}
