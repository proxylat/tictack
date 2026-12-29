using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TicTack
{
    // Mount-table snapshot cache: GetDrives()+IsReady costs ~218us/26KB per
    // call, and the initial sync probes once per file. Fail-closed TTL:
    // a vanished drive reports ready for at most 30s (copy then errors),
    // a fresh drive waits at most 30s (start-retry loop covers it).
    internal static class DriveGuard
    {
        private static readonly Func<DriveInfo[]> DefaultProbe = static () => DriveInfo.GetDrives();
        private static readonly object CacheLock = new();
        private static readonly Dictionary<Func<DriveInfo[]>, (List<(string Root, bool Ready)> Drives, DateTime At)> _caches = new();

        private static List<(string Root, bool Ready)> GetCachedDrives(Func<DriveInfo[]>? getDrives)
        {
            getDrives ??= DefaultProbe;
            var now = DateTime.UtcNow;
            lock (CacheLock)
            {
                if (_caches.TryGetValue(getDrives, out var hit)
                    && now - hit.At < TimeSpan.FromSeconds(30))
                    return hit.Drives;
            }

            // Probe outside CacheLock so one hung network mount does not stall other callers.
            var fresh = getDrives().Select(d =>
            {
                try { return (d.RootDirectory.FullName, d.IsReady); }
                catch { return (d.RootDirectory.FullName, false); }
            }).ToList();

            lock (CacheLock)
            {
                if (_caches.Count >= 16 && !_caches.ContainsKey(getDrives)) _caches.Clear();
                _caches[getDrives] = (fresh, DateTime.UtcNow);
            }
            return fresh;
        }

        internal static bool IsReady(string path, Func<DriveInfo[]>? getDrives = null)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try { return SelectReady(Path.GetFullPath(path), GetCachedDrives(getDrives)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
        }

        // Pure reachability selection over a mount list, split out so the
        // benchmark measures the selection without the probe or cache.
        internal static bool SelectReady(string fullPath, IReadOnlyList<(string Root, bool Ready)> drives)
        {
            var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            string? best = null;
            bool bestReady = false;
            foreach (var (root, ready) in drives)
            {
                if (!MatchesMountRoot(fullPath, root, cmp) || (best != null && root.Length <= best.Length)) continue;
                (best, bestReady) = (root, ready);
            }
            if (best == null || !bestReady) return false;
            return !(OperatingSystem.IsLinux() && best == "/" && IsLinuxMountPrefix(fullPath));
        }

        private static bool IsLinuxMountPrefix(string p) =>
            p == "/srv" || p.StartsWith("/srv/", StringComparison.Ordinal)
            || p == "/mnt" || p.StartsWith("/mnt/", StringComparison.Ordinal)
            || p == "/media" || p.StartsWith("/media/", StringComparison.Ordinal)
            || p.StartsWith("/run/media/", StringComparison.Ordinal);

        private static bool MatchesMountRoot(string fullPath, string root, StringComparison cmp) =>
            !string.IsNullOrEmpty(root) && fullPath.StartsWith(root, cmp)
            && (root.EndsWith('/') || root.EndsWith('\\') || fullPath.Length == root.Length
                || fullPath[root.Length] == '/' || fullPath[root.Length] == '\\');
    }
}
