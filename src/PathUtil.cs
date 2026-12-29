using System;
using System.IO;

namespace TicTack
{
    public static class PathUtil
    {
        public static string EnsureExtended(string path) =>
            EnsureExtended(path, OperatingSystem.IsWindows());

        internal static string EnsureExtended(string path, bool isWindows)
        {
            if (!isWindows || path.Length <= 240
                || path.StartsWith(@"\\?\", StringComparison.Ordinal)
                || path.StartsWith(@"\\.\", StringComparison.Ordinal))
                return path;
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return string.Concat(@"\\?\UNC\", path.AsSpan(2));
            // Require drive-root separator (C:\...) so drive-relative C:foo is not rewritten.
            if (path.Length >= 3 && path[1] == ':' && path[2] == '\\' && char.IsLetter(path[0]))
                return @"\\?\" + path;
            return path;
        }

        // Root-relative path used across the pipeline, deletion, and
        // versioning. On a prefix mismatch the path is returned unchanged.
        internal static string Relative(string path, string root) =>
            TryRelative(path, root, out var rel) ? rel : path;

        internal static bool TryRelative(string path, string root, out string relative)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!path.StartsWith(root, comparison))
            {
                relative = string.Empty;
                return false;
            }
            // Boundary guard (only when the root has no trailing separator):
            // /a/src must not swallow /a/src2/f.
            var rootEndsWithSeparator = root.Length > 0 && (root[root.Length - 1] == '\\' || root[root.Length - 1] == '/');
            if (!rootEndsWithSeparator && path.Length > root.Length && path[root.Length] != '\\' && path[root.Length] != '/')
            {
                relative = string.Empty;
                return false;
            }
            var rel = path.Substring(root.Length).TrimStart('\\', '/');
            foreach (var seg in rel.Split('\\', '/'))
            {
                if (seg == "..")
                {
                    relative = string.Empty;
                    return false;
                }
            }
            relative = rel;
            return true;
        }
    }
}
