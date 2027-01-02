using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using YamlDotNet.Core;

namespace TicTack;

public class ConfigTests
{
    [Fact]
    public void Load_ReturnsNull_WhenFileMissing()
    {
        var cfg = Config.Load(@"C:\nonexistent\path.yaml");
        Assert.Null(cfg);
    }

    [Fact]
    public void ParseVerification_ReturnsCorrectLevel()
    {
        Assert.Equal(VerificationLevel.Size, Config.ParseVerification("size"));
        Assert.Equal(VerificationLevel.DateAndSize, Config.ParseVerification("date_and_size"));
        Assert.Equal(VerificationLevel.DateAndSize, Config.ParseVerification("date-and-size"));
        Assert.Equal(VerificationLevel.DateAndSize, Config.ParseVerification("dateandsize"));
        Assert.Equal(VerificationLevel.Hash, Config.ParseVerification("hash"));
        Assert.Equal(VerificationLevel.Full, Config.ParseVerification("full"));
        Assert.Equal(VerificationLevel.DateAndSize, Config.ParseVerification(null!));
        Assert.Equal(VerificationLevel.DateAndSize, Config.ParseVerification("unknown"));
    }

    [Fact]
    public void ParseFileSizeLimit_ReturnsCorrectValues()
    {
        Assert.Null(Config.ParseFileSizeLimit(null));
        Assert.Null(Config.ParseFileSizeLimit("no-limit"));
        Assert.Null(Config.ParseFileSizeLimit("none"));
        Assert.Equal(500, Config.ParseFileSizeLimit(500));
        Assert.Equal(1000L, Config.ParseFileSizeLimit(1000L));
        Assert.Equal(200L, Config.ParseFileSizeLimit("200"));
        Assert.Null(Config.ParseFileSizeLimit("abc"));
    }

