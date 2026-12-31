namespace TicTack;

[Collection("SerialWatcher")]
public class WindowsDurabilityTests
{
    [Fact]
    [Trait("Category", "Windows")]
    public void MoveFileExW_WriteThrough_ReplacesReadOnlyExistingFileAtomically()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Path.Combine(Path.GetTempPath(), "tictack-win-mv-" + Guid.NewGuid().ToString("N"));
        var nested = Path.Combine(root, "a", "b");
        try
        {
            Assert.True(DurableIo.EnsureDirectoryDurable(nested, root));
            var target = Path.Combine(nested, "data.bin");
            var tmp = target + ".tictack.tmp";
            File.WriteAllText(target, "original-ro");
            File.SetAttributes(target, FileAttributes.ReadOnly);
            File.WriteAllText(tmp, "updated-wt");
            DurableIo.FlushFilePath(tmp);

            DurableIo.CommitTempFile(tmp, target, overwrite: true);

            Assert.Equal("updated-wt", File.ReadAllText(target));
            Assert.False(File.Exists(tmp));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    [Trait("Category", "Windows")]
    public void Windows_DiskCacheGuard_QueriesRealVolumeWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows()) return;

        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        var cfg = new TicTackConfig
        {
            Sources = [new SourceConfig { Path = sysRoot, Destination = sysRoot }],
        };
        var log = new RecordingLogger();
        DiskCacheGuard.WarnIfWriteCacheEnabled(cfg, log);
        Assert.DoesNotContain(log.Messages, m => m.Contains("durability: write-through"));
    }

    [Fact]
    [Trait("Category", "Windows")]
    public async Task Windows_RenameCollisionAndArchive_PreserveVersionsNotArchiveOnNtfs()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Path.Combine(Path.GetTempPath(), "tictack-win-arc-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(root, "src");
        var dstDir = Path.Combine(root, "dst");
        var archiveDir = Path.Combine(dstDir, ".archive");
        var versionsDir = Path.Combine(dstDir, ".versions");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);
        try
        {
            File.WriteAllText(Path.Combine(dstDir, "tmp.txt"), "atomic-new");
            File.WriteAllText(Path.Combine(dstDir, "doc.txt"), "atomic-old");
            var rename = new RenameAction(new ArchiveDeletion(archiveDir, dstDir), new RecordingLogger())
            {
                Versioning = new TimestampVersioning(versionsDir, dstDir, keepLast: 5),
            };
            var ev = new FileChangedEventArgs(ChangeType.Renamed, Path.Combine(srcDir, "doc.txt"), Path.Combine(srcDir, "tmp.txt"));
            var res = await rename.ExecuteAsync(new FileActionArgs(ev, srcDir, dstDir), CancellationToken.None);

            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal("atomic-new", File.ReadAllText(Path.Combine(dstDir, "doc.txt")));
            Assert.False(Directory.Exists(archiveDir));
            Assert.Single(Directory.GetFiles(versionsDir, "*", SearchOption.AllDirectories));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    [Trait("Category", "Windows")]
    public void CommitTempFile_ReplacesTargetHeldOpenWithShareDelete()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Path.Combine(Path.GetTempPath(), "tictack-win-posix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var target = Path.Combine(root, "open.txt");
            var tmp = target + ".tictack.tmp";
            File.WriteAllText(target, "old-open");
            File.WriteAllText(tmp, "new-atomic");
            DurableIo.FlushFilePath(tmp);

            using (var reader = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                DurableIo.CommitTempFile(tmp, target, overwrite: true);
                using var sr = new StreamReader(reader);
                Assert.Equal("old-open", sr.ReadToEnd());
            }

            Assert.Equal("new-atomic", File.ReadAllText(target));
            Assert.False(File.Exists(tmp));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
