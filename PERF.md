# PERF.md — Performance, Telemetry & Code-Quality Engineering Guide

> **Core Rule — Objectivity & No Foul Play:** Every report prints raw measured numbers (`Min`, `Med`, `Avg`, `Max`, `StdDev`, sample count, host/OS metadata, cache state, and baseline delta) with zero cherry-picking, zero suppressed warnings, and zero unverified claims.

Written in C#/.NET, using Windows Performance Toolkit (WPT), `perf`, `valgrind`, eBPF (`bpftrace`), and `.NET` profiling tools.

---

## 1. Two-Tier Pipeline Architecture

```text
                       EVERY COMMIT / PR (CI + Local Gate)
┌───────────────────────────────────────────────────────────────────────────────────┐
│  1. BUILD & STATIC GATE (0 warnings, 0 regressions)                               │
│     • dotnet build src + corpus + tests (TreatWarningsAsErrors=true everywhere)   │
│     • semgrep --config r/csharp src corpus                                        │
│     • ast-grep scan (sgconfig.yml + rules/ covering src/** + corpus/**)           │
│     • ripwire . --quality-delta=<base>..HEAD --dmm (structural regression gate)   │
├───────────────────────────────────────────────────────────────────────────────────┤
│  2. FUNCTIONAL + INVARIANT + SOAK TESTS                                           │
│     • TicTack.Tests (Unit, Stress, Windows, Perf alloc/ampl, GcSoakTests)         │
│     • Corpus.Tests  (Unit, BattleHardening, Enterprise, CorpusGcSoakTests, Perf)  │
│     • --blame-hang -> auto dotnet-pstacks + dotnet-dump SOS on both test jobs     │
├───────────────────────────────────────────────────────────────────────────────────┤
│  3. LIVE WORKLOAD TELEMETRY (TicTackSv + Corpus — Idle vs Active Load)            │
│     • dotnet-counters (System.Runtime + TicTack + Corpus EventSources -> JSON)    │
│     • dotnet-gcstats  (pause %, Gen0/1/2, AllocLarge LOH trigger check)           │
│     • dotnet-gcdump   (before/after heap diff -> KB delta + top growing types)    │
│     • dotnet-pstacks / dotnet-stack / OS threads (threads_usage_sum)              │
│     • OS stats        (CPU% 1c/all, Cycles delta, Private MB, Peak WS, I/O MB/s)  │
├───────────────────────────────────────────────────────────────────────────────────┤
│  4. OBJECTIVE SUMMARY & DELTA GATE (perf/summarize.py -> perf/delta.py)           │
│     • ASCII tables -> stdout + SUMMARY.md + $GITHUB_STEP_SUMMARY                  │
│     • perf-summary.json compared vs perf/baselines/<os>.json                      │
└───────────────────────────────────────────────────────────────────────────────────┘
                                        │
                                        ▼
                      DEDICATED LAB PROFILING (Linux + Windows)
┌───────────────────────────────────────┬───────────────────────────────────────────┐
│  LINUX                                │  WINDOWS                                  │
│  • sysctl kernel.perf_event_paranoid=1│  • WPR (General/Verbose/File: Triage, CPU,│
│  • perf stat (cycles,IPC,LLC,branches)│    Disk/File IO, Heap, VirtualAlloc,      │
│  • unified bpftrace (fsync latency +  │    Handle, RefSet, ResSet, .NET + custom  │
│    sched_switch off-CPU stacks)       │    TicTack/Corpus EventSources)           │
│  • fio fsync floor + 100k-file load   │  • wpaexporter (Profilers.wpaProfile)     │
│  • valgrind --tool=massif (AOT only)  │  • PerfView, RAMMap, VMMap, Procmon CLI   │
│  • BenchmarkDotNet (TicTack + Corpus) │  • diskspd + battle-test-w11.ps1 (Hyper-V)│
└───────────────────────────────────────┴───────────────────────────────────────────┘
```

### CI vs Lab Gate Thresholds (`perf/delta.py`)
Shared CI runners jitter ±15–30% on wall-clock time. Splitting thresholds prevents both false alarms and missed regressions:

