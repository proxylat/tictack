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
    public class UsnJournalMonitor : IFileMonitor, IGapSource
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess,
            uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, uint nInBufferSize,
            [Out] byte[] lpOutBuffer, uint nOutBufferSize,
            out uint lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(IntPtr hFile, IntPtr lpOverlapped);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string? systemName, string name, out Luid luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges,
            ref TokenPrivileges newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenPrivileges
        {
            public uint PrivilegeCount;
            public Luid Luid;
            public uint Attributes;
        }

        private const uint TokenAdjustPrivileges = 0x20;
        private const uint TokenQuery = 0x08;
        private const uint SePrivilegeEnabled = 0x02;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(IntPtr hFile, out ByHandleFileInfo lpFileInformation);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenFileById(IntPtr hVolumeHint, ref FileIdDescriptor lpFileId,
            uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandle(IntPtr hFile, [Out] char[] lpszFilePath,
            uint cchFilePath, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetVolumeInformation(string rootPathName, [Out] char[]? volumeNameBuffer,
            uint volumeNameSize, out uint volumeSerialNumber, out uint maximumComponentLength,
            out uint fileSystemFlags, [Out] char[] fileSystemNameBuffer, uint fileSystemNameSize);

        // Skip volumes whose filesystem cannot yield NTFS V2 USN records.
        internal static bool RequiresNtfsSkip(string? fileSystemName) =>
            !string.IsNullOrEmpty(fileSystemName) && !fileSystemName.Equals("NTFS", StringComparison.OrdinalIgnoreCase);

        private static string? QueryFileSystemName(string rootPath)
        {
            try
            {
                var fs = new char[32];
                if (GetVolumeInformation(rootPath, null, 0, out _, out _, out _, fs, (uint)fs.Length))
                {
                    var nul = Array.IndexOf(fs, '\0');
                    return nul >= 0 ? new string(fs, 0, nul) : new string(fs);
                }
            }
            catch { }
            return null;
        }

        // FILE_ID_DESCRIPTOR (winioctl.h): dwSize(4) + Type(4) + union.
        [StructLayout(LayoutKind.Sequential)]
        internal struct FileIdDescriptor
        {
            public int Size;
            public int Type;
            public long FileId;
            public long UnionTail;
        }

        internal static readonly int FileIdDescriptorSize = Marshal.SizeOf<FileIdDescriptor>();

        // USN_JOURNAL_DATA_V0/V1 prefix: the id and head cursor drive the baseline; MaximumSize/AllocationDelta feed the.
        internal static (ulong JournalId, long NextUsn, ulong MaximumSize, ulong AllocationDelta) ParseJournalData(byte[] buf, uint bytesReturned)
        {
            if (buf.Length < 24 || bytesReturned < 24) return (0, 0, 0, 0);
            var id = BitConverter.ToUInt64(buf, 0);
            var next = BitConverter.ToInt64(buf, 16);
            if (buf.Length < 56 || bytesReturned < 56) return (id, next, 0, 0);
            return (id, next, BitConverter.ToUInt64(buf, 40), BitConverter.ToUInt64(buf, 48));
        }

        private static (ulong JournalId, long NextUsn, ulong MaximumSize, ulong AllocationDelta) QueryJournal(IntPtr volume, string device, string priv)
        {
            var outBuf = new byte[64];
            bool ok = DeviceIoControl(volume, FsctlQueryUsnJournal, IntPtr.Zero, 0,
                outBuf, (uint)outBuf.Length, out var ret, IntPtr.Zero);
            int err = Marshal.GetLastWin32Error();
            if (ok && ret >= 24)
                return ParseJournalData(outBuf, ret);
            // Failure diagnostics: which branch fired, raw handle, bytes returned, in-process control call, documented-shape.
            var (mountedOk, mountedErr) = TestVolumeMounted(volume);
            var sample = TrySampleShape(device);
            throw new IOException("FSCTL_QUERY_USN_JOURNAL failed on " + device +
                " [" + ProbeMarker + "] (Win32 " + err +
                ", ok=" + ok + ", bytes=" + ret +
                ", handle=0x" + volume.ToString("X", CultureInfo.InvariantCulture) +
                ", mounted-control=" + (mountedOk ? "ok" : "fail/Win32 " + mountedErr) +
                ", sample-shape=" + sample +
                ", priv=" + priv + "); " +
                "USN member skipped, watcher/polling fallback in effect.");
        }

        // READ_USN_JOURNAL_DATA_V0 input: StartUsn is exclusive, Timeout bounds the block so Stop() never waits out a.
        [StructLayout(LayoutKind.Sequential)]
        private struct ReadUsnInput
        {
            public long StartUsn;
            public uint ReasonMask;
            public uint ReturnOnlyOnClose;
            public ulong Timeout;
            public ulong BytesToWaitFor;
            public ulong UsnJournalID;
        }

        // winioctl.h: CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 61, METHOD_BUFFERED, FILE_ANY_ACCESS).
        internal const uint FsctlQueryUsnJournal = 0x000900f4;
        // winioctl.h: CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 46, METHOD_NEITHER, FILE_ANY_ACCESS).
        internal const uint FsctlReadUsnJournal = 0x000900bb;
        // winioctl.h: CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 42, METHOD_BUFFERED, FILE_ANY_ACCESS).
        internal const uint FsctlIsVolumeMounted = 0x000900a8;
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareAll = 0x00000007;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileAttributeDirectory = 0x00000010;

        private const uint ReasonFileCreate = 0x00000100;
        private const uint ReasonFileDelete = 0x00000200;
        private const uint ReasonRenameOldName = 0x00001000;
        private const uint ReasonRenameNewName = 0x00002000;
        private const uint ReasonClose = 0x80000000;
        // Any content or metadata change worth re-syncing.
        private const uint ReasonModifyMask = 0x00000001 | 0x00000002 | 0x00000004
            | 0x00000010 | 0x00000020 | 0x00000040 | 0x00000400 | 0x00000800
            | 0x00004000 | 0x00008000 | 0x00010000 | 0x00020000 | 0x00040000
            | 0x00080000 | 0x00100000 | 0x00200000 | 0x00400000 | 0x00800000;
        // NTFS-side pre-filter: a record reaches us only if it carries at least one of these reasons.
        internal const uint ReasonWatchMask = ReasonFileCreate | ReasonFileDelete
            | ReasonRenameOldName | ReasonRenameNewName | ReasonModifyMask;

        // Parsed USN_RECORD_V2/V3 common prefix (both versions share these field offsets; the V3-only tail past.
        internal sealed class UsnRecord
        {
            public ulong FileRef;
            public ulong ParentRef;
            public long Usn;
            public uint Reason;
            public uint Attributes;
            public string FileName = string.Empty;
        }

        private static readonly IntPtr InvalidHandle = new(-1);

        private readonly string _path;
        private readonly string _prefix;
        private readonly int _restartDelaySec;
        private readonly int _pollIntervalMs;
        private readonly string _volumeDevice;
        private Thread? _worker;
        private volatile bool _stopping;
        private readonly object _handleLock = new();
        private Microsoft.Win32.SafeHandles.SafeFileHandle? _volumeHandle;
        private readonly ManualResetEventSlim _armed = new(false);
        // Sleep gate for the poll loop.
        private readonly ManualResetEventSlim _wake = new(false);
        // Rename-old path by file reference number.
        private readonly Dictionary<ulong, string> _pendingOldNames = new();
        private readonly Queue<ulong> _pendingOldOrder = new();
        private const int RenameStashCap = 4096;
        // FRNs with a completed rename pair.
        private readonly HashSet<ulong> _renameTargets = new();
        private readonly Queue<ulong> _renameTargetOrder = new();
        // Silent-drop observability: every by-id resolve failure lands here, so a live test with an empty collection can.
        internal long ResolveFailures;
        // ParentRef pre-filter (usn_parent_prefilter): FRNs of every directory under the watched tree.
        private readonly HashSet<ulong> _watchDirFrns = new();
        private readonly bool _parentPrefilter;
        internal bool _prefilterActive;
        private readonly ILogger? _log;
        internal long PrefilteredSkips;
        internal long _recordsSeen;
        // Tree-delete gap signal (usn_resolve_gap): last fire instant for the 60s cooldown.
        private DateTime _lastResolveGapUtc = DateTime.MinValue;
        internal TimeSpan ResolveGapCooldown = TimeSpan.FromSeconds(60);
        private readonly bool _resolveGap;
        // Offline-window checkpoint (usn_checkpoint): persisted cursor the next run replays from.
        private readonly bool _checkpointEnabled;
        private readonly StateDb? _checkpointStore;
        private readonly object _cursorLock = new object();
        private ulong _cursorJournalId;
        private long _cursorUsn;
        private DateTime _lastCheckpointWriteUtc = DateTime.MinValue;
        private bool _caughtUpOnce;
        // Reused 32 KiB resolve buffer (worker thread only): NTFS paths reach 32K, and a small buffer silently drops deep.
        private readonly char[] _resolvePathBuf = new char[32768];
        private long _eventsEmitted;
        // Swappable for tests: production resolves FRNs via the OS, tests inject a fake mapping (native calls need Windows).
        internal Func<string, ulong?> FrnOfPath = NativeFrnOfPath;

        public event EventHandler<FileChangedEventArgs>? Changed;
        public event EventHandler<MonitorErrorEventArgs>? Error;
        public event EventHandler? GapDetected;

        public UsnJournalMonitor(string path, int restartDelaySec = 10, int pollIntervalMs = 200,
            bool parentPrefilter = true, ILogger? log = null,
            bool resolveGap = true, bool checkpointEnabled = true, StateDb? checkpointStore = null)
        {
            // No platform check here: translation and parsing are pure and unit-tested cross-platform; ProbeVolume/Start.
            _path = Path.GetFullPath(path);
            _prefix = _path.EndsWith(Path.DirectorySeparatorChar) ? _path : _path + Path.DirectorySeparatorChar;
            _restartDelaySec = Math.Max(1, restartDelaySec);
            // Floor blocks a typo from re-creating the busy-spin (proven by ProcMon: solid QUERY+READ, ~40% CPU idle).
            _pollIntervalMs = Math.Max(50, pollIntervalMs);
            _parentPrefilter = parentPrefilter;
            _log = log;
            _resolveGap = resolveGap;
            _checkpointEnabled = checkpointEnabled;
            _checkpointStore = checkpointStore;
            var root = Path.GetPathRoot(_path);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
                throw new NotSupportedException("USN journal is per-volume; UNC paths are not supported: " + path);
            _volumeDevice = @"\\.\" + root.TrimEnd('\\');
        }

        // fsutil enables SeManageVolumePrivilege before touching the journal: presence in the token is not enough.
        internal static string EnableVolumePrivileges()
        {
            if (!OperatingSystem.IsWindows())
                return "unsupported";
            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token)
                || token == IntPtr.Zero)
                return "token:err" + Marshal.GetLastWin32Error();
            try
            {
                var parts = new List<string>();
                foreach (var name in new[] { "SeManageVolumePrivilege", "SeBackupPrivilege" })
                {
                    if (!LookupPrivilegeValue(null, name, out var luid))
                    {
                        parts.Add(name + ":lookup-err" + Marshal.GetLastWin32Error());
                        continue;
                    }
                    var state = new TokenPrivileges { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };
                    bool adjusted = AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero);
                    int w = Marshal.GetLastWin32Error();
                    parts.Add(name + (adjusted && w == 0 ? ":ok" : ":err" + w));
                }
                return string.Join("/", parts);
            }
            finally { CloseHandle(token); }
        }

        // Opens the volume and reads the journal head.
        internal (ulong JournalId, long NextUsn, ulong MaximumSize, ulong AllocationDelta) ProbeVolume()
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("UsnJournalMonitor requires Windows/NTFS.");
            var root = Path.GetPathRoot(_path);
            var fsName = !string.IsNullOrEmpty(root) ? QueryFileSystemName(root) : null;
            if (RequiresNtfsSkip(fsName))
                throw new IOException("Volume " + root + " is " + fsName + "; USN journal monitoring requires NTFS — use watcher mode.");
            // Best-effort: Disabled privileges stay disabled until adjusted, and failure here keeps the existing probe-skip.
            var priv = EnableVolumePrivileges();
            var handle = CreateFile(_volumeDevice, GenericRead | GenericWrite, FileShareAll,
                IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle == InvalidHandle)
            {
                var err = Marshal.GetLastWin32Error();
                throw new IOException("Cannot open volume " + _volumeDevice +
                    " (Win32 " + err + "); USN journal needs elevation — run as admin/SYSTEM or use watcher mode.");
            }
            try
            {
                return QueryJournal(handle, _volumeDevice, priv);
            }
            finally { CloseHandle(handle); }
        }

        public void Start()
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("UsnJournalMonitor requires Windows/NTFS.");
            Stop();
            _stopping = false;
            _caughtUpOnce = false;
            _armed.Reset();
            _wake.Reset();
            _worker = new Thread(WorkerLoop) { IsBackground = true };
            _worker.Start();
            // Same contract as FileWatcherMonitor: do not return until the first read is armed, so no change slips through.
            _armed.Wait(TimeSpan.FromSeconds(10));
        }

        private void WorkerLoop()
        {
            var priv = EnableVolumePrivileges();
            while (!_stopping)
            {
                try
                {
                    // Same documented sample shape as ProbeVolume (see note there): minimal-access opens fail FSCTL delivery on some.
                    if (!TryOpenVolume()) continue;
                    if (_stopping) break;

                    // Seed before the head is captured: dirs created in between still deliver CREATE records at/after it.
                    var buf = new byte[64 * 1024];
                    if (!TrySeedJournal(priv, buf, out var journalId, out var lastUsn)) continue;
                    _armed.Set();
                    PollJournal(journalId, ref lastUsn, buf);
                }
                finally
                {
                    CloseVolumeHandle(cancelIo: false);
                }
                if (!_stopping) SleepOrStop(_restartDelaySec * 1000);
            }
        }

        private bool TryAcquireVolumeHandle(out Microsoft.Win32.SafeHandles.SafeFileHandle? handle, out bool addedRef)
        {
            addedRef = false;
            lock (_handleLock)
            {
                handle = _volumeHandle;
                if (handle == null || handle.IsInvalid || handle.IsClosed)
                {
                    handle = null;
                    return false;
                }
                handle.DangerousAddRef(ref addedRef);
                return addedRef;
            }
        }

        private void CloseVolumeHandle(bool cancelIo)
        {
            Microsoft.Win32.SafeHandles.SafeFileHandle? h;
            lock (_handleLock)
            {
                h = _volumeHandle;
                _volumeHandle = null;
            }
            if (h == null || h.IsInvalid) return;
            if (cancelIo)
            {
                bool added = false;
                try
                {
                    h.DangerousAddRef(ref added);
                    if (added) CancelIoEx(h.DangerousGetHandle(), IntPtr.Zero);
                }
                catch { }
                finally
                {
                    if (added) h.DangerousRelease();
                }
            }
            try { h.Dispose(); } catch { }
        }

        private bool TryOpenVolume()
        {
            var raw = CreateFile(_volumeDevice, GenericRead | GenericWrite, FileShareAll,
                IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (raw == InvalidHandle || raw == IntPtr.Zero)
            {
                _armed.Set();
                FireError(new IOException("Failed to open volume: " + _volumeDevice));
                SleepOrStop(_restartDelaySec * 1000);
                return false;
            }
            var sfh = new Microsoft.Win32.SafeHandles.SafeFileHandle(raw, ownsHandle: true);
            lock (_handleLock)
            {
                if (_stopping)
                {
                    sfh.Dispose();
                    return false;
                }
                _volumeHandle = sfh;
            }
            return true;
        }

        private bool TrySeedJournal(string priv, byte[] buf, out ulong journalId, out long lastUsn)
        {
            SeedWatchDirs();
            journalId = 0;
            lastUsn = 0;
            ulong journalMaxSize;
            if (!TryAcquireVolumeHandle(out var vh, out var addedRef)) return false;
            try
            {
                var h = vh!.DangerousGetHandle();
                try { (journalId, lastUsn, journalMaxSize, _) = QueryJournal(h, _volumeDevice, priv); }
                catch (Exception ex)
                {
                    _armed.Set();
                    FireError(ex);
                    SleepOrStop(_restartDelaySec * 1000);
                    return false;
                }
                // First run only: replay the offline window from the persisted checkpoint.
                if (!_caughtUpOnce)
                {
                    _caughtUpOnce = true;
                    lastUsn = TryCatchUpOffline(h, journalId, lastUsn, buf);
                }
            }
            finally
            {
                if (addedRef) vh!.DangerousRelease();
            }

            // Seed receipt: dir count proves the tree was covered, journal+head are the baseline the re-baseline line.
            var leaf = Path.GetFileName(_path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(leaf)) leaf = _path;
            if (_prefilterActive)
                _log?.Debug("USN seeded: " + leaf + ": " + _watchDirFrns.Count + " dirs, journal=" + journalId + ", from=" + lastUsn);
            else
                _log?.Debug("USN seeded: " + leaf + ": journal=" + journalId + ", from=" + lastUsn + " (prefilter off)");
            // A small journal wraps in minutes on a busy volume, turning every poll into a re-baseline loop.
            if (journalMaxSize > 0 && journalMaxSize < 128UL * 1024 * 1024)
            {
                var drive = _volumeDevice.Length >= 2 ? _volumeDevice.Substring(_volumeDevice.Length - 2) : _volumeDevice;
                _log?.Warn("USN journal is " + (journalMaxSize / 1024 / 1024) + "MB on " + _volumeDevice
                    + "; consider: fsutil usn createjournal m=134217728 a=8388608 " + drive);
            }
            return true;
        }

        private void PollJournal(ulong journalId, ref long lastUsn, byte[] buf)
        {
            while (!_stopping)
            {
                List<UsnRecord>? records = null;
                try
                {
                    if (!TryAcquireVolumeHandle(out var vh, out var addedRef)) break;
                    bool headJumped;
                    try
                    {
                        records = ReadJournal(vh!.DangerousGetHandle(), journalId, ref lastUsn, buf, out headJumped);
                    }
                    finally
                    {
                        if (addedRef) vh!.DangerousRelease();
                    }
                    // A head jump skipped events the cursor can never revisit: same covering scan as a recreation.
                    if (headJumped) SignalGap();
                }
                catch (UsnJournalReadException jex)
                {
                    // Same recovery for every read failure; the Win32 code in the error line is the diagnosis (wrap vs deletion vs.
                    FireError(jex);
                    _log?.Info("USN journal unreadable (Win32 " + jex.Win32Code + ") on " + _volumeDevice
                        + ", re-baselining at new head (gap covered by on-demand rescan).");
                    SignalGap();
                    break;
                }
                catch (Exception ex)
                {
                    FireError(ex);
                    _log?.Info("USN journal read failed on " + _volumeDevice
                        + ", re-baselining at new head (gap covered by on-demand rescan).");
                    SignalGap();
                    break;
                }
                if (records != null)
                {
                    if (records.Count == 0)
                    {
                        // The read should block up to Timeout seconds, but some stacks return instantly when caught up — without this the.
                        SleepOrStop(_pollIntervalMs);
                    }
                    else
                    {
                        foreach (var rec in records)
                        {
                            if (_stopping) break;
                            Dispatch(rec);
                        }
                    }
                    WriteCheckpointIfDue(journalId, lastUsn);
                }
            }
        }

        internal void Dispatch(UsnRecord rec)
        {
            _recordsSeen++;
            if (_log != null)
                _log.Debug("USN usn=" + rec.Usn + " reason=0x" + rec.Reason.ToString("X8", System.Globalization.CultureInfo.InvariantCulture)
                    + " name=" + rec.FileName + " parent=" + rec.ParentRef);
            // Volume-wide journal: most records belong to other apps.
            if (!IsWatchedParent(rec.ParentRef)) { PrefilteredSkips++; return; }
            var evt = TranslateRecord(rec, ResolvePath);
            if (evt != null) { _eventsEmitted++; FireChanged(evt.ChangeType, evt.FullPath, evt.OldFullPath); }
        }

        // Coverage-gap signal: a journal re-baseline skips the records between the old cursor and the new head.
        internal void SignalGap()
        {
            try { GapDetected?.Invoke(this, EventArgs.Empty); }
            catch { }
        }

        // Pure translation step, separated for testing: parse and rename pairing without touching the volume.
        internal FileChangedEventArgs? TranslateRecord(UsnRecord rec, Func<ulong, string?> resolvePath)
        {
            bool isDir = (rec.Attributes & FileAttributeDirectory) != 0;
            ChangeType type;
            string? oldPath = null;
            if ((rec.Reason & ReasonFileDelete) != 0)
            {
                type = ChangeType.Deleted;
                _pendingOldNames.Remove(rec.FileRef);
                _renameTargets.Remove(rec.FileRef);
                // FRN lifecycle end: a later reuse starts untracked.
                if (isDir) _watchDirFrns.Remove(rec.FileRef);
            }
            else if ((rec.Reason & ReasonRenameOldName) != 0)
            {
                StashRenameOldName(rec, resolvePath);
                return null;
            }
            else if ((rec.Reason & ReasonRenameNewName) != 0)
            {
                var paired = TryPairRenameNewName(rec, resolvePath, isDir, out oldPath);
                if (paired == null) return null;
                type = paired.Value;
            }
            else
            {
                var classified = ClassifyCreateOrModify(rec, isDir);
                if (classified == null) return null;
                type = classified.Value;
            }

            string? full = ResolveEventPath(rec, resolvePath, type);
            if (full == null) return null;
            // A rename whose old path resolved outside the watched tree is a creation as far as the destination is concerned.
            if (type == ChangeType.Renamed && (oldPath == null || UnderWatch(oldPath) == null))
                return new FileChangedEventArgs(ChangeType.Created, full);
            return new FileChangedEventArgs(type, full, oldPath);
        }

        private void StashRenameOldName(UsnRecord rec, Func<ulong, string?> resolvePath)
        {
            // By the time the journal is read the file has already moved, so opening it by id returns the NEW path.
            var oldFull = UnderWatch(CombineParent(rec, resolvePath));
            if (oldFull != null)
            {
                // FIFO at the cap: stale queue stubs (already paired or deleted FRNs) drain without effect until one live entry.
                while (_pendingOldNames.Count >= RenameStashCap && _pendingOldOrder.Count > 0)
                    _pendingOldNames.Remove(_pendingOldOrder.Dequeue());
                _pendingOldNames[rec.FileRef] = oldFull;
                _pendingOldOrder.Enqueue(rec.FileRef);
            }
        }

        private ChangeType? TryPairRenameNewName(UsnRecord rec, Func<ulong, string?> resolvePath, bool isDir, out string? oldPath)
        {
            ChangeType type = ChangeType.Renamed;
            if (!_pendingOldNames.Remove(rec.FileRef, out oldPath))
            {
                // Duplicate delivery of an already-paired rename (same FRN): the rename event covered it, stay silent.
                if (_renameTargets.Contains(rec.FileRef)) return null;
                // Rename into the watched tree (or a missed old-name): report as creation of the new name.
                type = ChangeType.Created;
            }
            else
            {
                while (_renameTargets.Count >= RenameStashCap && _renameTargetOrder.Count > 0)
                    _renameTargets.Remove(_renameTargetOrder.Dequeue());
                _renameTargets.Add(rec.FileRef);
                _renameTargetOrder.Enqueue(rec.FileRef);
            }
            if (isDir && _parentPrefilter && _watchDirFrns.Contains(rec.ParentRef))
            {
                // Directory moved (or created) into the tree: track it plus its subtree, closing the move-in gap.
                _watchDirFrns.Add(rec.FileRef);
                AddSubtreeFrns(CombineParent(rec, resolvePath));
            }
            return type;
        }

        private ChangeType? ClassifyCreateOrModify(UsnRecord rec, bool isDir)
        {
            if ((rec.Reason & ReasonFileCreate) != 0)
            {
                // Create record for an already-paired rename target (same FRN): duplicate delivery of the new link, stay silent.
                if (_renameTargets.Contains(rec.FileRef)) return null;
                if (isDir && _parentPrefilter && _watchDirFrns.Contains(rec.ParentRef))
                    _watchDirFrns.Add(rec.FileRef);
                return ChangeType.Created;
            }
            else if ((rec.Reason & ReasonModifyMask) != 0)
            {
                // Directory mtime churns on every child change; the watcher has the same noise, but USN parity only needs dir.
                if (isDir) return null;
                return ChangeType.Modified;
            }
            else
            {
                return null;
            }
        }

        private string? ResolveEventPath(UsnRecord rec, Func<ulong, string?> resolvePath, ChangeType type)
        {
            string? full;
            if (type == ChangeType.Deleted)
            {
                // Deleted files cannot be opened by id; resolve through the (usually surviving) parent directory instead.
                var combined = CombineParent(rec, resolvePath);
                if (combined == null)
                    NoteUnresolvedDelete(rec.ParentRef);
                full = UnderWatch(combined);
            }
            else
            {
                // Event-time path first: by the time the journal is read the file may have moved (by-id then reports the NEW.
                full = UnderWatch(CombineParent(rec, resolvePath) ?? resolvePath(rec.FileRef));
            }
            return full;
        }

        // Tree-delete signal: a delete whose parent was a TRACKED dir but no longer resolves means the parent chain.
        internal void NoteUnresolvedDelete(ulong parentRef)
        {
            if (!_resolveGap || !_prefilterActive || !_watchDirFrns.Contains(parentRef)) return;
            var now = DateTime.UtcNow;
            if (now - _lastResolveGapUtc < ResolveGapCooldown) return;
            _lastResolveGapUtc = now;
            _log?.Info("USN delete with unresolvable tracked parent, covering scan picks up the deletes. [" + _path + "]");
            SignalGap();
        }

        // Checkpoint decision (pure, for tests): replay the stored cursor only when the journal is the same one and the.
        internal static bool CheckpointCoversGap(ulong storedId, long storedUsn, ulong journalId, long headUsn) =>
            CheckpointGapReason(storedId, storedUsn, journalId, headUsn) == null;

        // Null = the checkpoint covers the offline window (replay from it).
        internal static string? CheckpointGapReason(ulong storedId, long storedUsn, ulong journalId, long headUsn)
        {
            if (storedId != journalId)
                return "journal id changed (stored=" + storedId + " current=" + journalId + ")";
            if (storedUsn < 0)
                return "negative stored cursor (" + storedUsn + ")";
            if (storedUsn >= headUsn)
                return "stored cursor at/past head (stored=" + storedUsn + " head=" + headUsn + ")";
            return null;
        }

        private static string? CombineParent(UsnRecord rec, Func<ulong, string?> resolvePath)
        {
            var parent = resolvePath(rec.ParentRef);
            if (parent == null) return null;
            return Path.Combine(parent, rec.FileName);
        }

        // Null unless the path is the watched root or inside it (boundary-aware: /a/src must not match /a/src2/f).
        private string? UnderWatch(string? fullPath)
        {
            if (fullPath == null) return null;
            if (fullPath.Equals(_path, StringComparison.OrdinalIgnoreCase)) return fullPath;
            if (fullPath.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase)) return fullPath;
            return null;
        }

        internal string? ResolvePath(ulong fileRef)
        {
            if (!TryAcquireVolumeHandle(out var vh, out var addedRef)) return null;
            IntPtr fh;
            try
            {
                var desc = new FileIdDescriptor { Size = FileIdDescriptorSize, Type = 0, FileId = (long)fileRef };
                fh = OpenFileById(vh!.DangerousGetHandle(), ref desc, 0, FileShareAll, IntPtr.Zero, FileFlagBackupSemantics);
            }
            finally
            {
                if (addedRef) vh!.DangerousRelease();
            }
            if (fh == InvalidHandle || fh == IntPtr.Zero) { Interlocked.Increment(ref ResolveFailures); return null; }
            try
            {
                var buf = _resolvePathBuf;
                var len = GetFinalPathNameByHandle(fh, buf, (uint)buf.Length, 0);
                if (len == 0 || len >= (uint)buf.Length) { Interlocked.Increment(ref ResolveFailures); return null; }
                var p = new string(buf, 0, (int)len);
                // GetFinalPathNameByHandle returns \\?\C:\...; strip to the plain DOS path so downstream long-path handling.
                const string prefix = @"\\?\";
                if (p.StartsWith(prefix, StringComparison.Ordinal))
                    p = p.Substring(prefix.Length);
                return p;
            }
            finally { CloseHandle(fh); }
        }

        // Pack=4 is load-bearing: the native BY_HANDLE_FILE_INFORMATION is 52 bytes with 4-aligned fields.
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct ByHandleFileInfo
        {
            public uint FileAttributes;
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        private static ulong? NativeFrnOfPath(string path)
        {
            if (!OperatingSystem.IsWindows()) return null;
            IntPtr h;
            try
            {
                h = CreateFile(path, 0, FileShareAll, IntPtr.Zero, OpenExisting,
                    FileFlagBackupSemantics, IntPtr.Zero);
            }
            catch { return null; }
            if (h == InvalidHandle || h == IntPtr.Zero) return null;
            try
            {
                if (!GetFileInformationByHandle(h, out var info)) return null;
                return ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            }
            finally { CloseHandle(h); }
        }

        // Seeds the ParentRef pre-filter: the FRN of the watched root plus every directory beneath it.
        internal void SeedWatchDirs()
        {
            _watchDirFrns.Clear();
            _prefilterActive = false;
            if (!_parentPrefilter) return;
            try
            {
                foreach (var d in Directory.EnumerateDirectories(_path, "*", SearchOption.AllDirectories)
                    .Prepend(_path))
                {
                    ulong? frn;
                    try { frn = FrnOfPath(d); }
                    catch (Exception ex)
                    {
                        _watchDirFrns.Clear();
                        _log?.Warn("USN prefilter seed failed on '" + d + "', prefilter off for this run: " + ex.Message);
                        return;
                    }
                    if (frn != null) _watchDirFrns.Add(frn.Value);
                }
            }
            catch (Exception ex)
            {
                _watchDirFrns.Clear();
                _log?.Warn("USN prefilter seed aborted, prefilter off for this run: " + ex.Message);
                return;
            }
            _prefilterActive = _watchDirFrns.Count > 0;
        }

        internal bool IsWatchedParent(ulong parentRef)
        {
            return !_prefilterActive || _watchDirFrns.Contains(parentRef);
        }

        private static readonly EnumerationOptions SafeDirEnumOpts = new()
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };

        private void AddSubtreeFrns(string? root)
        {
            if (root == null || !_prefilterActive) return;
            IEnumerable<string> dirs;
            try
            {
                dirs = Directory.EnumerateDirectories(root, "*", SafeDirEnumOpts)
                    .Prepend(root);
            }
            catch { return; }
            foreach (var d in dirs)
            {
                ulong? frn;
                try { frn = FrnOfPath(d); }
                catch { continue; }
                if (frn != null) _watchDirFrns.Add(frn.Value);
            }
        }

        internal static bool TryParseRecord(byte[] buf, int offset, out UsnRecord? record)
        {
            record = null;
            // True USN_RECORD_V2 layout (winioctl.h): RecordLength@0, Major@4, FileRef@8, ParentRef@16, Usn@24, TimeStamp@32.
            if (offset < 0 || offset > buf.Length || buf.Length - offset < 60) return false;
            uint recLen = BitConverter.ToUInt32(buf, offset);
            if (recLen < 60 || (uint)offset + recLen > (uint)buf.Length) return false;
            ushort major = BitConverter.ToUInt16(buf, offset + 4);
            if (major != 2) return false;
            ushort nameLen = BitConverter.ToUInt16(buf, offset + 56);
            ushort nameOff = BitConverter.ToUInt16(buf, offset + 58);
            if (nameOff < 60 || (nameLen & 1) != 0 || nameOff + nameLen > recLen) return false;
            var fileName = Encoding.Unicode.GetString(buf, offset + nameOff, nameLen);
            if (fileName.Contains('\\') || fileName.Contains('/') || fileName.Contains('\0') || fileName == "..")
                return false;
            record = new UsnRecord
            {
                FileRef = BitConverter.ToUInt64(buf, offset + 8),
                ParentRef = BitConverter.ToUInt64(buf, offset + 16),
                Usn = BitConverter.ToInt64(buf, offset + 24),
                Reason = BitConverter.ToUInt32(buf, offset + 40),
                Attributes = BitConverter.ToUInt32(buf, offset + 52),
                FileName = fileName,
            };
            return true;
        }

        // Baked into the failure message so a pasted line proves which binary produced it.
        private const string ProbeMarker = "probe-v5";

        // In-probe control: the trivial ioctl on the same handle.
        private static (bool Ok, int Win32) TestVolumeMounted(IntPtr volume)
        {
            if (!DeviceIoControl(volume, FsctlIsVolumeMounted, IntPtr.Zero, 0,
                    Array.Empty<byte>(), 0, out _, IntPtr.Zero))
                return (false, Marshal.GetLastWin32Error());
            return (true, 0);
        }

        // probe-v4: retry the query on a fresh handle of the same documented shape.
        private static string TrySampleShape(string device)
        {
            var handle = CreateFile(device, GenericRead | GenericWrite, FileShareAll,
                IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle == InvalidHandle)
                return "open-err" + Marshal.GetLastWin32Error();
            try
            {
                var outBuf = new byte[64];
                bool ok = DeviceIoControl(handle, FsctlQueryUsnJournal, IntPtr.Zero, 0,
                    outBuf, (uint)outBuf.Length, out var ret, IntPtr.Zero);
                int err = Marshal.GetLastWin32Error();
                return ok && ret >= 24 ? "ok" : "fail/Win32 " + err;
            }
            finally { CloseHandle(handle); }
        }

        // Typed read failure: the Win32 code is the diagnosis (journal deleted vs invalid cursor vs access denied), so it.
        internal sealed class UsnJournalReadException : IOException
        {
            public int Win32Code { get; }
            public UsnJournalReadException(int win32)
                : base("FSCTL_READ_USN_JOURNAL_DATA failed (Win32 " + win32 + ").")
            {
                Win32Code = win32;
            }
        }

        // Reads one batch; advances lastUsn past the records returned.
        private static List<UsnRecord> ReadJournal(IntPtr volume, ulong journalId, ref long lastUsn, byte[] buf, out bool headJumped)
        {
            var input = new ReadUsnInput
            {
                StartUsn = lastUsn,
                ReasonMask = ReasonWatchMask,
                ReturnOnlyOnClose = 0,
                Timeout = 5,
                BytesToWaitFor = 1,
                UsnJournalID = journalId,
            };
            var size = Marshal.SizeOf<ReadUsnInput>();
            var ptr = Marshal.AllocHGlobal(size);
            headJumped = false;
            try
            {
                Marshal.StructureToPtr(input, ptr, false);
                if (!DeviceIoControl(volume, FsctlReadUsnJournal, ptr, (uint)size,
                        buf, (uint)buf.Length, out var ret, IntPtr.Zero))
                {
                    // Capture immediately: any later call may overwrite it.
                    throw new UsnJournalReadException(Marshal.GetLastWin32Error());
                }
                var records = new List<UsnRecord>();
                // First 8 bytes are the next-USN cursor, records follow.
                long headUsn = ret >= 8 ? BitConverter.ToInt64(buf, 0) : lastUsn;
                long floor = lastUsn;
                int off = 8;
                while (off + 4 <= ret)
                {
                    uint recLen = BitConverter.ToUInt32(buf, off);
                    if (recLen == 0 || off + recLen > ret) break;
                    if (TryParseRecord(buf, off, out var rec) && rec != null && rec.Usn > floor)
                    {
                        records.Add(rec);
                        if (rec.Usn > lastUsn) lastUsn = rec.Usn;
                    }
                    off += (int)recLen;
                }
                // Unparseable records (overflow-safe delta check).
                if (records.Count == 0 && headUsn > lastUsn && headUsn - lastUsn > 8 * 1024 * 1024)
                {
                    lastUsn = headUsn;
                    headJumped = true;
                }
                return records;
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }

        // Offline-window replay: reads [storedUsn, head) through the normal batch path and dispatches it, so changes made.
        private long TryCatchUpOffline(IntPtr volume, ulong journalId, long headUsn, byte[] buf)
        {
            if (!_checkpointEnabled || _checkpointStore == null) return headUsn;
            (ulong journalId, long lastUsn)? cp;
            try { cp = _checkpointStore.GetUsnCheckpoint(); }
            catch (Exception ex)
            {
                _log?.Info("USN checkpoint unreadable [" + _path + "], starting at head (journal=" + journalId + " head=" + headUsn + "): " + ex.Message);
                return headUsn;
            }
            if (cp == null)
            {
                _log?.Info("USN no checkpoint stored [" + _path + "], starting at head (journal=" + journalId + " head=" + headUsn + "); initial walk covers the window.");
                return headUsn;
            }
            // Normal clean stop: the final write landed exactly on head, so there is no offline window.
            if (cp.Value.journalId == journalId && cp.Value.lastUsn == headUsn)
            {
                _log?.Debug("USN cursor current [" + _path + "] (journal=" + journalId + " usn=" + headUsn + "), nothing to replay.");
                return headUsn;
            }
            var gapReason = CheckpointGapReason(cp.Value.journalId, cp.Value.lastUsn, journalId, headUsn);
            if (gapReason != null)
            {
                _log?.Info("USN checkpoint unusable [" + _path + "] (" + gapReason + "), starting at head (journal=" + journalId + " head=" + headUsn + "); initial walk covers the window.");
                return headUsn;
            }
            var lastUsn = cp.Value.lastUsn;
            var replayed = 0;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            try
            {
                while (!_stopping && lastUsn < headUsn && replayed < 100000 && DateTime.UtcNow < deadline)
                {
                    var batch = ReadJournal(volume, journalId, ref lastUsn, buf, out _);
                    if (batch.Count == 0) break;
                    foreach (var rec in batch)
                    {
                        if (_stopping) break;
                        Dispatch(rec);
                        replayed++;
                    }
                }
            }
            catch (UsnJournalReadException ex)
            {
                _log?.Info("USN offline catch-up abandoned [" + _path + "] (Win32 " + ex.Win32Code + "), starting at head (journal=" + journalId + " head=" + headUsn + ").");
                return headUsn;
            }
            if (lastUsn < headUsn)
                _log?.Debug("USN offline catch-up [" + _path + "] hit its bounds after " + replayed + " record(s) (journal=" + journalId + " stored=" + cp.Value.lastUsn + " head=" + headUsn + "), resuming at head; initial walk covers the rest.");
            else if (replayed > 0)
                _log?.Debug("USN offline catch-up [" + _path + "] replayed " + replayed + " record(s) (journal=" + journalId + " " + cp.Value.lastUsn + " -> " + headUsn + ").");
            return lastUsn;
        }

        // Live cursor pair for Stop()'s final write, plus the 30s periodic persist.
        private void WriteCheckpointIfDue(ulong journalId, long lastUsn)
        {
            if (!_checkpointEnabled || _checkpointStore == null) return;
            lock (_cursorLock) { _cursorJournalId = journalId; _cursorUsn = lastUsn; }
            var now = DateTime.UtcNow;
            if (now - _lastCheckpointWriteUtc < TimeSpan.FromSeconds(30)) return;
            _lastCheckpointWriteUtc = now;
            try { _checkpointStore.SetUsnCheckpoint(journalId, lastUsn); }
            catch (Exception ex) { _log?.Debug("USN checkpoint write failed: " + ex.Message); }
        }

        private void FireChanged(ChangeType type, string path, string? oldPath = null)
        {
            var handler = Changed;
            if (handler == null) return;
            try { handler(this, new FileChangedEventArgs(type, path, oldPath)); }
            catch (Exception ex) { FireError(ex); }
        }

        private void FireError(Exception ex)
        {
            var handler = Error;
            if (handler == null) return;
            try { handler(this, new MonitorErrorEventArgs(ex)); }
            catch { }
        }

        private void SleepOrStop(int ms)
        {
            try { _wake.Wait(ms); } catch (ObjectDisposedException) { }
        }

        public void Stop()
        {
            // Final checkpoint first, while the cursor is fresh: a clean stop restarts with ~zero replay.
            if (_checkpointEnabled && _checkpointStore != null)
            {
                try
                {
                    ulong j;
                    long u;
                    lock (_cursorLock) { j = _cursorJournalId; u = _cursorUsn; }
                    if (j != 0) _checkpointStore.SetUsnCheckpoint(j, u);
                }
                catch { }
            }
            _stopping = true;
            _armed.Set();
            _wake.Set();
            // Cancel the blocked DeviceIoControl before releasing the SafeFileHandle.
            CloseVolumeHandle(cancelIo: true);
            var worker = _worker;
            _worker = null;
            try { worker?.Join(TimeSpan.FromSeconds(10)); } catch { }
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            Stop();
            _armed.Dispose();
            _wake.Dispose();
        }
    }
}
