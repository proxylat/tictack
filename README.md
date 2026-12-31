<div align="center">

<pre>
 _____ _     _____          _    
|_   _(_) __|_   _|_ _  ___| | __
  | | | |/ __|| |/ _` |/ __| |/ /
  | | | | (__ | | (_| | (__|   &lt; 
  |_| |_|\___||_|\__,_|\___|_|\_\
</pre>

**One-way file synchronization, system image backup, and third-party automations.**

Written in C#/.NET (NativeAOT-compiled), profiled and verified with Windows Performance Toolkit (WPT), `perf`, `valgrind`, eBPF (`bpftrace`), and `.NET` diagnostics.

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11.0-512bd4.svg)](https://dotnet.microsoft.com)
[![NativeAOT](https://img.shields.io/badge/NativeAOT-Windows%20%7C%20Linux-5c2d91.svg)](https://github.com/proxylat/tictack/releases)
[![TicTack Release](https://img.shields.io/github/v/release/proxylat/tictack?filter=tictack-v*&label=TicTack&color=brightgreen)](https://github.com/proxylat/tictack/releases)
[![Corpus Release](https://img.shields.io/github/v/release/proxylat/tictack?filter=corpus-v*&label=Corpus&color=brightgreen)](https://github.com/proxylat/tictack/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20%7C%20Linux-informational.svg)](https://proxylat.github.io/tictack/)
[![Docs](https://img.shields.io/badge/docs-proxylat.github.io%2Ftictack-blue.svg)](https://proxylat.github.io/tictack/)

</div>

---

## Why TicTack

The repository ships two dependency-light binaries — `TicTackSv` and `Corpus`:
1. **File synchronization (`TicTackSv`):** Runs as a Windows service, a `systemd` unit, or directly from the CLI. It watches your user folders and mirrors changes to a backup drive with version history and deletion archiving.
2. **Low-latency remote sync (`TicTackSv` `remote_sync:`):** Pulls live changes from remote machines or VMs over encrypted `TTRM` v1 TCP (TLS 1.3 + ML-DSA-87 + mutual PSK) with an OS-sandboxed `--remote-agent` and push change stream.
3. **Third-party automations (`TicTackSv` `jobs:` & `external_drives:`):** Puts your whole backup stack on autopilot — one engine schedules, sandboxes, and monitors tools like `Corpus.exe`, `restic`, and `rclone`, so local mirroring, disk imaging, and offsite cloud backups run themselves.
4. **System image and volume backup (`Corpus.exe`):** A standalone Windows 10/11 tool that captures complete images of live drives and full disks while the system is running. It saves backups in a space-saving format that removes duplicate data, with support for full, incremental, and differential backups, integrity checks, pluggable encryption, and read-only network access. It parses NTFS `$ATTRIBUTE_LIST` extensions safely (never zeroing `$INDEX_ALLOCATION` directory B-trees), isolates per-record exclusion faults, skips BitLocker arming on EFI System Partitions, and preserves delta deduplication entries across full and fast captures. It exports to VHDX, WIM/ESD, and single-pass VMDK/OVF/OVA (1x peak disk) with unified `--compress` flags. For recovery, it restores systems onto blank or smaller drives, isolates UEFI `bcdboot` writes via `--apply --esp <S:>` (`/c /nofirmwaresync`), and test-boots backups in Hyper-V.

I built it because I could not find a tool that stayed idle when it had nothing to do while still matching the safety guards and feature set of closed-source backup suites.

## Design goals

- **Zero-CPU idle and flexible sync timing:** Mirror changes in real time, after a debounce delay, on a polling interval, or as a one-shot CLI run. Between file events, the service waits on OS notifications at 0% CPU.
- **Continuous Data Protection:** Live file changes mirror after your configured delay. Intra-root moves replay in place on the destination without entering `.archive`. Overwritten files (including atomic-save renames over existing targets) rotate into `.versions` with automatic per-overwrite GFS pruning, while `.archive` holds only deleted files (pruned manually or via scheduled `jobs:` with `--archive-forget`). Both folders support independent Grandfather-Father-Son (GFS) retention (`keep_daily`, `keep_weekly`, `keep_monthly`, `keep_yearly`, `keep_last`, `keep_within`, `--clean-all`) and `.pin` locks.
- **Crash consistency, sparse preservation, and power-loss recovery:** Existing backup files are never overwritten in place. New data streams to a temporary file beside the target, flushes to physical disk (`FlushFileBuffers` / `fsync`, purging poisoned temps on `EIO`), swaps in atomically (`MoveFileExW` with `MOVEFILE_WRITE_THROUGH` on Windows, with `FileRenameInfoEx` POSIX-semantics fallback when a reader holds the target open with `FILE_SHARE_DELETE`, or `rename` on Linux), and syncs every newly created ancestor directory—sharing the same barrier across copies, `.versions`, `.archive`, move replay, and `PowerGuard` recovery. Thin-provisioned virtual machine disks (sparse files) copy only their allocated data blocks without inflating to their full virtual size, and interrupted large transfers resume from where they stopped.
- **Fail fast, fail loud, and circuit-break anomalies:** A pre-read check catches file lock and permission failures before copying begins. Pre-flight disk fit checks verify the entire backup fits on the destination drive, and passive local network checks verify routing, link health, packet error deltas, and local gateway latency before cloud jobs start. Mass-deletion holds and sliding-window churn circuit-breakers pause ransomware-like spikes during a cooling-off period and write warning files to your Desktop.
- **Sandboxed third-party automations and low-latency remote sync:** Your automations (`restic`, `rclone`, `Corpus`) run inside OS process sandboxes (Windows JobObjects that block UI popups and terminate orphan child processes on timeout, or profileless Windows AppContainer via `sandbox_level: appcontainer`). On Windows, `service\win\build-service.bat --program-files` optionally deploys the service to `%ProgramFiles%\TicTack` with `SYSTEM`/`Administrators`-only NTFS ACLs (`icacls`) and stripped first-boot privileges (`sc privs`). Built-in remote LAN and VM transfers run over authenticated TCP inside a Low-Integrity, restricted, or Windows AppContainer token locked to the destination folder.
- **Built to protect SSD lifespan without sacrificing safety:** When nothing changes, TicTack writes zero bytes to disk—there are no background heartbeat timers or constant state flushes. During bursts of edits, tracking updates are grouped into single crash-safe writes, the local state journal stays bounded and shrinks automatically when idle, and a small on-demand memory cache keeps large libraries fast without thrashing your drive.

## Requirements and feature-specific dependencies

### Core requirements (always required)
- **Operating system:** **Windows 10/11** (`TicTackSv` service or CLI) or **Linux** (`systemd` for service mode, `inotify` for default folder watching, or CLI).
- **Build and runtime:** .NET 11 SDK (or published self-contained / NativeAOT binary). Five runtime NuGet packages: `YamlDotNet 18.1.2`, `Microsoft.Data.Sqlite 11.0.1`, `System.ServiceProcess.ServiceController 11.0.1`, `System.Diagnostics.EventLog 11.0.1`, and (Corpus only) `LTRData.DiscUtils.Vhdx 1.0.90`. (`Meziantou.Analyzer 3.0.259` is dev-only.)

### Feature-specific OS services, drivers, and tools (only required when using the feature)

| Feature | Platform | Underlying OS Services, Drivers & Binaries |
|---|---|---|
| **Live Volume / Disk Imaging (`Corpus`) & Locked-File VSS (`sync.file_access: vss`)** | Windows 10/11 (Admin / `LocalSystem`) | **Services:** `VSS` (Volume Shadow Copy), `EventSystem` (COM+ Event System), `swprv` (Software Shadow Copy Provider, must not be disabled).<br>**Kernel drivers:** `volsnap` (shadow copy driver), `volmgr` / `volmgrx` (Volume Manager / Dynamic Volume Manager).<br>**Inbox DLL / CLI:** `vssapi.dll` (supported on both JIT and NativeAOT), `vssadmin.exe` (writer diagnostics). Checked by `Corpus.exe --validate`. |
| **NTFS USN Journal Monitoring (`monitor.type: usn` & Corpus incremental USN)** | Windows 10/11 (Admin / `LocalSystem`) | NTFS volume + Administrator / `LocalSystem` privileges (falls back to standard folder watcher when unprivileged). |
| **BitLocker Volume Imaging (`Corpus` on encrypted drives)** | Windows 10/11 (Admin) | **Service & driver:** `BDESVC` (BitLocker Drive Encryption Service) and `fvevol` (BitLocker Filter Driver).<br>**Inbox CLI:** `manage-bde.exe` (suspends and resumes protection across the VSS freeze window; skips EFI System Partitions and validates `DriveLetter` / `\\?\Volume{guid}\` CIM filters). |
| **OS Notifications (`os_notifications`)** | Windows 10/11 | **Service:** `WpnService` / `WpnUserService` (Windows Push Notifications for Action Center Toasts; falls back to `WTSSendMessageW` when stopped or in Session 0). |
| **WIM / ESD / Bare-Metal Restore & Recovery Media (`Corpus` optional verbs)** | Windows 10/11 (or Linux with `wimlib`) | `dism.exe` (inbox) or `wimlib-imagex` (WIM/ESD capture, mount, and servicing); `diskpart.exe` and `bcdboot.exe` (inbox, for `--restore-disk` and `--repair-boot`); Windows ADK `oscdimg.exe` (only for `--build-media`); Hyper-V PowerShell module (only for `--optimize-vhd` and `--boot-verify`). |
| **Local Network Stability Check (`net_check: true` on `jobs:`)** | Windows 10/11 & Linux | Windows: in-box `.NET NetworkInformation` APIs. Linux: `/proc/net/route`, `/proc/net/dev`, `/sys/class/net`, and `ping` (when `net_check_icmp: true`). |
| **Third-Party Automations (`jobs:` & `external_drives:`)** | Windows 10/11 & Linux | Any external CLI tool invoked by your automations (`restic`, `rclone`, `rsync`, `age`, `Corpus.exe`). Register user-installed tools on the service `PATH` once via `service\win\add-tool-env.bat <tool>` or `sudo service/linux/add-tool-env.sh <tool>`. |
| **Windows Event Log (`TicTackSv` & `Corpus` alerts)** | Windows 10/11 | **Service:** `EventLog` (Windows Event Log). Recommended so `Warn` and `Error` entries appear in Event Viewer under sources `TicTackSv` and `Corpus`; degrades gracefully to `tictack.log` / `corpus.log` if stopped. |

### JIT vs. NativeAOT (`--aot`)

- **TicTack (`TicTackSv`) & Corpus (`Corpus.exe`):** Both support `--aot` (including VSS via `[GeneratedComInterface]` + `[LibraryImport]` + `StrategyBasedComWrappers`). Keep `e_sqlite3.dll` next to the AOT binary.
- **Diagnostics & build:** `TicTackSv` NativeAOT supports `dotnet-counters` and `dotnet-trace` (via `<EventSourceSupport>true</EventSourceSupport>` in `src/Properties/PublishProfiles/Aot.pubxml`; Corpus `Aot.pubxml` does not enable it). `dotnet-gcdump` and SOS heap walks require JIT (use ETW/PerfView, `cdb.exe`, `perf`, `bpftrace`, or `valgrind` for AOT). NativeAOT must be compiled on the target OS (MSVC on Windows, `clang` + `zlib` on Linux).

## Limitations

- **No macOS support for now:** TicTack targets Windows 10/11 and Linux. There is no macOS service, watcher, or snapshot integration yet.
- **Corpus is Windows-only for now:** Corpus depends on Windows VSS (`vssapi.dll`), direct NTFS `$MFT`, `$Bitmap`, and USN parsing, and VHDX/WIM APIs. TicTack file sync and third-party automations run on both Windows 10/11 and Linux.
- **One-way authority:** TicTack mirrors source to destination; it does not perform bidirectional merge conflict resolution.
- **No `%VAR%` or `~` expansion in config paths:** Because services run as `LocalSystem` or `root`, environment variables would resolve to the wrong profile. Use full paths (`C:\Users\Alice\Desktop`, `/home/alice/Pictures`) or Windows `[VolumeLabel]` syntax.

## Pre-built Releases & Package Managers

Pre-built NativeAOT packages are published independently on [GitHub Releases](https://github.com/proxylat/tictack/releases) with `SHA256SUMS.txt` and GitHub build provenance attestations: **TicTack** (`tictack-v*` tags: Windows installer + portable `.zip`, Linux portable `.tar.gz` / `.deb` / `.rpm` / Arch `.pkg.tar.zst` / detached `.dbg`) and **Corpus** (`corpus-v*` tags: Windows portable `.zip`).

- **Scoop (Windows):** `scoop bucket add tictack https://github.com/proxylat/tictack && scoop install tictack`
- **WinGet (Windows):** manifests live in `packaging/winget/` (`Proxylat.TicTack`).

## Documentation

Live site: **https://proxylat.github.io/tictack/**

- [Overview](https://proxylat.github.io/tictack/index.html#page-overview) · [Requirements & constraints](https://proxylat.github.io/tictack/index.html#page-requirements) · [Quickstart](https://proxylat.github.io/tictack/index.html#page-setup) · [CLI (TicTack)](https://proxylat.github.io/tictack/index.html#page-cli) · [YAML (TicTack)](https://proxylat.github.io/tictack/index.html#page-configuration) · [Remote sync](https://proxylat.github.io/tictack/index.html#page-remote) · [Third-party automations](https://proxylat.github.io/tictack/index.html#page-jobs) · [Corpus (Architecture)](https://proxylat.github.io/tictack/index.html#page-corpus) · [CLI (Corpus)](https://proxylat.github.io/tictack/index.html#page-corpus-cli) · [YAML (Corpus)](https://proxylat.github.io/tictack/index.html#page-corpus-yaml) · [Profiling & Security](https://proxylat.github.io/tictack/index.html#page-diagnostics)

## License

Licensed under [MIT](LICENSE).