    [Fact]
    public void Validate_ReturnsTrue_ForValidConfig()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst" });
        var log = new RecordingLogger();
        Assert.True(Config.Validate(cfg, log));
    }

    [Fact]
    public void Validate_AllowsRenameOnlyDurability()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { Durability = "rename-only" } });
        Assert.True(Config.Validate(cfg, new RecordingLogger()));
    }

    [Fact]
    public void Validate_RejectsUnknownDurability()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { Durability = "unsafe" } });
        var log = new RecordingLogger();
        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("Durability"));
    }

    [Fact]
    public void Validate_AllowsReadyQueueDrainStrategy()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { DrainStrategy = "ready_queue" } });
        Assert.True(Config.Validate(cfg, new RecordingLogger()));
    }

    [Fact]
    public void Validate_RejectsUnknownDrainStrategy()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { DrainStrategy = "heap" } });
        var log = new RecordingLogger();
        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("DrainStrategy"));
    }

    [Fact]
    public void Validate_AllowsFdatasyncDurability()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { Durability = "fdatasync" } });
        Assert.True(Config.Validate(cfg, new RecordingLogger()));
    }

    [Fact]
    public void Validate_AllowsPerBatchDirSync()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { DirSync = "per-batch" } });
        Assert.True(Config.Validate(cfg, new RecordingLogger()));
    }

    [Fact]
    public void Validate_RejectsUnknownDirSync()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { DirSync = "hourly" } });
        var log = new RecordingLogger();
        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("DirSync"));
    }

    [Fact]
    public void Validate_AllowsPipelinedCompleteMode()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { CompleteMode = "pipelined" } });
        Assert.True(Config.Validate(cfg, new RecordingLogger()));
    }

    [Fact]
    public void Validate_RejectsUnknownCompleteMode()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { CompleteMode = "parallel" } });
        var log = new RecordingLogger();
        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("CompleteMode"));
    }

    [Theory]
    [InlineData("hashh")]
    [InlineData("md5")]
    [InlineData("")]
    public void Validate_RejectsUnknownVerification(string verification)
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { Verification = verification } });
        var log = new RecordingLogger();
        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("Verification"));
    }

    [Fact]
    public void Validate_AllowsVerificationAliases()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src", Destination = @"D:\dst", Sync = new SyncConfig { Verification = "Date-And-Size" } });
        Assert.True(Config.Validate(cfg, new RecordingLogger()));
    }

    [Fact]
    public void Validate_ReturnsFalse_WhenNoSources()
    {
        var cfg = new TicTackConfig();
        var log = new RecordingLogger();
        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("No sources"));
    }

    [Fact]
    public void Validate_ReturnsFalse_WhenSourceMissingPath()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Destination = @"D:\dst" });
        var log = new RecordingLogger();
        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("Source path"));
    }

    [Fact]
    public void Validate_ReturnsFalse_WhenSourceMissingDestination()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = @"C:\src" });
        var log = new RecordingLogger();
        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("Destination is required"));
    }

    [Fact]
    public void Load_ParsesValidYaml()
    {
        var yaml = @"
sources:
  - path: C:\src
    destination: D:\dst
    filter:
      max_file_size_mb: 100
      exclude:
        - '*.tmp'
    sync:
      verification: hash
      retry:
        max_attempts: 3
        delay_ms: 500
        backoff: 2.0
      versioning:
        keep_last: 5
        path: D:\versions
      deletion:
        mode: mirror
monitor:
  type: watcher
  watcher_buffer_kb: 128
logging:
  level: debug
  path: C:\log.txt
  max_size_mb: 20
  max_files: 3
  console: true
watchdog:
  enabled: false
  interval_minutes: 60
";
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, yaml);
            var cfg = Config.Load(path)!;
            Assert.NotNull(cfg);
            Assert.Single(cfg.Sources);
            Assert.Equal(@"C:\src", cfg.Sources[0].Path);
            Assert.Equal(@"D:\dst", cfg.Sources[0].Destination);
            Assert.Equal("hash", cfg.Sources[0].Sync.Verification);
            Assert.Equal(3, cfg.Sources[0].Sync.Retry.MaxAttempts);
            Assert.Equal(100L, Config.ParseFileSizeLimit(cfg.Sources[0].Filter.MaxFileSizeMb));
            Assert.Contains("*.tmp", cfg.Sources[0].Filter.Exclude);
            Assert.Equal("mirror", cfg.Sources[0].Sync.Deletion!.Mode);
            Assert.Equal("watcher", cfg.Monitor.Type);
            Assert.Equal("debug", cfg.Logging.Level);
            Assert.False(cfg.Watchdog.Enabled);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_ExpandsPathsListIntoMultipleSources()
    {
        const string userDir = @"C:\Users\TestUser";
        var yaml = @"
sources:
  - paths:
      - '" + userDir + @"\Desktop'
      - '" + userDir + @"\Documents'
    destination: D:\Sync
    sync:
      verification: size
";
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, yaml);
            var cfg = Config.Load(path)!;
            Assert.NotNull(cfg);
            Assert.Equal(2, cfg.Sources.Count);
            Assert.Contains("Desktop", cfg.Sources[0].Path);
            Assert.Contains("Documents", cfg.Sources[1].Path);
            Assert.Contains("Desktop", cfg.Sources[0].Destination);
            Assert.Contains("Documents", cfg.Sources[1].Destination);
            Assert.Equal(Path.Combine(@"D:\Sync", "Desktop"), cfg.Sources[0].Destination);
            Assert.Equal(Path.Combine(@"D:\Sync", "Documents"), cfg.Sources[1].Destination);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_LeavesEnvironmentVariablesLiteral()
    {
        var yaml = @"
sources:
  - path: '%USERPROFILE%\Desktop'
    destination: D:\dst
logging:
  path: '%LOCALAPPDATA%\tictack.log'
";
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, yaml);
            var cfg = Config.Load(path)!;
            Assert.Equal(@"%USERPROFILE%\Desktop", cfg.Sources[0].Path);
            Assert.Equal(@"%LOCALAPPDATA%\tictack.log", cfg.Logging.Path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_RejectsUnknownProperty()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "sources: []\nunexpected: true\n");
            Assert.Throws<YamlException>(() => Config.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_RejectsDuplicateProperty()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "sources: []\nmonitor:\n  type: watcher\n  type: polling\n");
            Assert.Throws<YamlException>(() => Config.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DoubleQuotedWindowsPath_HintNamesSingleQuotes()
    {
        // The classic config crash: "C:\Users\..." in double quotes (\U
        // wants 8 hex digits). Main catches this via ConfigErrorHint and
        // prints the one-line fix instead of a stack trace.
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "sources:\n- path: \"C:\\Users\\x\"\n  destination: \"D:\\bk\"\n");
            var ex = Assert.ThrowsAny<Exception>(() => Config.Load(path));
            Assert.Contains("single quotes", Program.ConfigErrorHint(ex), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("", Program.ConfigErrorHint(new IOException("disk full")));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Validate_RejectsDuplicateDestination()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = "/tmp/tt-src-a", Destination = "/tmp/tt-dst" });
        cfg.Sources.Add(new SourceConfig { Path = "/tmp/tt-src-b", Destination = "/tmp/tt-dst" });
        var log = new RecordingLogger();

        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("same destination"));
    }

    [Fact]
    public void Validate_CaseDistinctPaths_OverlapIsOsAware()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = "/tmp/tt-Data", Destination = "/tmp/tt-data/sub" });
        var log = new RecordingLogger();

        // Linux is case-sensitive, so these are not overlapping.
        bool valid = Config.Validate(cfg, log);
        Assert.Equal(!OperatingSystem.IsWindows(), valid);
    }

    [Fact]
    public void Validate_RejectsInvalidFileSizeLimit()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig
        {
            Path = "/tmp/tt-src",
            Destination = "/tmp/tt-dst",
            Filter = new FilterConfig { MaxFileSizeMb = "abc" }
        });
        var log = new RecordingLogger();

        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("max_file_size_mb"));
    }

    [Fact]
    public void Validate_RejectsUnknownMonitorType()
    {
        var cfg = new TicTackConfig();
        cfg.Sources.Add(new SourceConfig { Path = "/tmp/tt-src", Destination = "/tmp/tt-dst" });
        cfg.Monitor = new MonitorConfig { Type = "watchr" };
        var log = new RecordingLogger();

        Assert.False(Config.Validate(cfg, log));
        Assert.Contains(log.Messages, m => m.Contains("monitor.type"));
    }

    [Fact]
    public void Validate_ReportsPathAndPathsConflict()
    {
        var yaml = "sources:\n  - path: '/tmp/tt-src'\n    paths:\n      - '/tmp/tt-other'\n    destination: '/tmp/tt-dst'\n";
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, yaml);
            var cfg = Config.Load(path)!;
            var log = new RecordingLogger();

            Assert.False(Config.Validate(cfg, log));
            Assert.Contains(log.Messages, m => m.Contains("both 'path' and 'paths'"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Validate_ReportsNullSyncOnExpandedPaths()
    {
        var yaml = "sources:\n  - paths:\n      - '/tmp/tt-src'\n    destination: '/tmp/tt-dst'\n    sync:\n";
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, yaml);
            var cfg = Config.Load(path)!;
            var log = new RecordingLogger();

            Assert.False(Config.Validate(cfg, log));
            Assert.Contains(log.Messages, m => m.Contains("missing 'sync' or 'state_db_path'"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DefaultValues_AreSet()
    {
        Assert.Equal(10.0, new SourceConfig().DebounceSeconds);
        Assert.Equal("watcher", new MonitorConfig().Type);
        Assert.Equal(LogLevel.Info, LogLevelParser.Parse(new LoggingConfig().Level));
        Assert.True(new WatchdogConfig().Enabled);
    }

    [Fact]
    public void MonitorConfig_Defaults_AreSet()
    {
        var m = new MonitorConfig();
        Assert.Equal("watcher", m.Type);
        Assert.Equal(64, m.WatcherBufferKb);
        Assert.Equal(3600, m.PollingIntervalSeconds);
        Assert.Equal(10, m.RestartDelaySeconds);
        Assert.Equal(200, m.UsnPollIntervalMs);
        Assert.True(m.UsnParentPrefilter);
        Assert.True(m.UsnResolveGap);
        Assert.True(m.UsnCheckpoint);
        Assert.False(m.Usn);
        Assert.True(m.PollingBackstop);
    }

    [Fact]
    public void ExternalDrives_DefaultCommand_IsNull()
    {
        Assert.Null(new ExternalDrivesConfig().Command);
    }

    [Fact]
    public void DeleteHoldDays_DefaultsToTheSharedConstant()
    {
        Assert.Equal(7, SyncConfig.DefaultDeleteHoldDays);
        Assert.Equal(SyncConfig.DefaultDeleteHoldDays, new SyncConfig().DeleteHoldDays);
    }

    [Fact]
    public void Load_ParsesRenamedKeys()
    {
        var yaml = "sources:\n  - path: '/tmp/tt-src'\n    destination: '/tmp/tt-dst'\n    sync:\n      bulk_cleanup_percent: 80\n      full_routine_check_days: 30\n      spike_window_minutes: 15\n      spike_bytes_gb: 5\n      spike_files: 100\n      spike_renames: 10\n      routine_check_days: 7\n      routine_check_files: 3\n      lock_wait_seconds: 120\n";
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, yaml);
            var cfg = Config.Load(path)!;
            var sync = cfg.Sources[0].Sync;
            Assert.Equal(80, sync.BulkCleanupPercent);
            Assert.Equal(30, sync.FullRoutineCheckDays);
            Assert.Equal(15, sync.SpikeWindowMinutes);
            Assert.Equal(5, sync.SpikeBytesGb);
            Assert.Equal(100, sync.SpikeFiles);
            Assert.Equal(10, sync.SpikeRenames);
            Assert.Equal(7, sync.RoutineCheckDays);
            Assert.Equal(3, sync.RoutineCheckFiles);
            Assert.Equal(120, sync.LockWaitSeconds);
            Assert.True(Config.Validate(cfg, new RecordingLogger()));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_RemovedKeysAreRejected()
    {
        var yaml = "sources:\n  - path: '/tmp/tt-src'\n    destination: '/tmp/tt-dst'\n    sync:\n      delete_locality_percent: 80\n      full_verify_days: 30\n      churn_window_minutes: 15\n      churn_bytes_gb: 5\n      churn_files: 100\n      churn_renames: 10\n      restore_verify_days: 7\n      restore_verify_files: 3\n      retry_lock_seconds: 120\n";
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, yaml);
            Assert.ThrowsAny<Exception>(() => Config.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LockWaitSeconds_DefaultsTo60()
    {
        Assert.Equal(60, new SyncConfig().LockWaitSeconds);
    }

    [Fact]
    public void RenamedKeys_DefaultToOff()
    {
        var sync = new SyncConfig();
        Assert.Equal(0, sync.BulkCleanupPercent);
        Assert.Equal(0, sync.RoutineCheckDays);
    }

    [Theory]
    [InlineData("30s", 30)]
    [InlineData("15m", 900)]
    [InlineData("6h", 21600)]
    [InlineData("30d", 2592000)]
    [InlineData("1h30m", 5400)]
    [InlineData(" 6 H ", 21600)]
    [InlineData("0s", 0)]
    [InlineData("2 days", 172800)]
    public void TryParseDuration_AcceptsSpellings(string raw, long expectedSeconds)
    {
        Assert.True(Config.TryParseDuration(raw, out var duration));
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), duration);
    }

    [Theory]
    [InlineData("90")]     // bare number: unit required
    [InlineData("abc")]
    [InlineData("5x")]
    [InlineData("-5m")]
    [InlineData("5000d")]  // >10y typo guard
    [InlineData("")]
    [InlineData(null)]
    public void TryParseDuration_RejectsGarbage(string? raw)
    {
        Assert.False(Config.TryParseDuration(raw, out _));
    }

    [Fact]
    public void Load_ParsesJobsDefaults()
    {
        var yaml = "sources:\n  - path: '/tmp/tt-src'\n    destination: '/tmp/tt-dst'\njobs_defaults:\n  missed_run: skip\n  timeout_minutes: 45\njobs:\n  - name: a\n    time: '00:00'\n    command: echo a\n";
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, yaml);
            var cfg = Config.Load(path)!;
            Assert.Equal("skip", cfg.JobsDefaults.MissedRun);
            Assert.Equal(45, cfg.JobsDefaults.TimeoutMinutes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_ParsesJobAndRetentionKeys()
    {
        var yaml = "sources:\n  - path: '/tmp/tt-src'\n    destination: '/tmp/tt-dst'\n    sync:\n      versioning:\n        path: '/tmp/tt-ver'\n        keep_last: 5\n        keep_within: 30d\n        keep_daily: 7\n        keep_weekly: 4\n        keep_monthly: 6\njobs:\n  - name: hourly\n    every: 6h\n    missed_run: skip\n    overlap: queue\n    jitter: 15m\n    pre_command: echo pre\n    post_command: echo post\n    on_failure: echo fail\n    eco_qos: true\n    on_ac_only: true\n    prevent_sleep: true\n    command: echo run\n";
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, yaml);
            var cfg = Config.Load(path)!;
            var ver = cfg.Sources[0].Sync.Versioning!;
            Assert.Equal(5, ver.KeepLast);
            Assert.Equal("30d", ver.KeepWithin);
            Assert.Equal(7, ver.KeepDaily);
            Assert.Equal(4, ver.KeepWeekly);
            Assert.Equal(6, ver.KeepMonthly);
            var job = cfg.Jobs[0];
            Assert.Equal("6h", job.Every);
            Assert.Equal("skip", job.MissedRun);
            Assert.Equal("queue", job.Overlap);
            Assert.Equal("15m", job.Jitter);
            Assert.Equal("echo pre", job.PreCommand);
            Assert.Equal("echo post", job.PostCommand);
            Assert.Equal("echo fail", job.OnFailure);
            Assert.True(job.EcoQos == true);
            Assert.True(job.OnAcOnly);
            Assert.True(job.PreventSleep);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void VersioningConfig_KeepLastDefaultsToNull()
    {
        Assert.Null(new VersioningConfig().KeepLast);
        Assert.Equal(0, new JobConfig().TimeoutMinutes);
    }

    [Fact]
    public void Durability_WriteThrough_IsRejectedByValidation()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "tt-wt-" + Guid.NewGuid().ToString("n"));
        var srcDir = Path.Combine(tmpRoot, "src");
        var dstDir = Path.Combine(tmpRoot, "dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);
        var cfgPath = Path.Combine(tmpRoot, "config.yaml");
        try
        {
            File.WriteAllText(cfgPath,
                $"sources:\n  - path: \"{srcDir.Replace("\\", "\\\\")}\"\n    destination: \"{dstDir.Replace("\\", "\\\\")}\"\n    sync:\n      durability: write-through\n");
            var cfg = Config.Load(cfgPath);
            Assert.NotNull(cfg);
            var log = new RecordingLogger();
            Assert.False(Config.Validate(cfg, log));
            Assert.Contains(log.Messages, m => m.Contains("Durability must be 'full', 'fdatasync', or 'rename-only'"));
        }
        finally { try { Directory.Delete(tmpRoot, true); } catch { } }
    }

    [Fact]
    public void Validate_AllowsZeroSourcesWithJobs_RejectsZeroSourcesWithoutJobs()
    {
        var noJobs = new TicTackConfig();
        Assert.False(Config.Validate(noJobs, new RecordingLogger()));

        var withJobs = new TicTackConfig
        {
            Jobs = new List<JobConfig>
            {
                new JobConfig { Name = "j1", Watch = true, Source = Path.GetTempPath(), Command = "echo ok" }
            }
        };
        Assert.True(Config.Validate(withJobs, new RecordingLogger()));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(250, true)]
    [InlineData(10000, true)]
    [InlineData(10001, false)]
    public void Validate_DeleteGraceMsBounds(int graceMs, bool expectedValid)
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "tictack-grace-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tmpRoot, "src");
        var dstDir = Path.Combine(tmpRoot, "dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);
        try
        {
            var cfg = new TicTackConfig
            {
                Sources = new List<SourceConfig>
                {
                    new SourceConfig
                    {
                        Path = srcDir,
                        Destination = dstDir,
                        Sync = new SyncConfig { DeleteGraceMs = graceMs }
                    }
                }
            };
            Assert.Equal(expectedValid, Config.Validate(cfg, new RecordingLogger()));
        }
        finally { try { Directory.Delete(tmpRoot, true); } catch { } }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public void Validate_RemoteTlsOverridesMutuallyExclusive(bool rsaOverride, bool ecdsaOverride, bool expectedValid)
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "tictack-tls-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpRoot);
        try
        {
            var cfg = new TicTackConfig
            {
                RemoteSync = new RemoteSystemConfig
                {
                    Listen = "127.0.0.1:27200",
                    Root = tmpRoot,
                    Psk = "0123456789abcdef0123456789abcdef",
                    TlsRsa4096Override = rsaOverride,
                    TlsEcdsaP384Override = ecdsaOverride,
                }
            };
            Assert.Equal(expectedValid, Config.Validate(cfg, new RecordingLogger()));
        }
        finally { try { Directory.Delete(tmpRoot, true); } catch { } }
    }
}
