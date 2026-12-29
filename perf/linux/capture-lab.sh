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
trap 'rm -rf "$OUT_DIR/aot-linux"' EXIT

PARANOID=$(cat /proc/sys/kernel/perf_event_paranoid 2>/dev/null || echo 2)
if [ "$PARANOID" -le 1 ] 2>/dev/null && command -v perf >/dev/null 2>&1; then
    echo "PMU unlocked (perf_event_paranoid=$PARANOID) — hardware cycles/IPC/cache-misses enabled."
    perf stat -x, -e cycles,instructions,cache-misses,branch-misses,context-switches -o "$OUT_DIR/perf-stat.csv" \
        -- bash "$REPO_ROOT/perf/run-perf.sh" --mode lab --out "$OUT_DIR" --baseline "$LAB_BASELINE"
    if [ -s "$OUT_DIR/perf-stat.csv" ] && [ -d "$OUT_DIR/jit" ]; then
        cp "$OUT_DIR/perf-stat.csv" "$OUT_DIR/jit/perf-stat.csv"
        python3 "$REPO_ROOT/perf/summarize.py" "$OUT_DIR/jit"
    fi
else
    echo "SKIP: PMU locked (perf_event_paranoid=$PARANOID) — unlock with: sudo sysctl kernel.perf_event_paranoid=1 kernel.kptr_restrict=0"
    bash "$REPO_ROOT/perf/run-perf.sh" --mode lab --out "$OUT_DIR" --baseline "$LAB_BASELINE"
fi

echo "Running BenchmarkDotNet microbenchmarks..."
BDN_LOG="$OUT_DIR/bare/bdn.log"
dotnet run -c Release --project "$REPO_ROOT/perf/benchmarks/TicTack.Benchmarks.csproj" \
    -- --artifacts "$OUT_DIR/bare/bdn" --filter '*FilterBenchmarks*' '*CorpusBenchmarks*' >"$BDN_LOG" 2>&1
if grep -qE 'returned 0 benchmarks|Declaring type must be unsealed|ValidationError' "$BDN_LOG"; then
    echo "ERROR: BenchmarkDotNet had zero matches or validation errors (see $BDN_LOG)" >&2
    exit 1
fi

if [ "$(id -u)" -eq 0 ] && command -v dotnet-trace >/dev/null 2>&1; then
    echo "Capturing unified Linux kernel+CLR trace (dotnet-trace collect-linux)..."
    if ! dotnet-trace collect-linux --duration 00:00:10 -o "$OUT_DIR/bare/kuni.nettrace" \
        -- dotnet "$REPO_ROOT/src/bin/Release/net11.0-windows/TicTackSv.dll" --help >"$OUT_DIR/bare/dotnet-trace.log" 2>&1; then
        echo "WARN: dotnet-trace collect-linux failed (see $OUT_DIR/bare/dotnet-trace.log)" >&2
    fi
else
    echo "SKIP: dotnet-trace collect-linux (requires root and dotnet-trace installed)."
fi

if command -v fio >/dev/null 2>&1; then
    mkdir -p "$OUT_DIR/fio-tmp"
    if ! fio --name=tictack-floor --directory="$OUT_DIR/fio-tmp" --rw=write --size=64m --fsync=1 \
        --output-format=json --output="$OUT_DIR/fio.json" >"$OUT_DIR/bare/fio.log" 2>&1; then
        echo "WARN: fio baseline failed (see $OUT_DIR/bare/fio.log)" >&2
    fi
    rm -rf "$OUT_DIR/fio-tmp"
else
    echo "SKIP: fio not installed."
fi

if command -v bpftrace >/dev/null 2>&1 && { [ "$(id -u)" -eq 0 ] || getcap "$(command -v bpftrace)" 2>/dev/null | grep -q cap_bpf; }; then
    mkdir -p "$OUT_DIR/bare"
    set +e
    timeout --preserve-status -s INT 10 bpftrace -e '
        tracepoint:syscalls:sys_enter_fsync { @s[tid] = nsecs; }
        tracepoint:syscalls:sys_exit_fsync /@s[tid]/ { @fsync_us = hist((nsecs - @s[tid]) / 1000); delete(@s[tid]); }
        tracepoint:sched:sched_switch { if (args->prev_state != 0) { @offcpu[args->prev_comm] = count(); } }
    ' >"$OUT_DIR/bare/bpftrace.log" 2>&1
    bpf_rc=$?
    set -e
    if [ "$bpf_rc" -ne 0 ] && [ "$bpf_rc" -ne 130 ]; then
        echo "WARN: bpftrace exited $bpf_rc (see $OUT_DIR/bare/bpftrace.log)" >&2
    fi
else
    echo "SKIP: bpftrace (requires root or cap_bpf on bpftrace binary)."
fi

VALGRIND_AOT=""
if [ -x "$REPO_ROOT/service/linux/TicTackSv" ]; then
    VALGRIND_AOT="$REPO_ROOT/service/linux/TicTackSv"
elif [ -x "$OUT_DIR/aot-linux/TicTackSv" ]; then
    VALGRIND_AOT="$OUT_DIR/aot-linux/TicTackSv"
fi
if [ -n "$VALGRIND_AOT" ] && [ -x "$VALGRIND_AOT" ] && command -v valgrind >/dev/null 2>&1; then
    echo "Running mandatory valgrind --tool=massif on NativeAOT binary: $VALGRIND_AOT"
    valgrind --tool=massif --massif-out-file="$OUT_DIR/bare/valgrind-aot.massif" \
        "$VALGRIND_AOT" --help >"$OUT_DIR/bare/valgrind-aot.log" 2>&1
else
    echo "WARNING: valgrind or NativeAOT binary unavailable (install valgrind and build Linux AOT)." >&2
fi
