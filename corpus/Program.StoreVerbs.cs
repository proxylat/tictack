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

namespace Corpus
{
    static partial class Program
    {
        private static int RunImageVerb(CorpusConfig cfg, CliArgs cli, ILogger log)
        {
            if (cli.ToVmdk != null || cli.ToOvf != null || cli.ToOva != null)
                return RunDirectOvfImage(cfg, cli, log);
            if (cli.ToVhdx != null || cli.ToWim != null || cli.ToEsd != null)
                return RunSingleFile(cfg, cli.Volume, cli.Name, cli.DiskArg, cli.ToVhdx, cli.ToWim, cli.ToEsd, cli.Zstd, cli.VhdxWriter, cli.Append, cli.Incremental, cli.ParentArg, cli.ForceFull, cli.Inline, cli.CliExcludes, log, !cli.BufferedIo, cli.SkipIfUnchanged, cli.SplitSwm, cli.OptimizeVhd, cli.CompressFlag);
            Directory.CreateDirectory(cfg.StorePath);
            using var imageStoreLock = StoreLock.Acquire(cfg.StorePath, cli.RetryLockFlag == null ? null : StoreLock.ParseRetryTimeout(cli.RetryLockFlag), log);
            if (!string.IsNullOrEmpty(cli.DiskArg))
                return RunImageDisk(cfg, cli.DiskArg, cli.Volume, cli.Name, cli.Incremental, cli.ParentArg, cli.ForceFull, cli.CliExcludes, log, !cli.BufferedIo, cli.SkipIfUnchanged, cli.Differential, cli.VerifyBlocks, cli.OnlyVolumesArg, cli.SkipRecovery);
            if (!string.IsNullOrEmpty(cli.VolumesArg))
                return RunConsistencyGroup(cfg, cli.VolumesArg, cli.Name ?? "cg", cli.CliExcludes, log, !cli.BufferedIo, cli.SkipIfUnchanged);
            if (string.IsNullOrEmpty(cli.Volume) || string.IsNullOrEmpty(cli.Name))
            {
                log.Error("--image requires --volume <path> --name <snapshot> (or --disk <N> --name <snapshot>)");
                return 1;
            }
            if (!cli.Inline)
            {
                if (cli.Incremental || cli.ParentArg != null || cli.ForceFull)
                {
                    log.Error("--incremental/--parent/--full need --inline (fast capture is always full)");
                    return 1;
                }
                using var store = CreateStore(cfg, log);
                using var source = OpenSource(cli.Volume, log, !cli.BufferedIo, cfg);
                var excl = ResolveImageExclusions(cfg, source, cli.Volume, cli.CliExcludes, log);
                var m = excl == null
                    ? store.ImageFast(source, cli.Name, skipIfUnchanged: cli.SkipIfUnchanged)
                    : store.ImageFast(source, cli.Name, new ImageOptions(Exclusions: excl), cli.SkipIfUnchanged);
                log.Info($"snapshot {m.Generation:D6}-{m.Name}: {m.Chunks.Count} chunks (landing, optimize pending)");
                return 0;
            }
            if (cli.Incremental && cli.ParentArg != null)
            {
                log.Error("--incremental and --parent are mutually exclusive");
                return 1;
            }
            var parentGen = 0;
            if (cli.ParentArg != null && !TryParent(cli.ParentArg, log, out parentGen))
                return 1;
            using (var store = CreateStore(cfg, log))
            using (var source = OpenSource(cli.Volume, log, !cli.BufferedIo, cfg))
            {
                var m = store.Image(source, cli.Name, new ImageOptions(ParentGeneration: parentGen, Incremental: cli.Incremental, ForceFull: cli.ForceFull, ChangeSource: new MftDigestChangeSource(), Exclusions: ResolveImageExclusions(cfg, source, cli.Volume, cli.CliExcludes, log), Differential: cli.Differential, VerifyBlocks: cli.VerifyBlocks), cli.SkipIfUnchanged);
                log.Info($"snapshot {m.Generation:D6}-{m.Name}: {m.Chunks.Count} chunks");
            }
            return 0;
        }

