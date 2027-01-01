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
        private static IBlockSource OpenSource(string volume, ILogger log, bool useUnbuffered = true, CorpusConfig? cfg = null) =>
            volume.Length == 2 && volume[1] == ':' && char.IsAsciiLetter(volume[0])
                ? new VssBlockSource(
                    volume,
                    log,
                    useUnbuffered,
                    strictWriters: cfg?.StrictVssWriters ?? true,
                    preFreeze: string.IsNullOrWhiteSpace(cfg?.PreFreeze) ? null : () => RunFreezeHook(cfg!.PreFreeze, "pre_freeze", log, throwOnFail: true),
                    postThaw: string.IsNullOrWhiteSpace(cfg?.PostThaw) ? null : () => RunFreezeHook(cfg!.PostThaw, "post_thaw", log, throwOnFail: false))
                : new FileBlockSource(volume, useUnbuffered);

        private static void RunFreezeHook(string command, string phase, ILogger log, bool throwOnFail)
        {
            log.Info($"consistency hook ({phase}): {command}");
            var (exitCode, _, stderr, timedOut) = ProcessRunner.RunAsync(
                command, Path.GetTempPath(), redirect: true, timeoutMs: 300_000).GetAwaiter().GetResult();
            if (timedOut || exitCode != 0)
            {
                var msg = timedOut
                    ? $"{phase} hook timed out after 5 minutes"
                    : $"{phase} hook exited with code {exitCode}: {stderr.Trim()}";
                if (throwOnFail) throw new InvalidOperationException(msg);
                log.Warn(msg);
            }
        }

        private static int RunConsistencyGroup(
            CorpusConfig cfg, string volumesArg, string name,
            List<string> cliExcludes, ILogger log, bool useUnbuffered, bool skipIfUnchanged)
        {
            var volumes = volumesArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (volumes.Length == 0)
            {
                log.Error("--volumes requires at least one drive (e.g. C:,D:)");
                return 1;
            }
            var groupId = Guid.NewGuid().ToString("N");
            var scopes = new List<BitLockerCaptureScope>(volumes.Length);
            try
            {
                foreach (var v in volumes)
                    scopes.Add(BitLockerCaptureScope.Arm(v, ManageBdeBitLocker.Instance, log));
                Action? pre = string.IsNullOrWhiteSpace(cfg.PreFreeze) ? null : () => RunFreezeHook(cfg.PreFreeze, "pre_freeze", log, throwOnFail: true);
                Action? post = string.IsNullOrWhiteSpace(cfg.PostThaw) ? null : () => RunFreezeHook(cfg.PostThaw, "post_thaw", log, throwOnFail: false);
                using var set = VssSnapshotSet.Create(volumes, log, null, cfg.StrictVssWriters, pre, post);
                using var lifetime = new DiskCaptureLifetime(set, scopes, volumes);
                var key = ChunkId.EnsureKey(cfg.StorePath);
                using var store = CreateStore(cfg, log);
                for (int i = 0; i < volumes.Length; i++)
                {
                    var vol = volumes[i];
                    using var src = new DiskSnapshotSource(lifetime, vol, set.DeviceFor(vol), scopes[i], useUnbuffered);
                    var excl = ResolveImageExclusions(cfg, src, vol, cliExcludes, log);
                    var snapName = $"{name}-{vol.TrimEnd(':', '\\')}";
                    var m = excl == null
                        ? store.ImageFast(src, snapName, skipIfUnchanged: skipIfUnchanged)
                        : store.ImageFast(src, snapName, new ImageOptions(Exclusions: excl), skipIfUnchanged);
                    m.ConsistencyGroupId = groupId;
                    ManifestStore.Save(Path.Combine(cfg.StorePath, "manifests"), m, key, preserveCreatedUtc: true);
                    log.Info($"consistency-group {groupId}: {m.Generation:D6}-{m.Name} ({m.Chunks.Count} chunks)");
                }
                set.Complete();
                return 0;
            }
            catch
            {
                foreach (var s in scopes) { try { s.Dispose(); } catch { } }
                throw;
            }
        }

        private static string? ProbeVolume(string? volume, ILogger log)
        {
            if (string.IsNullOrEmpty(volume))
            {
                log.Error("needs --volume <drive, e.g. T:>");
                return null;
            }
            return volume;
        }

        private static int VssList(string baseDir)
        {
            if (!OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("--vss-list needs Windows");
                return 1;
            }
            var r = ProcessRunner.RunAsync("vssadmin list writers", baseDir, true).GetAwaiter().GetResult();
            Console.WriteLine(r.Stdout);
            if (r.TimedOut) Console.Error.WriteLine("vssadmin timed out");
            if (!string.IsNullOrEmpty(r.Stderr)) Console.Error.WriteLine(r.Stderr);
            return r.TimedOut ? 1 : r.ExitCode;
        }

        private static int RunProbe(string verb, string volume, ILogger log)
        {
            switch (verb)
            {
                case "vss-snap":
                    using (var s = VssSnapshot.Create(volume, log))
                        log.Info("device: " + s.DeviceObject);
                    return 0;
                case "vss-read": return ProbeVssRead(volume, log);
                case "vss-dump": return ProbeVssDump(volume, log);
                case "bitmap-stats": return ProbeBitmapStats(volume, log);
                default: return 1;
            }
        }

        private static int ProbeVssRead(string volume, ILogger log)
        {
            using var s = VssSnapshot.Create(volume, log);
            var dev = s.DeviceObject.TrimEnd('\\');
            using var raw = new FileStream(dev, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var fs = new VssReadStream(raw, VssBlockSource.DeviceLength(volume, dev), () => { });
            var buf = new byte[64 * 1024];
            var filled = 0;
            int n;
            while (filled < buf.Length && (n = fs.Read(buf, filled, buf.Length - filled)) > 0)
                filled += n;
            log.Info($"read {filled} bytes: sha256={Convert.ToHexString(SHA256.HashData(buf.AsSpan(0, filled)))} head={Convert.ToHexString(buf, 0, Math.Min(8, filled))}");
            return 0;
        }

        private static int ProbeVssDump(string volume, ILogger log)
        {
            using var s = VssSnapshot.Create(volume, log);
            var dev = s.DeviceObject.TrimEnd('\\');
            var vlen = VssBlockSource.DeviceLength(volume, dev);
            string h1, h2;
            using (var raw = new FileStream(dev, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var fs = new VssReadStream(raw, vlen, () => { }))
                h1 = HashStream(fs);
            using (var raw = new FileStream(dev, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var fs = new VssReadStream(raw, vlen, () => { }))
                h2 = HashStream(fs);
            log.Info($"vss-dump {volume} pass1={h1} pass2={h2} stable={h1 == h2}");
            return 0;
        }

        private static int ProbeBitmapStats(string volume, ILogger log)
        {
            using var s = VssSnapshot.Create(volume, log);
            var bpc = VolumeBitmap.BytesPerCluster(volume + "\\");
            var total = VolumeBitmap.TotalBytes(volume + "\\");
            var runs = VolumeBitmap.ReadRuns(s.DeviceObject.TrimEnd('\\'), total / bpc);
            long used = 0;
            foreach (var r in runs) used += r.Count;
            log.Info($"{volume} {used}/{total / bpc} clusters used ({used * bpc}/{total} bytes) in {runs.Count} runs");
            for (var i = 0; i < Math.Min(5, runs.Count); i++)
                log.Info($"  run {i}: LCN {runs[i].Start} +{runs[i].Count}");
            return 0;
        }

        // Runs dump for harness-side masked compares. --volume gives geometry
        // (identical on live root and its shadows); --device reads an existing
        // frozen device instead of snapshotting (zero skew vs a hashed shadow).
        private static int RunBitmapDump(string? volume, string? device, string? outPath, ILogger log)
        {
            if (string.IsNullOrEmpty(outPath))
            {
                log.Error("--bitmap-dump requires --out <path>");
                return 1;
            }
            var vol = ProbeVolume(volume, log);
            if (vol == null) return 1;
            var bpc = VolumeBitmap.BytesPerCluster(vol + "\\");
            var total = VolumeBitmap.TotalBytes(vol + "\\");
            IReadOnlyList<(long Start, long Count)> runs;
            if (!string.IsNullOrEmpty(device))
            {
                runs = VolumeBitmap.ReadRuns(device, total / bpc);
            }
            else
            {
                using var s = VssSnapshot.Create(vol, log);
                runs = VolumeBitmap.ReadRuns(s.DeviceObject.TrimEnd('\\'), total / bpc);
            }
            VolumeBitmap.WriteRuns(outPath, bpc, total / bpc, runs);
            log.Info($"bitmap-dump {vol}: {runs.Count} runs -> {outPath}");
            return 0;
        }

        private static string HashStream(Stream s)
        {
            using var sha = SHA256.Create();
            var buf = new byte[1024 * 1024];
            int n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0)
                sha.TransformBlock(buf, 0, n, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(sha.Hash!);
        }

        private static bool TrySnapshot(string? arg, ILogger log, out int generation)
        {
            generation = 0;
            if (string.IsNullOrEmpty(arg) || !int.TryParse(arg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out generation) || generation <= 0)
            {
                log.Error("invalid --snapshot (want a positive generation number, got: " + arg + ")");
                return false;
            }
            return true;
        }

        private static bool TryParent(string? arg, ILogger log, out int generation)
        {
            generation = 0;
            if (string.IsNullOrEmpty(arg) || !int.TryParse(arg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out generation) || generation <= 0)
            {
                log.Error("invalid --parent (want a positive generation number, got: " + arg + ")");
                return false;
            }
            return true;
        }

        static void PrintVersion()
        {
            var asm = Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            Console.WriteLine("Corpus " + (info ?? asm.GetName().Version?.ToString() ?? "unknown"));
        }

        private static readonly string[] HelpLines =
        {
            "Corpus — system imaging",
            "",
            "  --image --volume <path|X:> --name <snap> [--differential] [--verify-blocks]  Fast landing capture (default, always full; run --gc/optimize to fold)",
            "      --inline [--incremental | --parent <gen>] [--full]   Classic packed capture instead of landing",
            "  --image --volumes <C:,D:> --name <snap>   Atomic multi-volume VSS consistency group capture",
            "  --image --disk <N> --name <snap> [--incremental | --parent <layoutGen>] [--full]  Image every non-skipped partition of PhysicalDriveN (elevated Windows)",
            "  --export --snapshot <gen> --out <path> [--zstd] [--compress none|fast|max]  Export a snapshot to a file",
            "  --export-vhdx (--snapshot <gen> | --layout <gen>) --out <path> [--zstd] [--compress none|fast|max]  Export a snapshot or layout to dynamic VHDX",
            "  --export-vmdk (--snapshot <gen> | --layout <gen>) --out <file.vmdk> [--skip-recovery] [--zstd] [--compress none|fast|max]  Export to streamOptimized VMDK",
            "  --export-ovf (--snapshot <gen> | --layout <gen>) --out <file.ovf|dir> [--skip-recovery] [--zstd] [--compress none|fast|max]  Export to OVF + VMDK + SHA-256 .mf",
            "  --export-ova (--snapshot <gen> | --layout <gen>) --out <file.ova> [--skip-recovery] [--zstd] [--compress none|fast|max]  Export to single-pass OVA (UEFI/GPT with --layout)",
            "  --image (--disk <N> | --volume <X:>) --to-vmdk|--to-ovf|--to-ova <path> [--skip-recovery] [--only-volumes C:] [--partitions 1,3] [--exclude <p>]... [--zstd] [--compress none|fast|max]  Direct storeless VMDK/OVF/OVA export (bypasses chunk store)",
            "      OVF/OVA flags: [--hw-version vmx-22] [--vmdk-hw-version 14] [--guest-os <id>] [--guest-os-id <n>] [--controller auto|nvme|ahci|sata|scsi|lsisas|pvscsi|pscsi]",
            "                     [--pvscsi|--pscsi|--nvme|--ahci|--sata|--scsi|--lsisas] [--target-vm vmware|vbox | --vbox] [--uefi|--bios] [--cpus <N>] [--ram-mb <MB>] [--vram-mb <MB>]",
            "                     [--net nat|bridged|hostonly|none] [--nic e1000e|vmxnet3] [--sound|--no-sound] [--sound-dev <dev>] [--sound-autodetect|--no-sound-autodetect]",
            "                     [--usb|--no-usb] [--vbox-usb|--no-vbox-usb] [--svga-autodetect|--no-svga-autodetect] [--3d|--no-3d] [--tpm|--no-tpm] [--secure-boot|--no-secure-boot]",
            "                     [--tools-synctime|--no-tools-synctime] [--vbox-vmw-config|--no-vbox-vmw-config]",
            "      --clone-from <base.vhdx>  Reflink export: clone base (gen N-1 contents) + overwrite dirty ranges only (same-volume COW, else plain-copy WRN)",
            "  --image --volume <path|X:> --to-vhdx <file|dir> [--zstd] [--compress none|fast|max] [--vhdx-writer <discutils|virtdisk>]  Single-file VHDX backup, no store (writer flag is temporary: A/B spike, loser deleted same day)",
            "      --skip-if-unchanged  Exit 0 with no new gen when the source matches the latest snapshot (volume+disk; --full wins; storeless --to-* refuses)",
            "      --buffered-io  Opt out of unbuffered (O_DIRECT/NO_BUFFERING) extent reads for weird drivers (bulk capture only)",
            "      --parent <base.vhdx>  Differencing child holding dirty-vs-parent chunks only (depth 1, parent immutable while the child lives; no --exclude)",
            "  --image --volume <X:> --to-wim <file|dir> [--compress none|fast|max] | --to-esd <file|dir> [--compress recovery]  Single-file WIM/ESD via inbox DISM from the VSS snapshot (Windows, elevated)",
            "  Imaging requires: VSS + EventSystem services and volsnap driver running, swprv service enabled ('corpus --validate' reports them)",
            "      --to-wim <base.wim> --append  New image index in an existing WIM (gen = count+1; ESD/solid and --compress refused)",
            "  --retry-lock <90|10m|2h>  Wait up to the duration for a contended store lock (writers: image/gc/optimize-to-fit; default fails loud naming the holder)",
            "  --optimize-to-fit [--bytes N]  Compact the chunk store in place (+ prune oldest gens to N bytes via GC)",
            "  --extract --snapshot <gen> --paths <a,b> --out <dir>  Pull files/folders out of a snapshot (no ADS/ACL/EFS — WRN names path+reason each)",
            "  --vss-list                   Relay 'vssadmin list writers' (Windows)",
            "  --vss-snap --volume <X:>     Create+delete a VSS snapshot probe (Windows, elevated)",
            "  --vss-read --volume <X:>     Read a 64 KiB extent via snapshot probe (Windows, elevated)",
            "  --vss-dump --volume <X:>     Hash one snapshot twice (read-stability probe)",
            "  --bitmap-stats --volume <X:> Used-cluster stats over a snapshot (Windows, elevated)",
            "  --bitmap-dump --volume <X:> [--device <dev>] --out <file>  Dump allocated runs (Windows, elevated)",
            "  --verify --snapshot <gen> [--chain]              Verify a snapshot (exit 1 on failure; --chain also walks parent links to genesis, a gap fails loud even if the target alone verifies)",
            "  --deep-verify --snapshot <gen>                   Re-read deep_verify_percent of chunks from packs, hash-compare (exit 1 on mismatch; percent 0 = no-op)",
            "  --mount-snapshot --snapshot <gen> [--stream [--port <N>]]  Materialize a snapshot read-only under temp or serve WebDAV (Ctrl+C to unmount)",
            "  --serve-nbd --snapshot <gen> [--port <N>]                  Serve a snapshot read-only over loopback NBD (Ctrl+C to stop)",
            "  --list-snapshots                     List snapshots (\"gen name\" lines)",
            "  --gc [--dry-run | --confirm] [--keep-daily N] [--keep-weekly N] [--keep-monthly N] [--keep-yearly N]",
            "      Garbage-collect pruned snapshots (manual; --service runs this on schedule)",
            "      retention: keep_last/keep_within_days/keep_daily/keep_weekly/keep_monthly/keep_yearly/pin from config; exports outside the store are untouched",
            "      retention pool is shared between volume and disk snapshots (use two stores for isolation)",
            "  --service                              Run scheduled GC (gc_daily_at) + landing optimize (optimize_every) until Ctrl+C",
            "  --locate-winre                         Print winre.wim source+path (reagentc/known-path/partition-scan; exit 1 when absent)",
            "  --restore-disk ... --repair-boot       Recreate layout + reinstall bootloader after restore (default: print manual steps)",
            "  --prepare-universal --windows-dir <offline> --driver <dir>... [--nic-dir <d>] [--gpu-dir <d>] [--dry-run]",
            "      Offline storage-driver inject (DISM) + NIC/GPU first-boot staging into a restored tree",
            "      [--trim-resetbase] [--trim-disable-feature <name>]... [--trim-remove-package <id>]... [--trim-no-hibernate]",
            "      Footprint trim = REMOVAL (ResetBase is irreversible; feature/package lists are caller-named, never builtin; hibernate stages to SetupComplete.cmd for first boot)",
            "      [--unattend <file>] [--lang-pack <cab>]... [--remove-kb <KB|identity-fragment>]... [--reg-hive <f> --reg-key <k> --reg-name <n> --reg-type <t> --reg-data <d>]",
            "      Servicing order: drivers, first-boot staging, lang packs, unattend, trim, KB removal, registry; KB guard refuses the live OS",
            "  --convert --wim <src> --to <dest> [--index N] [--compress none|fast|max|recovery]  Convert WIM<->ESD or re-export single-index (.esd implies recovery; multi-image source requires --index)",
            "  --merge-swm --swm <first.swm> --to <dest.wim>  Reunite a split set (join needs ALL parts)",
            "  --wim-info --wim <image>  Human-readable dossier: indexes, sizes, languages",
            "  --mount --wim <image> --index <N> --mount-dir <empty dir>  Read/write servicing mount (our marker; never over non-empty dir)",
            "  --unmount --mount-dir <dir> --commit | --discard  Commit or throw away servicing (exactly one; foreign mounts refused)",
            "  --apply --wim <image> [--index N] --target <D:> [--esp <S:>]  Apply image to partition + bcdboot, no WinPE boot needed (with --esp, writes target store isolated via /c /nofirmwaresync; without --esp, preserves host default via /d /addlast; refuses live-OS volume)",
            "  --image --volume <X:> --to-wim <file|dir> --split-swm <sizeMb>  Split the WIM into FAT32-sized .swm parts (DISM on Windows, wimlib on Linux; Corpus policy: no ESD split)",
            "  --optimize-wim --wim <file> [--recompress] [--compress none|fast|max|recovery]  Dedupe (+ optional recompress) a WIM in place via wimlib optimize (--compress implies --recompress; Windows refuses naming wimlib)",
            "  --compress none|fast|max  For --to-vhdx/--to-vmdk/--to-ovf/--to-ova/--export*: controls .zst sidecar (none=off, fast=zstd 1, max=zstd 9; --zstd uses config level)",
            "  --image --volume <path|X:> --to-vhdx <file|dir> [--optimize-vhd]  Compact the VHDX post-verify via Optimize-VHD Mode Full (Windows Hyper-V module; refuses differencing children)",
            "  --record-compact --snapshot <gen> [--windows-dir <offline>]  Record Compact OS state beside the snapshot manifest (record-only; Windows queries live)",
            "  --check-boot-mode --disk <N> --firmware <UEFI|BIOS>  Refuse GPT-on-BIOS / MBR-on-UEFI with the conversion path",
            "  --check-repair --disk <N>  Live-layout repair checks + diskpart/bcdboot plan (read-only, exit 1 names the blocker)",
            "  --boot-verify --vhdx <path> [--vm-name <n>] [--timeout-seconds <s>] [--memory-mb <mb>] [--generation <1|2>] [--skip-fs-check]  Boot a VHDX in Hyper-V, poll heartbeat to healthy (defaults 300s, 2048MB; auto-detects Gen 1/2; runs pre-boot chkdsk unless --skip-fs-check)",
            "  --build-media --staging-dir <dir> | --usb <drive> | --iso <file>  Build WinPE recovery media (exactly one sink)",
            "      [--adk <dir>] [--include-store <store>] [--db <db>] [--driver <infdir>]... [--initialize]",
            "      [--payload <dir>]  Skip re-publish (ADK box without the SDK: publish dir)",
            "  --list-disks                           List physical disks (Windows; empty on Linux)",
            "  --list-volumes                         List ready volumes (\"name filesystem bytes\" lines)",
            "  --disk-layout --disk <N>  Print DiskLayout JSON to stdout, capture nothing (Windows, elevated)",
            "  --restore-disk --layout <D> --target <disk#|\\\\.\\PhysicalDriveN|file> [--store <p>] [--index <p>]",
            "      --confirm-type <TOKEN> [--allow-boot-disk] [--skip-verify] [--dry-run] [--partitions <1,3,4>] [--shrink-to-fit]  Restore every non-skipped extent at its recorded offset",
            "      --partitions restores a subset (MSR auto-included, structural); target may be smaller than the source disk",
            "  --restore --snapshot <gen> --target <disk#|\\\\.\\PhysicalDriveN|file> [--store <p>] [--index <p>]",
            "      --confirm-type <TOKEN> [--allow-boot-disk] [--skip-verify] [--dry-run]  Restore a snapshot",
            "  --copy --from <store> --to <store> (--snapshot <gen> | --chain <gen>) [--chain]  Copy one snapshot, missing packs only (--chain includes ancestors)",
            "  --sync --from <store> --to <store>  Copy every snapshot the dest lacks, missing packs only (same id.key, or an empty dest)",
            "  --exclude <path|pattern>  (repeatable, volume captures only) merged over config exclude, recorded in the manifest ($LogFile never excludable)",
            "  --validate             Check config_corpus.yaml and exit",
            "  --config <path>        Config file (default: config_corpus.yaml beside the exe)",
            "  --version              Print version and exit",
            "  --help                 This text",
            "",
            "  incrementals reuse the parent's clean chunks without re-reading; any doubt → full re-image",
            "  per-pack encryption is an external shell hook (encrypt: in config), never builtin crypto",
            "  restore streams chunk-by-chunk, then re-reads the whole target to verify:",
            "    wall time is ~2x sequential device speed; --confirm-type is required always",
            "    (even --dry-run); a refused run names the want-TOKEN to re-run with",
        };

        static void PrintHelp()
        {
            foreach (var line in HelpLines)
                Console.WriteLine(line);
        }
    }
}