| Metric Class | CI Hard Gate (`--mode ci`) | Lab Hard Gate (`--mode lab`) |
|---|---|---|
| Build warnings, test failures, `semgrep`, `ast-grep`, `ripwire` gating | `0` (strict) | `0` (strict) |
| Managed allocations / op & I/O amplification | `> +20%` / `> +15%` | `> +10%` / `> +5%` |
| Post-GC heap growth & Private Bytes | `> +25%` | `> +15%` / `> +10%` |
| Cycles delta / op | `> +40%` | `> +15%` |
| Median wall-clock latency | `> +50%` (catastrophic guard) | `> +10%` (calibrated hardware) |

---

## 2. Toolset & JIT vs NativeAOT Coverage

### Stack
- **CI + Local Gate (Cross-OS):** `dotnet-counters` (`System.Runtime,TicTack,Corpus`), `dotnet-gcstats`, `dotnet-gcdump`, `dotnet-pstacks`, `dotnet-stack`, `dotnet-dump` + `dotnet-symbol` (`--dump` / `-WithDump` & CI hang dumps), `Meziantou.Analyzer` (`TreatWarningsAsErrors`), `semgrep r/csharp`, `ast-grep` (`sgconfig.yml` + `rules/`), `ripwire` (`--quality-delta`, `--dmm`), `BenchmarkDotNet` (`perf/benchmarks/`).
- **Private Linux Lab (`perf/linux/capture-lab.sh`):** `perf stat` (hardware `cycles`, `instructions`, `cache-misses`, `branch-misses`), unified `bpftrace` (`fsync`/`fdatasync` latency histogram + `sched_switch` off-CPU blocking stacks), `fio` (storage fsync floor), `valgrind --tool=massif` (`--valgrind-aot <path>`, NativeAOT Linux only), `dotnet-trace collect-linux` (manual unified managed+kernel trace).
- **Private Windows Lab (`perf/windows/capture-lab.ps1`):** `WPR` (General/Verbose/File: First level triage, CPU, Disk IO, File IO, Heap, VirtualAlloc, Handle, Reference Set, Resident Set, `.NET Activity` + `perf/windows/TicTack.wprp!TicTackEvents`) + `wpaexporter.exe` (`Profilers.wpaProfile` — 10 tables filtered to `TicTackSv.exe` & `Corpus.exe`), `etw-mcp` (`Microsoft.Windows.EventTracing.MCP`), `plugintool` (`Microsoft.Performance.Toolkit.Plugins.Cli`), `PerfView` (`-WithPerfView`), `RAMMap` + `VMMap`, `Procmon64` CLI (`-WithProcmon` → `procmon_sum`), `cdb.exe` / `WinDbg` (native AOT dump stacks via `-WithDump`), `-WithAot` (auto-publishes `Aot.pubxml` with `<EventSourceSupport>true</EventSourceSupport>`), `QueryProcessCycleTime` / `GetProcessIoCounters`, `diskspd`, `battle-test-w11.ps1`.

### JIT vs NativeAOT Tool Coverage
| Target Build | EventPipe (`dotnet-counters`, `dotnet-trace`) | Heap / Managed Stacks (`gcstats`, `gcdump`, `pstacks`, `stack`) | OS / Native & Threads (`threads_usage_sum`, `WPR/WPA`, `PerfView`, `Procmon`, `RAMMap`/`VMMap`, `perf`, `bpftrace`, `valgrind`) | Dump / Symbols (`dotnet-dump`, `dotnet-symbol`, `cdb.exe`) |
|---|---|---|---|---|
| **JIT (`Corpus`, `TicTack --jit`)** | Full support (`System.Runtime`, `TicTack`, `Corpus`) | Full support | Full support (OS threads via `ps -L` / `Get-Process.Threads`, kernel I/O, PMU) | Full support (`SOS`, `clrthreads`, `gcroot`) |
| **NativeAOT (`TicTackSv.exe --aot`)** | **Supported** via `<EventSourceSupport>true</EventSourceSupport>` in `Aot.pubxml` (`-WithAot`) | Limited / not supported (`gcdump`/`SOS` heap walk unavailable) | **Primary profiler** (`--aot-exe` / `-WithAot` captures OS `threads_usage_sum`, ETW/WPR/WPA, `PerfView`, `perf`, `bpftrace`, Linux `valgrind`) | Wired native stacks (`cdb.exe -z <dmp> -c "~*k; q"` + `dotnet-symbol`) |

