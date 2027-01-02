using System.Globalization;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace TicTack
{
    // Default flags keep TLS 1.3 with an ML-DSA-87 (FIPS 204) certificate.
    // Each flag is an explicit opt-in. There is no automatic fallback.
    public readonly record struct RemoteTlsOptions(bool UseRsa4096, bool AllowTls12, bool UseEcdsaP384 = false)
    {
        public System.Security.Authentication.SslProtocols Protocols => AllowTls12
            ? System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
            : System.Security.Authentication.SslProtocols.Tls13;
    }

    public class TicTackConfig
    {
        public IList<SourceConfig> Sources { get; set; }
        public MonitorConfig Monitor { get; set; }
        public LoggingConfig Logging { get; set; }
        public IList<JobConfig> Jobs { get; set; }
        public JobsDefaultsConfig JobsDefaults { get; set; }
        public WatchdogConfig Watchdog { get; set; }
        public ExternalDrivesConfig ExternalDrives { get; set; }
        public RemoteSystemConfig? RemoteSync { get; set; }
        public bool StrictConfigPerms { get; set; }
        public bool EcoQos { get; set; }
        public bool PreventSleep { get; set; }

        // Minutes to wait for [VolumeLabel] volumes to appear (slow USB spin-up) before failing fast on unresolved labels.
        public double VolumeWaitMinutes { get; set; }

        // SCM delayed-auto-start toggle (DelayedAutostart registry value).
        public bool DelayedAutostart { get; set; }

        // SCM service name override for side-by-side installs (test services).
        public string? ServiceName { get; set; }

        // Optional Windows service/process tuning (all null = don't touch).
        public int? PreshutdownTimeoutMs { get; set; }
        public int? ServicesPipeTimeoutMs { get; set; }
        public int? CpuPriorityClass { get; set; }
        public int? IoPriority { get; set; }
        public int? PagePriority { get; set; }

        // Service token restriction (REG_MULTI_SZ RequiredPrivileges via ChangeServiceConfig2 level 6).
        public string[]? RequiredPrivileges { get; set; }

        // Populated by ExpandPathsList for problems that are only visible during expansion; Validate reports them.
        [YamlIgnore]
        public IList<string> Errors { get; set; }

        public TicTackConfig()
        {
            Errors = new List<string>();
            Sources = new List<SourceConfig>();
            Monitor = new MonitorConfig();
            Logging = new LoggingConfig();
            Jobs = new List<JobConfig>();
            JobsDefaults = new JobsDefaultsConfig();
            Watchdog = new WatchdogConfig();
            ExternalDrives = new ExternalDrivesConfig();
            VolumeWaitMinutes = 2;
            DelayedAutostart = false;
        }
    }

    public class SourceConfig
    {
        public string Path { get; set; }
        public IList<string> Paths { get; set; } = new List<string>();
        public string Destination { get; set; }
        public string StateDbPath { get; set; }
        public double DebounceSeconds { get; set; }
        public FilterConfig Filter { get; set; }
        public SyncConfig Sync { get; set; }

        [YamlIgnore]
        public string? RemoteEndpoint { get; set; }
        [YamlIgnore]
        public bool RemoteTls { get; set; }
        [YamlIgnore]
        public RemoteTlsOptions RemoteTlsOptions { get; set; }
        [YamlIgnore]
        public byte[]? RemotePsk { get; set; }
        [YamlIgnore]
        public byte[]? RemoteServerSpkiPin { get; set; }

        public SourceConfig()
        {
            Path = string.Empty;
            Paths = new List<string>();
            Destination = string.Empty;
            StateDbPath = string.Empty;
            DebounceSeconds = 10;
            Filter = new FilterConfig();
            Sync = new SyncConfig();
        }
    }

    public class FilterConfig
    {
        public object? MaxFileSizeMb { get; set; }
        public IList<string> Exclude { get; set; } = new List<string>();

        public FilterConfig()
        {
            Exclude = new List<string>();
        }
    }

    public class SyncConfig
    {
        public const int DefaultDeleteHoldDays = 7;

        public string? Verification { get; set; }
        public string Durability { get; set; }
        public string DrainStrategy { get; set; }
        public string DirSync { get; set; }
        public string CompleteMode { get; set; }
        public int InitialSyncWorkers { get; set; }
        public int StateDbCacheKb { get; set; } = 8000;
        public RetryConfig Retry { get; set; }
        public string? LockHandling { get; set; }
        public string FileAccess { get; set; }
        public int LockWaitSeconds { get; set; }
        // Optional destination free-space floor in GB (null/<=0 = disabled).
        public double? MinFreeGb { get; set; }
        public bool StrictFitCheck { get; set; }
        public int DeleteThresholdCount { get; set; }
        public long? DeleteThresholdSizeGb { get; set; }
        public double DeleteThresholdPercent { get; set; }
        // Bulk-cleanup shortcut: when a would-be-blocked batch has this share (percent) of its paths under one parent.
        public double BulkCleanupPercent { get; set; }
        public int DeleteHoldDays { get; set; }
        public int DeleteGraceMs { get; set; } = 250;

        // Full content routine-check cadence in days: when due, files whose size+mtime look unchanged are still.
        public int FullRoutineCheckDays { get; set; }

        // Spike guard: sliding-window anomaly brake.
        public int SpikeWindowMinutes { get; set; }
        public long SpikeBytesGb { get; set; }
        public int SpikeFiles { get; set; }
        public int SpikeRenames { get; set; }

        // Proof-by-restore: every N days, hash-compare a random sample of destination files against their sources.
        public int RoutineCheckDays { get; set; }
        public int RoutineCheckFiles { get; set; }

        // Destination self-defense: when true, the destination root is hardened at startup so only the service identity.
        public bool DestinationProtect { get; set; }
        public VersioningConfig? Versioning { get; set; }
        public DeletionConfig? Deletion { get; set; }

        public SyncConfig()
        {
            Verification = "date_and_size";
            Durability = "full";
            DrainStrategy = "scan";
            DirSync = "per-file";
            CompleteMode = "inline";
            InitialSyncWorkers = 2;
            Retry = new RetryConfig();
            LockHandling = "retry";
            FileAccess = "direct";
            LockWaitSeconds = 60;
            DeleteThresholdCount = 1000;
            DeleteThresholdSizeGb = 50;
            DeleteThresholdPercent = 50;
            BulkCleanupPercent = 0;
            DeleteHoldDays = DefaultDeleteHoldDays;
            FullRoutineCheckDays = 14;
            SpikeWindowMinutes = 60;
            SpikeBytesGb = 100;
            SpikeFiles = 50000;
            SpikeRenames = 10000;
            RoutineCheckDays = 0;
            RoutineCheckFiles = 10;
            DestinationProtect = false;
        }
    }

    public class RetryConfig
    {
        public int MaxAttempts { get; set; }
        public int DelayMs { get; set; }
        public double Backoff { get; set; }

        public RetryConfig()
        {
            MaxAttempts = 5;
            DelayMs = 1000;
            Backoff = 2.0;
        }
    }

    public class VersioningConfig
    {
        public string? Path { get; set; }
        // GFS retention with OR-semantics per file: a version survives when ANY policy keeps it.
        public int? KeepLast { get; set; }
        public string? KeepWithin { get; set; }
        public int? KeepDaily { get; set; }
        public int? KeepWeekly { get; set; }
        public int? KeepMonthly { get; set; }
        public int? KeepYearly { get; set; }
    }

    public class DeletionConfig
    {
        public string? Mode { get; set; }
        public string? Path { get; set; }
        public int? KeepLast { get; set; }
        public string? KeepWithin { get; set; }
        public int? KeepDaily { get; set; }
        public int? KeepWeekly { get; set; }
        public int? KeepMonthly { get; set; }
        public int? KeepYearly { get; set; }

        public DeletionConfig()
        {
            Mode = "archive";
        }
    }

    public class MonitorConfig
    {
        public string Type { get; set; }
        public int WatcherBufferKb { get; set; }
        public int PollingIntervalSeconds { get; set; }
        public int RestartDelaySeconds { get; set; }
        public int UsnPollIntervalMs { get; set; }
        // USN only: skip journal records whose parent dir is outside the watched tree before any path resolve.
        public bool UsnParentPrefilter { get; set; }
        // USN only: fire a rate-limited covering gap when a delete's tracked parent no longer resolves (tree-delete.
        public bool UsnResolveGap { get; set; }
        // USN only: persist (journal id, cursor) across restarts so startup replays the offline journal window instead of.
        public bool UsnCheckpoint { get; set; }
        // Composite-only: also tap the NTFS USN journal as a third member.
        public bool Usn { get; set; }
        // Composite-only: keep the polling member as the hourly backstop.
        public bool PollingBackstop { get; set; }

        public MonitorConfig()
        {
            Type = "watcher";
            WatcherBufferKb = 64;
            PollingIntervalSeconds = 3600;
            RestartDelaySeconds = 10;
            UsnPollIntervalMs = 200;
            UsnParentPrefilter = true;
            UsnResolveGap = true;
            UsnCheckpoint = true;
            Usn = false;
            PollingBackstop = true;
        }
    }

    public class LoggingConfig
    {
        public string? Level { get; set; }
        public string? Path { get; set; }
        public string? AlertPath { get; set; }
        // Optional hard off for the Desktop .txt alerts.
        public bool? AlertEnabled { get; set; }
        public bool OsNotifications { get; set; }
        public bool? CmdPrompts { get; set; }
        public bool OsPrompts { get; set; }
        public int? AlertTimeoutSeconds { get; set; }
        public int MaxSizeMb { get; set; }
        public int MaxFiles { get; set; }
        public bool Console { get; set; }

        public LoggingConfig()
        {
            Level = "info";
            AlertEnabled = false;
            OsNotifications = true;
            CmdPrompts = false;
            OsPrompts = true;
            MaxSizeMb = 10;
            MaxFiles = 5;
            Console = false;
        }
    }

    public class JobConfig
    {
        public string? Name { get; set; }
        public string? Time { get; set; }
        public string? Command { get; set; }
        public string? WorkingDir { get; set; }
        // 0 = unset: the scheduler resolves jobs_defaults.timeout_minutes, else 10.
        public int TimeoutMinutes { get; set; }
        // Cadence: daily (default) | weekly | monthly.
        public string? Schedule { get; set; }
        public string? Day { get; set; }
        public string? RunOnceOn { get; set; }
        // Interval trigger ("6h", "15m", "30s", "1s", "1d"): fires every span after the previous run finished.
        public string? Every { get; set; }
        // Weekly mask ("days: [mon, wed, fri]"): fires on each listed weekday.
        public IList<string> Days { get; set; } = new List<string>();
        // Missed-run policy: catch_up | skip.
        public string? MissedRun { get; set; }
        // Overlap policy: skip (stand down while the previous run is active) or queue (wait, then run).
        public string? Overlap { get; set; }
        // Jitter ("15m"): random 0..span delay before each fire so jobs do not align into I/O storms at boot or midnight.
        public string? Jitter { get; set; }
        // Hooks: pre_command gates the run (non-zero skips the main command), post_command runs after the main command.
        public string? PreCommand { get; set; }
        public string? PostCommand { get; set; }
        public string? OnFailure { get; set; }
        // Laptop trio: idle CPU priority (null = inherit jobs_defaults / eco_qos), skip while on battery, hold a sleep.
        public bool? EcoQos { get; set; }
        public bool? OnAcOnly { get; set; }
        public bool? PreventSleep { get; set; }
        // Null = inherit jobs_defaults.show_terminal (default false).
        public bool? ShowTerminal { get; set; }
        public bool? Sandbox { get; set; }
        public string? SandboxLevel { get; set; }
        public bool Watch { get; set; }
        public bool RunOnStart { get; set; }
        public string? Source { get; set; }
        public bool? Inherit { get; set; }
        public double? DebounceSeconds { get; set; }
        public IList<string> Exclude { get; set; } = new List<string>();
        public object? MaxFileSizeMb { get; set; }
        public string? FileAccess { get; set; }
        public string? LockHandling { get; set; }
        public int? LockWaitSeconds { get; set; }
        public string? Destination { get; set; }
        public double? MinFreeGb { get; set; }
        public RetryConfig? Retry { get; set; }
        public int? SpikeWindowMinutes { get; set; }
        public long? SpikeBytesGb { get; set; }
        public int? SpikeFiles { get; set; }
        public int? SpikeRenames { get; set; }
        public MonitorConfig? Monitor { get; set; }
        // Optional cloud/network stability gate before launching the job.
        public bool? NetCheck { get; set; }
        public string? NetCheckHost { get; set; }
        public int? NetCheckSamples { get; set; }
        public int? NetCheckMaxMs { get; set; }
        public int? NetCheckWaitSeconds { get; set; }
        public bool? NetCheckIcmp { get; set; }

        public JobConfig()
        {
            TimeoutMinutes = 0;
            Days = new List<string>();
        }
    }

    // Shared job defaults: per-job values override these.
    public class JobsDefaultsConfig
    {
        public bool? Inherit { get; set; }
        public double? DebounceSeconds { get; set; }
        public IList<string>? Exclude { get; set; }
        public object? MaxFileSizeMb { get; set; }
        public string? FileAccess { get; set; }
        public string? LockHandling { get; set; }
        public int? LockWaitSeconds { get; set; }
        public double? MinFreeGb { get; set; }
        public RetryConfig? Retry { get; set; }
        public int? SpikeWindowMinutes { get; set; }
        public long? SpikeBytesGb { get; set; }
        public int? SpikeFiles { get; set; }
        public int? SpikeRenames { get; set; }
        public MonitorConfig? Monitor { get; set; }
        public bool? EcoQos { get; set; }
        public string? MissedRun { get; set; }
        public string? Overlap { get; set; }
        public bool? OnAcOnly { get; set; }
        public bool? PreventSleep { get; set; }
        public int? TimeoutMinutes { get; set; }
        public bool? ShowTerminal { get; set; }
        public bool? Sandbox { get; set; }
        public string? SandboxLevel { get; set; }
        public bool? NetCheck { get; set; }
        public string? NetCheckHost { get; set; }
        public int? NetCheckSamples { get; set; }
        public int? NetCheckMaxMs { get; set; }
        public int? NetCheckWaitSeconds { get; set; }
        public bool? NetCheckIcmp { get; set; }
    }

    public class WatchdogConfig
    {
        public bool Enabled { get; set; }
        public int IntervalMinutes { get; set; }

        public WatchdogConfig()
        {
            Enabled = true;
            IntervalMinutes = 30;
        }
    }

    public class ExternalDrivesConfig
    {
        public string? Command { get; set; }
        public string? WorkingDir { get; set; }
        public IList<string> ExcludeDrives { get; set; } = new List<string>();
        public bool RequireMarkerFile { get; set; }
        public string? MarkerFileName { get; set; }

        public ExternalDrivesConfig()
        {
            ExcludeDrives = new List<string>();
            RequireMarkerFile = true;
            MarkerFileName = ".tictack-target";
        }
    }

    public static class Config
    {
        private const long MaxConfigBytes = 4 * 1024 * 1024;

        // YamlDotNet's reflection deserializer carries RequiresDynamicCode, but the 16.3.0 build contains no runtime.
        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reflection-only deserializer; model assemblies are trim-rooted in the Aot publish profile.")]
        public static TicTackConfig? Load(string path)
        {
            if (!File.Exists(path)) return null;
            var fi = new FileInfo(path);
            if (fi.Length > MaxConfigBytes)
                throw new InvalidDataException($"Config file exceeds maximum allowed size ({MaxConfigBytes} bytes): {path}");

            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .WithDuplicateKeyChecking()
                .Build();

            using (var reader = new StreamReader(path))
            {
                var cfg = deserializer.Deserialize<TicTackConfig>(reader);
                ExpandPathsList(cfg);
                return cfg;
            }
        }

        private static bool ValidateJobLimits(TicTackConfig cfg, ILogger log)
        {
            bool valid = true;
            if (cfg.JobsDefaults != null && !IsValidFileSizeLimit(cfg.JobsDefaults.MaxFileSizeMb))
            {
                log.Error("jobs_defaults.max_file_size_mb must be a positive number, 'no-limit', or 'none'");
                valid = false;
            }
            if (cfg.Jobs != null)
            {
                foreach (var job in cfg.Jobs)
                {
                    if (!IsValidFileSizeLimit(job.MaxFileSizeMb))
                    {
                        log.Error("max_file_size_mb must be a positive number, 'no-limit', or 'none' for job: " + (job.Name ?? "<unnamed>"));
                        valid = false;
                    }
                }
            }
            return valid;
        }

        public static bool Validate(TicTackConfig cfg, ILogger log)
        {
            bool hasRemote = cfg.RemoteSync != null && (cfg.RemoteSync.HasAgent || cfg.RemoteSync.HasClient);
            bool hasJobs = cfg.Jobs != null && cfg.Jobs.Count > 0;
            if ((cfg.Sources == null || cfg.Sources.Count == 0) && !hasRemote && !hasJobs)
            {
                log.Error("No sources configured");
                return false;
            }
            bool valid = ValidateJobLimits(cfg, log);
            if (cfg.Errors != null)
            {
                foreach (var err in cfg.Errors)
                {
                    log.Error(err);
                    valid = false;
                }
            }
            if (cfg.Monitor != null && !IsValidMonitorType(cfg.Monitor.Type))
            {
                log.Error("monitor.type must be 'watcher', 'usn', 'polling', or 'composite' (got: " + (cfg.Monitor.Type ?? "null") + ") [default monitor]");
                valid = false;
            }
            if (cfg.Monitor != null && cfg.Monitor.Usn
                && !string.Equals(cfg.Monitor.Type, "composite", StringComparison.OrdinalIgnoreCase))
                log.Warn("monitor.usn only applies to type 'composite'; ignored for type '" + cfg.Monitor.Type + "'. [default monitor]");
            if (cfg.Monitor != null && !cfg.Monitor.PollingBackstop
                && !string.Equals(cfg.Monitor.Type, "composite", StringComparison.OrdinalIgnoreCase))
                log.Warn("monitor.polling_backstop only applies to type 'composite'; ignored for type '" + cfg.Monitor.Type + "'. [default monitor]");
            if (!ValidateServiceKnobs(cfg, log))
                valid = false;
            var destinations = new Dictionary<string, string>(PathComparer);
            if (cfg.Sources != null)
            {
                foreach (var src in cfg.Sources)
                {
                    if (!ValidateSource(src, destinations, log)) valid = false;
                }
            }
            if (cfg.RemoteSync != null && !ValidateRemoteSystem(cfg, cfg.RemoteSync, destinations, log))
                valid = false;
            return valid;
        }

        private static bool ValidateServiceKnobs(TicTackConfig cfg, ILogger log)
        {
            bool valid = true;
            if (!string.IsNullOrWhiteSpace(cfg.ServiceName) && !ServiceTuning.IsValidServiceName(cfg.ServiceName.Trim()))
            {
                log.Error("service_name must be 1..64 ASCII letters, digits, '_' or '-' (got: " + cfg.ServiceName + ")");
                valid = false;
            }
            if (double.IsNaN(cfg.VolumeWaitMinutes) || double.IsInfinity(cfg.VolumeWaitMinutes) || cfg.VolumeWaitMinutes < 0)
            {
                log.Error("volume_wait_minutes must be finite and >= 0 (got: " + cfg.VolumeWaitMinutes + ")");
                valid = false;
            }
            if (cfg.PreshutdownTimeoutMs.HasValue && cfg.PreshutdownTimeoutMs.Value <= 0)
            {
                log.Error("preshutdown_timeout_ms must be > 0 (got: " + cfg.PreshutdownTimeoutMs.Value + ")");
                valid = false;
            }
            if (cfg.ServicesPipeTimeoutMs.HasValue && cfg.ServicesPipeTimeoutMs.Value <= 0)
            {
                log.Error("services_pipe_timeout_ms must be > 0 (got: " + cfg.ServicesPipeTimeoutMs.Value + ")");
                valid = false;
            }
            if (cfg.CpuPriorityClass.HasValue && (cfg.CpuPriorityClass.Value < 1 || cfg.CpuPriorityClass.Value > 6))
            {
                log.Error("cpu_priority_class must be between 1 and 6 (got: " + cfg.CpuPriorityClass.Value + ")");
                valid = false;
            }
            if (cfg.IoPriority.HasValue && (cfg.IoPriority.Value < 0 || cfg.IoPriority.Value > 3))
            {
                log.Error("io_priority must be between 0 and 3 (got: " + cfg.IoPriority.Value + ")");
                valid = false;
            }
            if (cfg.PagePriority.HasValue && (cfg.PagePriority.Value < 1 || cfg.PagePriority.Value > 5))
            {
                log.Error("page_priority must be between 1 and 5 (got: " + cfg.PagePriority.Value + ")");
                valid = false;
            }
            return valid;
        }
        // One source stanza: paths, monitor, destinations, numeric knobs.
        private static bool ValidateSource(SourceConfig src, Dictionary<string, string> destinations, ILogger log)
        {
            bool valid = true;
            if (string.IsNullOrEmpty(src.Path))
            {
                log.Error("Source path is required");
                valid = false;
            }
            if (string.IsNullOrEmpty(src.Destination))
            {
                log.Error("Destination is required for source: " + src.Path);
                valid = false;
            }
            valid = ValidatePathsNotOverlapping(src, log) && valid;
            if (src.Sync != null && !string.Equals(src.Sync.Durability, "full", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(src.Sync.Durability, "fdatasync", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(src.Sync.Durability, "rename-only", StringComparison.OrdinalIgnoreCase))
            {
                log.Error("Durability must be 'full', 'fdatasync', or 'rename-only' for source: " + src.Path);
                valid = false;
            }
            if (!ValidateSyncOptions(src, log))
                valid = false;
            if (src.Filter != null && !IsValidFileSizeLimit(src.Filter.MaxFileSizeMb))
            {
                log.Error("max_file_size_mb must be a number, 'no-limit', or 'none' for source: " + src.Path);
                valid = false;
            }
            if (!string.IsNullOrEmpty(src.RemoteEndpoint) && (src.RemotePsk == null || src.RemotePsk.Length == 0))
            { log.Error("remote_sync PSK is required for remote source: " + src.Path); valid = false; }
            return ValidateDestinations(src, destinations, log) && valid;
        }

        // Source and destination must not overlap in either direction.
        private static bool ValidatePathsNotOverlapping(SourceConfig src, ILogger log)
        {
            bool valid = true;

            if (!string.IsNullOrEmpty(src.Path) && !string.IsNullOrEmpty(src.Destination))
            {
                try
                {
                    var source = Path.GetFullPath(src.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var destination = Path.GetFullPath(src.Destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    // Case-sensitive on Linux, where two paths differing only in case are genuinely different directories.
                    var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    if (source.Equals(destination, cmp)
                        || destination.StartsWith(source + Path.DirectorySeparatorChar, cmp)
                        || source.StartsWith(destination + Path.DirectorySeparatorChar, cmp))
                    {
                        log.Error("Source and destination overlap: " + src.Path + " -> " + src.Destination);
                        valid = false;
                    }
                }
                catch (Exception ex)
                {
                    log.Error("Invalid source or destination path: " + ex.Message);
                    valid = false;
                }
            }
            return valid;
        }


        private static bool ValidateSyncOptions(SourceConfig src, ILogger log)
        {
            if (src.Sync == null) return true;
            bool valid = true;
            if (!string.Equals(src.Sync.DrainStrategy, "scan", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(src.Sync.DrainStrategy, "ready_queue", StringComparison.OrdinalIgnoreCase))
            {
                log.Error("DrainStrategy must be 'scan' or 'ready_queue' for source: " + src.Path);
                valid = false;
            }
            if (!string.Equals(src.Sync.DirSync, "per-file", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(src.Sync.DirSync, "per-batch", StringComparison.OrdinalIgnoreCase))
            {
                log.Error("DirSync must be 'per-file' or 'per-batch' for source: " + src.Path);
                valid = false;
            }
            if (!string.Equals(src.Sync.CompleteMode, "inline", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(src.Sync.CompleteMode, "pipelined", StringComparison.OrdinalIgnoreCase))
            {
                log.Error("CompleteMode must be 'inline' or 'pipelined' for source: " + src.Path);
                valid = false;
            }
            if (!IsValidVerification(src.Sync.Verification))
            {
                log.Error("Verification must be 'size', 'date_and_size', 'hash', or 'full' for source: " + src.Path);
                valid = false;
            }
            if (!string.Equals(src.Sync.FileAccess, "direct", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(src.Sync.FileAccess, "vss", StringComparison.OrdinalIgnoreCase))
            {
                log.Error("FileAccess must be 'direct' or 'vss' for source: " + src.Path);
                valid = false;
            }
            if (src.Sync.StateDbCacheKb != 0 && src.Sync.StateDbCacheKb < 500)
            {
                log.Error("state_db_cache_kb must be 0 (default) or >= 500 for source: " + src.Path);
                valid = false;
            }
            if (src.Sync.DeleteGraceMs < 0 || src.Sync.DeleteGraceMs > 10000)
            {
                log.Error("delete_grace_ms must be 0..10000 for source: " + src.Path);
                valid = false;
            }
            return valid;
        }

        // Destination paths: no drive roots, no source-inside-source, no duplicates, all absolute.
        private static bool ValidateDestinations(SourceConfig src, Dictionary<string, string> destinations, ILogger log)
        {
            bool valid = true;

            if (!string.IsNullOrEmpty(src.Destination))
            {
                try
                {
                    var dest = Path.GetFullPath(src.Destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (destinations.TryGetValue(dest, out var other))
                    {
                        log.Error("Two sources map to the same destination: " + other + " and " + src.Path + " -> " + src.Destination);
                        valid = false;
                    }
                    else
                    {
                        destinations[dest] = src.Path;
                    }
                }
                catch (Exception ex)
                {
                    log.Error("Invalid destination path: " + ex.Message);
                    valid = false;
                }
            }
            return valid;
        }



        private static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        public static bool IsValidMonitorType(string? type)
        {
            if (string.IsNullOrEmpty(type)) return false;
            var t = type.ToLowerInvariant();
            return t == "watcher" || t == "usn" || t == "polling" || t == "composite";
        }

        public static long? ParseFileSizeLimit(object? val) =>
            TryParseFileSizeLimit(val, out var limit) ? limit : null;

        public static bool IsValidFileSizeLimit(object? val) => TryParseFileSizeLimit(val, out _);

        // Single token table: parser and validator cannot drift.
        private static bool TryParseFileSizeLimit(object? val, out long? limit)
        {
            limit = null;
            switch (val)
            {
                case null: return true;
                case int i when i >= 0: limit = i; return true;
                case long l when l >= 0: limit = l; return true;
                case string s when s == "no-limit" || s == "none": return true;
                case string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0: limit = n; return true;
                default: return false;
            }
        }

        static void ExpandPathsList(TicTackConfig cfg)
        {
            var expanded = new List<SourceConfig>();
            foreach (var src in cfg.Sources)
            {
                if (src.Paths != null && src.Paths.Count > 0)
                {
                    if (!string.IsNullOrEmpty(src.Path))
                        cfg.Errors.Add("Source has both 'path' and 'paths'; 'path' is ignored for: " + src.Path);
                    foreach (var p in src.Paths)
                    {
                        if (src.Sync == null || src.StateDbPath == null)
                            cfg.Errors.Add("Source is missing 'sync' or 'state_db_path': " + p);
                        // Path.GetFileName only splits on the platform separator, so on Linux a Windows path returns whole.
                        var trimmed = p.TrimEnd('\\', '/');
                        var folder = Path.GetFileName(trimmed);
                        if (folder == trimmed && trimmed.Contains('\\'))
                            folder = trimmed.Substring(trimmed.LastIndexOf('\\') + 1);
                        if (string.IsNullOrEmpty(folder) || folder == "." || folder == "..")
                        {
                            cfg.Errors.Add("Source 'paths' entry has unsafe leaf folder name: " + p);
                            continue;
                        }
                        expanded.Add(new SourceConfig
                        {
                            Path = p,
                            Destination = Path.Combine(src.Destination ?? "", folder),
                            DebounceSeconds = src.DebounceSeconds,
                            Filter = src.Filter,
                            Sync = src.Sync ?? new SyncConfig(),
                            StateDbPath = src.StateDbPath ?? string.Empty
                        });
                    }
                }
                else
                {
                    expanded.Add(src);
                }
            }
            cfg.Sources = expanded;
        }

        // Single source of truth for the token set: display names, the parse switch, and validation cannot drift apart.
        private static readonly (string Token, VerificationLevel Level)[] VerificationTokens =
        {
            ("size", VerificationLevel.Size),
            ("dateandsize", VerificationLevel.DateAndSize),
            ("hash", VerificationLevel.Hash),
            ("full", VerificationLevel.Full)
        };

        public static VerificationLevel ParseVerification(string? value)
        {
            var normalized = NormalizeVerification(value);
            if (normalized != null)
            {
                foreach (var (token, level) in VerificationTokens)
                {
                    if (token == normalized) return level;
                }
            }
            return VerificationLevel.DateAndSize;
        }

        public static bool IsValidVerification(string? value)
        {
            var normalized = NormalizeVerification(value);
            if (normalized == null) return false;
            foreach (var (token, _) in VerificationTokens)
            {
                if (token == normalized) return true;
            }
            return false;
        }

        static string? NormalizeVerification(string? value) =>
            value != null ? value.ToLowerInvariant().Replace("_", "").Replace("-", "") : null;

        // Duration spelling shared by every/keep_within/jitter: "30s", "15m", "6h", "30d", compounds ("1h30m"), optional.
        public static bool TryParseDuration(string? value, out TimeSpan duration)
        {
            duration = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(value)) return false;
            var s = value.Trim().ToLowerInvariant();
            if (s.StartsWith('-')) return false;
            long totalSeconds = 0;
            int i = 0, parsed = 0;
            while (i < s.Length)
            {
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                int numStart = i;
                while (i < s.Length && char.IsDigit(s[i])) i++;
                if (i == numStart) return false;
                if (!long.TryParse(s.AsSpan(numStart, i - numStart), NumberStyles.Integer, CultureInfo.InvariantCulture, out var num)) return false;
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                int unitStart = i;
                while (i < s.Length && char.IsLetter(s[i])) i++;
                if (i == unitStart) return false;
                var unit = s.Substring(unitStart, i - unitStart);
                long mult = unit switch
                {
                    "s" or "sec" or "secs" or "second" or "seconds" => 1,
                    "m" or "min" or "mins" or "minute" or "minutes" => 60,
                    "h" or "hr" or "hrs" or "hour" or "hours" => 3600,
                    "d" or "day" or "days" => 86400,
                    _ => -1,
                };
                if (mult < 0) return false;
                const long maxSeconds = 3660L * 86400; // >10y: typo guard
                if (num > (maxSeconds - totalSeconds) / mult) return false;
                totalSeconds += num * mult;
                parsed++;
            }
            if (parsed == 0) return false;
            duration = TimeSpan.FromSeconds(totalSeconds);
            return true;
        }

        private static bool ValidateRemoteAuth(TicTackConfig cfg, RemoteSystemConfig rs, ILogger log)
        {
            if (!ConfigGuard.CheckSecretFile(rs.PskFile, log, cfg.StrictConfigPerms))
                return false;
            bool valid = true;
            var rawPsk = ResolveRawRemotePsk(rs.Psk, rs.PskEnv, rs.PskFile);
            if (string.IsNullOrEmpty(rawPsk))
            {
                log.Error("remote_sync requires a non-empty PSK via psk, psk_env, or psk_file");
                valid = false;
            }
            else if (rawPsk.Length < 16)
            {
                log.Error("remote_sync PSK must be at least 16 characters (use a high-entropy random PSK of 32+ chars).");
                valid = false;
            }
            if (!string.IsNullOrWhiteSpace(rs.ServerSpkiPin) && ParseSpkiPin(rs.ServerSpkiPin) == null)
            {
                log.Error("remote_sync.server_spki_pin must be a 64-character hex SHA-256 fingerprint (32 bytes).");
                valid = false;
            }
            return valid;
        }

        private static bool ValidateRemoteSystem(TicTackConfig cfg, RemoteSystemConfig rs, Dictionary<string, string> destinations, ILogger log)
        {
            bool valid = true;
            if (rs.TlsRsa4096Override && rs.TlsEcdsaP384Override)
            {
                log.Error("remote_sync.tls_rsa4096_override and remote_sync.tls_ecdsa_p384_override cannot both be true");
                valid = false;
            }
            if ((rs.HasAgent || rs.HasClient) && !ValidateRemoteAuth(cfg, rs, log))
                valid = false;
            if (rs.HasAgent)
            {
                if (string.IsNullOrWhiteSpace(rs.Listen))
                {
                    log.Error("remote_sync.listen is required when configuring remote agent");
                    valid = false;
                }
                else if (!TryParseEndpoint(rs.Listen, out _, out _))
                {
                    log.Error("remote_sync.listen must be host:port with port 1..65535");
                    valid = false;
                }
                if (string.IsNullOrWhiteSpace(rs.Root))
                {
                    log.Error("remote_sync.root is required when configuring remote agent");
                    valid = false;
                }
            }
            if (rs.HasClient)
            {
                foreach (var ep in rs.GetEndpoints())
                {
                    if (!TryParseEndpoint(ep, out _, out _))
                    {
                        log.Error("remote_sync.host must be host:port with port 1..65535: " + ep);
                        valid = false;
                    }
                }
                if (string.IsNullOrWhiteSpace(rs.Destination))
                {
                    log.Error("remote_sync.destination is required when remote_sync.host is set");
                    valid = false;
                }
                foreach (var resolved in ResolveRemoteSources(cfg))
                {
                    if (!ValidateSource(resolved, destinations, log)) valid = false;
                }
            }
            return valid;
        }

        public static IList<SourceConfig> ResolveRemoteSources(TicTackConfig cfg)
        {
            var result = new List<SourceConfig>();
            var rs = cfg.RemoteSync;
            if (rs == null || !rs.HasClient) return result;

            var baseSrc = cfg.Sources != null && cfg.Sources.Count > 0 ? cfg.Sources[0] : new SourceConfig();
            var endpoints = rs.GetEndpoints();
            var psk = ResolveRemotePsk(rs.Psk, rs.PskEnv, rs.PskFile);
            var spkiPin = ParseSpkiPin(rs.ServerSpkiPin);

            foreach (var ep in endpoints)
            {
                var dest = endpoints.Count == 1
                    ? rs.Destination
                    : Path.Combine(rs.Destination, SanitizeEndpointDir(ep));
                var basePath = TryParseEndpoint(ep, out var h, out var p)
                    ? $"remote://{h}:{p}"
                    : "remote://" + ep;

                result.Add(new SourceConfig
                {
                    Path = basePath,
                    Destination = dest,
                    StateDbPath = rs.StateDbPath ?? baseSrc.StateDbPath,
                    DebounceSeconds = rs.DebounceSeconds ?? baseSrc.DebounceSeconds,
                    Filter = rs.Filter ?? baseSrc.Filter,
                    Sync = rs.Sync ?? baseSrc.Sync,
                    RemoteEndpoint = ep,
                    RemoteTls = rs.Tls,
                    RemoteTlsOptions = rs.TlsOptions,
                    RemotePsk = psk,
                    RemoteServerSpkiPin = spkiPin,
                });
            }
            return result;
        }

        internal static bool TryParseEndpoint(string endpoint, out string host, out int port)
        {
            host = string.Empty;
            port = 0;
            if (string.IsNullOrWhiteSpace(endpoint)) return false;
            int colon = endpoint.LastIndexOf(':');
            if (colon <= 0 || colon == endpoint.Length - 1) return false;
            host = endpoint.Substring(0, colon).Trim('[', ']');
            if (string.IsNullOrEmpty(host) || host.Contains("..", StringComparison.Ordinal))
                return false;
            foreach (var c in host)
            {
                if (c < 0x20 || c == '/' || c == '\\' || c == '\0')
                    return false;
            }
            return int.TryParse(endpoint.AsSpan(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
                && port >= 1 && port <= 65535;
        }

        private static string? ResolveRawRemotePsk(string? psk, string? pskEnv, string? pskFile)
        {
            if (!string.IsNullOrEmpty(psk))
                return psk;
            if (!string.IsNullOrEmpty(pskEnv))
                return Environment.GetEnvironmentVariable(pskEnv);
            if (!string.IsNullOrEmpty(pskFile) && File.Exists(pskFile))
                return File.ReadAllText(pskFile).Trim();
            return null;
        }

        private static readonly byte[] PskKdfSalt = Encoding.UTF8.GetBytes("TicTack.RemoteSync.PSK.v2");
        private const int PskKdfIterations = 210_000;

        internal static byte[] ResolveRemotePsk(string? psk, string? pskEnv, string? pskFile)
        {
            var raw = ResolveRawRemotePsk(psk, pskEnv, pskFile);
            if (string.IsNullOrEmpty(raw))
                return Array.Empty<byte>();
            var rawBytes = Encoding.UTF8.GetBytes(raw);
            try
            {
                return Rfc2898DeriveBytes.Pbkdf2(rawBytes, PskKdfSalt, PskKdfIterations, HashAlgorithmName.SHA256, 32);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(rawBytes);
            }
        }

        internal static byte[]? ParseSpkiPin(string? pin)
        {
            if (string.IsNullOrWhiteSpace(pin)) return null;
            var sb = new StringBuilder(64);
            foreach (var c in pin)
            {
                if (c is ':' or '-' || char.IsWhiteSpace(c)) continue;
                sb.Append(c);
            }
            if (sb.Length != 64) return null;
            try { return Convert.FromHexString(sb.ToString()); }
            catch (FormatException) { return null; }
        }

        internal static string SanitizeEndpointDir(string ep)
        {
            var sb = new System.Text.StringBuilder(ep.Length);
            foreach (var c in ep)
            {
                if (char.IsAsciiLetterOrDigit(c) || c == '.' || c == '-' || c == '_')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            var safe = sb.ToString().Replace("..", "_", StringComparison.Ordinal);
            return string.IsNullOrEmpty(safe) || safe == "." ? "endpoint" : safe;
        }
    }

    public class RemoteSystemConfig
    {
        public string? Listen { get; set; }
        public string? Root { get; set; }
        public string? AllowIp { get; set; }
        public int MaxClients { get; set; } = 8;
        public bool Sandbox { get; set; } = true;
        public string SandboxLevel { get; set; } = "low";

        public string? Host { get; set; }
        public IList<string> Hosts { get; set; } = new List<string>();
        public string Destination { get; set; } = string.Empty;

        public bool Tls { get; set; } = true;
        // Explicit opt-ins only. Defaults: TLS 1.3 with an ML-DSA-87 certificate.
        public bool TlsRsa4096Override { get; set; }
        public bool TlsEcdsaP384Override { get; set; }
        public bool TlsTls12Override { get; set; }
        public string? ServerSpkiPin { get; set; }
        public string? Psk { get; set; }
        public string? PskEnv { get; set; }
        public string? PskFile { get; set; }

        // Nullable overrides: null inherits from sources[0].
        public double? DebounceSeconds { get; set; }
        public string? StateDbPath { get; set; }
        public FilterConfig? Filter { get; set; }
        public SyncConfig? Sync { get; set; }

        [YamlIgnore]
        public RemoteTlsOptions TlsOptions => new(TlsRsa4096Override, TlsTls12Override, TlsEcdsaP384Override);

        [YamlIgnore]
        public bool HasAgent => !string.IsNullOrWhiteSpace(Listen) || !string.IsNullOrWhiteSpace(Root);

        [YamlIgnore]
        public bool HasClient => !string.IsNullOrWhiteSpace(Host) || (Hosts != null && Hosts.Count > 0);

        public IList<string> GetEndpoints()
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(Host)) list.Add(Host.Trim());
            if (Hosts != null)
            {
                foreach (var h in Hosts)
                {
                    if (!string.IsNullOrWhiteSpace(h)) list.Add(h.Trim());
                }
            }
            return list;
        }
    }

    public static partial class VolumeResolver
    {
        public static void ResolveConfig(TicTackConfig cfg, ILogger? log = null) =>
            ResolveConfig(cfg, GetVolumes(log));

        internal static void ResolveConfig(TicTackConfig cfg, IEnumerable<(string label, string root)> volumes)
        {
            if (cfg == null || cfg.Sources == null) return;
            var map = BuildVolumeMap(volumes);

            foreach (var src in cfg.Sources)
            {
                src.Path = Resolve(src.Path, map);
                for (var i = 0; i < src.Paths.Count; i++)
                    src.Paths[i] = Resolve(src.Paths[i], map);
                src.Destination = Resolve(src.Destination, map);
                src.StateDbPath = Resolve(src.StateDbPath, map);
                if (src.Sync?.Versioning?.Path != null)
                    src.Sync.Versioning.Path = Resolve(src.Sync.Versioning.Path, map);
                if (src.Sync?.Deletion?.Path != null)
                    src.Sync.Deletion.Path = Resolve(src.Sync.Deletion.Path, map);
            }

            if (cfg.Logging?.Path != null) cfg.Logging.Path = Resolve(cfg.Logging.Path, map);
            if (cfg.Logging?.AlertPath != null) cfg.Logging.AlertPath = Resolve(cfg.Logging.AlertPath, map);
            if (cfg.RemoteSync != null)
            {
                if (cfg.RemoteSync.Root != null) cfg.RemoteSync.Root = Resolve(cfg.RemoteSync.Root, map);
                if (!string.IsNullOrEmpty(cfg.RemoteSync.Destination)) cfg.RemoteSync.Destination = Resolve(cfg.RemoteSync.Destination, map);
                if (cfg.RemoteSync.StateDbPath != null) cfg.RemoteSync.StateDbPath = Resolve(cfg.RemoteSync.StateDbPath, map);
                if (cfg.RemoteSync.PskFile != null) cfg.RemoteSync.PskFile = Resolve(cfg.RemoteSync.PskFile, map);
            }

            if (cfg.Jobs != null)
            {
                foreach (var job in cfg.Jobs)
                {
                    if (job.Source != null) job.Source = Resolve(job.Source, map);
                    if (job.WorkingDir != null) job.WorkingDir = Resolve(job.WorkingDir, map);
                    if (job.Command != null) job.Command = Resolve(job.Command, map);
                }
            }

            if (cfg.ExternalDrives?.WorkingDir != null) cfg.ExternalDrives.WorkingDir = Resolve(cfg.ExternalDrives.WorkingDir, map);
            if (cfg.ExternalDrives?.Command != null) cfg.ExternalDrives.Command = Resolve(cfg.ExternalDrives.Command, map);
        }

        internal static List<string> FindUnresolvedLabels(TicTackConfig cfg)
        {
            var fields = new List<string>();
            if (cfg == null) return fields;
            if (cfg.Sources != null)
            {
                foreach (var src in cfg.Sources)
                {
                    AddField(fields, src.Path);
                    if (src.Paths != null) fields.AddRange(src.Paths);
                    AddField(fields, src.Destination);
                    AddField(fields, src.StateDbPath);
                    if (src.Sync?.Versioning != null) AddField(fields, src.Sync.Versioning.Path);
                    if (src.Sync?.Deletion != null) AddField(fields, src.Sync.Deletion.Path);
                }
            }
            if (cfg.Logging != null)
            {
                AddField(fields, cfg.Logging.Path);
                AddField(fields, cfg.Logging.AlertPath);
            }
            if (cfg.RemoteSync != null)
            {
                AddField(fields, cfg.RemoteSync.Root);
                AddField(fields, cfg.RemoteSync.Destination);
                AddField(fields, cfg.RemoteSync.StateDbPath);
                AddField(fields, cfg.RemoteSync.PskFile);
            }
            if (cfg.Jobs != null)
            {
                foreach (var job in cfg.Jobs)
                {
                    AddField(fields, job.Source);
                    AddField(fields, job.WorkingDir);
                }
            }
            if (cfg.ExternalDrives != null) AddField(fields, cfg.ExternalDrives.WorkingDir);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var labels = new List<string>();
            foreach (var field in fields)
            {
                if (string.IsNullOrEmpty(field)) continue;
                foreach (var label in MatchLabels(field))
                    if (seen.Add(label)) labels.Add(label);
            }
            return labels;
        }

        private static void AddField(List<string> fields, string? value)
        {
            if (!string.IsNullOrEmpty(value)) fields.Add(value);
        }

        internal static bool EnsureResolved(TicTackConfig cfg, double waitMinutes, ILogger log)
        {
            if (double.IsNaN(waitMinutes) || double.IsInfinity(waitMinutes) || waitMinutes < 0) waitMinutes = 0;
            if (waitMinutes > 1440) waitMinutes = 1440;
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(waitMinutes);
            bool warned = false;
            while (true)
            {
                ResolveConfig(cfg, log);
                var missing = FindUnresolvedLabels(cfg);
                if (missing.Count == 0) return true;
                if (DateTime.UtcNow >= deadline)
                {
                    log.Error("Volume(s) not available: " + string.Join(", ", missing)
                        + ". Check the drive is plugged in and the label matches.");
                    return false;
                }
                if (!warned)
                {
                    log.Warn("Waiting for volume(s): " + string.Join(", ", missing));
                    warned = true;
                }
                else
                {
                    log.Debug("Still waiting for volume(s): " + string.Join(", ", missing));
                }
                System.Threading.Thread.Sleep(TimeSpan.FromSeconds(10));
            }
        }
    }
}
