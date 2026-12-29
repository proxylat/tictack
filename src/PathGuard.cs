using System;
using System.IO;
using System.Runtime.InteropServices;

namespace TicTack
{
    internal static class PathGuard
    {
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandle(IntPtr hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

        internal static bool VerifyUnixHandleInRoot(int fd, string rootFull)
        {
            if (!OperatingSystem.IsLinux()) return true;
            var target = File.ResolveLinkTarget($"/proc/self/fd/{fd}", returnFinalTarget: false)?.FullName;
            return !string.IsNullOrEmpty(target)
                && IsStrictlyInsideRoot(target, CanonicalizeDir(rootFull), StringComparison.Ordinal);
        }

        internal static bool VerifyWindowsHandleInRoot(IntPtr rawHandle, string rootFull)
        {
            var buf = new char[1024];
            uint len = GetFinalPathNameByHandle(rawHandle, buf, (uint)buf.Length, 0);
            if (len == 0) return false;
            if (len >= buf.Length)
            {
                buf = new char[len + 1];
                len = GetFinalPathNameByHandle(rawHandle, buf, (uint)buf.Length, 0);
                if (len == 0 || len >= buf.Length) return false;
            }
            var finalPath = StripExtendedPrefix(new string(buf, 0, (int)len));
            return IsStrictlyInsideRoot(finalPath, StripExtendedPrefix(CanonicalizeDir(rootFull)), StringComparison.OrdinalIgnoreCase);
        }

        internal static string CanonicalizeDir(string dir)
        {
            var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            try
            {
                if (Directory.Exists(full))
                {
                    var resolved = Directory.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName;
                    if (!string.IsNullOrEmpty(resolved))
                        return Path.GetFullPath(resolved).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return full;
        }

        private static string StripExtendedPrefix(string path) =>
            path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.Substring(4) : path;

        private static bool IsStrictlyInsideRoot(string candidate, string root, StringComparison cmp) =>
            candidate.Length > root.Length
            && candidate.StartsWith(root, cmp)
            && (candidate[root.Length] == Path.DirectorySeparatorChar
                || candidate[root.Length] == Path.AltDirectorySeparatorChar);
    }
}
