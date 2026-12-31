using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TicTack
{
    // Shared crash-consistency primitives (Pillai OSDI '14, NTFS MoveFileExW write-through, fsyncgate purge).
    internal static class DurableIo
    {
        private const uint MOVEFILE_REPLACE_EXISTING = 0x1;
        private const uint MOVEFILE_WRITE_THROUGH = 0x8;
        private const int ErrorAccessDenied = 5;

        private static readonly StringComparison PathComparison =
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);

        // Creates missing directory levels and flushes every newly created directory plus its existing parent.
        // Zero extra syscalls on the steady-state path when dir already exists.
        internal static bool EnsureDirectoryDurable(string? dir, string? stopRoot = null)
        {
            if (string.IsNullOrEmpty(dir)) return true;
            var extDir = PathUtil.EnsureExtended(dir);
            if (Directory.Exists(extDir)) return true;

            var normStop = string.IsNullOrEmpty(stopRoot) ? null : PathUtil.EnsureExtended(stopRoot).TrimEnd('\\', '/');
            var missing = new List<string>();
            string? existingParent = null;
            var cur = extDir;
            while (!string.IsNullOrEmpty(cur) && !Directory.Exists(cur))
            {
                missing.Add(cur);
                if (normStop != null && string.Equals(cur.TrimEnd('\\', '/'), normStop, PathComparison))
                {
                    cur = Path.GetDirectoryName(cur);
                    break;
                }
                cur = Path.GetDirectoryName(cur);
            }
            if (!string.IsNullOrEmpty(cur) && Directory.Exists(cur))
                existingParent = cur;

            Directory.CreateDirectory(extDir);

            var ok = true;
            if (existingParent != null && !CopyAction.FlushDirectory(existingParent))
                ok = false;
            for (var i = missing.Count - 1; i >= 0; i--)
            {
                if (!CopyAction.FlushDirectory(missing[i]))
                    ok = false;
            }
            return ok;
        }

        // Atomic commit: Windows uses MoveFileExW(MOVEFILE_WRITE_THROUGH); POSIX uses rename(2).
        internal static void CommitTempFile(string tmp, string dst, bool overwrite = true)
        {
            var tmpExt = PathUtil.EnsureExtended(tmp);
            var dstExt = PathUtil.EnsureExtended(dst);
            if (File.Exists(tmpExt) && (File.GetAttributes(tmpExt) & FileAttributes.ReparsePoint) != FileAttributes.None)
                throw new UnauthorizedAccessException("Refusing to commit reparse point temp file: " + tmp);
            if (File.Exists(dstExt))
            {
                if (!overwrite)
                    throw new IOException("Destination file already exists: " + dst);
                if ((File.GetAttributes(dstExt) & FileAttributes.ReparsePoint) != FileAttributes.None)
                    throw new UnauthorizedAccessException("Refusing to overwrite reparse point destination: " + dst);
                File.SetAttributes(dstExt, FileAttributes.Normal);
            }
            if (OperatingSystem.IsWindows())
            {
                var flags = MOVEFILE_WRITE_THROUGH | (overwrite ? MOVEFILE_REPLACE_EXISTING : 0u);
                if (MoveFileExW(tmpExt, dstExt, flags)) return;
                var err = Marshal.GetLastWin32Error();
                if (overwrite && err == ErrorAccessDenied && WinPosixReplace.TryReplace(tmpExt, dstExt))
                    return;
                throw new Win32Exception(err);
            }
            File.Move(tmpExt, dstExt, overwrite);
        }

        internal static void FlushFilePath(string path)
        {
            var ext = PathUtil.EnsureExtended(path);
            if ((File.GetAttributes(ext) & FileAttributes.ReparsePoint) != FileAttributes.None)
                throw new UnauthorizedAccessException("Refusing to flush reparse point: " + path);
            using var s = File.Open(ext, FileMode.Open, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete);
            s.Flush(true);
        }

        // Removes a temp and its resume sidecar after an fsync/FlushFileBuffers failure (fsyncgate protection).
        internal static void PurgePoisonedTemp(string tmpPath)
        {
            try { if (File.Exists(tmpPath + ".resume")) File.Delete(tmpPath + ".resume"); } catch { }
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }

        private static FileStream CreateExclusiveTemp(string tmpPath)
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (OperatingSystem.IsLinux())
                opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            return new FileStream(PathUtil.EnsureExtended(tmpPath), opts);
        }

        internal static void WriteAtomicText(string path, string content)
        {
            var dir = PrepareAtomicDir(path, out var tmp);
            var bytes = Encoding.UTF8.GetBytes(content);
            try
            {
                using (var fs = CreateExclusiveTemp(tmp))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                FinishAtomicCommit(tmp, path, dir);
            }
            catch { PurgePoisonedTemp(tmp); throw; }
        }

        internal static async System.Threading.Tasks.Task WriteAtomicStreamAsync(string path, Stream src, System.Threading.CancellationToken ct)
        {
            var dir = PrepareAtomicDir(path, out var tmp);
            try
            {
                using (var fs = CreateExclusiveTemp(tmp))
                {
                    await src.CopyToAsync(fs, 81920, ct);
                    fs.Flush(true);
                }
                FinishAtomicCommit(tmp, path, dir);
            }
            catch { PurgePoisonedTemp(tmp); throw; }
        }

        private static string? PrepareAtomicDir(string path, out string tmp)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)
                && (File.GetAttributes(PathUtil.EnsureExtended(dir)) & FileAttributes.ReparsePoint) != FileAttributes.None)
                throw new UnauthorizedAccessException("Refusing atomic write into reparse point directory: " + dir);
            if (!EnsureDirectoryDurable(dir))
                throw new IOException("Could not fsync directory" + CopyAction.DirSyncDetail());
            tmp = string.Concat(path, ".", Guid.NewGuid().ToString("n").AsSpan(0, 8), ".tictack.tmp");
            return dir;
        }

        private static void FinishAtomicCommit(string tmp, string path, string? dir)
        {
            CommitTempFile(tmp, path, overwrite: true);
            if (!CopyAction.FlushDirectory(dir))
                throw new IOException("Could not fsync directory" + CopyAction.DirSyncDetail());
        }
    }
}
