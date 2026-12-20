#!/usr/bin/env bash
# Linux Bare-Metal Lab Collector:
#   - Probes PMU (kernel.perf_event_paranoid <= 1) -> perf stat hardware counters
#   - Single unified bpftrace script (fsync/fdatasync latency hist + off-CPU sched_switch)
#   - fio fsync baseline (if installed)
#   - 3,000-file TicTack + 256 MiB Corpus lab run via perf/run-perf.sh --mode lab
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
OUT_DIR="${1:-$REPO_ROOT/perf-out/$(date +%Y%m%d-%H%M%S)-lab}"
LAB_BASELINE="$REPO_ROOT/perf/baselines/lab-linux.json"
mkdir -p "$OUT_DIR" "$OUT_DIR/bare"

PARANOID=$(cat /proc/sys/kernel/perf_event_paranoid 2>/dev/null || echo 2)
if [ "$PARANOID" -le 1 ] 2>/dev/null && command -v perf >/dev/null 2>&1; then
    echo "PMU unlocked (perf_event_paranoid=$PARANOID) — hardware cycles/IPC/cache-misses enabled."
    perf stat -x, -e cycles,instructions,cache-misses,branch-misses,context-switches -o "$OUT_DIR/perf-stat.csv" \
        -- bash "$REPO_ROOT/perf/run-perf.sh" --mode lab --out "$OUT_DIR" --baseline "$LAB_BASELINE" --skip-tests --dump --no-summary
else
    echo "PMU locked (perf_event_paranoid=$PARANOID) — unlock with: sudo sysctl kernel.perf_event_paranoid=1 kernel.kptr_restrict=0"
    bash "$REPO_ROOT/perf/run-perf.sh" --mode lab --out "$OUT_DIR" --baseline "$LAB_BASELINE" --skip-tests --dump --no-summary
fi

echo "Running BenchmarkDotNet microbenchmarks..."
dotnet run -c Release --project "$REPO_ROOT/perf/benchmarks/TicTack.Benchmarks.csproj" \
    -- --filter '*FilterBenchmarks*|*CorpusBenchmarks*' >"$OUT_DIR/bare/bdn.log" 2>&1 || true

if [ "$(id -u)" -eq 0 ] && command -v dotnet-trace >/dev/null 2>&1; then
    echo "Capturing unified Linux kernel+CLR trace (dotnet-trace collect-linux)..."
    dotnet-trace collect-linux --duration 00:00:10 -o "$OUT_DIR/bare/kuni.nettrace" \
        -- dotnet "$REPO_ROOT/src/bin/Release/net11.0-windows/TicTackSv.dll" --help >/dev/null 2>&1 || true
fi

if command -v fio >/dev/null 2>&1; then
    mkdir -p "$OUT_DIR/fio-tmp"
    fio --name=tictack-floor --directory="$OUT_DIR/fio-tmp" --rw=write --size=64m --fsync=1 \
        --output-format=json --output="$OUT_DIR/fio.json" >/dev/null 2>&1 || true
    rm -rf "$OUT_DIR/fio-tmp"
fi

if command -v bpftrace >/dev/null 2>&1 && { [ "$(id -u)" -eq 0 ] || getcap "$(command -v bpftrace)" 2>/dev/null | grep -q cap_bpf; }; then
    mkdir -p "$OUT_DIR/bare"
    timeout --preserve-status -s INT 10 bpftrace -e '
        tracepoint:syscalls:sys_enter_fsync { @s[tid] = nsecs; }
        tracepoint:syscalls:sys_exit_fsync /@s[tid]/ { @fsync_us = hist((nsecs - @s[tid]) / 1000); delete(@s[tid]); }
        tracepoint:sched:sched_switch { if (args->prev_state != 0) { @offcpu[args->prev_comm] = count(); } }
    ' >"$OUT_DIR/bare/bpftrace.log" 2>&1 || true
fi

VALGRIND_AOT=""
if [ -x "$REPO_ROOT/service/linux/TicTackSv" ]; then
    VALGRIND_AOT="$REPO_ROOT/service/linux/TicTackSv"
else
    echo "Publishing Linux NativeAOT binary for mandatory valgrind check..."
    dotnet publish "$REPO_ROOT/src/TicTack.csproj" -c Release -r linux-x64 -p:PublishAot=true -o "$OUT_DIR/aot-linux" -v q --nologo >"$OUT_DIR/bare/build-tictack-aot.log" 2>&1 || true
    if [ -x "$OUT_DIR/aot-linux/TicTackSv" ]; then
        VALGRIND_AOT="$OUT_DIR/aot-linux/TicTackSv"
    fi
fi
if [ -n "$VALGRIND_AOT" ] && [ -x "$VALGRIND_AOT" ] && command -v valgrind >/dev/null 2>&1; then
    echo "Running mandatory valgrind --tool=massif on NativeAOT binary: $VALGRIND_AOT"
    valgrind --tool=massif --massif-out-file="$OUT_DIR/bare/valgrind-aot.massif" \
        "$VALGRIND_AOT" --help >"$OUT_DIR/bare/valgrind-aot.log" 2>&1 || true
else
    echo "WARNING: valgrind or NativeAOT binary unavailable (install valgrind and build Linux AOT)." >&2
fi

python3 "$REPO_ROOT/perf/summarize.py" "$OUT_DIR"
python3 "$REPO_ROOT/perf/delta.py" "$OUT_DIR/perf-summary.json" "$LAB_BASELINE" --mode lab