        private static int RunSnapshotStoreVerb(string verb, CorpusConfig cfg, CliArgs cli, string baseDir, ILogger log)
        {
            switch (verb)
            {
                case "export":
                    return RunExport(cfg, cli, log);
                case "export-vhdx":
                    return RunExportVhdx(cfg, cli, log);
                case "export-vmdk":
                case "export-ovf":
                case "export-ova":
                    return RunOvfFamilyExport(verb, cfg, cli, log);
                case "verify":
                    if (!TrySnapshot(cli.SnapshotArg, log, out var verifyGen)) { log.Error("--verify requires --snapshot <gen>"); return 1; }
                    using (var store = CreateStore(cfg, log))
                        return store.Verify(verifyGen, cli.Chain) ? 0 : 1;
                case "deep-verify":
                    if (!TrySnapshot(cli.SnapshotArg, log, out var deepGen)) { log.Error("--deep-verify requires --snapshot <gen>"); return 1; }
                    return RunDeepVerify(cfg, baseDir, deepGen, log);
                case "mount-snapshot":
                    if (!TrySnapshot(cli.SnapshotArg, log, out var mountGen)) { log.Error("--mount-snapshot requires --snapshot <gen>"); return 1; }
                    if (cli.Stream)
                    {
                        using var dav = StreamWebDavMount.Start(cfg.StorePath, Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db"), mountGen, log, cli.NbdPort);
                        Console.WriteLine("WebDAV mounted: " + dav.Url + " (Authorization: Bearer " + dav.SessionToken + " or Basic password; Ctrl+C to unmount)");
                        using var wait = new ManualResetEventSlim(false);
                        Console.CancelKeyPress += (_, e) => { e.Cancel = true; wait.Set(); };
                        wait.Wait();
                        return 0;
                    }
                    return RunMountSnapshot(cfg, baseDir, mountGen, null, log);
                case "serve-nbd":
                    return RunServeNbd(cfg, cli, log);
                case "list-snapshots":
                    using (var store = CreateStore(cfg, log))
                    {
                        foreach (var (gen, snap) in store.ListSnapshots())
                            Console.WriteLine(gen + " " + snap);
                    }
                    return 0;
                default:
                    return 1;
            }
        }

        private static int RunExport(CorpusConfig cfg, CliArgs cli, ILogger log)
        {
            if (!TrySnapshot(cli.SnapshotArg, log, out var exportGen) || string.IsNullOrEmpty(cli.OutPath))
            {
                log.Error("--export requires --snapshot <gen> --out <path>");
                return 1;
            }
            var exportLevel = CompressArgs.ResolveSidecarZstdLevel(cli.CompressFlag, cli.Zstd, cfg.Compression.Level, out var exportErr);
            if (exportErr != null) { log.Error(exportErr); return 1; }
            using (var store = CreateStore(cfg, log))
                store.Export(exportGen, cli.OutPath);
            if (exportLevel.HasValue)
                SingleFileBackup.CompressSidecar(cli.OutPath, log, exportLevel.Value);
            return 0;
        }

        private static OvfVmProfile BuildOvfProfile(CorpusConfig cfg, CliArgs cli, bool defaultUefi, string? detectedController = null)
        {
            var ovf = cfg.Ovf;
            return OvfVmProfile.Resolve(
                uefi: cli.Uefi ?? ovf?.Uefi ?? defaultUefi,
                controller: cli.Controller ?? ovf?.Controller,
                detectedController: detectedController,
                hardwareVersion: cli.HwVersion ?? ovf?.HardwareVersion,
                guestOs: cli.GuestOs ?? ovf?.GuestOs,
                guestOsId: cli.GuestOsId ?? ovf?.GuestOsId,
                cpus: cli.Cpus ?? ovf?.Cpus,
                memoryMb: cli.RamMb ?? ovf?.RamMb,
                networkMode: cli.NetMode ?? ovf?.NetworkMode,
                nicModel: cli.NicModel ?? ovf?.NicModel,
                enableSound: cli.Sound ?? ovf?.Sound ?? true,
                soundDev: cli.SoundDev ?? ovf?.SoundDev,
                soundAutoDetect: cli.SoundAutoDetect ?? ovf?.SoundAutoDetect ?? true,
                enableUsb: cli.Usb ?? ovf?.Usb ?? true,
                usbOnVbox: cli.UsbOnVbox ?? ovf?.UsbOnVbox ?? false,
                vramMb: cli.VramMb ?? ovf?.VramMb,
                svgaAutoDetect: cli.SvgaAutoDetect ?? ovf?.SvgaAutoDetect ?? true,
                enable3d: cli.Enable3d ?? ovf?.Enable3d ?? false,
                enableTpm: cli.EnableTpm ?? ovf?.Tpm ?? false,
                enableSecureBoot: cli.EnableSecureBoot ?? ovf?.SecureBoot ?? false,
                toolsSyncTime: cli.ToolsSyncTime ?? ovf?.ToolsSyncTime ?? true,
                emitVmwConfigOnVbox: cli.VboxVmwConfig ?? ovf?.EmitVmwConfigOnVbox,
                vmdkVirtualHwVersion: cli.VmdkHwVersion ?? ovf?.VmdkVirtualHwVersion,
                targetVm: cli.TargetVm ?? ovf?.TargetVm);
        }

        private static int RunOvfFamilyExport(string verb, CorpusConfig cfg, CliArgs cli, ILogger log)
        {
            if (string.IsNullOrEmpty(cli.OutPath))
            {
                log.Error($"--{verb} requires (--snapshot <gen> | --layout <gen>) --out <path>");
                return 1;
            }
            var sidecarLevel = CompressArgs.ResolveSidecarZstdLevel(cli.CompressFlag, cli.Zstd, cfg.Compression.Level, out var compErr);
            if (compErr != null) { log.Error(compErr); return 1; }
            using var store = CreateStore(cfg, log);
            if (!string.IsNullOrEmpty(cli.LayoutArg))
            {
                if (!int.TryParse(cli.LayoutArg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var layoutGen) || layoutGen <= 0)
                {
                    log.Error("invalid --layout (want a positive layout generation, got: " + cli.LayoutArg + ")");
                    return 1;
                }
                var layout = store.GetLayout(layoutGen);
                var profile = BuildOvfProfile(cfg, cli, defaultUefi: true, detectedController: layout.StorageController);
                return RunOvfExportTarget(verb, cli.OutPath, sidecarLevel, log,
                    () => store.ExportDiskVmdk(layoutGen, cli.OutPath, cli.SkipRecovery),
                    () => store.ExportDiskOvf(layoutGen, cli.OutPath, cli.SkipRecovery, profile),
                    () => store.ExportDiskOva(layoutGen, cli.OutPath, cli.SkipRecovery, profile));
            }
            if (!TrySnapshot(cli.SnapshotArg, log, out var gen))
            {
                log.Error($"--{verb} requires (--snapshot <gen> | --layout <gen>) --out <path>");
                return 1;
            }
            var volProfile = BuildOvfProfile(cfg, cli, defaultUefi: false);
            return RunOvfExportTarget(verb, cli.OutPath, sidecarLevel, log,
                () => store.ExportVmdk(gen, cli.OutPath),
                () => store.ExportOvf(gen, cli.OutPath, volProfile),
                () => store.ExportOva(gen, cli.OutPath, volProfile));
        }

        // Direct storeless --image (--disk <N> | --volume <X:>) --to-vmdk|--to-ovf|--to-ova:
        // bypasses the chunk store completely and streams straight from VSS into VMDK/OVF/OVA.
        private static int RunDirectOvfImage(CorpusConfig cfg, CliArgs cli, ILogger log)
        {
            var kinds = (cli.ToVmdk != null ? 1 : 0) + (cli.ToOvf != null ? 1 : 0) + (cli.ToOva != null ? 1 : 0);
            if (kinds != 1) { log.Error("--to-vmdk/--to-ovf/--to-ova are mutually exclusive (exactly one)"); return 1; }
            var (format, outPath) = cli.ToVmdk != null ? ("vmdk", cli.ToVmdk)
                : cli.ToOvf != null ? ("ovf", cli.ToOvf) : ("ova", cli.ToOva!);
            if (outPath.StartsWith("--", StringComparison.Ordinal))
            {
                log.Error($"bare --to-{format} refuses (missing <file|dir>, got flag: {outPath})");
                return 1;
            }
            if (!string.IsNullOrEmpty(cli.DiskArg) && !string.IsNullOrEmpty(cli.Volume))
            {
                log.Error("--disk and --volume are mutually exclusive");
                return 1;
            }
            var sidecarLevel = CompressArgs.ResolveSidecarZstdLevel(cli.CompressFlag, cli.Zstd, cfg.Compression.Level, out var compErr);
            if (compErr != null) { log.Error(compErr); return 1; }
            if (!string.IsNullOrEmpty(cli.DiskArg))
                return RunDirectDiskOvf(cfg, cli, format, outPath, sidecarLevel, log);
            if (string.IsNullOrEmpty(cli.Volume))
            {
                log.Error($"--image --to-{format} requires --disk <N> or --volume <path|X:>");
                return 1;
            }
            using var source = OpenSource(cli.Volume, log, !cli.BufferedIo, cfg);
            var excl = ResolveImageExclusions(cfg, source, cli.Volume, cli.CliExcludes, log);
            var vmName = Path.GetFileNameWithoutExtension(outPath);
            var volProfile = BuildOvfProfile(cfg, cli, defaultUefi: false);
            var res = format switch
            {
                "vmdk" => new OvfExportResult("", outPath, "", OvfExporter.AlignedCapacity(source.Length), 0, OvfExporter.ExportVmdk(outPath, source.Length, s => OvfExporter.StreamBlockSource(source, s, 0, excl)).FileBytes),
                "ovf" => OvfExporter.ExportOvf(outPath, vmName, source.Length, s => OvfExporter.StreamBlockSource(source, s, 0, excl), volProfile),
                _ => OvfExporter.ExportOva(outPath, vmName, source.Length, s => OvfExporter.StreamBlockSource(source, s, 0, excl), volProfile),
            };
            if (sidecarLevel.HasValue)
                SingleFileBackup.CompressSidecar(format == "ovf" ? res.VmdkPath : outPath, log, sidecarLevel.Value);
            log.Info($"direct {format.ToUpperInvariant()} export of {cli.Volume} -> {outPath} complete");
            return 0;
        }

        private static int RunDirectDiskOvf(CorpusConfig cfg, CliArgs cli, string format, string outPath, int? sidecarLevel, ILogger log)
        {
            if (!int.TryParse(cli.DiskArg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var diskNumber) || diskNumber < 0)
            {
                log.Error("invalid --disk (want a non-negative disk number, got: " + cli.DiskArg + ")");
                return 1;
            }
            HashSet<int>? includeParts = null;
            if (!string.IsNullOrEmpty(cli.PartitionsArg))
            {
                includeParts = new HashSet<int>();
                foreach (var tok in cli.PartitionsArg.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!int.TryParse(tok.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) || n <= 0)
                    {
                        log.Error("invalid --partitions entry: " + tok);
                        return 1;
                    }
                    includeParts.Add(n);
                }
            }
            HashSet<string>? onlyVolumes = null;
            if (!string.IsNullOrEmpty(cli.OnlyVolumesArg))
            {
                onlyVolumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tok in cli.OnlyVolumesArg.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var norm = DiskCapture.NormalizeDrive(tok);
                    if (string.IsNullOrEmpty(norm))
                    {
                        log.Error("invalid --only-volumes entry: " + tok);
                        return 1;
                    }
                    onlyVolumes.Add(norm);
                }
            }
            var excludes = Store.MergeExclusionNames(cfg.Exclude, cli.CliExcludes);
            var plan = DiskCapture.BuildPlan(diskNumber, log, !cli.BufferedIo, cfg.StrictVssWriters, cli.SkipRecovery, includeParts, onlyVolumes);
            var vmName = Path.GetFileNameWithoutExtension(outPath);
            var profile = BuildOvfProfile(cfg, cli, defaultUefi: true, detectedController: plan.StorageController);
            var res = OvfExporter.ExportDiskPlanDirect(format, outPath, vmName, plan, excludes, log, profile);
            if (sidecarLevel.HasValue)
                SingleFileBackup.CompressSidecar(format == "ovf" ? res.VmdkPath : outPath, log, sidecarLevel.Value);
            log.Info($"direct bootable {format.ToUpperInvariant()} (UEFI/GPT, hw={profile.HardwareVersion}, controller={profile.StorageController}, net={profile.NetworkMode}/{profile.NicModel}) of disk {diskNumber} -> {outPath} complete ({res.VmdkBytes} VMDK bytes, {res.PopulatedBytes} populated)");
            return 0;
        }

