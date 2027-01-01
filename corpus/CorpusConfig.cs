using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics.CodeAnalysis;
using TicTack;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Corpus
{
    public class CorpusCompressionConfig
    {
        public int Level { get; set; }
        public int MaxDecompressedMb { get; set; }

        public CorpusCompressionConfig()
        {
            Level = 3;
            MaxDecompressedMb = 16;
        }
    }

    public class CorpusLoggingConfig
    {
        public string? Level { get; set; }
        public string? Path { get; set; }
        public bool Console { get; set; }

        public bool Backup { get; set; } = true;

        // Live console progress: auto = single-line status when stdout is a
        // real console, classic % lines when redirected; on = force live;
        // off = classic % lines everywhere (no MFT filename map, zero cost).
        public string Progress { get; set; } = "auto";
        public bool ProgressName { get; set; } = true;
        public bool ProgressPath { get; set; }
        public bool OsNotifications { get; set; } = true;
        public bool OsPrompts { get; set; } = true;

        public CorpusLoggingConfig()
        {
            Level = "info";
            Console = true;
        }
    }

    public class CorpusOvfConfig
    {
        public string? TargetVm { get; set; }
        public string? Controller { get; set; }
        public string? HardwareVersion { get; set; }
        public string? GuestOs { get; set; }
        public string? GuestOsId { get; set; }
        public bool? Uefi { get; set; }
        public int? Cpus { get; set; }
        public int? RamMb { get; set; }
        public string? NetworkMode { get; set; }
        public string? NicModel { get; set; }
        public bool? Sound { get; set; }
        public string? SoundDev { get; set; }
        public bool? SoundAutoDetect { get; set; }
        public bool? Usb { get; set; }
        public bool? UsbOnVbox { get; set; }
        public int? VramMb { get; set; }
        public bool? SvgaAutoDetect { get; set; }
        public bool? Enable3d { get; set; }
        public bool? Tpm { get; set; }
        public bool? SecureBoot { get; set; }
        public bool? ToolsSyncTime { get; set; }
        public bool? EmitVmwConfigOnVbox { get; set; }
        public string? VmdkVirtualHwVersion { get; set; }
    }

    public class CorpusRetentionConfig
    {
        public int KeepLast { get; set; }
        public int KeepWithinDays { get; set; }
        public int KeepDaily { get; set; }
        public int KeepWeekly { get; set; }
        public int KeepMonthly { get; set; }
        public int KeepYearly { get; set; }
        public IList<int> Pin { get; set; } = new List<int>();

        public CorpusRetentionConfig()
        {
            KeepLast = 4;
            KeepWithinDays = 0;
        }
    }

    // exclusion names; null = CapturePolicy defaults. Explicit yaml
    // replaces the whole list, never merges.
    public class CorpusConfig
    {
        // Chunk packs + manifests live here. Required.
        public string StorePath { get; set; }
        // Chunk-index .db root. Empty = platform default (see StateRoot).
        public string StateDbPath { get; set; }
        public int ChunkMib { get; set; }
        public CorpusCompressionConfig Compression { get; set; }
        public CorpusLoggingConfig Logging { get; set; }
        // GC roots: union of keep-last-N, keep-within-days, pinned gens.
        public CorpusRetentionConfig Retention { get; set; }
        // exclusion names; null = CapturePolicy defaults.
        public IList<string>? Exclude { get; set; }
        // Per-pack encryption hook: shell command with {input}/{output}
        // substitution (same shape as TicTack jobs). Empty = stored
        // unencrypted. Runs per pack after sealing, never per chunk; a hook
        // failure fails the job loud. Corpus ships zero builtin crypto.
        public string Encrypt { get; set; }
        public string Decrypt { get; set; } = string.Empty;
        // Service cadence (--service only; manual --gc ignores these):
        // daily GC wall-clock time and landing-optimize interval.
        public string GcDailyAt { get; set; }
        public string OptimizeEvery { get; set; }
        // Chunker: "fixed" (ChunkMib blocks) or "buzhash" (content-defined,
        // avg ~ChunkMib). Default fixed: old snapshots read unchanged.
        public string Chunker { get; set; }
        // Reed-Solomon parity per pack, percent of pack bytes. 0 = off.
        public int EccOverheadPercent { get; set; }
        // Background deep-verify: percent of packs re-hashed per run.
        // 0 = off (verify-on-write only).
        public int DeepVerifyPercent { get; set; }
        // WORM: refuse prune/GC/delete paths loud. Default false.
        public bool WormMode { get; set; }
        // Change alarm: Error + alert when one generation changes more
        // than this percent of stored bytes. 0 = off.
        public double ChangeAlarmPercent { get; set; }
        // Off-store HMAC key: path or env var so id.key can live outside
        // the writable backup store.
        public string? KeyPath { get; set; }
        public string? KeyEnv { get; set; }
        public bool StrictConfigPerms { get; set; }
        public bool DestinationProtect { get; set; }
        // Parallel hash/compress workers (0 = auto, clamped 2..16).
        public int Workers { get; set; }
        // Optional destination store free-space floor in GB (null/<=0 = disabled).
        public double? MinFreeGb { get; set; }
        // Optional strict whole-image fit pre-check (false = warn on marginal, true = refuse upfront).
        public bool StrictFitCheck { get; set; }
        // Optional Windows 11 EcoQoS / Linux nice +10 background mode.
        public bool EcoQos { get; set; }
        // Consistency group & VSS writer policy: fail-closed when any writer errors.
        public bool StrictVssWriters { get; set; } = true;
        // Optional pre-freeze / post-thaw commands bracketing DoSnapshotSet.
        public string PreFreeze { get; set; } = string.Empty;
        public string PostThaw { get; set; } = string.Empty;
        // Optional OVF/OVA export defaults (CLI flags override any field set here).
        public CorpusOvfConfig? Ovf { get; set; }

        public CorpusConfig()
        {
            StorePath = string.Empty;
            StateDbPath = string.Empty;
            ChunkMib = 4;
            Encrypt = string.Empty;
            GcDailyAt = "02:00";
            OptimizeEvery = "00:15:00";
            Chunker = "fixed";
            EccOverheadPercent = 0;
            DeepVerifyPercent = 0;
            WormMode = false;
            ChangeAlarmPercent = 0;
            Compression = new CorpusCompressionConfig();
            Logging = new CorpusLoggingConfig();
            Retention = new CorpusRetentionConfig();
            Exclude = null;
        }

        // AOT: fixed config shape, rooted via TrimmerRootAssembly Corpus and
        private const long MaxConfigBytes = 4 * 1024 * 1024;

        // proven by --validate smoke on an AOT binary.
        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Fixed config shape rooted via TrimmerRootAssembly Corpus; proven by smoke test.")]
        public static CorpusConfig? Load(string path)
        {
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > MaxConfigBytes)
                throw new InvalidDataException($"Corpus config exceeds maximum allowed size ({MaxConfigBytes} bytes): {path}");

            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .WithDuplicateKeyChecking()
                .Build();

            using (var reader = new StreamReader(path))
            {
                var cfg = deserializer.Deserialize<CorpusConfig>(reader);
                if (cfg != null) ResolveVolumes(cfg);
                return cfg;
            }
        }

        public static void ResolveVolumes(CorpusConfig cfg)
        {
            if (!string.IsNullOrEmpty(cfg.StorePath))
                cfg.StorePath = VolumeResolver.Resolve(cfg.StorePath);
            if (!string.IsNullOrEmpty(cfg.StateDbPath))
                cfg.StateDbPath = VolumeResolver.Resolve(cfg.StateDbPath);
            if (!string.IsNullOrEmpty(cfg.KeyPath))
                cfg.KeyPath = VolumeResolver.Resolve(cfg.KeyPath);
            if (cfg.Logging != null && !string.IsNullOrEmpty(cfg.Logging.Path))
                cfg.Logging.Path = VolumeResolver.Resolve(cfg.Logging.Path);
        }

        public static bool Validate(CorpusConfig cfg, ILogger log)
        {
            var valid = true;
            if (string.IsNullOrEmpty(cfg.StorePath))
            {
                log.Error("store_path is required");
                valid = false;
            }
            if (cfg.ChunkMib < 1 || cfg.ChunkMib > 64)
            {
                log.Error("chunk_mib must be 1..64 (got: " + cfg.ChunkMib + ")");
                valid = false;
            }
            var level = cfg.Compression != null ? cfg.Compression.Level : 3;
            if (level < 1 || level > 22)
            {
                log.Error("compression.level must be 1..22 (got: " + level + ")");
                valid = false;
            }
            var maxDecompMb = cfg.Compression != null ? cfg.Compression.MaxDecompressedMb : 16;
            if (maxDecompMb < 0 || maxDecompMb > 1024)
            {
                log.Error("compression.max_decompressed_mb must be 0 (default 16) or 1..1024 (got: " + maxDecompMb + ")");
                valid = false;
            }
            valid &= ValidateRetention(cfg.Retention ?? new CorpusRetentionConfig(), log);
            valid &= ValidateTuning(cfg, log);
            if (cfg.Ovf != null)
                valid &= ValidateOvf(cfg.Ovf, log);
            return valid;
        }

        private static bool ValidateOvf(CorpusOvfConfig ovf, ILogger log)
        {
            var valid = true;
            if (ovf.Cpus is < 1 or > 64)
            {
                log.Error("ovf.cpus must be 1..64 (got: " + ovf.Cpus + ")");
                valid = false;
            }
            if (ovf.RamMb is < 512 or > 262144)
            {
                log.Error("ovf.ram_mb must be 512..262144 (got: " + ovf.RamMb + ")");
                valid = false;
            }
            if (ovf.VramMb is < 16 or > 2048)
            {
                log.Error("ovf.vram_mb must be 16..2048 (got: " + ovf.VramMb + ")");
                valid = false;
            }
            if (!string.IsNullOrWhiteSpace(ovf.TargetVm)
                && ovf.TargetVm.Trim().ToLowerInvariant() is not ("vmware" or "vbox" or "virtualbox"))
            {
                log.Error("ovf.target_vm must be vmware or vbox (got: " + ovf.TargetVm + ")");
                valid = false;
            }
            if (!string.IsNullOrWhiteSpace(ovf.Controller)
                && ovf.Controller.Trim().ToLowerInvariant() is not ("auto" or "nvme" or "ahci" or "sata" or "scsi" or "lsisas" or "pvscsi" or "pscsi"))
            {
                log.Error("ovf.controller must be auto|nvme|ahci|sata|scsi|lsisas|pvscsi|pscsi (got: " + ovf.Controller + ")");
                valid = false;
            }
            if (!string.IsNullOrWhiteSpace(ovf.NetworkMode)
                && ovf.NetworkMode.Trim().ToLowerInvariant() is not ("nat" or "bridged" or "bridge" or "hostonly" or "host-only" or "none" or "off" or "disabled"))
            {
                log.Error("ovf.network_mode must be nat|bridged|hostonly|none (got: " + ovf.NetworkMode + ")");
                valid = false;
            }
            if (!string.IsNullOrWhiteSpace(ovf.NicModel)
                && ovf.NicModel.Trim().ToLowerInvariant() is not ("e1000e" or "vmxnet3"))
            {
                log.Error("ovf.nic_model must be e1000e or vmxnet3 (got: " + ovf.NicModel + ")");
                valid = false;
            }
            return valid;
        }

        public static void ApplyCompression(CorpusConfig cfg)
        {
            var mb = cfg.Compression != null && cfg.Compression.MaxDecompressedMb > 0
                ? cfg.Compression.MaxDecompressedMb
                : 16;
            global::Corpus.Compression.MaxDecompressedBytes = mb * 1024 * 1024;
        }

        private static bool ValidateRetention(CorpusRetentionConfig retention, ILogger log)
        {
            var valid = true;
            if (retention.KeepLast < 1)
            {
                log.Error("retention.keep_last must be >= 1 (got: " + retention.KeepLast + ")");
                valid = false;
            }
            if (retention.KeepWithinDays < 0)
            {
                log.Error("retention.keep_within_days must be >= 0 (got: " + retention.KeepWithinDays + ")");
                valid = false;
            }
            foreach (var pin in retention.Pin ?? new List<int>())
            {
                if (pin <= 0)
                {
                    log.Error("retention.pin must hold positive generation numbers (got: " + pin + ")");
                    valid = false;
                    break;
                }
            }
            return valid;
        }

        private static bool ValidateTuning(CorpusConfig cfg, ILogger log)
        {
            var valid = true;
            if (!TimeSpan.TryParse(cfg.GcDailyAt, out var dailyAt) || dailyAt < TimeSpan.Zero || dailyAt >= TimeSpan.FromDays(1))
            {
                log.Error("gc_daily_at must be HH:mm within a day (got: " + cfg.GcDailyAt + ")");
                valid = false;
            }
            if (!TimeSpan.TryParse(cfg.OptimizeEvery, out var every) || every <= TimeSpan.Zero)
            {
                log.Error("optimize_every must be a positive interval (got: " + cfg.OptimizeEvery + ")");
                valid = false;
            }
            if (cfg.Chunker != "fixed" && cfg.Chunker != "buzhash")
            {
                log.Error("chunker must be fixed or buzhash (got: " + cfg.Chunker + ")");
                valid = false;
            }
            if (cfg.EccOverheadPercent < 0 || cfg.EccOverheadPercent > 50)
            {
                log.Error("ecc_overhead_percent must be 0..50 (got: " + cfg.EccOverheadPercent + ")");
                valid = false;
            }
            if (cfg.DeepVerifyPercent < 0 || cfg.DeepVerifyPercent > 100)
            {
                log.Error("deep_verify_percent must be 0..100 (got: " + cfg.DeepVerifyPercent + ")");
                valid = false;
            }
            if (cfg.ChangeAlarmPercent < 0 || cfg.ChangeAlarmPercent > 100)
            {
                log.Error("change_alarm_percent must be 0..100 (got: " + cfg.ChangeAlarmPercent + ")");
                valid = false;
            }
            return valid;
        }

        // Chunk-index root: explicit config wins, else the platform store.
        // Same shape as TicTack's StateDbRoot, Corpus-owned default dir.
        public static string StateRoot(CorpusConfig cfg)
        {
            if (!string.IsNullOrEmpty(cfg.StateDbPath)) return cfg.StateDbPath;
            return OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Corpus")
                : "/var/lib/corpus";
        }

        // Log-backup target: output-file dir on the single-file lane when the
        // knob is on, else null (store lane keeps StateRoot, knob-off disables).
        // Pure (no probe) so Main can compare it against the resolved dir.
        internal static string? LogBackupTargetDir(CorpusConfig? cfg, string? toVhdx, string? toWim, string? toEsd)
        {
            if (cfg == null || cfg.Logging == null || !cfg.Logging.Backup)
                return null;
            var firstOutput = toVhdx ?? toWim ?? toEsd;
            if (string.IsNullOrEmpty(firstOutput))
                return null;
            return Path.GetDirectoryName(Path.GetFullPath(firstOutput));
        }

        // Resolved dir: target when writable, else StateRoot; null only when off.
        internal static string? ResolveLogBackupDir(CorpusConfig? cfg, string? toVhdx, string? toWim, string? toEsd, string stateRoot)
        {
            var target = LogBackupTargetDir(cfg, toVhdx, toWim, toEsd);
            if (string.IsNullOrEmpty(target))
                return cfg == null || cfg.Logging == null || cfg.Logging.Backup ? stateRoot : null;
            var probePath = Path.Combine(target, ".corpus-write-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var probe = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
                return target;
            }
            catch
            {
                return stateRoot;
            }
        }
    }
}
