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
        private static int RunSingleFile(CorpusConfig cfg, string? volume, string? name, string? diskArg, string? toVhdx, string? toWim, string? toEsd, bool zstd, string? vhdxWriter, bool append, bool incremental, string? parentArg, bool forceFull, bool inline, List<string> cliExcludes, ILogger log, bool useUnbuffered = true, bool skipIfUnchanged = false, string? splitSwm = null, bool optimizeVhd = false, string? compressFlag = null)
        {
            if (!ValidateSingleFileFlags(volume, name, diskArg, toVhdx, toWim, toEsd, zstd, vhdxWriter, append, incremental, parentArg, forceFull, inline, skipIfUnchanged, splitSwm, optimizeVhd, log, out var splitMb))
                return 1;
            if (append)
            {
                if (!string.IsNullOrEmpty(compressFlag))
                {
                    log.Error("--compress cannot combine with --append (DISM /Append-Image inherits the existing WIM compression)");
                    return 1;
                }
                return RunSingleFileAppendWim(cfg, volume!, toWim!, splitMb, cliExcludes, log);
            }
            if (toVhdx != null)
            {
                var sidecarLevel = CompressArgs.ResolveSidecarZstdLevel(compressFlag, zstd, cfg.Compression.Level, out var err);
                if (err != null) { log.Error(err); return 1; }
                return RunSingleFileVhdx(cfg, volume!, toVhdx, sidecarLevel, vhdxWriter, parentArg, cliExcludes, useUnbuffered, optimizeVhd, log);
            }
            return RunSingleFileWimOrEsd(cfg, volume!, toWim, toEsd, splitMb, compressFlag, cliExcludes, log);
        }

        private static bool ValidateSingleFileFlags(
            string? volume, string? name, string? diskArg, string? toVhdx, string? toWim, string? toEsd,
            bool zstd, string? vhdxWriter, bool append, bool incremental, string? parentArg, bool forceFull,
            bool inline, bool skipIfUnchanged, string? splitSwm, bool optimizeVhd, ILogger log, out int splitMb)
        {
            splitMb = 0;
            if (!ValidateSingleFileTarget(volume, name, diskArg, toVhdx, toWim, toEsd, incremental, forceFull, inline, skipIfUnchanged, log))
                return false;
            return ValidateSingleFileOptions(toVhdx, toWim, zstd, vhdxWriter, append, parentArg, splitSwm, optimizeVhd, log, out splitMb);
        }

        private static bool ValidateSingleFileTarget(
            string? volume, string? name, string? diskArg, string? toVhdx, string? toWim, string? toEsd,
            bool incremental, bool forceFull, bool inline, bool skipIfUnchanged, ILogger log)
        {
            var kinds = (toVhdx != null ? 1 : 0) + (toWim != null ? 1 : 0) + (toEsd != null ? 1 : 0);
            if (kinds != 1) { log.Error("--to-vhdx/--to-wim/--to-esd are mutually exclusive (exactly one)"); return false; }
            foreach (var t in new[] { toVhdx, toWim, toEsd })
            {
                if (t != null && t.StartsWith("--", StringComparison.Ordinal)) { log.Error("bare --to-vhdx/--to-wim/--to-esd refuses (missing <file|dir>, got flag: " + t + ")"); return false; }
            }
            if (string.IsNullOrEmpty(volume)) { log.Error("--image --to-vhdx/--to-wim/--to-esd requires --volume <path|X:>"); return false; }
            if (!string.IsNullOrEmpty(diskArg)) { log.Error("--to-vhdx/--to-wim/--to-esd cannot combine with --disk"); return false; }
            if (!string.IsNullOrEmpty(name)) { log.Error("--to-vhdx/--to-wim/--to-esd store no snapshot, --name is refused (drop it)"); return false; }
            if (incremental || forceFull || inline) { log.Error("--to-vhdx/--to-wim/--to-esd take no --inline/--incremental/--full (store concepts)"); return false; }
            if (skipIfUnchanged) { log.Error("--skip-if-unchanged needs a store capture (--image/--disk without --to-*)"); return false; }
            return true;
        }

        private static bool ValidateSingleFileOptions(
            string? toVhdx, string? toWim, bool zstd, string? vhdxWriter, bool append, string? parentArg,
            string? splitSwm, bool optimizeVhd, ILogger log, out int splitMb)
        {
            splitMb = 0;
            if (parentArg != null && toVhdx == null) { log.Error("--parent <base.vhdx> needs --to-vhdx (differencing child of a full VHDX)"); return false; }
            if (zstd && toVhdx == null) { log.Error("--zstd needs --to-vhdx (WIM/ESD are already compressed)"); return false; }
            if (vhdxWriter != null && toVhdx == null) { log.Error("--vhdx-writer needs --to-vhdx"); return false; }
            if (optimizeVhd && toVhdx == null) { log.Error("--optimize-vhd needs --to-vhdx (full VHDX post-step)"); return false; }
            if (optimizeVhd && parentArg != null) { log.Error("--optimize-vhd refuses a --parent differencing child (compact the full parent instead)"); return false; }
            if (optimizeVhd && !OperatingSystem.IsWindows()) { log.Error("--optimize-vhd needs Windows (Hyper-V Optimize-VHD)"); return false; }
            if (append && toWim == null) { log.Error("--append needs --to-wim <base.wim> (new image index in an existing WIM)"); return false; }
            if (splitSwm != null)
            {
                if (splitSwm.StartsWith("--", StringComparison.Ordinal)) { log.Error("bare --split-swm refuses (missing <sizeMb>, got flag: " + splitSwm + ")"); return false; }
                if (toWim == null) { log.Error("--split-swm needs --to-wim <base.wim> (Corpus policy: no ESD split; DISM itself splits ESD fine)"); return false; }
                if (!int.TryParse(splitSwm, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out splitMb) || splitMb <= 0)
                { log.Error("invalid --split-swm (want a positive part size in MB, got: " + splitSwm + ")"); return false; }
            }
            return true;
        }

        private static int RunSingleFileAppendWim(CorpusConfig cfg, string volume, string toWim, int splitMb, List<string> cliExcludes, ILogger log)
        {
            using var source = OpenSource(volume, log, cfg: cfg);
            var snap = (source as IVolumeHandleProvider)?.SnapshotDevicePath;
            if (snap == null)
            {
                log.Error("--to-wim --append need --volume <drive:> (a live volume, not a file: " + volume + ")");
                return 1;
            }
            var snapDir = snap.EndsWith('\\') ? snap : snap + "\\";
            var merged = Store.MergeExclusionNames(cfg.Exclude, cliExcludes);
            var dism = new DismRunner();
            var info = dism.Run("/Get-WimInfo /WimFile:" + ProcessRunner.QuoteArg(toWim));
            if (info.ExitCode != 0)
            {
                log.Error($"--append: cannot read indexes of {toWim} (exit {info.ExitCode}: {info.Stderr})");
                return 1;
            }
            SingleFileBackup.AppendWim(snapDir, toWim, SingleFileBackup.CountImageIndexes(info.Stdout) + 1, merged, dism, log);
            if (splitMb > 0)
                SplitWimFile(toWim, splitMb, log);
            return 0;
        }

        private static int RunSingleFileVhdx(CorpusConfig cfg, string volume, string toVhdx, int? sidecarLevel, string? vhdxWriter, string? parentArg, List<string> cliExcludes, bool useUnbuffered, bool optimizeVhd, ILogger log)
        {
            VhdxWriterKind kind;
            try { kind = ExtentSinkFactory.ParseKind(vhdxWriter); }
            catch (SingleFileBackupException ex) { log.Error(ex.Message); return 1; }
            if (parentArg != null)
            {
                if (parentArg.StartsWith("--", StringComparison.Ordinal)) { log.Error("bare --parent refuses (missing <base.vhdx>, got flag: " + parentArg + ")"); return 1; }
                if (kind != VhdxWriterKind.DiscUtils) { log.Error("--parent <base.vhdx> needs the DiscUtils writer (differencing create is a DiscUtils path)"); return 1; }
                using var source = OpenSource(volume, log, useUnbuffered, cfg);
                var explicitExcl = Store.ExplicitExclusionNames(cfg.Exclude, cliExcludes);
                if (explicitExcl.Count > 0) { log.Error("--parent cannot combine with exclusions (baked into the full parent at creation; got: " + string.Join(", ", explicitExcl) + ")"); return 1; }
                var chunkBytes = cfg.ChunkMib * 1024 * 1024;
                var dirty = DifferencingVhdx.ComputeDirtyVsParent(source, parentArg, chunkBytes, log);
                var child = DifferencingVhdx.CreateDiff(source, volume, toVhdx, parentArg, dirty, chunkBytes, log);
                if (sidecarLevel.HasValue) SingleFileBackup.CompressSidecar(child, log, sidecarLevel.Value);
                return 0;
            }
            using (var source = OpenSource(volume, log, useUnbuffered, cfg))
            {
                var excl = ResolveImageExclusions(cfg, source, volume, cliExcludes, log);
                var path = SingleFileBackup.BackupVhdx(source, volume, toVhdx, kind, excl, log);
                if (optimizeVhd) OptimizeVhd.Compact(path, new PowershellOptimizeRunner(), log);
                if (sidecarLevel.HasValue) SingleFileBackup.CompressSidecar(path, log, sidecarLevel.Value);
            }
            return 0;
        }

        private static int RunSingleFileWimOrEsd(CorpusConfig cfg, string volume, string? toWim, string? toEsd, int splitMb, string? compressFlag, List<string> cliExcludes, ILogger log)
        {
            if (!CompressArgs.TryParseWimOrEsd(toWim != null, compressFlag, log, out var wimCompress))
                return 1;
            using var source = OpenSource(volume, log, cfg: cfg);
            var snap = (source as IVolumeHandleProvider)?.SnapshotDevicePath;
            if (snap == null)
            {
                log.Error("--to-wim/--to-esd need --volume <drive:> (a live volume, not a file: " + volume + ")");
                return 1;
            }
            var snapDir = snap.EndsWith('\\') ? snap : snap + "\\";
            var merged = Store.MergeExclusionNames(cfg.Exclude, cliExcludes);
            var dism = new DismRunner();
            if (toWim != null)
            {
                var wimPath = SingleFileBackup.BackupWim(snapDir, volume, toWim, merged, dism, log, compress: wimCompress);
                if (splitMb > 0)
                    SplitWimFile(wimPath, splitMb, log);
            }
            else
                SingleFileBackup.BackupEsd(snapDir, volume, toEsd, merged, dism, log, compress: wimCompress);
            return 0;
        }

        // SWM target: beside the WIM, same stem (<name>.swm, siblings
        // <name>2.swm...). Backend follows the OS: inbox DISM on Windows,
        // wimlib where it exists (Linux), loud when neither is present.
        private static void SplitWimFile(string wimPath, int sizeMb, ILogger log)
        {
            IWimRunner runner = OperatingSystem.IsWindows()
                ? new DismWimRunner(new DismRunner())
                : new WimlibRunner();
            var swm = Path.ChangeExtension(wimPath, "swm");
            WimBackend.SplitSwm(wimPath, swm, sizeMb, runner, log);
        }

        // --gc: manual only, never automatic. Bare prints the plan and
        // asks for --confirm (exit 1); --dry-run plans without deleting
        // (exit 0); --confirm executes (exit 0).
        private static int RunDeepVerify(CorpusConfig cfg, string baseDir, int gen, ILogger log)
        {
            SnapshotManifest manifest;
            using (var store = CreateStore(cfg, log))
                manifest = store.GetManifest(gen);
            var db = Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db");
            var summary = DeepVerifyJob.Run(cfg.StorePath, db, manifest, cfg.DeepVerifyPercent, log,
                new ZstdDeltaCodec(cfg.Compression.Level), CancellationToken.None);
            log.Info("deep-verify: " + summary.Checked + "/" + summary.TotalChunks + " checked, " + summary.Failed + " failed");
            return summary.Ok ? 0 : 1;
        }

        private static int RunMountSnapshot(CorpusConfig cfg, string baseDir, int gen, string? parentDir, ILogger log)
        {
            var db = Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db");
            using var mount = SnapshotMount.Mount(cfg.StorePath, db, gen, log,
                new SnapshotMountOptions(parentDir), CancellationToken.None);
            log.Info("snapshot " + gen + " mounted at " + mount.MountPath + " (Ctrl+C to unmount)");
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            cts.Token.WaitHandle.WaitOne();
            return 0;
        }

        private static int RunGc(CorpusConfig cfg, bool dryRun, bool confirm, ILogger log,
            int? keepDaily = null, int? keepWeekly = null, int? keepMonthly = null, int? keepYearly = null)
        {
            if (dryRun && confirm)
            {
                log.Error("--dry-run and --confirm are mutually exclusive");
                return 1;
            }
            var ret = cfg.Retention ?? new CorpusRetentionConfig();
            if (keepDaily.HasValue) ret.KeepDaily = keepDaily.Value;
            if (keepWeekly.HasValue) ret.KeepWeekly = keepWeekly.Value;
            if (keepMonthly.HasValue) ret.KeepMonthly = keepMonthly.Value;
            if (keepYearly.HasValue) ret.KeepYearly = keepYearly.Value;
            var gc = new GarbageCollector(
                cfg.StorePath,
                Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db"),
                ret, log,
                wormMode: cfg.WormMode);
            var plan = gc.Plan();
            if (plan.DropManifests.Count == 0 && plan.DropPacks.Count == 0 && plan.DropLayouts.Count == 0)
            {
                Console.WriteLine("nothing to collect");
                log.Info("nothing to collect");
                return 0;
            }
            Console.WriteLine($"gc plan: drop {plan.DropManifests.Count} snapshots, {plan.DeadChunks} chunks, {plan.DeadBytes} bytes, {plan.DropPacks.Count} packs");
            foreach (var m in plan.DropManifests)
                Console.WriteLine("  drop manifest: " + m);
            foreach (var l in plan.DropLayouts)
                Console.WriteLine("  drop layout: " + l);
            foreach (var p in plan.DropPacks)
                Console.WriteLine("  drop pack: " + p);
            foreach (var n in plan.Notes)
            {
                Console.WriteLine("  note: " + n);
                log.Warn(n);
            }
            if (confirm)
            {
                gc.Execute(plan);
                // Mirrors the Execute summary: plan lines print to stdout,
                // so the result must too (log-only is invisible console:false).
                Console.WriteLine($"gc: dropped {plan.DropManifests.Count} snapshots, {plan.DeadChunks} chunks, {plan.DeadBytes} bytes, {plan.DropPacks.Count} packs");
                return 0;
            }
            if (dryRun)
            {
                Console.WriteLine("marks only, no deletes");
                return 0;
            }
            Console.WriteLine("re-run with --confirm");
            return 1;
        }

        // Long-running host for scheduled GC + landing optimize: blocks
        // until Ctrl+C. Manual --gc is untouched; the schedule comes from
        // gc_daily_at/optimize_every (config-validated, refused loud here
        // too since --service can run with an unvalidated config).
        private static int RunService(CorpusConfig cfg, ILogger log)
        {
            if (!TimeSpan.TryParse(cfg.GcDailyAt, out var dailyAt) || dailyAt < TimeSpan.Zero || dailyAt >= TimeSpan.FromDays(1))
            {
                log.Error("gc_daily_at must be HH:mm within a day (got: " + cfg.GcDailyAt + ")");
                return 1;
            }
            if (!TimeSpan.TryParse(cfg.OptimizeEvery, out var every) || every <= TimeSpan.Zero)
            {
                log.Error("optimize_every must be a positive interval (got: " + cfg.OptimizeEvery + ")");
                return 1;
            }
            var level = cfg.Compression != null ? cfg.Compression.Level : 3;
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            using var host = new GcHost(cfg.StorePath,
                Path.Combine(CorpusConfig.StateRoot(cfg), "corpus-chunks.db"),
                cfg.Retention ?? new CorpusRetentionConfig(), log, cfg.ChunkMib, level,
                new GcSchedule(dailyAt, every), cfg.Encrypt, cfg.WormMode);
            log.Info("service running: gc daily at " + cfg.GcDailyAt + ", optimize every " + cfg.OptimizeEvery + " (Ctrl+C to stop)");
            host.Run(cts.Token);
            return 0;
        }

        // Item 15a proof verb: locate winre.wim via reagentc + known path +
        // partition scan. Prints "<source> <path>", exit 1 when absent (the
        // caller falls back to the ADK path or refuses honestly).
    }
}
