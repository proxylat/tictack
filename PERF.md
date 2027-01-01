# Performance and quality guide

Every report prints raw numbers (min, median, average, max, standard deviation, sample count, host info, cache state, and baseline delta) with no suppressed warnings.

## How checks run

1. Static checks run on every commit and pull request: zero-warning builds, formatting, Semgrep, 12 `ast-grep` rules, workflow lint, and local code-structure delta checks.
2. Tests cover TicTack, Corpus, soak runs, and fuzzing smoke seeds, with automatic hang dumps if a test stalls.
3. Perf runs in CI mode (`./perf/run-perf.sh --mode ci`) pre-warm `TicTackSv` and `Corpus` once, then test 500-file full-durability sync and a 32 MiB Corpus workload, capturing runtime counters, GC pauses, heap growth, stacks, CPU, memory, and disk I/O. On Linux, `ProcessHardening.Apply` sets `PR_SET_DUMPABLE=0`, which restricts `/proc/<pid>/io` to root after startup; non-root runs record `io_bytes` and `io_rate_mbps` as `null` instead of truncated startup page-cache reads.
4. Summary output prints tables to stdout and compares against the saved baseline.

Dedicated lab runs (`./perf/linux/capture-lab.sh` on Linux, `.\perf\windows\capture-lab.ps1` on Windows) test 3,000 files and a 256 MiB Corpus workload with automatic dumps, hardware CPU counters, eBPF, `fio`, Valgrind (Linux NativeAOT), WPR/WPA, Procmon, PerfView, RAMMap, and microbenchmarks (written under `perf-out/<run>/bare/bdn`, or `perf-out/bdn` standalone).

## Script map (`perf/`)

| Script | Purpose |
| --- | --- |
| `verify-commit.sh` | Repo gate called by `lab-check` (`--project-only`: builds, tests, format, static/fuzz; `--perf-only`: `run-perf.sh --mode ci`). |
| `run-perf.sh` / `run-perf.ps1` | Runs TicTack + Corpus JIT (`perf-out/<run>/jit/`) and auto-published NativeAOT (`perf-out/<run>/aot/`) workloads, collects `.NET` counters/GC stats (plus automatic dumps in `lab` mode), then runs `summarize.py` and `delta.py`. |
| `summarize.py` | Aggregates raw logs into `perf-summary.json` and summary tables. |
| `delta.py` | Compares `perf-summary.json` against baseline JSON; auto-ratchets locally when faster with zero warnings on full runs. |
| `linux/capture-lab.sh` | Manual Linux lab collector (`perf stat`, BenchmarkDotNet, `dotnet-trace`, `fio`, `bpftrace`, NativeAOT `valgrind --tool=massif`). |
| `windows/capture-lab.ps1` | Manual Windows lab collector (WPR/WPA, Procmon scrubber, RAMMap/VMMap, `diskspd`, BenchmarkDotNet, AppVerifier). |
| `benchmarks/` | BenchmarkDotNet project (defaults output to `perf-out/bdn`). |

## CI and lab thresholds

Shared CI runners vary on wall-clock time, so CI uses wider warning and failure bands. Lab runs check tighter hardware limits.

| Metric | CI (`--mode ci`) | Lab (`--mode lab`) |
| --- | --- | --- |
| Build warnings, test failures, structural rule hits, lock contention | `> 0` fail | `> 0` fail |
| Static scan hits | `> base` fail | `> base` fail |
| Code structure delta (local only) | `> base` warn | `> base` warn |
| Allocations and I/O bytes | `> +12%` warn / `> +20%` fail | `+-10%` |
| Latency (`*_ms`) | `> +40%` and `>= +250ms` warn / `> +100%` and `>= +1000ms` fail | `+-10%` / `+-15%` |
| Unit benchmark score | `> +40%` and `>= +50` warn / `> +100%` and `>= +100` fail | `+-15%` |
| Private memory and peak working set | `> +25%` and `>= +25 MB` warn / `> +75%` and `>= +50 MB` fail | `+-10%` |
| CPU usage (idle / load) | idle: `> +30%` and `>= +5pp` warn / `> +100%` and `>= +15pp` fail; load: warn only | `+-15%` |
| Disk I/O rate | `> +25%` warn (never fails) | `+-20%` |
| Hard page faults | `> +50%` and `>= +4 MiB` warn / `> +150%` and `>= +16 MiB` fail | `+-25%` |
| Heap growth | `> +25%` and `>= +5120 KB` warn / `> +75%` and `>= +20480 KB` fail | `+-15%` |
| CPU cycles | `> +35%` warn / `> +75%` fail | `+-15%` |
| Write amplification | `> +15%` warn / `> +40%` fail | `+-5%` |

## JIT vs NativeAOT profiling

| Build | EventPipe | Heap and managed stacks | OS and native profiling |
| --- | --- | --- | --- |
| JIT (`Corpus`, `TicTack --jit`) | `dotnet-counters`, `dotnet-trace` | `gcstats`, `gcdump`, `stack` | WPR/WPA, PerfView, Procmon, `perf`, `bpftrace`, `dotnet-dump` |
| NativeAOT (`TicTackSv --aot`) | `dotnet-counters`, `dotnet-trace` | Not supported | WPR/WPA, PerfView, `perf`, `bpftrace`, Linux `valgrind`, `cdb.exe` |

## Linux hardware counter setup

Linux blocks hardware CPU counters and rootless `bpftrace` by default. Unlock both for a lab session:

```bash
sudo sysctl kernel.perf_event_paranoid=1 kernel.kptr_restrict=0
sudo setcap cap_bpf,cap_perfmon,cap_sys_resource=ep /usr/bin/bpftrace
```

## Commands

```bash
# Tests (Linux skips Windows-only tests automatically)
dotnet test tests/TicTack.Tests.csproj -c Release
dotnet test corpus/tests/Corpus.Tests.csproj -c Release

# Release builds
dotnet build src/TicTack.csproj -c Release --no-incremental
dotnet build corpus/Corpus.csproj -c Release --no-incremental

# Full local verify (LAB-CHECK + PER-PROJECT; perf runs via lab-check --perf-only)
./perf/verify-commit.sh
lab-check --perf-only                          # run policy + perf + auto-ratchet delta gate

# Perf harness (CI or lab mode; lab enables dumps automatically)
./perf/run-perf.sh --mode ci
./perf/run-perf.sh --mode lab

# Linux lab run
./perf/linux/capture-lab.sh
```

```powershell
# Windows lab run
.\perf\windows\capture-lab.ps1

# Windows lab run (always includes JIT + NativeAOT and 8-stage battle test with per-stage image cleanup)
.\perf\windows\capture-lab.ps1 -KeepEtl

# Windows Application Verifier (Handles, Heaps, Locks, Memory, TLS) on TicTackSv + Corpus
.\perf\windows\run-appverif.ps1
```
