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
    public sealed class FileWatcherMonitor : IFileMonitor, IGapSource
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess,
            uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadDirectoryChangesW(IntPtr hDirectory,
            IntPtr lpBuffer, uint nBufferLength, bool bWatchSubtree,
            uint dwNotifyFilter, out uint lpBytesReturned,
            IntPtr lpOverlapped, IntPtr lpCompletionRoutine);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(IntPtr hFile,
            IntPtr lpOverlapped, out uint lpNumberOfBytesTransferred, bool bWait);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        // Cancels a blocked synchronous ReadDirectoryChangesW issued from the worker thread.
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(IntPtr hFile, IntPtr lpOverlapped);

        private const uint FileListDirectory = 0x0001;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint FileShareDelete = 0x00000004;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagOverlapped = 0x40000000;
        private const int ErrorInvalidHandle = 6;
        private const int ErrorOperationAborted = 995;
        private const int ErrorIoPending = 997;
        private const uint NotifyFileName = 0x00000001;
        private const uint NotifyDirName = 0x00000002;
        private const uint NotifySize = 0x00000008;
        private const uint NotifyLastWrite = 0x00000010;
        private const int ActionAdded = 1;
        private const int ActionRemoved = 2;
        private const int ActionModified = 3;
        private const int ActionRenamedOld = 4;
        private const int ActionRenamedNew = 5;

        private IntPtr _dirHandle;
        private Thread? _worker;
        private volatile bool _stopping;
        private string? _pendingRename;
        private readonly ManualResetEventSlim _armed = new(false);
        private readonly string _path;
        private readonly int _bufferSize;
        private readonly int _restartDelaySec;

        public event EventHandler<FileChangedEventArgs>? Changed;
        public event EventHandler<MonitorErrorEventArgs>? Error;
        public event EventHandler? GapDetected;

        public FileWatcherMonitor(string path, int bufferKb = 256, int restartDelaySec = 10)
        {
            _path = path;
            _bufferSize = Math.Max(4, bufferKb) * 1024;
            _restartDelaySec = restartDelaySec;
        }

        public void Start()
        {
            Stop();
            _stopping = false;
            _armed.Reset();
            _worker = new Thread(WorkerLoop) { IsBackground = true };
            _worker.Start();
            // Do not return until the first ReadDirectoryChangesW is armed: a change written before then is not buffered and.
            _armed.Wait(TimeSpan.FromSeconds(10));
        }

        private void WorkerLoop()
        {
            while (!_stopping)
            {
                try
                {
                    var h = CreateFile(_path, FileListDirectory,
                        FileShareRead | FileShareWrite | FileShareDelete,
                        IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOverlapped, IntPtr.Zero);
                    _dirHandle = h;

                    if (h == new IntPtr(-1))
                    {
                        _armed.Set();
                        FireError(new IOException("Failed to open directory: " + _path));
                        SleepOrStop(5000);
                        continue;
                    }

                    // Stop() may already have run before the handle existed (it then closed nothing).
                    if (_stopping)
                        break;

                    var buf = new byte[_bufferSize];
                    PumpMessages(h, buf);
                }
                catch (Exception ex) when (!_stopping)
                {
                    _armed.Set();
                    FireError(ex);
                }
                finally
                {
                    // Exactly-once close: Stop() may race us here; whoever wins the exchange owns the handle, preventing double-close.
                    var h = Interlocked.Exchange(ref _dirHandle, IntPtr.Zero);
                    if (h != IntPtr.Zero && h != new IntPtr(-1))
                        CloseHandle(h);
                    FlushRename();
                }
                SleepOrStop(_restartDelaySec * 1000);
            }
        }

        private void PumpMessages(IntPtr h, byte[] buf)
        {
            var ovSize = Marshal.SizeOf<NativeOverlapped>();
            var ovPtr = Marshal.AllocHGlobal(ovSize);
            var bufPin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            using var ioEvent = new ManualResetEvent(false);
            try
            {
                var bufAddr = bufPin.AddrOfPinnedObject();
                while (!_stopping)
                {
                    if (!ReadNextBatch(h, bufAddr, (uint)buf.Length, ovPtr, ovSize, ioEvent, out var ret))
                        break;
                    if (ret == 0)
                    {
                        FireError(new IOException("ReadDirectoryChangesW buffer overflow; rescanning"));
                        Rescan();
                        SignalGap();
                        break;
                    }
                    ParseEvents(buf, ret);
                }
            }
            finally
            {
                bufPin.Free();
                Marshal.FreeHGlobal(ovPtr);
            }
        }

        // Overlapped ReadDirectoryChangesW returns TRUE when queued with ret undefined; always finish via GetOverlappedResult.
        private bool ReadNextBatch(IntPtr h, IntPtr bufAddr, uint bufLen, IntPtr ovPtr, int ovSize,
            ManualResetEvent ioEvent, out uint ret)
        {
            ioEvent.Reset();
            for (var i = 0; i < ovSize; i++) Marshal.WriteByte(ovPtr, i, 0);
            Marshal.StructureToPtr(new NativeOverlapped { EventHandle = ioEvent.SafeWaitHandle.DangerousGetHandle() }, ovPtr, false);

            var queued = ReadDirectoryChangesW(h, bufAddr, bufLen, true,
                NotifyFileName | NotifyDirName | NotifySize | NotifyLastWrite,
                out ret, ovPtr, IntPtr.Zero);
            var err = queued ? 0 : Marshal.GetLastWin32Error();
            _armed.Set();
            if (_stopping) CancelIoEx(h, IntPtr.Zero);

            if (!queued && err != ErrorIoPending)
                return HandleReadError(err);
            return GetOverlappedResult(h, ovPtr, out ret, true) || HandleReadError(Marshal.GetLastWin32Error());
        }

        private bool HandleReadError(int err)
        {
            if (err != ErrorInvalidHandle && err != ErrorOperationAborted)
                FireError(new IOException("ReadDirectoryChangesW error " + err));
            return false;
        }

        private void ParseEvents(byte[] buf, uint len)
        {
            var offset = 0;
            while (offset + 12 <= len)
            {
                var next = BitConverter.ToInt32(buf, offset);
                var action = BitConverter.ToInt32(buf, offset + 4);
                var nameLen = BitConverter.ToInt32(buf, offset + 8);
                if (nameLen < 0 || offset + 12 + nameLen > len)
                {
                    FireError(new IOException("Malformed ReadDirectoryChangesW event"));
                    break;
                }
                var name = Encoding.Unicode.GetString(buf, offset + 12, nameLen);
                var full = Path.Combine(_path, name);

                switch (action)
                {
                    case ActionAdded: FlushRename(); FireChanged(ChangeType.Created, full); break;
                    case ActionRemoved: FlushRename(); FireChanged(ChangeType.Deleted, full); break;
                    case ActionModified: FlushRename(); FireChanged(ChangeType.Modified, full); break;
                    case ActionRenamedOld: _pendingRename = full; break;
                    case ActionRenamedNew:
                        if (_pendingRename != null)
                        {
                            FireChanged(ChangeType.Renamed, full, _pendingRename);
                            _pendingRename = null;
                        }
                        else FireChanged(ChangeType.Created, full);
                        break;
                }
                if (next == 0) break;
                if (next < 12 || offset + next > len)
                {
                    FireError(new IOException("Malformed ReadDirectoryChangesW event chain"));
                    break;
                }
                offset += next;
            }
        }

        internal void RescanNow() => Rescan();

        private void Rescan() =>
            MonitorRescan.FireModifiedFiles(_path, FireError, (t, p) => FireChanged(t, p));

        // Coverage-gap signal: the overflow above may have hidden changes (including deletes the Modified-only rescan.
        internal void SignalGap()
        {
            try { GapDetected?.Invoke(this, EventArgs.Empty); }
            catch { }
        }

        private void FlushRename()
        {
            if (_pendingRename != null)
            {
                FireChanged(ChangeType.Deleted, _pendingRename);
                _pendingRename = null;
            }
        }

        private void FireChanged(ChangeType type, string path, string? oldPath = null)
        {
            var h = Changed;
            if (h != null)
            {
                try { h(this, new FileChangedEventArgs(type, path, oldPath)); }
                catch (Exception ex) { FireError(ex); }
            }
        }

        private void FireError(Exception ex)
        {
            var h = Error;
            if (h != null)
            {
                try { h(this, new MonitorErrorEventArgs(ex)); }
                catch { }
            }
        }

        private void SleepOrStop(int ms)
        {
            var end = DateTime.UtcNow.AddMilliseconds(ms);
            while (!_stopping && DateTime.UtcNow < end)
                Thread.Sleep(100);
        }

        public void Stop()
        {
            _stopping = true;
            var h = _dirHandle;
            if (h != IntPtr.Zero && h != new IntPtr(-1))
            {
                // Cancel the worker's pending overlapped read before joining so GetOverlappedResult unblocks cleanly.
                try { CancelIoEx(h, IntPtr.Zero); } catch { }
            }
            if (_worker != null && _worker.IsAlive)
            {
                var joined = _worker.Join(3000);
                _worker = null;
                if (joined) return;
            }
            // Worker is gone or stuck in a filter driver: claim and close the handle exactly once.
            var leftover = Interlocked.Exchange(ref _dirHandle, IntPtr.Zero);
            if (leftover != IntPtr.Zero && leftover != new IntPtr(-1))
                CloseHandle(leftover);
        }

        // Intentionally does not dispose _armed: the worker can still signal it on a retry path after Stop()'s bounded.
        public void Dispose() => Stop();
    }

    // Shared by the two watcher implementations: report every existing file as Modified so a missed event or overflow.
    internal static class MonitorRescan
    {
        internal static void FireModifiedFiles(string path, Action<Exception> onError, Action<ChangeType, string> fire)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    fire(ChangeType.Modified, file);
            }
            catch (Exception ex) { onError(ex); }
        }
    }

}
