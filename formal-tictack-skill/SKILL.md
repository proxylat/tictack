---
name: verify-tictack
description: Formally verify TicTackSv and Corpus in an isolated .verify-out/ harness — config validation, sync/durability, versioning/GFS, deferred holds/churn, TTRM remote sync, scheduler/net-check, Corpus store lifecycle, and disk/CPU/I/O churn.
---

# verify-tictack

Drive `TicTackSv` and `Corpus` end-to-end inside an isolated `$VROOT`
directory. Cross-platform checks run on Linux and Windows; VSS, USN, JobObject,
AppContainer, and Hyper-V checks require Windows 10/11 (Admin when noted).

## Scope

- Binaries / projects:
  - `src/TicTack.csproj` -> `TicTackSv` (`TicTackSv.exe` on Windows, `TicTackSv` on Linux; `Version=2.4.0`, `net11.0-windows`, `EventSourceSupport=true` in `src/Properties/PublishProfiles/Aot.pubxml`).
  - `corpus/Corpus.csproj` -> `Corpus` (`Corpus.exe`; `Version=2.4.0`, links 12 shared `src/*.cs` files).
  - Tests: `tests/TicTack.Tests.csproj` (`CrashWorker` reference; traits `Category=Windows`, `Category=Perf`), `corpus/tests/Corpus.Tests.csproj` (`Category=Perf`), `fuzz/TicTack.Fuzz.csproj`, `perf/tests/test_perf_pipeline.py`.
- Alerts guard: set `TICTACK_DISABLE_ALERTS=1` during automated runs so desktop
  toasts/prompts never block headless verification.

## Isolation & Doctor

Never write to `/tmp`, real user backup folders, or installed Windows services.

```bash
REPO="$(git rev-parse --show-toplevel)"
VROOT="$REPO/.verify-out"
mkdir -p "$VROOT"

dotnet --info | head -n 20
dotnet build "$REPO/src/TicTack.csproj" -c Release --locked-mode
dotnet build "$REPO/corpus/Corpus.csproj" -c Release --locked-mode
```

Fail fast if `dotnet` is missing, build emits warnings (`TreatWarningsAsErrors=true`),
or `$VROOT` resolves outside the repository.

## Drive

```bash
export TICTACK_DISABLE_ALERTS=1
TT_BIN="${TICTACK_BIN:-$REPO/src/bin/Release/net11.0-windows/TicTackSv}"
[ -x "$TT_BIN" ] || TT_BIN="$REPO/src/bin/Release/net11.0-windows/linux-x64/TicTackSv"
"$TT_BIN" --version
"$TT_BIN" --help > "$VROOT/tictack-help.log"
```

Note: `--once`, `--rebuild`, and `--external-drives` exit `0` even on per-file
or per-drive errors — always assert on log output and destination state, not
exit code alone.

## Evidence & Cleanup

- Store logs, `date +%s.%N` timestamps, SQLite snapshots, and `sha256sum`
  outputs under `$VROOT/`.
- Remove `$VROOT` when finished (keep `.verify-out/` untracked).

## Private Lab & Full Gate (Linux & Windows)

- Full local pre-push gate: `lab-check --full` (zero-warning build, tests, static/security scans, and perf delta).
- Linux private lab: `./perf/linux/capture-lab.sh` (3,000-file `durability: full`, 256 MiB Corpus, PMU `perf stat`, `bpftrace`, `fio`, Valgrind AOT, BenchmarkDotNet, dumps).
- Windows private lab: `.\perf\windows\capture-lab.ps1` (JIT + NativeAOT, WPR/WPA CSVs, Procmon, PerfView, RAMMap, diskspd, BenchmarkDotNet, native dumps; pass `-WithBattleTest` for live OS C: backup, VHDX/WIM/ESD/VMDK/OVF/OVA exports, bare-metal restore, and Hyper-V boot check).

## Feature Specs

- `features/config-validation-and-guards.md` — `--validate`, duplicate keys, overlaps, `strict_config_perms`
- `features/sync-once-and-durability.md` — `--once`, verification, durability modes, sparse & `.resume`
- `features/versioning-archive-and-gfs.md` — `--forget`, `--archive-forget`, `--versions-list/pin/unpin`, `--clean-all`
- `features/deferred-holds-and-churn.md` — `--deferred-list/check/approve/reprove`, `.tictack-churn-hold`
- `features/remote-sync-ttrm.md` — `--remote-agent`, TLS + mutual PSK, path jail, sandbox levels
- `features/scheduler-watch-and-netcheck.md` — `jobs:`, `watch:`/`inherit:`, `jobs.db`, `net_check` defaults
- `features/corpus-store-lifecycle.md` — `--image`, `--verify`, `--deep-verify`, exports, `--gc`, `--serve-nbd`
- `features/disk-and-io-churn.md` — idle `0 B/s`, `StateDb` WAL, `perf/run-perf.sh --mode ci`, `perf/delta.py`