## 3. Linux Hardware PMU & Rootless eBPF Setup

By default, Linux sets `/proc/sys/kernel/perf_event_paranoid = 2` (blocks HW `cycles`, `instructions`, `cache-misses`) and restricts `bpftrace` to root. Unlock both for your session:
```bash
sudo sysctl kernel.perf_event_paranoid=1 kernel.kptr_restrict=0
sudo setcap cap_bpf,cap_perfmon,cap_sys_resource=ep /usr/bin/bpftrace
```
`perf/linux/capture-lab.sh` auto-detects both and records `pmu: unlocked` vs `pmu: locked` in `bare/meta.json`.

---

## 4. Quick Commands & Manual Cheat-Sheet

### Tests & Release Builds
```bash
# Unit + functional tests (Linux skips Windows-only traits automatically)
dotnet test tests/TicTack.Tests.csproj -c Release
dotnet test corpus/tests/Corpus.Tests.csproj -c Release

# Zero-warning Release builds
dotnet build src/TicTack.csproj -c Release --no-incremental
dotnet build corpus/Corpus.csproj -c Release --no-incremental

# Publish Corpus standalone (Windows)
dotnet publish corpus/Corpus.csproj -c Release -r win-x64 --self-contained -o publish/corpus

# Publish TicTack NativeAOT on Windows (EventPipe/EventSource enabled via Aot.pubxml)
service/win/build-service.bat --aot
```

### Microbenchmarks (BenchmarkDotNet)
```bash
dotnet build perf/benchmarks/TicTack.Benchmarks.csproj -c Release
dotnet run -c Release --project perf/benchmarks/TicTack.Benchmarks.csproj -- --filter '*FilterBenchmarks*'
dotnet run -c Release --project perf/benchmarks/TicTack.Benchmarks.csproj -- --filter '*CorpusBenchmarks*'
```

### Local Gate, Perf Harness & Linux Lab
```bash
# Full local pre-push gate (builds + tests + semgrep + ast-grep + ripwire + perf + delta)
./perf/verify-commit.sh

# Install optional git pre-push hook
./perf/install-hooks.sh

# Perf harness (add --dump for dotnet-dump + dotnet-symbol, --aot-exe PATH for NativeAOT)
./perf/run-perf.sh --mode ci
./perf/run-perf.sh --mode lab --dump
python3 perf/delta.py perf-out/latest/perf-summary.json perf/baselines/linux.json --adopt

# Linux Lab (PMU perf stat + bpftrace + fio; add --valgrind-aot PATH for NativeAOT massif)
./perf/linux/capture-lab.sh
./perf/linux/capture-lab.sh --valgrind-aot ./publish/tictack-aot/TicTackSv

# Manual unified managed+kernel Linux trace (requires root + kernel >= 6.4)
sudo dotnet-trace collect-linux --process-id <PID> --duration 00:00:15 -o perf-out/kuni.nettrace
```

### Windows Lab, WPR/WPA CSVs, PerfView & ETW MCP
```powershell
# WPR (scoped to TicTack+Corpus workload) + wpaexporter CSVs + RAMMap + Procmon + PerfView + BattleTest
.\perf\windows\capture-lab.ps1 -WithBattleTest -WithProcmon -WithPerfView

# Profile NativeAOT TicTackSv.exe (captures threads_usage_sum + dotnet-counters + WPR/WPA)
.\perf\windows\capture-lab.ps1 -AotExe .\publish\aot\TicTackSv.exe -KeepEtl -WithPluginsCli

# Query kept lab.etl via Microsoft.Windows.EventTracing.MCP (etw-mcp)
etw-mcp
```
