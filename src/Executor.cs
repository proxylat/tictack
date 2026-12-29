using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace TicTack
{
    internal enum CopyCheckpoint
    {
        TempCreated,
        DataFlushed,
        BeforeCommit,
        AfterCommit
    }

    public enum FileDurability
    {
        Full,
        FDataSync,
        RenameOnly
    }

    // Amortizes destination-directory fsyncs over a batch (dir_sync=per-batch): per-file copies record their parent.
    public sealed class DirSyncBatcher
    {
        private readonly HashSet<string> _dirs = new(StringComparer.Ordinal);
        private readonly object _gate = new();

        public void Record(string? dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            lock (_gate) _dirs.Add(dir);
        }

        public bool FlushAll(ILogger? log)
        {
            string[] snapshot;
            lock (_gate)
            {
                if (_dirs.Count == 0) return true;
                snapshot = new string[_dirs.Count];
                _dirs.CopyTo(snapshot);
                _dirs.Clear();
            }
            foreach (var d in snapshot)
            {
                if (!Directory.Exists(d)) continue;
                if (CopyAction.FlushDirectory(d)) continue;
                log?.Warn("Directory fsync failed: " + d + CopyAction.DirSyncDetail());
                lock (_gate)
                {
                    foreach (var rest in snapshot)
                    {
                        if (Directory.Exists(rest)) _dirs.Add(rest);
                    }
                }
                return false;
            }
            return true;
        }
    }

    // Copy-phase output for the pipelined completer (complete_mode=pipelined): everything the complete phase needs.
    internal sealed class TempCopyResult
    {
        public bool Success { get; set; }
        public string? ErrorMessage { get; set; }
        public bool Retryable { get; set; }
        public string Dst { get; set; } = "";
        public string Tmp { get; set; } = "";
        public string? SourceHash { get; set; }
        public long BytesCopied { get; set; }
        public double CopyMs { get; set; } = -1;

        public static TempCopyResult Fail(string message, bool retryable = false) =>
            new TempCopyResult { Success = false, ErrorMessage = message, Retryable = retryable };
    }

    public sealed class CopyAction : IFileAction
    {
        private readonly IFileAccessor _accessor;
        private readonly FileDurability _durability;
        private readonly Action<CopyCheckpoint>? _checkpoint;
        private readonly ILogger? _log;

        [DllImport("libc", EntryPoint = "open", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        static extern int OpenDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
        static extern int Fsync(int fd);

        [DllImport("libc", EntryPoint = "fdatasync", SetLastError = true)]
        static extern int Fdatasync(int fd);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        static extern int Close(int fd);

        const int O_RDONLY = 0;
        const int O_DIRECTORY = 0x10000;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, uint nInBufferSize,
            IntPtr lpOutBuffer, uint nOutBufferSize,
            out uint lpBytesReturned, IntPtr lpOverlapped);

        const uint FSCTL_SET_SPARSE = 0x000900C4;
        const uint FSCTL_QUERY_ALLOCATED_RANGES = 0x000940CF;
        const int ERROR_MORE_DATA = 234;

        [StructLayout(LayoutKind.Sequential)]
        struct FILE_ALLOCATED_RANGE_BUFFER
        {
            public long FileOffset;
            public long Length;
        }

        // Directory fsync on Windows: open the directory with backup semantics and flush it, so the rename entry itself.
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateDirectoryHandle(string lpFileName, uint dwDesiredAccess,
            uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FlushFileBuffers(IntPtr hFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        const uint WIN_GENERIC_READ = 0x80000000;
        const uint WIN_GENERIC_WRITE = 0x40000000;
        const uint WIN_SHARE_ALL = 0x7;
        const uint WIN_OPEN_EXISTING = 3;
        const uint WIN_FLAG_BACKUP_SEMANTICS = 0x02000000;

        public CopyAction(IFileAccessor accessor, bool fullDurability = true, ILogger? log = null)
            : this(accessor, fullDurability ? FileDurability.Full : FileDurability.RenameOnly, null, log)
        {
        }

        public CopyAction(IFileAccessor accessor, FileDurability durability, ILogger? log = null)
            : this(accessor, durability, null, log)
        {
        }

        internal CopyAction(IFileAccessor accessor, bool fullDurability, Action<CopyCheckpoint>? checkpoint, ILogger? log = null)
            : this(accessor, fullDurability ? FileDurability.Full : FileDurability.RenameOnly, checkpoint, log)
        {
        }

        internal CopyAction(IFileAccessor accessor, FileDurability durability, Action<CopyCheckpoint>? checkpoint, ILogger? log = null)
        {
            _accessor = accessor;
            if (durability == FileDurability.FDataSync && !OperatingSystem.IsLinux())
            {
                log?.Debug("fdatasync is Linux-only, using full durability on " + Environment.OSVersion.Platform);
                durability = FileDurability.Full;
            }
            _durability = durability;
            _checkpoint = checkpoint;
            _log = log;
        }

        // When set (dir_sync=per-batch), per-file directory fsyncs are skipped; the owner must call FlushAll before.
        public DirSyncBatcher? DirBatch { get; set; }

        // Off by default.
        public bool ComputeSourceHash { get; set; }
        public long MinFreeBytes { get; set; }
        public long ResumeThresholdBytes { get; set; } = 16L * 1024 * 1024;
        internal Func<string, long>? FreeSpaceOverride { get; set; }

        public async Task<ActionResult> ExecuteAsync(FileActionArgs args, CancellationToken ct)
        {
            // Inline mode: copy then complete on this thread — same order, checkpoints, and errors as the split phases below.
            var tmp = await CopyToTempAsync(args, ct);
            if (!tmp.Success)
                return ActionResult.Fail(tmp.ErrorMessage ?? "Copy failed", tmp.Retryable);
            return CompleteTemp(tmp, ct);
        }

        // Copy phase: probe, stream bytes to .tictack.tmp, stamp the source mtime.
        internal async Task<TempCopyResult> CopyToTempAsync(FileActionArgs args, CancellationToken ct)
        {
            try
            {
                var src = args.ChangeEvent.FullPath;
                var dst = PathUtil.EnsureExtended(args.DestPath);
                var tmp = dst + ".tictack.tmp";

                if (MinFreeBytes > 0
                    && !DiskSpaceGuard.HasHeadroom(args.DestPath, args.SourceSnapshot?.Length ?? 0, MinFreeBytes, out var avail, FreeSpaceOverride))
                {
                    return TempCopyResult.Fail(
                        $"Destination low on free space ({avail / (1024 * 1024)} MiB available, need headroom for min_free_gb).",
                        retryable: false);
                }

                var srcAttributes = args.SourceSnapshot?.Attributes;
                if (!srcAttributes.HasValue && FileSnapshot.TryRead(src, out var currentSnap))
                    srcAttributes = currentSnap.Attributes;
                if (IsReparseSource(src, args.SourceRoot, srcAttributes))
                    return TempCopyResult.Fail("Refusing to copy symlink/reparse point: " + src, retryable: false);

                var dir = PathUtil.EnsureExtended(Path.GetDirectoryName(dst) ?? "");
                if (!string.IsNullOrEmpty(dir) && !DurableIo.EnsureDirectoryDurable(dir))
                    throw new IOException("Could not fsync destination directory" + DirSyncDetail());

                using (var probe = _accessor.OpenRead(src))
                    probe.ReadByte();

                var isSparse = (srcAttributes.GetValueOrDefault() & FileAttributes.SparseFile) == FileAttributes.SparseFile;

                var (bytesCopied, copyMs, sourceHash) = await StreamToTempAsync(src, tmp, args.DestPath, isSparse, args.SourceSnapshot, ct);
                StampTempMtime(tmp, src, args, dst);
                return new TempCopyResult
                {
                    Success = true,
                    Dst = dst,
                    Tmp = tmp,
                    SourceHash = sourceHash,
                    BytesCopied = bytesCopied,
                    CopyMs = copyMs
                };
            }
            catch (UnauthorizedAccessException ex) { return TempCopyResult.Fail(ex.Message); }
            catch (DirectoryNotFoundException ex) { return TempCopyResult.Fail(ex.Message); }
            catch (PathTooLongException ex) { return TempCopyResult.Fail(ex.Message); }
            catch (NotSupportedException ex) { return TempCopyResult.Fail(ex.Message); }
            // Retryable: sharing violations and transient IO.
            catch (IOException ex)
            {
                if (DiskSpaceGuard.IsDiskFull(ex))
                {
                    CleanupTemp(args.DestPath, force: true);
                    return TempCopyResult.Fail("Destination disk full: " + ex.Message, retryable: false);
                }
                CleanupTemp(args.DestPath, force: false);
                return TempCopyResult.Fail(ex.Message, retryable: true);
            }
            catch (Win32Exception ex) { CleanupTemp(args.DestPath, force: false); return TempCopyResult.Fail(ex.Message, retryable: true); }
        }

        private static void CleanupTemp(string destPath, bool force)
        {
            try
            {
                var t = PathUtil.EnsureExtended(destPath) + ".tictack.tmp";
                if ((force || !File.Exists(t + ".resume")) && File.Exists(t))
                    File.Delete(t);
            }
            catch { }
        }
        private static bool HasReparseAncestor(string src, string sourceRoot)
        {
            var rootFull = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var cur = Path.GetDirectoryName(Path.GetFullPath(src));
            while (!string.IsNullOrEmpty(cur) && cur.Length > rootFull.Length && cur.StartsWith(rootFull, cmp))
            {
                try
                {
                    if ((File.GetAttributes(PathUtil.EnsureExtended(cur)) & FileAttributes.ReparsePoint) != FileAttributes.None)
                        return true;
                }
                catch { return false; }
                var parent = Path.GetDirectoryName(cur);
                if (string.Equals(parent, cur, cmp)) break;
                cur = parent;
            }
            return false;
        }

        private static bool IsReparseSource(string src, string? sourceRoot, FileAttributes? snapAttrs)
        {
            if ((snapAttrs.GetValueOrDefault() & FileAttributes.ReparsePoint) != FileAttributes.None)
                return true;
            if (src.StartsWith("remote://", StringComparison.OrdinalIgnoreCase))
                return false;
            if (FileSnapshot.TryRead(src, out var live)
                && (live.Attributes & FileAttributes.ReparsePoint) != FileAttributes.None)
                return true;
            return !string.IsNullOrEmpty(sourceRoot) && HasReparseAncestor(src, sourceRoot);
        }

        private static void EnsureSafeTempTarget(string tmp, bool resumed)
        {
            if (!File.Exists(tmp)) return;
            if ((File.GetAttributes(tmp) & FileAttributes.ReparsePoint) != FileAttributes.None)
                throw new UnauthorizedAccessException("Refusing to write through reparse point temp file: " + tmp);
            if (!resumed)
                File.Delete(tmp);
        }

        private void PrepareTempStream(Stream srcStream, FileStream dstStream, string destPath, bool resumed, long resumeOffset, bool isSparse)
        {
            if (resumed)
            {
                srcStream.Seek(resumeOffset, SeekOrigin.Begin);
                dstStream.Seek(resumeOffset, SeekOrigin.Begin);
                return;
            }
            if (isSparse)
            {
                if (OperatingSystem.IsWindows())
                    DeviceIoControl(dstStream.SafeFileHandle.DangerousGetHandle(),
                        FSCTL_SET_SPARSE, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                return;
            }
            if (MinFreeBytes > 0
                && !DiskSpaceGuard.HasHeadroom(destPath, srcStream.Length, MinFreeBytes, out var availNow, FreeSpaceOverride))
                throw new IOException($"Destination low on free space ({availNow / (1024 * 1024)} MiB available) before preallocation.");
            dstStream.SetLength(srcStream.Length);
        }

        // Byte pump: sparse flag or preallocate, then hashed or plain copy.
        private async Task<(long BytesCopied, double CopyMs, string? SourceHash)> StreamToTempAsync(string src, string tmp, string destPath, bool isSparse, FileSnapshot? snap, CancellationToken ct)
        {
            long bytesCopied = 0;
            double copyMs = -1;
            string? sourceHash = null;
            EnsureSafeTempTarget(tmp, resumed: true);
            bool resumed = TryPrepareResume(src, tmp, snap, out long resumeOffset);
            EnsureSafeTempTarget(tmp, resumed);
            using (var srcStream = _accessor.OpenRead(src))
            using (var dstStream = new FileStream(
                tmp,
                resumed ? FileMode.Open : FileMode.CreateNew,
                resumed ? FileAccess.ReadWrite : FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.None))
            {
                _checkpoint?.Invoke(CopyCheckpoint.TempCreated);
                var sw = TicTackEventSource.Log.IsEnabled() ? Stopwatch.StartNew() : null;
                PrepareTempStream(srcStream, dstStream, destPath, resumed, resumeOffset, isSparse);
                try
                {
                    if (isSparse && !resumed)
                        sourceHash = await CopySparseAsync(srcStream, dstStream, ComputeSourceHash, ct).ConfigureAwait(false);
                    else if (ComputeSourceHash && !resumed)
                        sourceHash = await CopyHashedAsync(srcStream, dstStream, ct).ConfigureAwait(false);
                    else
                        await srcStream.CopyToAsync(dstStream, 81920, ct);
                }
                catch (Exception ex) when (snap.HasValue && snap.Value.Length >= ResumeThresholdBytes && dstStream.Position > 0 && !DiskSpaceGuard.IsDiskFull(ex))
                {
                    SaveResumeSidecar(dstStream, tmp, snap.Value);
                    throw;
                }
                bytesCopied = dstStream.Position;
                if (sw != null) copyMs = sw.Elapsed.TotalMilliseconds;
            }
            return (bytesCopied, copyMs, sourceHash);
        }

        private static async Task<string> CopyHashedAsync(Stream srcStream, FileStream dstStream, CancellationToken ct)
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(FileHasher.BufferSize);
            try
            {
                int read;
                while ((read = await srcStream.ReadAsync(buffer.AsMemory(0, FileHasher.BufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await dstStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }

        private static async Task<string?> CopySparseAsync(Stream srcStream, FileStream dstStream, bool computeHash, CancellationToken ct)
        {
            if (OperatingSystem.IsWindows() && srcStream is FileStream srcFs
                && TryGetAllocatedRanges(srcFs.SafeFileHandle, srcStream.Length, out var ranges))
            {
                return await CopyAllocatedRangesAsync(srcStream, dstStream, ranges, computeHash, ct).ConfigureAwait(false);
            }
            using var hasher = computeHash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            var buffer = ArrayPool<byte>.Shared.Rent(FileHasher.BufferSize);
            try
            {
                int read;
                while ((read = await srcStream.ReadAsync(buffer.AsMemory(0, FileHasher.BufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    hasher?.AppendData(buffer, 0, read);
                    if (buffer.AsSpan(0, read).IndexOfAnyExcept((byte)0) < 0)
                        dstStream.Seek(read, SeekOrigin.Current);
                    else
                        await dstStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                dstStream.SetLength(srcStream.Length);
                dstStream.Seek(srcStream.Length, SeekOrigin.Begin);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            return hasher != null ? Convert.ToHexStringLower(hasher.GetHashAndReset()) : null;
        }

        private static async Task CopyOneRangeAsync(
            Stream srcStream, FileStream dstStream, FILE_ALLOCATED_RANGE_BUFFER range, byte[] buffer, IncrementalHash? hasher, CancellationToken ct)
        {
            srcStream.Seek(range.FileOffset, SeekOrigin.Begin);
            dstStream.Seek(range.FileOffset, SeekOrigin.Begin);
            long rem = range.Length;
            while (rem > 0)
            {
                var take = (int)Math.Min(FileHasher.BufferSize, rem);
                var read = await srcStream.ReadAsync(buffer.AsMemory(0, take), ct).ConfigureAwait(false);
                if (read == 0) break;
                hasher?.AppendData(buffer, 0, read);
                await dstStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                rem -= read;
            }
        }

        private static async Task<string?> CopyAllocatedRangesAsync(
            Stream srcStream, FileStream dstStream, List<FILE_ALLOCATED_RANGE_BUFFER> ranges, bool computeHash, CancellationToken ct)
        {
            using var hasher = computeHash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            var buffer = ArrayPool<byte>.Shared.Rent(FileHasher.BufferSize);
            try
            {
                long cursor = 0;
                foreach (var range in ranges)
                {
                    if (range.Length < 0 || range.FileOffset < cursor)
                        throw new InvalidDataException("Invalid or overlapping sparse range.");
                    if (range.FileOffset > cursor && hasher != null)
                        HashZeros(hasher, buffer, range.FileOffset - cursor);
                    await CopyOneRangeAsync(srcStream, dstStream, range, buffer, hasher, ct).ConfigureAwait(false);
                    cursor = checked(range.FileOffset + range.Length);
                }
                if (srcStream.Length > cursor && hasher != null)
                    HashZeros(hasher, buffer, srcStream.Length - cursor);
                dstStream.SetLength(srcStream.Length);
                dstStream.Seek(srcStream.Length, SeekOrigin.Begin);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            return hasher != null ? Convert.ToHexStringLower(hasher.GetHashAndReset()) : null;
        }

        private static void HashZeros(IncrementalHash hasher, byte[] buffer, long count)
        {
            Array.Clear(buffer, 0, Math.Min(buffer.Length, (int)Math.Min(count, buffer.Length)));
            while (count > 0)
            {
                var step = (int)Math.Min(buffer.Length, count);
                hasher.AppendData(buffer, 0, step);
                count -= step;
            }
        }

        private const int MaxSparseRanges = 100_000;

        private static bool AppendValidatedRanges(
            FILE_ALLOCATED_RANGE_BUFFER[] outBuf, int count, long offset, long fileLength, List<FILE_ALLOCATED_RANGE_BUFFER> ranges)
        {
            for (int i = 0; i < count; i++)
            {
                var r = outBuf[i];
                if (r.FileOffset < offset || r.Length <= 0 || r.FileOffset > fileLength - r.Length || ranges.Count >= MaxSparseRanges)
                    return false;
                ranges.Add(r);
            }
            return true;
        }

        private static unsafe bool TryGetAllocatedRanges(
            Microsoft.Win32.SafeHandles.SafeFileHandle handle, long fileLength, out List<FILE_ALLOCATED_RANGE_BUFFER> ranges)
        {
            ranges = new List<FILE_ALLOCATED_RANGE_BUFFER>();
            if (fileLength <= 0) return true;
            var outBuf = new FILE_ALLOCATED_RANGE_BUFFER[256];
            long offset = 0;
            while (offset < fileLength)
            {
                var query = new FILE_ALLOCATED_RANGE_BUFFER { FileOffset = offset, Length = fileLength - offset };
                fixed (FILE_ALLOCATED_RANGE_BUFFER* pOut = outBuf)
                {
                    bool ok = DeviceIoControl(
                        handle.DangerousGetHandle(), FSCTL_QUERY_ALLOCATED_RANGES,
                        new IntPtr(&query), (uint)sizeof(FILE_ALLOCATED_RANGE_BUFFER),
                        new IntPtr(pOut), (uint)(outBuf.Length * sizeof(FILE_ALLOCATED_RANGE_BUFFER)),
                        out uint bytesReturned, IntPtr.Zero);
                    if (!ok && Marshal.GetLastWin32Error() != ERROR_MORE_DATA)
                        return false;
                    int count = (int)(bytesReturned / (uint)sizeof(FILE_ALLOCATED_RANGE_BUFFER));
                    if (!AppendValidatedRanges(outBuf, count, offset, fileLength, ranges))
                        return false;
                    if (ok || count == 0) break;
                    long nextOffset = outBuf[count - 1].FileOffset + outBuf[count - 1].Length;
                    if (nextOffset <= offset) return false;
                    offset = nextOffset;
                }
            }
            return true;
        }

        private static void SaveResumeSidecar(FileStream dstStream, string tmp, FileSnapshot snap)
        {
            try
            {
                dstStream.Flush(true);
                var resumePath = tmp + ".resume";
                if (File.Exists(resumePath))
                {
                    if ((File.GetAttributes(resumePath) & FileAttributes.ReparsePoint) != FileAttributes.None)
                        return;
                    File.Delete(resumePath);
                }
                using var rs = new FileStream(resumePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256);
                var payload = System.Text.Encoding.UTF8.GetBytes($"{snap.Length}|{snap.LastWriteTimeUtcTicks}|{dstStream.Position}");
                rs.Write(payload);
                rs.Flush(true);
            }
            catch { }
        }

        private bool TryPrepareResume(string src, string tmp, FileSnapshot? snap, out long resumeOffset)
        {
            resumeOffset = 0;
            if (!snap.HasValue || snap.Value.Length < ResumeThresholdBytes) return false;
            var resumePath = tmp + ".resume";
            if (!File.Exists(tmp) || !File.Exists(resumePath)) return false;

            try
            {
                if ((File.GetAttributes(resumePath) & FileAttributes.ReparsePoint) != FileAttributes.None)
                    return false;
                if (new FileInfo(resumePath).Length > 256)
                    return false;
                var parts = File.ReadAllText(resumePath).Trim().Split('|');
                if (parts.Length != 3) return false;
                if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long len)
                    || !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long mtime)
                    || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long written))
                    return false;
                if (len != snap.Value.Length || mtime != snap.Value.LastWriteTimeUtcTicks) return false;
                if (written <= 0 || written >= len || new FileInfo(tmp).Length < written) return false;

                var localPrefix = FileHasher.ComputeHexPrefix(tmp, written, null);
                string? remotePrefix = _accessor is IPrefixHashProvider php
                    ? (php.TryComputePrefixHash(src, written, out var h) ? h : null)
                    : FileHasher.ComputeHexPrefix(src, written, _accessor);
                if (localPrefix == null || !string.Equals(localPrefix, remotePrefix, StringComparison.Ordinal))
                    return false;

                resumeOffset = written;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Best-effort mtime stamp; never fails the copy when it cannot.
        private void StampTempMtime(string tmp, string src, FileActionArgs args, string dst)
        {
            try
            {
                var sourceSnapshot = args.SourceSnapshot;
                if (!sourceSnapshot.HasValue && FileSnapshot.TryRead(src, out var current))
                    sourceSnapshot = current;
                if (sourceSnapshot.HasValue)
                    File.SetLastWriteTimeUtc(tmp, sourceSnapshot.Value.LastWriteTimeUtc);
            }
            catch (Exception ex)
            {
                // Without the source mtime the destination re-copies on every date/size comparison; never fail the copy for it.
                _log?.Warn("Could not preserve source timestamp on " + dst + ": " + ex.Message);
            }
        }

        // Complete phase: flush, atomic rename, directory sync.
        internal ActionResult CompleteTemp(TempCopyResult tmp, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var dst = tmp.Dst;
                var timed = TicTackEventSource.Log.IsEnabled();
                try
                {
                    if ((File.GetAttributes(tmp.Tmp) & FileAttributes.ReparsePoint) != FileAttributes.None)
                        throw new UnauthorizedAccessException("Refusing to flush reparse point temp file: " + tmp.Tmp);
                    using (var s = File.Open(tmp.Tmp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        var fsw = timed ? Stopwatch.StartNew() : null;
                        FlushData(s);
                        if (fsw != null) TicTackEventSource.Log.FsyncCompleted(fsw.Elapsed.TotalMilliseconds);
                        _checkpoint?.Invoke(CopyCheckpoint.DataFlushed);
                    }
                }
                catch (IOException)
                {
                    DurableIo.PurgePoisonedTemp(tmp.Tmp);
                    throw;
                }

                _checkpoint?.Invoke(CopyCheckpoint.BeforeCommit);
                DurableIo.CommitTempFile(tmp.Tmp, dst, overwrite: true);
                _checkpoint?.Invoke(CopyCheckpoint.AfterCommit);
                try { var rp = tmp.Tmp + ".resume"; if (File.Exists(rp)) File.Delete(rp); } catch { }

                if (!SyncDirectory(dst))
                    return ActionResult.Fail("Could not fsync destination directory" + DirSyncDetail(), retryable: true);

                // Count only fully committed copies.
                if (tmp.CopyMs >= 0) TicTackEventSource.Log.CopyCompleted(tmp.CopyMs);
                TicTackEventSource.Log.FileCopied(tmp.BytesCopied);
                // The hash covers the bytes the copy loop wrote; rename and dir sync don't touch content, so it stays valid here.
                return new ActionResult { Success = true, SourceHash = tmp.SourceHash, BytesCopied = tmp.BytesCopied };
            }
            catch (UnauthorizedAccessException ex) { return ActionResult.Fail(ex.Message); }
            catch (DirectoryNotFoundException ex) { return ActionResult.Fail(ex.Message); }
            catch (PathTooLongException ex) { return ActionResult.Fail(ex.Message); }
            catch (NotSupportedException ex) { return ActionResult.Fail(ex.Message); }
            catch (IOException ex) { return ActionResult.Fail(ex.Message, retryable: !DiskSpaceGuard.IsDiskFull(ex)); }
            catch (Win32Exception ex) { return ActionResult.Fail(ex.Message, retryable: true); }
        }

        private void FlushData(FileStream s)
        {
            switch (_durability)
            {
                // File data + size durable, mtime may roll back on crash (safe direction: the next comparison re-copies).
                case FileDurability.FDataSync:
                    var fd = (int)s.SafeFileHandle.DangerousGetHandle();
                    if (Fdatasync(fd) != 0)
                        throw new IOException("fdatasync failed, errno " + Marshal.GetLastPInvokeError());
                    break;
                case FileDurability.RenameOnly:
                    s.Flush();
                    break;
                default:
                    s.Flush(true);
                    break;
            }
        }

        private bool SyncDirectory(string dst)
        {
            var parent = Path.GetDirectoryName(dst);
            var batch = DirBatch;
            if (batch != null)
            {
                batch.Record(parent);
                return true;
            }
            return FlushDirectory(parent);
        }

        // Last dir-sync failure on THIS thread (diagnostic only): raw OS error + step ("open"/"flush"), so a failing.
        [ThreadStatic]
        internal static int DirSyncError;
        [ThreadStatic]
        internal static string? DirSyncStep;

        // Renders the thread-local failure above for error messages and logs.
        internal static string DirSyncDetail() =>
            DirSyncError != 0 ? " (os error " + DirSyncError + " at " + (DirSyncStep ?? "?") + ")" : "";

        internal static int LinuxOpenDirFlags =>
            RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? (O_RDONLY | 0x4000 /* O_DIRECTORY */ | 0x8000 /* O_NOFOLLOW */ | 0x80000 /* O_CLOEXEC */)
                : (O_RDONLY | 0x10000 /* O_DIRECTORY */ | 0x20000 /* O_NOFOLLOW */ | 0x80000 /* O_CLOEXEC */);

        internal static bool FlushDirectory(string? path)
        {
            if (string.IsNullOrEmpty(path)) return true;
            if (OperatingSystem.IsLinux())
            {
                var fd = OpenDirectory(path, LinuxOpenDirFlags);
                if (fd < 0) { DirSyncError = Marshal.GetLastSystemError(); DirSyncStep = "open"; return false; }
                try
                {
                    if (Fsync(fd) != 0) { DirSyncError = Marshal.GetLastSystemError(); DirSyncStep = "flush"; return false; }
                    return true;
                }
                finally { _ = Close(fd); }
            }
            if (OperatingSystem.IsWindows())
            {
                // FlushFileBuffers on a directory handle fails with ERROR_ACCESS_DENIED when the handle is read-only on several.
                if (FlushDirectoryHandle(path, WIN_GENERIC_READ | WIN_GENERIC_WRITE)) return true;
                return FlushDirectoryHandle(path, WIN_GENERIC_READ);
            }
            return true;
        }

        private static bool FlushDirectoryHandle(string? path, uint access)
        {
            if (string.IsNullOrEmpty(path)) return true;
            var handle = CreateDirectoryHandle(PathUtil.EnsureExtended(path),
                access, WIN_SHARE_ALL, IntPtr.Zero,
                WIN_OPEN_EXISTING, WIN_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) { DirSyncError = Marshal.GetLastWin32Error(); DirSyncStep = "open"; return false; }
            try
            {
                if (!FlushFileBuffers(handle)) { DirSyncError = Marshal.GetLastWin32Error(); DirSyncStep = "flush"; return false; }
                DirSyncError = 0;
                return true;
            }
            finally { CloseHandle(handle); }
        }

    }

    public class RenameAction : IFileAction
    {
        private readonly IDeletionStrategy? _deletion;
        private readonly ILogger? _log;
        internal IVersioningStrategy? Versioning { get; init; }

        public RenameAction(IDeletionStrategy? deletion = null, ILogger? log = null)
        {
            _deletion = deletion;
            _log = log;
        }

        public async Task<ActionResult> ExecuteAsync(FileActionArgs args, CancellationToken ct)
        {
            if (args.OldDestPath == null)
                return ActionResult.Ok();

            var oldDest = PathUtil.EnsureExtended(args.OldDestPath);
            var dest = PathUtil.EnsureExtended(args.DestPath);

            try
            {
                var r = await MoveDirectoryTreeAsync(oldDest, dest, args, ct);
                if (r == null && File.Exists(oldDest))
                    r = await MoveFileAsync(oldDest, dest, args, ct);
                if (r != null) return r;
            }
            catch (IOException ex)
            {
                _log?.Error("Rename failed: " + args.OldDestPath + " -> " + args.DestPath + ": " + ex.Message);
                return ActionResult.Fail(ex.Message, retryable: true);
            }
            catch (Win32Exception ex)
            {
                _log?.Error("Rename failed: " + args.OldDestPath + " -> " + args.DestPath + ": " + ex.Message);
                return ActionResult.Fail(ex.Message, retryable: true);
            }
            catch (Exception ex)
            {
                _log?.Error("Rename failed: " + args.OldDestPath + " -> " + args.DestPath + ": " + ex.Message);
                return ActionResult.Fail(ex.Message);
            }
            return ActionResult.Ok();
        }
        // Directory rename: move the tree, or clear the collision through the deletion strategy first.
        private async Task<ActionResult?> MoveDirectoryTreeAsync(string oldDest, string dest, FileActionArgs args, CancellationToken ct)
        {
            if (Directory.Exists(oldDest))
            {
                if (!Directory.Exists(dest))
                    return MoveDirDurable(oldDest, dest);
                // Collision: the old-name tree holds destination-only content.
                if (_deletion == null)
                {
                    var msg = "Rename target exists, old tree preserved: " + args.OldDestPath;
                    _log?.Warn(msg);
                    return ActionResult.Fail(msg);
                }
                var deleted = await _deletion.HandleDeletionAsync(null, args.OldDestPath!, ct); // null returns Ok() at method top
                if (!deleted.Success)
                {
                    _log?.Error("Rename cleanup failed: " + args.OldDestPath + ": " + deleted.ErrorMessage);
                    return deleted;
                }
                // The strategy consumed the old tree (mirror deletes, archive moves it aside); move only if something is left to.
                if (Directory.Exists(oldDest))
                    return MoveDirDurable(oldDest, dest);
            }
            return null;
        }

        private ActionResult? MoveDirDurable(string oldDest, string dest)
        {
            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent) && !DurableIo.EnsureDirectoryDurable(parent))
                throw new IOException("Could not fsync destination directory" + CopyAction.DirSyncDetail());
            Directory.Move(oldDest, dest);
            if (!SyncParents(oldDest, dest))
                return ActionResult.Fail("Could not fsync rename directory" + CopyAction.DirSyncDetail(), retryable: true);
            return null;
        }

        // File rename collision: version the overwritten target (or overwrite in place under NoVersioning) instead of archiving as a deletion.
        private async Task<ActionResult?> MoveFileAsync(string oldDest, string dest, FileActionArgs args, CancellationToken ct)
        {
            if (!File.Exists(oldDest)) return null;
            var dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir) && !DurableIo.EnsureDirectoryDurable(dir))
                throw new IOException("Could not fsync destination directory" + CopyAction.DirSyncDetail());
            var overwrite = false;
            if (File.Exists(dest))
            {
                var (error, allowOverwrite) = await ResolveFileCollisionAsync(args, ct);
                if (error != null) return error;
                overwrite = allowOverwrite;
            }
            DurableIo.CommitTempFile(oldDest, dest, overwrite);
            if (!SyncParents(oldDest, dest))
                return ActionResult.Fail("Could not fsync rename directory" + CopyAction.DirSyncDetail(), retryable: true);
            return null;
        }

        private async Task<(ActionResult? Error, bool Overwrite)> ResolveFileCollisionAsync(FileActionArgs args, CancellationToken ct)
        {
            if (Versioning != null)
            {
                var versioned = await Versioning.ArchivePreviousVersionAsync(args.DestPath, ct);
                if (!versioned.Success)
                {
                    _log?.Error("Rename versioning failed: " + args.DestPath + ": " + versioned.ErrorMessage);
                    return (versioned, false);
                }
                return (null, true);
            }
            if (_deletion == null)
            {
                var msg = "Rename target exists, old file preserved: " + args.OldDestPath;
                _log?.Warn(msg);
                return (ActionResult.Fail(msg), false);
            }
            var deleted = await _deletion.HandleDeletionAsync(null, args.DestPath, ct);
            if (!deleted.Success)
            {
                _log?.Error("Rename cleanup failed: " + args.DestPath + ": " + deleted.ErrorMessage);
                return (deleted, false);
            }
            return (null, false);
        }

        // A directory fsync flushes every pending entry change in that dir, so one sync per affected parent covers the.

        private bool SyncParents(string oldPath, string newPath)
        {
            var ok = true;
            string? synced = null;
            foreach (var p in new[] { newPath, oldPath })
            {
                string? parent = null;
                try { parent = Path.GetDirectoryName(p); } catch { }
                if (string.IsNullOrEmpty(parent)) continue;
                if (parent.Equals(synced, StringComparison.Ordinal)) continue;
                synced = parent;
                if (!CopyAction.FlushDirectory(parent))
                {
                    _log?.Debug("Rename directory sync failed: " + parent);
                    ok = false;
                }
            }
            return ok;
        }
    }
}