        private static int RunOvfExportTarget(
            string verb, string outPath, int? sidecarLevel, ILogger log,
            Action exportVmdk, Func<OvfExportResult> exportOvf, Action exportOva)
        {
            switch (verb)
            {
                case "export-vmdk":
                    exportVmdk();
                    if (sidecarLevel.HasValue) SingleFileBackup.CompressSidecar(outPath, log, sidecarLevel.Value);
                    return 0;
                case "export-ovf":
                    var ovf = exportOvf();
                    if (sidecarLevel.HasValue) SingleFileBackup.CompressSidecar(ovf.VmdkPath, log, sidecarLevel.Value);
                    return 0;
                case "export-ova":
                    exportOva();
                    if (sidecarLevel.HasValue) SingleFileBackup.CompressSidecar(outPath, log, sidecarLevel.Value);
                    return 0;
                default:
                    return 1;
            }
        }

        private static int RunServeNbd(CorpusConfig cfg, CliArgs cli, ILogger log)
        {
            var dbPath = Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db");
            NbdServer server;
            if (!string.IsNullOrEmpty(cli.LayoutArg) && TrySnapshot(cli.LayoutArg, log, out var layoutGen))
                server = NbdServer.StartForLayout(cfg.StorePath, dbPath, layoutGen, log, cli.NbdPort);
            else if (TrySnapshot(cli.SnapshotArg, log, out var snapGen))
                server = NbdServer.StartForSnapshot(cfg.StorePath, dbPath, snapGen, log, cli.NbdPort);
            else
            {
                log.Error("--serve-nbd requires --snapshot <gen> or --layout <gen>");
                return 1;
            }
            using (server)
            {
                server.Start();
                Console.WriteLine($"nbd://127.0.0.1:{server.Port} (Ctrl+C to stop)");
                using var wait = new ManualResetEventSlim(false);
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; wait.Set(); };
                wait.Wait();
            }
            return 0;
        }

        private static int RunExportVhdx(CorpusConfig cfg, CliArgs cli, ILogger log)
        {
            var sidecarLevel = CompressArgs.ResolveSidecarZstdLevel(cli.CompressFlag, cli.Zstd, cfg.Compression.Level, out var compErr);
            if (compErr != null) { log.Error(compErr); return 1; }
            if (!string.IsNullOrEmpty(cli.LayoutArg))
            {
                if (!TrySnapshot(cli.LayoutArg, log, out var layoutGen) || string.IsNullOrEmpty(cli.OutPath))
                {
                    log.Error("--export-vhdx --layout requires --layout <gen> --out <path>");
                    return 1;
                }
                using (var store = CreateStore(cfg, log))
                    store.ExportDiskVhdx(layoutGen, cli.OutPath);
                if (sidecarLevel.HasValue)
                    SingleFileBackup.CompressSidecar(cli.OutPath, log, sidecarLevel.Value);
                return 0;
            }
            if (!TrySnapshot(cli.SnapshotArg, log, out var vhdxGen) || string.IsNullOrEmpty(cli.OutPath))
            {
                log.Error("--export-vhdx requires --snapshot <gen> (or --layout <gen>) --out <path>");
                return 1;
            }
            if (cli.CloneFrom != null)
            {
                if (cli.CloneFrom.StartsWith("--", StringComparison.Ordinal))
                {
                    log.Error("bare --clone-from refuses (missing <base.vhdx>, got flag: " + cli.CloneFrom + ")");
                    return 1;
                }
                using (var store = CreateStore(cfg, log))
                    ReflinkExport.ExportVhdxFromClone(store, vhdxGen, cli.OutPath, cli.CloneFrom, log);
                if (sidecarLevel.HasValue)
                    SingleFileBackup.CompressSidecar(cli.OutPath, log, sidecarLevel.Value);
                return 0;
            }
            using (var store = CreateStore(cfg, log))
                store.ExportVhdx(vhdxGen, cli.OutPath);
            if (sidecarLevel.HasValue)
                SingleFileBackup.CompressSidecar(cli.OutPath, log, sidecarLevel.Value);
            return 0;
        }

        private static int RunOptimizeToFit(CorpusConfig cfg, CliArgs cli, ILogger log)
        {
            long? budget = null;
            if (cli.BudgetBytes != null)
            {
                if (!long.TryParse(cli.BudgetBytes, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var b) || b <= 0)
                {
                    log.Error("invalid --bytes (want a positive byte count, got: " + cli.BudgetBytes + ")");
                    return 1;
                }
                budget = b;
            }
            using var deltaCodec = new ZstdDeltaCodec(cfg.Compression.Level);
            var optimizer = new StoreOptimizer(cfg.StorePath, Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db"), cfg.Retention ?? new CorpusRetentionConfig(), log, cfg.ChunkMib, cfg.Compression.Level, cfg.Encrypt, deltaCodec, cfg.EccOverheadPercent, cfg.WormMode, cfg.Decrypt);
            using (StoreLock.Acquire(cfg.StorePath, cli.RetryLockFlag == null ? null : StoreLock.ParseRetryTimeout(cli.RetryLockFlag), log))
                optimizer.Optimize(budget);
            return 0;
        }

        private static int RunExtractVerb(CorpusConfig cfg, CliArgs cli, ILogger log)
        {
            if (!TrySnapshot(cli.SnapshotArg, log, out var extractGen) || string.IsNullOrEmpty(cli.ExtractPaths) || string.IsNullOrEmpty(cli.OutPath))
            {
                log.Error("--extract requires --snapshot <gen> --paths <a,b> --out <dir>");
                return 1;
            }
            var index = EnsureWritableIndex(Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db"), log);
            var summary = SelectiveExtract.Extract(cfg.StorePath, index, extractGen, cli.ExtractPaths.Split(','), cli.OutPath, log, new ZstdDeltaCodec(cfg.Compression.Level));
            log.Info($"extracted {summary.Files} files + {summary.Directories} dirs ({summary.Bytes} bytes, {summary.Skipped} skipped) from snapshot {extractGen}");
            return 0;
        }

        private static int RunRecordCompact(CorpusConfig cfg, CliArgs cli, ILogger log)
        {
            if (!TrySnapshot(cli.SnapshotArg, log, out var compactGen))
            {
                log.Error("--record-compact requires --snapshot <gen> [--windows-dir <offline>]");
                return 1;
            }
            if (!OperatingSystem.IsWindows())
            {
                log.Error("--record-compact needs Windows (compact.exe query)");
                return 1;
            }
            var state = CompactQuery.Query(new CompactQuery.ProcessCompactRunner(), cli.WindowsDir);
            CompactStateRecord.Write(cfg.StorePath, compactGen, state, log);
            return 0;
        }

        private static ILogger CreateLogger(CorpusConfig? cfg, string baseDir, string? backupDir)
        {
            var logging = cfg?.Logging ?? new CorpusLoggingConfig();
            var logPath = !string.IsNullOrEmpty(logging.Path) ? logging.Path : Path.Combine(baseDir, "corpus.log");
            var fallbackDir = cfg != null ? CorpusConfig.StateRoot(cfg) : baseDir;
            var dir = string.IsNullOrEmpty(backupDir) ? fallbackDir : backupDir;
            if (!string.IsNullOrEmpty(backupDir))
            {
                var probePath = Path.Combine(backupDir, ".corpus-write-test-" + Guid.NewGuid().ToString("N"));
                try
                {
                    using var probe = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
                }
                catch { dir = fallbackDir; }
            }
            // Shared factory (primitive params, no TicTack config model):
            // size-rotated primary + time-bounded .bak + optional console.
            return LoggerFactory.Create(
                logging.Level, logPath, 10, 5, null,
                console: logging.Console,
                eventLog: OperatingSystem.IsWindows(),
                backupPath: Path.Combine(dir, "corpus.log.bak"),
                eventLogSource: "Corpus",
                osNotifications: logging.OsNotifications,
                osPrompts: logging.OsPrompts);
        }

        private static Store CreateStore(CorpusConfig cfg, ILogger log)
        {
            var store = new Store(
                cfg.StorePath,
                Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db"),
                cfg.ChunkMib, cfg.Compression.Level, log,
                cfg.Encrypt, new ZstdDeltaCodec(cfg.Compression.Level),
                changeAlarmPercent: cfg.ChangeAlarmPercent,
                chunker: cfg.Chunker,
                eccOverheadPercent: cfg.EccOverheadPercent,
                decryptHook: cfg.Decrypt);
            store.WormMode = cfg.WormMode;
            store.Workers = cfg.Workers;
            store.MinFreeBytes = DiskSpaceGuard.GbToBytes(cfg.MinFreeGb);
            store.StrictFitCheck = cfg.StrictFitCheck;
            store.ProgressOpts = LiveProgressOptions.FromConfig(cfg.Logging);
            return store;
        }

        private static int RunListVolumes(ILogger log)
        {
            var vols = DiskInventory.ListVolumes();
            if (vols.Count == 0)
                log.Info("no ready volumes enumerated");
            foreach (var v in vols)
                Console.WriteLine(v.Name + " " + v.FileSystem + " " + v.Size);
            return 0;
        }

        private static int RunListDisks(ILogger log)
        {
            var disks = DiskInventory.ListDisks();
            if (disks.Count == 0)
                log.Info("no physical disks enumerated (Linux returns empty; on Windows run elevated)");
            foreach (var d in disks)
                Console.WriteLine(d.Number + " " + d.DevicePath + " " + d.Size + (d.IsBoot ? " boot" : ""));
            return 0;
        }

        // --disk-layout: discovery verb (config-free, like --list-disks):
        // live GPT read, capture nothing, JSON to stdout. Linux → exit 1.
        private static int RunDiskLayout(string? diskArg, ILogger log)
        {
            if (string.IsNullOrEmpty(diskArg) || !int.TryParse(diskArg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var diskNumber) || diskNumber < 0)
            {
                log.Error("--disk-layout requires --disk <N> (non-negative disk number, got: " + diskArg + ")");
                return 1;
            }
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("--disk-layout needs Windows");
                return 1;
            }
            Console.WriteLine(JsonSerializer.Serialize(PartitionTable.ReadDisk(diskNumber, log), CorpusJsonContext.Default.DiskLayout));
            return 0;
        }

        // Read-only media (DVD ISO-9660, write-protected USB): SQLite needs a
        // writable db (WAL/journal live beside it) even for pure reads, so a
        // media db copy is staged to temp. Missing db passes through — Store
        // fails loud with its own message, never a confusing copy error.
        private static string EnsureWritableIndex(string indexPath, ILogger log)
        {
            try
            {
                var dir = Path.GetDirectoryName(indexPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    var probe = Path.Combine(dir, ".corpus-write-probe-" + Guid.NewGuid().ToString("n"));
                    using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                    File.Delete(probe);
                }
                return indexPath;
            }
            catch when (File.Exists(indexPath))
            {
                var tmp = Path.Combine(Path.GetTempPath(), "corpus-restore-index-" + Guid.NewGuid().ToString("n") + ".db");
                var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (OperatingSystem.IsLinux())
                    opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var src = File.OpenRead(indexPath))
                using (var dst = new FileStream(tmp, opts))
                    src.CopyTo(dst);
                log.Info($"index on read-only media, staged writable copy at {tmp}");
                return tmp;
            }
        }

        // --restore: --store wins, else the baked config; relative store
        // paths resolve beside the exe (the stick's store_path is 'store').
        // Index: --index, else the media db copy, else StateRoot. The id.key
        // check runs BEFORE new Store — restore must never mint a key.
        private static int RunRestore(CorpusConfig cfg, string baseDir, string? snapshotArg, string? target,
            string? storeFlag, string? indexFlag, string? confirmToken, bool allowBootDisk, bool skipVerify, bool dryRun, ILogger log)
        {
            if (!TrySnapshot(snapshotArg, log, out var gen) || string.IsNullOrEmpty(target))
            {
                log.Error("--restore requires --snapshot <gen> --target <disk#|\\\\.\\PhysicalDriveN|file>");
                return 1;
            }
            var storePath = !string.IsNullOrEmpty(storeFlag) ? storeFlag : cfg.StorePath;
            if (string.IsNullOrEmpty(storePath))
            {
                log.Error("--restore needs --store <path> (or store_path in config)");
                return 1;
            }
            if (!Path.IsPathRooted(storePath))
                storePath = Path.GetFullPath(Path.Combine(baseDir, storePath));
            if (!RestoreOrchestrator.HasIdentityKey(storePath))
            {
                log.Error($"no id.key in {storePath} (restore never creates one — check --store)");
                return 1;
            }
            var mediaDb = Path.Combine(storePath, "corpus-chunks.db");
            var indexPath = !string.IsNullOrEmpty(indexFlag) ? indexFlag
                : File.Exists(mediaDb) ? mediaDb
                : Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db");
            indexPath = EnsureWritableIndex(indexPath, log);
            using var store = new Store(storePath, indexPath, cfg.ChunkMib, cfg.Compression.Level, log, cfg.Encrypt, new ZstdDeltaCodec(cfg.Compression.Level));
            store.ProgressOpts = LiveProgressOptions.FromConfig(cfg.Logging);
            var orch = new RestoreOrchestrator(store, log, RestoreOrchestrator.OpenTarget);
            orch.ProgressOpts = LiveProgressOptions.FromConfig(cfg.Logging);
            return orch.Restore(new RestoreOptions(gen, target, storePath, indexPath, confirmToken, allowBootDisk, skipVerify, dryRun));
        }

        // --image --disk: whole-disk capture via the store lane (one manifest
        // per non-skipped partition + sealed layout sidecar). Volume captures
        // are untouched: --volume with --disk is rejected, never merged.
        private static int RunImageDisk(CorpusConfig cfg, string? diskArg, string? volume, string? name,
            bool incremental, string? parentArg, bool forceFull, List<string> cliExcludes, ILogger log, bool useUnbuffered = true, bool skipIfUnchanged = false, bool differential = false, bool verifyBlocks = false, string? onlyVolumesArg = null, bool skipRecovery = false)
        {
            if (string.IsNullOrEmpty(diskArg) || string.IsNullOrEmpty(name))
            {
                log.Error("--image --disk requires --disk <N> --name <snapshot>");
                return 1;
            }
            if (!string.IsNullOrEmpty(volume))
            {
                log.Error("--volume cannot be combined with --disk (capture a volume or a disk, not both)");
                return 1;
            }
            if (incremental && parentArg != null)
            {
                log.Error("--incremental and --parent are mutually exclusive");
                return 1;
            }
            if (!int.TryParse(diskArg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var diskNumber) || diskNumber < 0)
            {
                log.Error("invalid --disk (want a non-negative disk number, got: " + diskArg + ")");
                return 1;
            }
            var parentGen = 0;
            if (parentArg != null && !TryParent(parentArg, log, out parentGen))
                return 1;
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("--image --disk needs Windows");
                return 1;
            }
            IReadOnlySet<string>? onlyVolumes = null;
            if (!string.IsNullOrWhiteSpace(onlyVolumesArg))
            {
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var v in onlyVolumesArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    set.Add(v.TrimEnd('\\'));
                onlyVolumes = set;
            }
            DiskImager.CapturePlan = (d, l) => DiskCapture.BuildPlan(d, l, useUnbuffered, strictWriters: cfg.StrictVssWriters, skipRecovery: skipRecovery, onlyVolumes: onlyVolumes);
            using (var store = CreateStore(cfg, log))
            {
                var exclusions = Store.MergeExclusionNames(cfg.Exclude, cliExcludes);
                var layout = store.ImageDisk(diskNumber, name,
                    new DiskImageOptions(Incremental: incremental, ForceFull: forceFull, ParentLayoutGen: parentGen, Differential: differential, VerifyBlocks: verifyBlocks, Exclusions: exclusions), skipIfUnchanged);
                log.Info($"disk image {layout.Generation:D6}-disk{diskNumber}: {layout.Partitions.Count} partitions");
            }
            return 0;
        }

        // --restore-disk: whole-disk restore via RestoreDisk (one manifest
        // per non-skipped extent at its recorded offset). Store/index/token
        // posture mirrors --restore; validation errors stay byte-identical
        // to the stub this replaced (Cli_RestoreDisk_RequiresLayout pins them).
        // --partitions <1,3,4> narrows to a subset (MSR auto-included).
        private static int RunRestoreDisk(CorpusConfig cfg, string baseDir, string? layoutArg, string? partitionsArg, string? target,
            string? storeFlag, string? indexFlag, string? confirmToken, bool allowBootDisk, bool skipVerify, bool dryRun, bool repairBoot, bool shrinkToFit, ILogger log)
        {
            if (string.IsNullOrEmpty(layoutArg) || string.IsNullOrEmpty(target))
            {
                log.Error("--restore-disk requires --layout <gen> --target <disk#|\\\\.\\PhysicalDriveN|file>");
                return 1;
            }
            if (!int.TryParse(layoutArg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var layoutGen) || layoutGen <= 0)
            {
                log.Error("invalid --layout (want a positive layout generation number, got: " + layoutArg + ")");
                return 1;
            }
            List<int>? partitions = null;
            if (partitionsArg != null)
            {
                partitions = new List<int>();
                foreach (var piece in partitionsArg.Split(','))
                {
                    if (!int.TryParse(piece.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) || n <= 0)
                    {
                        log.Error("invalid --partitions (want comma-separated partition numbers, got: " + partitionsArg + ")");
                        return 1;
                    }
                    if (!partitions.Contains(n))
                        partitions.Add(n);
                }
            }
            var storePath = !string.IsNullOrEmpty(storeFlag) ? storeFlag : cfg.StorePath;
            if (string.IsNullOrEmpty(storePath))
            {
                log.Error("--restore-disk needs --store <path> (or store_path in config)");
                return 1;
            }
            if (!Path.IsPathRooted(storePath))
                storePath = Path.GetFullPath(Path.Combine(baseDir, storePath));
            if (!RestoreOrchestrator.HasIdentityKey(storePath))
            {
                log.Error($"no id.key in {storePath} (restore never creates one — check --store)");
                return 1;
            }
            var mediaDb = Path.Combine(storePath, "corpus-chunks.db");
            var indexPath = !string.IsNullOrEmpty(indexFlag) ? indexFlag
                : File.Exists(mediaDb) ? mediaDb
                : Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db");
            indexPath = EnsureWritableIndex(indexPath, log);
            using var store = new Store(storePath, indexPath, cfg.ChunkMib, cfg.Compression.Level, log, cfg.Encrypt, new ZstdDeltaCodec(cfg.Compression.Level));
            store.ProgressOpts = LiveProgressOptions.FromConfig(cfg.Logging);
            var orch = new RestoreOrchestrator(store, log, RestoreOrchestrator.OpenTarget);
            orch.ProgressOpts = LiveProgressOptions.FromConfig(cfg.Logging);
            return orch.RestoreDisk(new DiskRestoreOptions(layoutGen, target, storePath, indexPath, confirmToken, allowBootDisk, skipVerify, dryRun, RepairBoot: repairBoot, Partitions: partitions, ShrinkToFit: shrinkToFit));
        }

        // --copy/--sync: git-like delta transfer between two stores (missing
        // packs only, manifests verbatim, no format change). --copy takes one
        // snapshot (--snapshot <gen>, or --chain <gen> with ancestors);
        // --sync takes every snapshot the dest lacks. Index paths follow the
        // restore rule: store-local db when present, else the shared state db.
        private static int RunTransfer(CorpusConfig cfg, string verb, string? fromFlag, string? toFlag,
            string? snapshotArg, bool chain, int chainGen, ILogger log)
        {
            if (string.IsNullOrEmpty(fromFlag) || string.IsNullOrEmpty(toFlag))
            {
                log.Error("--" + verb + " requires --from <store> --to <store>");
                return 1;
            }
            TransferOptions opts;
            if (verb == "sync")
            {
                if (!string.IsNullOrEmpty(snapshotArg) || chain || chainGen > 0)
                {
                    log.Error("--sync copies every missing snapshot (use --copy with --snapshot/--chain for one)");
                    return 1;
                }
                opts = new TransferOptions();
            }
            else
            {
                if (chainGen > 0 && !string.IsNullOrEmpty(snapshotArg)
                    && (!int.TryParse(snapshotArg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var sg) || sg != chainGen))
                {
                    log.Error("--snapshot and --chain name different generations (pass one)");
                    return 1;
                }
                var gen = chainGen;
                if (gen <= 0 && (!int.TryParse(snapshotArg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out gen) || gen <= 0))
                {
                    log.Error("--copy requires --snapshot <gen> or --chain <gen>");
                    return 1;
                }
                opts = new TransferOptions(Snapshot: gen, IncludeChain: chain || chainGen > 0);
            }
            var defaultDb = Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db");
            var r = StoreTransfer.Copy(fromFlag, StoreTransfer.ResolveIndexPath(fromFlag, defaultDb),
                toFlag, StoreTransfer.ResolveIndexPath(toFlag, defaultDb), opts, log);
            Console.WriteLine($"{verb}: {r.ManifestsCopied} manifests, {r.PacksCopied} packs ({r.PackBytesCopied} bytes), {r.LandingCopied} landing, {r.LayoutsCopied} layouts");
            return 0;
        }

        // CLI --exclude (repeatable, --image only): merged over the config
        // policy (config null = built-in defaults), resolved to extents by
        // the item-4 resolver. Null only when the merged set is empty
        // (explicit opt-out) or unresolvable (non-Windows, no MFT).
        // Snapshot-first: the frozen shadow the bytes come from — a live
        // MFT could shift mid-capture and tear the manifest.
        private static MftExclusionResolver? ResolveImageExclusions(CorpusConfig cfg, IBlockSource source, string volume, List<string> cliExcludes, ILogger log)
        {
            var merged = Store.MergeExclusionNames(cfg.Exclude, cliExcludes);
            if (merged.Count == 0)
                return null;
            var device = (source as IVolumeHandleProvider)?.SnapshotDevicePath;
            if (device == null)
                device = volume.Length == 2 && volume[1] == ':' && char.IsAsciiLetter(volume[0]) && OperatingSystem.IsWindows()
                    ? @"\\.\" + volume
                    : volume;
            var resolver = MftExclusionResolver.TryCreate(device, merged, log);
            if (resolver == null && !OperatingSystem.IsWindows())
                log.Warn("exclusions unresolvable on this platform (no MFT), capturing all: " + string.Join(", ", merged));
            return resolver;
        }

        // single-file backup: capture straight to one file, no chunk
        // store, no snapshot. Exactly one of --to-vhdx/--to-wim/--to-esd;
        // store concepts (--name/--inline/--incremental/--parent/--full)
        // and --disk are refused, never merged.
    }
}
