using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TicTack
{
    public class MirrorDeletion : IDeletionStrategy
    {
        private static ActionResult DeleteEntryIfSafe(string ext, string destPath, bool isDir)
        {
            if ((File.GetAttributes(ext) & FileAttributes.ReparsePoint) != FileAttributes.None)
                return ActionResult.Fail((isDir ? "Refusing to delete reparse point directory: " : "Refusing to delete reparse point: ") + destPath);
            if (isDir)
                Directory.Delete(ext, true);
            else
            {
                File.SetAttributes(ext, FileAttributes.Normal);
                File.Delete(ext);
            }
            CopyAction.FlushDirectory(Path.GetDirectoryName(destPath));
            return ActionResult.Ok();
        }

        public Task<ActionResult> HandleDeletionAsync(string? sourcePath, string destPath, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var ext = PathUtil.EnsureExtended(destPath);
                if (File.Exists(ext))
                    return Task.FromResult(DeleteEntryIfSafe(ext, destPath, isDir: false));
                if (Directory.Exists(ext))
                    return Task.FromResult(DeleteEntryIfSafe(ext, destPath, isDir: true));
                return Task.FromResult(ActionResult.Ok());
            }
            catch (Exception ex) { return Task.FromResult(ActionResult.Fail(ex.Message)); }
        }
    }

    public class ArchiveDeletion : IDeletionStrategy
    {
        private readonly string _archiveBase;
        private readonly string _destBase;

        public ArchiveDeletion(string archiveBase, string destBase)
        {
            _archiveBase = archiveBase;
            _destBase = destBase;
        }

        static void ArchiveFile(string src, string archivePath, string archiveRoot)
        {
            var srcExt = PathUtil.EnsureExtended(src);
            if ((File.GetAttributes(srcExt) & FileAttributes.ReparsePoint) != FileAttributes.None)
                throw new IOException("Refusing to archive reparse point: " + src);
            var dir = Path.GetDirectoryName(archivePath);
            if (!string.IsNullOrEmpty(dir) && !DurableIo.EnsureDirectoryDurable(dir, archiveRoot))
                throw new IOException("Could not fsync archive directory" + CopyAction.DirSyncDetail());
            var temp = archivePath + "." + Guid.NewGuid().ToString("N") + ".tictack.tmp";
            try
            {
                using (var input = File.OpenRead(srcExt))
                using (var output = new FileStream(PathUtil.EnsureExtended(temp), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
                if (!FileHasher.SameContent(src, temp))
                    throw new IOException("Archive validation failed: " + src);
                DurableIo.CommitTempFile(temp, archivePath, overwrite: true);
                // Ordering barrier (Pillai): archive directory entry must be durable BEFORE src is unlinked,
                // otherwise a power cut can lose both copies.
                if (!CopyAction.FlushDirectory(dir))
                    throw new IOException("Could not fsync archive directory" + CopyAction.DirSyncDetail());
                File.Delete(srcExt);
                CopyAction.FlushDirectory(Path.GetDirectoryName(src));
            }
            finally { try { if (File.Exists(PathUtil.EnsureExtended(temp))) File.Delete(PathUtil.EnsureExtended(temp)); } catch { } }
        }

        private string RelFromSyncRoot(string p, string? syncRoot)
        {
            if (syncRoot != null && PathUtil.TryRelative(p, syncRoot, out var fromSync) && !string.IsNullOrEmpty(fromSync))
                return fromSync;
            if (PathUtil.TryRelative(p, _destBase, out var fromDest) && !string.IsNullOrEmpty(fromDest))
                return fromDest;
            throw new InvalidOperationException("Deletion target escapes sync/destination root: " + p);
        }

        private void ArchiveDirectory(string destPath, string destExt, string? syncRoot)
        {
            if ((File.GetAttributes(destExt) & FileAttributes.ReparsePoint) != FileAttributes.None)
                throw new IOException("Refusing to traverse reparse point directory: " + destPath);
            var relDir = RelFromSyncRoot(destPath, syncRoot);
            var enumOpts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var f in Directory.EnumerateFiles(destExt, "*", enumOpts))
            {
                if (!PathUtil.TryRelative(f, destPath, out var fRel) && !PathUtil.TryRelative(f, destExt, out fRel))
                    continue;
                ArchiveFile(f, Path.Combine(_archiveBase, relDir, fRel), _archiveBase);
            }
            RemoveEmptyDirectories(destExt);
            CopyAction.FlushDirectory(Path.GetDirectoryName(destPath));
        }

        public Task<ActionResult> HandleDeletionAsync(string? sourcePath, string destPath, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var rawParent = Path.GetDirectoryName(_archiveBase.TrimEnd('\\', '/'));
                var syncRoot = !string.IsNullOrEmpty(rawParent) && rawParent != "/" && rawParent != "\\" ? rawParent : null;
                var destExt = PathUtil.EnsureExtended(destPath);
                if (File.Exists(destExt))
                    ArchiveFile(destPath, Path.Combine(_archiveBase, RelFromSyncRoot(destPath, syncRoot)), _archiveBase);
                else if (Directory.Exists(destExt))
                    ArchiveDirectory(destPath, destExt, syncRoot);
                return Task.FromResult(ActionResult.Ok());
            }
            catch (Exception ex) { return Task.FromResult(ActionResult.Fail(ex.Message)); }
        }

        private static void RemoveEmptyDirectories(string root)
        {
            foreach (var sub in Directory.EnumerateDirectories(root))
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != FileAttributes.None)
                    continue;
                RemoveEmptyDirectories(sub);
            }
            using var entries = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
            if (!entries.MoveNext())
                Directory.Delete(root, recursive: false);
        }
    }

    public static class DeletionStrategyFactory
    {
        public static IDeletionStrategy Create(DeletionConfig? config, string destBase)
        {
            if (config == null) return new ArchiveDeletion(Path.Combine(destBase, ".archive"), destBase);
            var mode = config.Mode != null ? config.Mode.ToLowerInvariant() : null;
            switch (mode)
            {
                case "mirror": return new MirrorDeletion();
                case "archive":
                    var path = config.Path ?? Path.Combine(destBase, ".archive");
                    return new ArchiveDeletion(path, destBase);
                default: return new ArchiveDeletion(Path.Combine(destBase, ".archive"), destBase);
            }
        }
    }

    // Separate GFS retention pruner for .archive (independent from .versions).
    public static class ArchivePruner
    {
        public static (int Kept, int Pruned, int Failed) Forget(
            string archiveDir,
            RetentionPolicy policy,
            bool dryRun,
            ILogger log,
            DateTime? now = null)
        {
            if (string.IsNullOrEmpty(archiveDir) || !Directory.Exists(archiveDir))
                return (0, 0, 0);
            if ((File.GetAttributes(PathUtil.EnsureExtended(archiveDir)) & FileAttributes.ReparsePoint) != FileAttributes.None)
            {
                log.Warn("Archive retention refused: archive directory is a reparse point: " + archiveDir);
                return (0, 0, 1);
            }
            if (policy.IsEmpty)
            {
                log.Info("Archive retention skipped (no policy configured): " + archiveDir);
                return (0, 0, 0);
            }

            var files = new List<VersionFile>();
            var enumOpts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var p in Directory.EnumerateFiles(archiveDir, "*", enumOpts))
            {
                DateTime ts;
                try { ts = File.GetLastWriteTime(p); }
                catch { continue; }
                files.Add(new VersionFile(p, ts, hasTimestamp: true, pinned: false));
            }

            var decisions = policy.Evaluate(files, now ?? DateTime.Now);
            int kept = 0, pruned = 0, failed = 0;
            foreach (var d in decisions)
            {
                if (d.Keep)
                {
                    kept++;
                    continue;
                }
                if (dryRun)
                {
                    log.Info("[DRY-RUN] prune archive: " + d.Path + " (" + d.Reason + ")");
                    pruned++;
                    continue;
                }
                try
                {
                    File.SetAttributes(d.Path, FileAttributes.Normal);
                    File.Delete(d.Path);
                    pruned++;
                }
                catch (Exception ex)
                {
                    log.Warn("Archive prune failed for " + d.Path + ": " + ex.Message);
                    failed++;
                }
            }

            if (!dryRun && pruned > 0)
                RemoveEmptyDirs(archiveDir);
            return (kept, pruned, failed);
        }

        private static void RemoveEmptyDirs(string root)
        {
            var enumOpts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var dir in Directory.GetDirectories(root, "*", enumOpts))
            {
                try
                {
                    if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
                        Directory.Delete(dir);
                }
                catch { }
            }
        }
    }
}
