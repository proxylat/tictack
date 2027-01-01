using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TicTack;

[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace Corpus
{
    // System imaging CLI. Verbs: image a block
    // source, export/verify/list snapshots, build WinPE recovery media,
    // restore a snapshot to a disk/file, list disks, validate config.
    static partial class Program
    {
        private sealed class CliArgs
        {
            public string CfgPath = "";
            public string? Verb, Volume, Name, SnapshotArg, OutPath, Device, ParentArg;
            public bool Incremental, Differential, VerifyBlocks, ForceFull, Chain, Initialize, AllowBootDisk, SkipVerify, DryRun, Confirm, Inline, RepairBoot, SkipFsCheck, ShrinkToFit, Stream;
            public string? AdkDir, IncludeStore, DbPath, StagingDir, UsbDrive, IsoPath, PayloadDir, Target, StoreFlag, IndexFlag;
            public string? DiskArg, LayoutArg, PartitionsArg, OnlyVolumesArg, FromFlag, ToFlag, ConfirmToken;
            public readonly List<string> Drivers = new();
            public readonly List<string> CliExcludes = new();
            public int ChainGen, NbdPort, BootGen;
            public string? WindowsDir, NicDir, GpuDir, Firmware, VhdxFlag, VmNameFlag, BootTimeoutFlag, BootMemoryFlag;
            public string? ToVhdx, ToWim, ToEsd, ToVmdk, ToOvf, ToOva, VhdxWriter, Controller, BudgetBytes, ExtractPaths, CloneFrom, RetryLockFlag, SplitSwm;
            public string? HwVersion, GuestOs, GuestOsId, NetMode, NicModel, TargetVm, SoundDev, VmdkHwVersion;
            public int? Cpus, RamMb, VramMb;
            public bool? Uefi, Sound, SoundAutoDetect, Usb, UsbOnVbox, SvgaAutoDetect, Enable3d, EnableTpm, EnableSecureBoot, ToolsSyncTime, VboxVmwConfig;
            public bool Zstd, Append, BufferedIo, SkipIfUnchanged, OptimizeVhd, Recompress, TrimResetBase, TrimNoHibernate, Commit, Discard, SkipRecovery;
            public readonly List<string> TrimFeatures = new();
            public readonly List<string> TrimPackages = new();
            public readonly List<string> LangPacks = new();
            public readonly List<string> RemoveKbs = new();
            public string? WimPath, MountDir, CompressFlag, SwmPath, UnattendFile, RegHive, RegKey, RegName, RegType, RegData, VolumesArg, EspFlag;
            public int? KeepDaily, KeepWeekly, KeepMonthly, KeepYearly;
        }

        static int Main(string[] args)
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var cli = new CliArgs { CfgPath = Path.Combine(baseDir, "config_corpus.yaml") };
            var parseRc = ParseCliArgs(args, cli);
            if (parseRc.HasValue)
                return parseRc.Value;

            if (cli.Verb == null)
            {
                PrintHelp();
                return 1;
            }

            CorpusConfig? cfg;
            try
            {
                cfg = CorpusConfig.Load(cli.CfgPath);
            }
            catch (YamlDotNet.Core.YamlException ex)
            {
                Console.Error.WriteLine("Invalid config " + cli.CfgPath + ": " + ex.Message);
                return 1;
            }
            var backupDir = CorpusConfig.ResolveLogBackupDir(cfg, cli.ToVhdx, cli.ToWim, cli.ToEsd, cfg != null ? CorpusConfig.StateRoot(cfg) : baseDir);
            var log = CreateLogger(cfg, baseDir, backupDir);
            if (!ApplyStartupGuards(cfg, cli, backupDir, log))
                return 1;
            try
            {
                var probeRc = DispatchConfigFreeVerb(cli.Verb, cli, baseDir, log);
                if (probeRc.HasValue)
                    return probeRc.Value;
                if (!ValidateStoreConfig(cfg, cli, log))
                    return 1;
                return DispatchStoreVerb(cli.Verb, cli, cfg!, baseDir, log);
            }
            catch (StoredSkippedException)
            {
                return 0;
            }
            catch (StoreLockException ex)
            {
                log.Error(ex.Message);
                return 1;
            }
            catch (Exception ex)
            {
                log.Error("corpus " + cli.Verb + " failed", ex);
                return 1;
            }
            finally
            {
                (log as IDisposable)?.Dispose();
            }
        }

        private static int? ParseCliArgs(string[] args, CliArgs cli)
        {
            for (int i = 0; i < args.Length; i++)
            {
                var flag = args[i].ToLowerInvariant();
                if (flag is "--help" or "-h" or "-?") { PrintHelp(); return 0; }
                if (flag is "--version" or "-v") { PrintVersion(); return 0; }
                if (TryParseVerbFlag(flag, cli)) continue;
                if (TryParseBoolOrSpecialFlag(flag, args, ref i, cli)) continue;
                if (TryParseValueFlag(flag, args, ref i, cli)) continue;
                if (TryParseServicingFlag(flag, args, ref i, cli)) continue;
                Console.Error.WriteLine("Unknown argument: " + args[i]);
                PrintHelp();
                return 1;
            }
            return null;
        }

        private static bool TryParseVerbFlag(string flag, CliArgs cli)
        {
            var verb = flag switch
            {
                "--validate" => "validate",
                "--image" => "image",
                "--disk-layout" => "disk-layout",
                "--restore-disk" => "restore-disk",
                "--export" => "export",
                "--export-vhdx" => "export-vhdx",
                "--export-vmdk" => "export-vmdk",
                "--export-ovf" => "export-ovf",
                "--export-ova" => "export-ova",
                "--verify" => "verify",
                "--deep-verify" => "deep-verify",
                "--mount-snapshot" => "mount-snapshot",
                "--serve-nbd" => "serve-nbd",
                "--list-snapshots" => "list-snapshots",
                "--list-volumes" => "list-volumes",
                "--gc" => "gc",
                "--service" => "service",
                "--locate-winre" => "locate-winre",
                "--prepare-universal" => "prepare-universal",
                "--check-boot-mode" => "check-boot-mode",
                "--check-repair" => "check-repair",
                "--boot-verify" => "boot-verify",
                "--vss-list" => "vss-list",
                "--vss-snap" => "vss-snap",
                "--vss-read" => "vss-read",
                "--vss-dump" => "vss-dump",
                "--bitmap-stats" => "bitmap-stats",
                "--bitmap-dump" => "bitmap-dump",
                "--copy" => "copy",
                "--sync" => "sync",
                "--build-media" => "build-media",
                "--restore" => "restore",
                "--list-disks" => "list-disks",
                "--optimize-to-fit" => "optimize-to-fit",
                "--extract" => "extract",
                "--optimize-wim" => "optimize-wim",
                "--record-compact" => "record-compact",
                "--convert" => "convert",
                "--merge-swm" => "merge-swm",
                "--wim-info" => "wim-info",
                "--mount" => "mount",
                "--unmount" => "unmount",
                "--apply" => "apply",
                _ => null,
            };
            if (verb == null) return false;
            cli.Verb = verb;
            return true;
        }

        private static readonly Dictionary<string, Action<CliArgs>> BoolFlags = new(StringComparer.Ordinal)
        {
            ["--repair-boot"] = c => c.RepairBoot = true,
            ["--confirm"] = c => c.Confirm = true,
            ["--inline"] = c => c.Inline = true,
            ["--incremental"] = c => c.Incremental = true,
            ["--differential"] = c => c.Differential = true,
            ["--verify-blocks"] = c => c.VerifyBlocks = true,
            ["--full"] = c => c.ForceFull = true,
            ["--initialize"] = c => c.Initialize = true,
            ["--allow-boot-disk"] = c => c.AllowBootDisk = true,
            ["--skip-verify"] = c => c.SkipVerify = true,
            ["--zstd"] = c => c.Zstd = true,
            ["--append"] = c => c.Append = true,
            ["--buffered-io"] = c => c.BufferedIo = true,
            ["--skip-if-unchanged"] = c => c.SkipIfUnchanged = true,
            ["--optimize-vhd"] = c => c.OptimizeVhd = true,
            ["--recompress"] = c => c.Recompress = true,
            ["--trim-resetbase"] = c => c.TrimResetBase = true,
            ["--trim-no-hibernate"] = c => c.TrimNoHibernate = true,
            ["--commit"] = c => c.Commit = true,
            ["--discard"] = c => c.Discard = true,
            ["--dry-run"] = c => c.DryRun = true,
            ["--skip-recovery"] = c => c.SkipRecovery = true,
            ["--skip-fs-check"] = c => c.SkipFsCheck = true,
            ["--shrink-to-fit"] = c => c.ShrinkToFit = true,
            ["--stream"] = c => c.Stream = true,
            ["--nvme"] = c => c.Controller = "nvme",
            ["--sata"] = c => c.Controller = "ahci",
            ["--ahci"] = c => c.Controller = "ahci",
            ["--scsi"] = c => c.Controller = "scsi",
            ["--lsisas"] = c => c.Controller = "lsisas",
            ["--pvscsi"] = c => c.Controller = "pvscsi",
            ["--pscsi"] = c => c.Controller = "pvscsi",
            ["--vbox"] = c => c.TargetVm = "vbox",
            ["--uefi"] = c => c.Uefi = true,
            ["--bios"] = c => c.Uefi = false,
            ["--sound"] = c => c.Sound = true,
            ["--no-sound"] = c => c.Sound = false,
            ["--sound-autodetect"] = c => c.SoundAutoDetect = true,
            ["--no-sound-autodetect"] = c => c.SoundAutoDetect = false,
            ["--usb"] = c => c.Usb = true,
            ["--no-usb"] = c => c.Usb = false,
            ["--vbox-usb"] = c => c.UsbOnVbox = true,
            ["--no-vbox-usb"] = c => c.UsbOnVbox = false,
            ["--svga-autodetect"] = c => c.SvgaAutoDetect = true,
            ["--no-svga-autodetect"] = c => c.SvgaAutoDetect = false,
            ["--3d"] = c => c.Enable3d = true,
            ["--no-3d"] = c => c.Enable3d = false,
            ["--tpm"] = c => c.EnableTpm = true,
            ["--no-tpm"] = c => c.EnableTpm = false,
            ["--secure-boot"] = c => c.EnableSecureBoot = true,
            ["--no-secure-boot"] = c => c.EnableSecureBoot = false,
            ["--tools-synctime"] = c => c.ToolsSyncTime = true,
            ["--no-tools-synctime"] = c => c.ToolsSyncTime = false,
            ["--vbox-vmw-config"] = c => c.VboxVmwConfig = true,
            ["--no-vbox-vmw-config"] = c => c.VboxVmwConfig = false,
        };

        private static bool TryParseBoolOrSpecialFlag(string flag, string[] args, ref int i, CliArgs cli)
        {
            if (BoolFlags.TryGetValue(flag, out var act)) { act(cli); return true; }
            if (flag != "--chain") return false;
            if (i + 1 < args.Length && int.TryParse(args[i + 1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var cg) && cg > 0)
            {
                cli.Chain = true;
                cli.ChainGen = cg;
                i++;
            }
            else
                cli.Chain = true;
            return true;
        }

        private static readonly Dictionary<string, Action<CliArgs, string>> ValueFlags = new(StringComparer.Ordinal)
        {
            ["--config"] = (c, v) => c.CfgPath = v,
            ["--device"] = (c, v) => c.Device = v,
            ["--volume"] = (c, v) => c.Volume = v,
            ["--volumes"] = (c, v) => c.VolumesArg = v,
            ["--name"] = (c, v) => c.Name = v,
            ["--snapshot"] = (c, v) => c.SnapshotArg = v,
            ["--out"] = (c, v) => c.OutPath = v,
            ["--parent"] = (c, v) => c.ParentArg = v,
            ["--from"] = (c, v) => c.FromFlag = v,
            ["--to"] = (c, v) => c.ToFlag = v,
            ["--exclude"] = (c, v) => c.CliExcludes.Add(v),
            ["--target"] = (c, v) => c.Target = v,
            ["--esp"] = (c, v) => c.EspFlag = v,
            ["--disk"] = (c, v) => c.DiskArg = v,
            ["--layout"] = (c, v) => c.LayoutArg = v,
            ["--partitions"] = (c, v) => c.PartitionsArg = v,
            ["--only-volumes"] = (c, v) => c.OnlyVolumesArg = v,
            ["--store"] = (c, v) => c.StoreFlag = v,
            ["--index"] = (c, v) => c.IndexFlag = v,
            ["--confirm-type"] = (c, v) => c.ConfirmToken = v,
            ["--to-vhdx"] = (c, v) => c.ToVhdx = v,
            ["--to-wim"] = (c, v) => c.ToWim = v,
            ["--to-esd"] = (c, v) => c.ToEsd = v,
            ["--to-vmdk"] = (c, v) => c.ToVmdk = v,
            ["--to-ovf"] = (c, v) => c.ToOvf = v,
            ["--to-ova"] = (c, v) => c.ToOva = v,
            ["--vhdx-writer"] = (c, v) => c.VhdxWriter = v,
            ["--controller"] = (c, v) => c.Controller = v,
            ["--hw-version"] = (c, v) => c.HwVersion = v,
            ["--guest-os"] = (c, v) => c.GuestOs = v,
            ["--guest-os-id"] = (c, v) => c.GuestOsId = v,
            ["--net"] = (c, v) => c.NetMode = v,
            ["--nic"] = (c, v) => c.NicModel = v,
            ["--sound-dev"] = (c, v) => c.SoundDev = v,
            ["--vmdk-hw-version"] = (c, v) => c.VmdkHwVersion = v,
            ["--target-vm"] = (c, v) => c.TargetVm = v,
            ["--cpus"] = (c, v) => { if (int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)) c.Cpus = n; },
            ["--ram-mb"] = (c, v) => { if (int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)) c.RamMb = n; },
            ["--vram-mb"] = (c, v) => { if (int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)) c.VramMb = n; },
            ["--port"] = (c, v) => { if (int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var p)) c.NbdPort = p; },
            ["--generation"] = (c, v) => { if (int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var g)) c.BootGen = g; },
            ["--bytes"] = (c, v) => c.BudgetBytes = v,
            ["--paths"] = (c, v) => c.ExtractPaths = v,
            ["--clone-from"] = (c, v) => c.CloneFrom = v,
            ["--retry-lock"] = (c, v) => c.RetryLockFlag = v,
            ["--split-swm"] = (c, v) => c.SplitSwm = v,
            ["--keep-daily"] = (c, v) => { if (int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)) c.KeepDaily = n; },
            ["--keep-weekly"] = (c, v) => { if (int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)) c.KeepWeekly = n; },
            ["--keep-monthly"] = (c, v) => { if (int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)) c.KeepMonthly = n; },
            ["--keep-yearly"] = (c, v) => { if (int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)) c.KeepYearly = n; },
        };

        private static bool TryParseValueFlag(string flag, string[] args, ref int i, CliArgs cli)
        {
            if (!ValueFlags.TryGetValue(flag, out var act)) return false;
            if (i + 1 < args.Length) act(cli, args[++i]);
            return true;
        }

        private static readonly Dictionary<string, Action<CliArgs, string>> ServicingFlags = new(StringComparer.Ordinal)
        {
            ["--vhdx"] = (c, v) => c.VhdxFlag = v,
            ["--vm-name"] = (c, v) => c.VmNameFlag = v,
            ["--timeout-seconds"] = (c, v) => c.BootTimeoutFlag = v,
            ["--memory-mb"] = (c, v) => c.BootMemoryFlag = v,
            ["--windows-dir"] = (c, v) => c.WindowsDir = v,
            ["--nic-dir"] = (c, v) => c.NicDir = v,
            ["--gpu-dir"] = (c, v) => c.GpuDir = v,
            ["--firmware"] = (c, v) => c.Firmware = v,
            ["--adk"] = (c, v) => c.AdkDir = v,
            ["--include-store"] = (c, v) => c.IncludeStore = v,
            ["--db"] = (c, v) => c.DbPath = v,
            ["--driver"] = (c, v) => c.Drivers.Add(v),
            ["--staging-dir"] = (c, v) => c.StagingDir = v,
            ["--usb"] = (c, v) => c.UsbDrive = v,
            ["--iso"] = (c, v) => c.IsoPath = v,
            ["--payload"] = (c, v) => c.PayloadDir = v,
            ["--trim-disable-feature"] = (c, v) => c.TrimFeatures.Add(v),
            ["--trim-remove-package"] = (c, v) => c.TrimPackages.Add(v),
            ["--wim"] = (c, v) => c.WimPath = v,
            ["--mount-dir"] = (c, v) => c.MountDir = v,
            ["--compress"] = (c, v) => c.CompressFlag = v,
            ["--swm"] = (c, v) => c.SwmPath = v,
            ["--unattend"] = (c, v) => c.UnattendFile = v,
            ["--lang-pack"] = (c, v) => c.LangPacks.Add(v),
            ["--reg-hive"] = (c, v) => c.RegHive = v,
            ["--reg-key"] = (c, v) => c.RegKey = v,
            ["--reg-name"] = (c, v) => c.RegName = v,
            ["--reg-type"] = (c, v) => c.RegType = v,
            ["--reg-data"] = (c, v) => c.RegData = v,
            ["--remove-kb"] = (c, v) => c.RemoveKbs.Add(v),
        };

        private static bool TryParseServicingFlag(string flag, string[] args, ref int i, CliArgs cli)
        {
            if (!ServicingFlags.TryGetValue(flag, out var act)) return false;
            if (i + 1 < args.Length) act(cli, args[++i]);
            return true;
        }

        private static bool ApplyStartupGuards(CorpusConfig? cfg, CliArgs cli, string? backupDir, ILogger log)
        {
            ProcessHardening.Apply(log);
            if (!ConfigGuard.CheckConfigFile(cli.CfgPath, log, cfg?.StrictConfigPerms ?? false))
                return false;
            if (cfg != null)
            {
                if (cfg.EcoQos)
                    ProcessHardening.ApplyEcoQos(log);
                ChunkId.ConfigureOverride(cfg.KeyPath, cfg.KeyEnv);
                if (!ConfigGuard.CheckSecretFile(cfg.KeyPath, log, cfg.StrictConfigPerms))
                    return false;
                if (cfg.DestinationProtect && !string.IsNullOrEmpty(cfg.StorePath))
                    DestinationGuard.Enforce(cfg.StorePath, log);
            }
            var backupTarget = CorpusConfig.LogBackupTargetDir(cfg, cli.ToVhdx, cli.ToWim, cli.ToEsd);
            if (!string.IsNullOrEmpty(backupTarget) && !string.Equals(backupDir, backupTarget, StringComparison.OrdinalIgnoreCase))
                log.Warn("Log backup dir " + backupTarget + " not writable; using " + backupDir + " instead.");
            return true;
        }

        private static int? DispatchConfigFreeVerb(string verb, CliArgs cli, string baseDir, ILogger log)
        {
            switch (verb)
            {
                case "vss-list": return VssList(baseDir);
                case "list-disks": return RunListDisks(log);
                case "list-volumes": return RunListVolumes(log);
                case "disk-layout": return RunDiskLayout(cli.DiskArg, log);
                case "vss-snap":
                case "vss-read":
                case "vss-dump":
                case "bitmap-stats":
                    var probeVol = ProbeVolume(cli.Volume, log);
                    return probeVol == null ? 1 : RunProbe(verb, probeVol, log);
                case "bitmap-dump": return RunBitmapDump(cli.Volume, cli.Device, cli.OutPath, log);
                case "locate-winre": return RunLocateWinre(log);
                case "prepare-universal": return RunPrepareUniversal(cli.WindowsDir, cli.Drivers, cli.NicDir, cli.GpuDir, cli.DryRun, cli.TrimResetBase, cli.TrimFeatures, cli.TrimPackages, cli.TrimNoHibernate, cli.UnattendFile, cli.LangPacks, cli.RegHive, cli.RegKey, cli.RegName, cli.RegType, cli.RegData, cli.RemoveKbs, log);
                case "convert": return RunConvert(cli.WimPath, cli.ToFlag, cli.IndexFlag, cli.CompressFlag, log);
                case "merge-swm": return RunMergeSwm(cli.SwmPath, cli.ToFlag, log);
                case "wim-info": return RunWimInfo(cli.WimPath, log);
                case "mount": return RunMount(cli.WimPath, cli.IndexFlag, cli.MountDir, log);
                case "unmount": return RunUnmount(cli.MountDir, cli.Commit, cli.Discard, log);
                case "apply": return RunApply(cli.WimPath, cli.IndexFlag, cli.Target, cli.EspFlag, log);
                case "optimize-wim": return RunOptimizeWim(cli.WimPath, cli.Recompress, cli.CompressFlag, log);
                case "check-boot-mode": return RunCheckBootMode(cli.DiskArg, cli.Firmware, log);
                case "check-repair": return RunCheckRepair(cli.DiskArg, log);
                case "boot-verify": return RunBootVerify(cli.VhdxFlag, cli.VmNameFlag, cli.BootTimeoutFlag, cli.BootMemoryFlag, log, cli.BootGen, !cli.SkipFsCheck);
                default: return null;
            }
        }

        private static bool ValidateStoreConfig(CorpusConfig? cfg, CliArgs cli, ILogger log)
        {
            if (cfg == null)
            {
                if (!File.Exists(cli.CfgPath))
                    log.Error("config not found: " + cli.CfgPath + " (copy config_corpus.yaml.example to config_corpus.yaml beside Corpus.exe, or pass --config <path>)");
                else
                    log.Error("config invalid (empty?): " + cli.CfgPath);
                return false;
            }
            if (!string.IsNullOrEmpty(cli.StoreFlag))
                cfg.StorePath = cli.StoreFlag;
            if (!CorpusConfig.Validate(cfg, log))
                return false;
            CorpusConfig.ApplyCompression(cfg);
            if (cli.Confirm && cli.Verb != "gc")
            {
                log.Error("--confirm is only valid with --gc");
                return false;
            }
            return true;
        }

        private static int DispatchStoreVerb(string verb, CliArgs cli, CorpusConfig cfg, string baseDir, ILogger log)
        {
            switch (verb)
            {
                case "validate":
                    log.Info("store: " + cfg.StorePath);
                    log.Info("state root: " + CorpusConfig.StateRoot(cfg));
                    VssHealth.ReportServiceStates(log);
                    log.Info("chunk: " + cfg.ChunkMib + " MiB, zstd level " + cfg.Compression.Level);
                    log.Info("exclusions: " + string.Join(", ", CapturePolicy.EffectiveSkip(cfg.Exclude)));
                    log.Info("Corpus config valid");
                    return 0;
                case "image":
                    return RunImageVerb(cfg, cli, log);
                case "export":
                case "export-vhdx":
                case "export-vmdk":
                case "export-ovf":
                case "export-ova":
                case "verify":
                case "deep-verify":
                case "mount-snapshot":
                case "list-snapshots":
                    return RunSnapshotStoreVerb(verb, cfg, cli, baseDir, log);
                case "build-media":
                    MediaBuilder.Build(new MediaBuildOptions(cli.AdkDir, cli.IncludeStore, cli.DbPath, cli.Drivers.ToArray(), cli.StagingDir, cli.UsbDrive, cli.IsoPath, cli.Initialize, cli.PayloadDir), log);
                    return 0;
                case "restore":
                    return RunRestore(cfg, baseDir, cli.SnapshotArg, cli.Target, cli.StoreFlag, cli.IndexFlag, cli.ConfirmToken, cli.AllowBootDisk, cli.SkipVerify, cli.DryRun, log);
                case "restore-disk":
                    return RunRestoreDisk(cfg, baseDir, cli.LayoutArg, cli.PartitionsArg, cli.Target, cli.StoreFlag, cli.IndexFlag, cli.ConfirmToken, cli.AllowBootDisk, cli.SkipVerify, cli.DryRun, cli.RepairBoot, cli.ShrinkToFit, log);
                case "gc":
                    using (StoreLock.Acquire(cfg.StorePath, cli.RetryLockFlag == null ? null : StoreLock.ParseRetryTimeout(cli.RetryLockFlag), log))
                        return RunGc(cfg, cli.DryRun, cli.Confirm, log, cli.KeepDaily, cli.KeepWeekly, cli.KeepMonthly, cli.KeepYearly);
                case "service":
                    return RunService(cfg, log);
                case "copy":
                case "sync":
                    return RunTransfer(cfg, verb, cli.FromFlag, cli.ToFlag, cli.SnapshotArg, cli.Chain, cli.ChainGen, log);
                case "optimize-to-fit":
                    return RunOptimizeToFit(cfg, cli, log);
                case "extract":
                    return RunExtractVerb(cfg, cli, log);
                case "record-compact":
                    return RunRecordCompact(cfg, cli, log);
                default:
                    return 1;
            }
        }

    }
}
