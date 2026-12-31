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
        private static int RunLocateWinre(ILogger log)
        {
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("--locate-winre needs Windows");
                return 1;
            }
            var found = WinReLocate.Locate(new WindowsWinReProbe(), log);
            if (found == null) return 1;
            Console.WriteLine(found.Source + " " + found.Path);
            return 0;
        }

        // offline storage-driver inject (DISM) + NIC/GPU
        // first-boot staging into a restored (offline) Windows tree. --driver
        // is required (storage inject is the core); NIC/GPU dirs warn-and-skip
        // when absent. Never runs against the live OS dir — offline only.
        // WIM file ops run through the backend seam: inbox DISM on
        // Windows, wimlib shell-out on Linux (same string protocol).
        private static IWimRunner CreateWimRunner() =>
            OperatingSystem.IsWindows()
                ? new DismWimRunner(new DismRunner())
                : new WimlibRunner();

        private static bool IsBare(string? value) =>
            !string.IsNullOrEmpty(value) && value.StartsWith("--", StringComparison.Ordinal);

        // convert + single-index export: both directions are the
        // same op (source-agnostic export). --index optional on
        // single-image sources (defaults 1), required on multi-image.
        private static int RunConvert(string? wimPath, string? dest, string? indexFlag, string? compressFlag, ILogger log)
        {
            if (string.IsNullOrEmpty(wimPath) || IsBare(wimPath) || string.IsNullOrEmpty(dest) || IsBare(dest))
            {
                log.Error("--convert requires --wim <source> --to <dest> (bare flag refuses)");
                return 1;
            }
            int? index = null;
            if (!string.IsNullOrEmpty(indexFlag))
            {
                if (!int.TryParse(indexFlag, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 1)
                {
                    log.Error("invalid --index (want a positive image number, got: " + indexFlag + ")");
                    return 1;
                }
                index = n;
            }
            var compress = WimCompression.Max;
            if (!CompressArgs.TryParseOptional(compressFlag, log, out var parsedCompress))
                return 1;
            if (parsedCompress.HasValue)
                compress = parsedCompress.Value;
            else if (dest.EndsWith(".esd", StringComparison.OrdinalIgnoreCase))
            {
                compress = WimCompression.Recovery;
                log.Info("--convert to .esd implies --compress recovery (ESD is always solid)");
            }
            WimImageOps.Convert(wimPath, dest, index, compress, CreateWimRunner(), log);
            return 0;
        }

        // wimlib optimize: dedupe (+ optional recompress) in place.
        // No DISM equivalent exists — the Windows runner refuses naming
        // wimlib as the path. Sizes + reclaimed bytes logged by the op.
        private static int RunOptimizeWim(string? wimPath, bool recompress, string? compressFlag, ILogger log)
        {
            if (string.IsNullOrEmpty(wimPath) || IsBare(wimPath))
            {
                log.Error("--optimize-wim requires --wim <file> [--recompress] [--compress none|fast|max|recovery] (bare flag refuses)");
                return 1;
            }
            if (!CompressArgs.TryParseOptional(compressFlag, log, out var compress))
                return 1;
            if (compress.HasValue)
            {
                if (recompress)
                    log.Info("--compress implies --recompress in wimlib optimize");
                WimOptimize.Optimize(wimPath, compress.Value, CreateWimRunner(), log);
            }
            else
                WimOptimize.Optimize(wimPath, recompress, CreateWimRunner(), log);
            return 0;
        }

        // SWM merge: reunite a split set (join needs ALL parts).
        private static int RunMergeSwm(string? swmPath, string? dest, ILogger log)
        {
            if (string.IsNullOrEmpty(swmPath) || IsBare(swmPath) || string.IsNullOrEmpty(dest) || IsBare(dest))
            {
                log.Error("--merge-swm requires --swm <first.swm> --to <dest.wim> (bare flag refuses)");
                return 1;
            }
            WimImageOps.MergeSwm(swmPath, dest, CreateWimRunner(), log);
            return 0;
        }

        // image dossier: indexes, sizes, languages (+ recorded
        // compact state when a sidecar path is derivable — not here: pass
        // null, the report owns the file read when given).
        private static int RunWimInfo(string? wimPath, ILogger log)
        {
            if (string.IsNullOrEmpty(wimPath) || IsBare(wimPath))
            {
                log.Error("--wim-info requires --wim <image> (bare flag refuses)");
                return 1;
            }
            Console.WriteLine(WimInfoReport.Get(wimPath, CreateWimRunner(), log).ToString());
            return 0;
        }

        // mount: read/write servicing mount + our marker (never
        // mount over a non-empty dir; marker reclaims only our mounts).
        private static int RunMount(string? wimPath, string? indexFlag, string? mountDir, ILogger log)
        {
            if (string.IsNullOrEmpty(wimPath) || IsBare(wimPath) || string.IsNullOrEmpty(mountDir) || IsBare(mountDir))
            {
                log.Error("--mount requires --wim <image> --index <N> --mount-dir <empty dir> (bare flag refuses)");
                return 1;
            }
            if (string.IsNullOrEmpty(indexFlag) || !int.TryParse(indexFlag, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var index) || index < 1)
            {
                log.Error("--mount requires --index <N> (positive image number, got: " + indexFlag + ")");
                return 1;
            }
            WimMount.Mount(wimPath, index, mountDir, CreateWimRunner(), log);
            return 0;
        }

        // unmount: exactly one of --commit/--discard (no silent
        // default — committing or throwing away servicing must be explicit).
        private static int RunUnmount(string? mountDir, bool commit, bool discard, ILogger log)
        {
            if (string.IsNullOrEmpty(mountDir) || IsBare(mountDir))
            {
                log.Error("--unmount requires --mount-dir <dir> (bare flag refuses)");
                return 1;
            }
            if (commit == discard)
            {
                log.Error("--unmount requires exactly one of --commit | --discard");
                return 1;
            }
            WimMount.Unmount(mountDir, commit, CreateWimRunner(), log);
            return 0;
        }

        // Install-without-USB flow: apply a WIM/ESD straight to a partition
        // + bcdboot, from the live OS or WinPE — no boot.wim needed. Index
        // rule mirrors --convert (single→default, multi→require). Refuses
        // the live-OS volume; /CheckIntegrity covers the WIM, not the write.
        private static int RunApply(string? wimPath, string? indexFlag, string? targetDir, string? espDrive, ILogger log)
        {
            if (string.IsNullOrEmpty(wimPath) || IsBare(wimPath) || string.IsNullOrEmpty(targetDir) || IsBare(targetDir))
            {
                log.Error("--apply requires --wim <image> --target <dir> (bare flag refuses)");
                return 1;
            }
            if (espDrive != null && IsBare(espDrive))
            {
                log.Error("--esp requires a drive letter (bare flag refuses)");
                return 1;
            }
            int? index = null;
            if (!string.IsNullOrEmpty(indexFlag))
            {
                if (!int.TryParse(indexFlag, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 1)
                {
                    log.Error("invalid --index (want a positive image number, got: " + indexFlag + ")");
                    return 1;
                }
                index = n;
            }
            IWimApplyBootRunner? boot = OperatingSystem.IsWindows() ? new BcdbootRunner(log, espDrive) : null;
            WimApply.Apply(wimPath, index, targetDir, CreateWimRunner(), log, boot);
            return 0;
        }

        private static int RunPrepareUniversal(string? windowsDir, List<string> drivers, string? nicDir, string? gpuDir, bool dryRun, bool trimResetBase, List<string> trimFeatures, List<string> trimPackages, bool trimNoHibernate, string? unattendFile, List<string> langPacks, string? regHive, string? regKey, string? regName, string? regType, string? regData, List<string> removeKbs, ILogger log)
        {
            if (string.IsNullOrEmpty(windowsDir) || !Directory.Exists(windowsDir))
            {
                log.Error("--prepare-universal requires --windows-dir <offline Windows dir> (got: " + windowsDir + ")");
                return 1;
            }
            // Registry edit needs all five parts or none (partial = refuse,
            // never guess the missing piece).
            var regParts = new[] { regHive, regKey, regName, regType, regData };
            if (regParts.Any(p => p != null) && regParts.Any(string.IsNullOrEmpty))
            {
                log.Error("--reg-hive/--reg-key/--reg-name/--reg-type/--reg-data are all required together (partial edit refuses)");
                return 1;
            }
            var rc = UniversalRestore.InjectStorageDrivers(new UniversalRestoreOptions(drivers.ToArray(), windowsDir, dryRun), new WindowsDismDriverInjector(log), log);
            if (rc != 0) return rc;
            rc = UniversalRestore.StageFirstBootDrivers(new FirstBootOptions(nicDir, gpuDir, windowsDir, dryRun), new FileFirstBootStager(), log);
            if (rc != 0) return rc;
            // Payload adds first (drivers above, then language packs), then
            // the answer file that may reference them.
            if (langPacks.Count > 0)
            {
                rc = OfflineServicing.AddLangPack(windowsDir, langPacks, new WindowsTrimRunner(), log, dryRun);
                if (rc != 0) return rc;
            }
            if (!string.IsNullOrEmpty(unattendFile))
            {
                rc = OfflineServicing.ApplyUnattend(windowsDir, unattendFile, new WindowsTrimRunner(), log, dryRun);
                if (rc != 0) return rc;
            }
            // footprint trim (REMOVAL — each op deletes something;
            // ResetBase is irreversible, stated again in flag help). Runs
            // after servicing so the base reset covers the injected drivers.
            // powercfg never runs live (that would hit the tech box): the
            // off switch is staged into SetupComplete.cmd for first boot.
            if (trimResetBase || trimFeatures.Count > 0 || trimPackages.Count > 0)
            {
                rc = OfflineTrim.Trim(new OfflineTrimOptions(windowsDir, trimResetBase, trimFeatures.ToArray(), trimPackages.ToArray(), false, dryRun), new WindowsTrimRunner(), log);
                if (rc != 0) return rc;
            }
            // KB removal after servicing (never the live OS — the guard
            // inside refuses %SystemRoot%).
            if (removeKbs.Count > 0)
            {
                rc = OfflineKb.RemoveKb(windowsDir, removeKbs, new WindowsTrimRunner(), log, dryRun);
                if (rc != 0) return rc;
            }
            // Registry tweaks last (config over content).
            if (regHive != null)
            {
                rc = OfflineRegistry.SetValue(regHive, regKey!, regName!, regType!, regData!, new WindowsRegistryRunner(), log, dryRun);
                if (rc != 0) return rc;
            }
            if (trimNoHibernate)
                return OfflineTrim.StageNoHibernate(windowsDir, dryRun, log);
            return 0;
        }

        // boot-mode half: GPT wants UEFI, MBR wants BIOS. Firmware is
        // explicit (no guessing the target box); layout is captured live.
        private static int RunCheckBootMode(string? diskArg, string? firmware, ILogger log)
        {
            if (string.IsNullOrEmpty(diskArg) || !int.TryParse(diskArg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var diskNumber) || diskNumber < 0)
            {
                log.Error("--check-boot-mode requires --disk <N> (non-negative disk number, got: " + diskArg + ")");
                return 1;
            }
            if (!string.Equals(firmware, "UEFI", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(firmware, "BIOS", StringComparison.OrdinalIgnoreCase))
            {
                log.Error("--check-boot-mode requires --firmware <UEFI|BIOS> (got: " + firmware + ")");
                return 1;
            }
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("--check-boot-mode needs Windows");
                return 1;
            }
            return UniversalRestore.CheckBootMode(PartitionTable.ReadDisk(diskNumber, log), firmware!, log);
        }

        // live-layout repair checks + diskpart/bcdboot
        // plan. Read-only (ApplyLayout/InstallBootloader only run inside
        // --restore-disk --repair-boot on the PE target) — safe on the
        // live box. Exit 1 names the blocker (ESP floor, MSR, style).
        private static int RunCheckRepair(string? diskArg, ILogger log)
        {
            if (string.IsNullOrEmpty(diskArg) || !int.TryParse(diskArg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var diskNumber) || diskNumber < 0)
            {
                log.Error("--check-repair requires --disk <N> (non-negative disk number, got: " + diskArg + ")");
                return 1;
            }
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("--check-repair needs Windows");
                return 1;
            }
            var layout = PartitionTable.ReadDisk(diskNumber, log);
            var blocked = BootRepairOrchestrator.CheckLayout(layout);
            if (blocked != null)
            {
                log.Error(blocked);
                return 1;
            }
            Console.WriteLine(BootRepairOrchestrator.Plan(layout, diskNumber).TrimEnd());
            log.Info("repair checks passed (plan above, nothing applied)");
            return 0;
        }

        private static bool HasPsQuote(string? s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (var ch in s)
                if (ch is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b' or '\0' or '\r' or '\n')
                    return true;
            return false;
        }

        private static bool TryParsePositiveInt(string? raw, int fallback, out int value)
        {
            value = fallback;
            return string.IsNullOrEmpty(raw)
                || (int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value) && value > 0);
        }

        // boot a VHDX in Hyper-V and poll the heartbeat
        // IC to healthy (first boot takes minutes — the runner polls every
        // 15s to the timeout). No vSwitch: the verify VM stays offline.
        private static int RunBootVerify(string? vhdx, string? vmName, string? timeoutFlag, string? memoryFlag, ILogger log, int generation = 0, bool checkFs = true)
        {
            if (string.IsNullOrEmpty(vhdx))
            {
                log.Error("--boot-verify requires --vhdx <path> (export one first)");
                return 1;
            }
            if (!TryParsePositiveInt(timeoutFlag, 300, out var timeout))
            {
                log.Error("--timeout-seconds must be a positive integer (got: " + timeoutFlag + ")");
                return 1;
            }
            if (!TryParsePositiveInt(memoryFlag, 2048, out var memoryMb))
            {
                log.Error("--memory-mb must be a positive integer (got: " + memoryFlag + ")");
                return 1;
            }
            if (HasPsQuote(vhdx) || HasPsQuote(vmName))
            {
                log.Error("--vhdx/--vm-name must not contain single quotes or control characters");
                return 1;
            }
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("--boot-verify needs Windows");
                return 1;
            }
            return BootVerifyOrchestrator.Verify(
                new BootVerifyOptions(vhdx, vmName ?? "corpus-bootverify", timeout, memoryMb, generation, checkFs),
                new WindowsHyperVRunner(log, timeout, memoryMb), log);
        }

        // Drive-letter-colon ("T:") images the live volume through VSS;
        // anything else is a file path for FileBlockSource.
    }
}
