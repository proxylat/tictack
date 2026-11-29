namespace TicTack;

public class VolumeResolverTests
{
    [Fact]
    public void Resolve_ReplacesVolumeLabelCaseInsensitively()
    {
        var result = VolumeResolver.Resolve("[Backup]\\folder\\file.txt", new[]
        {
            (label: "backup", root: "D:")
        });

        Assert.Equal("D:\\folder\\file.txt", result);
    }

    [Fact]
    public void Resolve_LeavesUnknownLabelLiteral()
    {
        var path = "[Missing]\\file.txt";

        Assert.Equal(path, VolumeResolver.Resolve(path, Array.Empty<(string label, string root)>()));
    }

    [Fact]
    public void ResolveConfig_ResolvesAllDocumentedPathFields()
    {
        var cfg = new TicTackConfig
        {
            Sources = new List<SourceConfig>
            {
                new SourceConfig
                {
                    Path = "[SRC]\\input",
                    Paths = new List<string> { "[SRC]\\one", "[SRC]\\two" },
                    Destination = "[DST]\\output",
                    StateDbPath = "[DST]\\state",
                    Sync = new SyncConfig
                    {
                        Versioning = new VersioningConfig { Path = "[DST]\\versions" },
                        Deletion = new DeletionConfig { Path = "[DST]\\archive" }
                    }
                }
            },
            Logging = new LoggingConfig { Path = "[DST]\\log.txt", AlertPath = "[DST]\\alerts" },
            Jobs = new List<JobConfig> { new JobConfig { WorkingDir = "[SRC]\\jobs" } },
            ExternalDrives = new ExternalDrivesConfig { WorkingDir = "[DST]\\external" }
        };
        var volumes = new[]
        {
            (label: "SRC", root: "C:"),
            (label: "DST", root: "D:")
        };

        VolumeResolver.ResolveConfig(cfg, volumes);

        var src = cfg.Sources[0];
        Assert.Equal("C:\\input", src.Path);
        Assert.Equal(new[] { "C:\\one", "C:\\two" }, src.Paths);
        Assert.Equal("D:\\output", src.Destination);
        Assert.Equal("D:\\state", src.StateDbPath);
        Assert.Equal("D:\\versions", src.Sync.Versioning!.Path);
        Assert.Equal("D:\\archive", src.Sync.Deletion!.Path);
        Assert.Equal("D:\\log.txt", cfg.Logging.Path);
        Assert.Equal("D:\\alerts", cfg.Logging.AlertPath);
        Assert.Equal("C:\\jobs", cfg.Jobs[0].WorkingDir);
        Assert.Equal("D:\\external", cfg.ExternalDrives.WorkingDir);
    }

    static TicTackConfig CfgWith(string destination, string? command = null)
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = "/tmp/src", Destination = destination });
        if (command != null)
            cfg.Jobs.Add(new JobConfig { Command = command });
        return cfg;
    }

    [Fact]
    public void CommandResolution_SubstitutesKnownLabel()
    {
        var cfg = CfgWith("/tmp/dst", "[D]\\backup \"{source}\"");
        VolumeResolver.ResolveConfig(cfg, new[] { (label: "D", root: "E:") });
        Assert.Equal("E:\\backup \"{source}\"", cfg.Jobs[0].Command);
    }

    [Fact]
    public void CommandResolution_LeavesShellBracketsAlone()
    {
        var cfg = CfgWith("/tmp/dst", "powershell $a[0] --out [ZZZ]");
        VolumeResolver.ResolveConfig(cfg, new[] { (label: "D", root: "E:") });
        Assert.Equal("powershell $a[0] --out [ZZZ]", cfg.Jobs[0].Command);
    }

    [Fact]
    public void FindUnresolvedLabels_IgnoresCommandText()
    {
        var cfg = CfgWith("[Nope]\\x", "echo $a[0]");
        VolumeResolver.ResolveConfig(cfg, new[] { (label: "D", root: "E:") });
        Assert.Equal(new[] { "Nope" }, VolumeResolver.FindUnresolvedLabels(cfg));
    }

    [Fact]
    public void EnsureResolved_FalseOnZeroWaitWhenMissing()
    {
        var cfg = CfgWith("[NopeTestLabel]\\x");
        var log = new RecordingLogger();
        Assert.False(VolumeResolver.EnsureResolved(cfg, 0, log));
        Assert.Contains(log.Messages, m => m.StartsWith("ERR:") && m.Contains("NopeTestLabel"));
    }

    [Fact]
    public void EnsureResolved_TrueWhenResolved()
    {
        var cfg = CfgWith("/tmp/dst");
        var log = new RecordingLogger();
        Assert.True(VolumeResolver.EnsureResolved(cfg, 0, log));
        Assert.DoesNotContain(log.Messages, m => m.StartsWith("ERR:"));
    }

    [Fact]
    public void VolumeWaitMinutes_DefaultIsTwo()
    {
        Assert.Equal(2, new TicTackConfig().VolumeWaitMinutes);
    }

    [Fact]
    public void VolumeWaitMinutes_YamlKeyMaps()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "volume_wait_minutes: 5\nsources: []\n");
            Assert.Equal(5, Config.Load(path)!.VolumeWaitMinutes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Validator_RejectsNegativeVolumeWait()
    {
        var cfg = CfgWith(Path.GetTempPath(), null);
        cfg.VolumeWaitMinutes = -1;
        var log = new RecordingLogger();
        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.StartsWith("ERR:") && m.Contains("volume_wait_minutes"));
    }
}
