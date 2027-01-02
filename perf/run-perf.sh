#!/usr/bin/env bash
# CI + local performance & telemetry harness for TicTack and Corpus.
# Wires dotnet-counters, dotnet-gcstats, dotnet-gcdump, dotnet-pstacks,
# OS resource counters, Category=Perf tests, and static/quality metrics,
# then runs perf/summarize.py + perf/delta.py.
set -euo pipefail

MODE="ci"
OUT_DIR=""
BASELINE=""

while [ $# -gt 0 ]; do
    case "$1" in
        --mode) MODE="${2:-ci}"; shift ;;
        --out) OUT_DIR="${2:-}"; shift ;;
        --baseline) BASELINE="${2:-}"; shift ;;
        -h|--help)
            echo "Usage: $0 [--mode ci|lab] [--out DIR] [--baseline JSON]"
            exit 0 ;;
        *) echo "Unknown flag: $1" >&2; exit 2 ;;
    esac
    shift
done

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="$(command -v dotnet || true)"
if [ -z "$DOTNET" ]; then
    echo "ERROR: dotnet not found in PATH" >&2
    exit 1
fi
export PATH="$HOME/.dotnet/tools:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1

TS="$(date +%Y%m%d-%H%M%S)"
if [ -z "$OUT_DIR" ]; then OUT_DIR="$REPO_ROOT/perf-out/$TS-$MODE"; fi
BASE_OUT_DIR="$OUT_DIR"
AOT_DIR="$BASE_OUT_DIR/aot-linux"
mkdir -p "$BASE_OUT_DIR"
ln -sfn "$BASE_OUT_DIR" "$REPO_ROOT/perf-out/latest"
if [ -z "$BASELINE" ]; then BASELINE="$REPO_ROOT/perf/baselines/linux.json"; fi

cleanup() {
    pkill -P $$ 2>/dev/null || true
    rm -rf "$BASE_OUT_DIR/jit/scratch" "$BASE_OUT_DIR/aot/scratch" \
        "$BASE_OUT_DIR/bin-tt" "$BASE_OUT_DIR/obj-tt" 2>/dev/null || true
    if [ "$MODE" != "lab" ]; then
        rm -rf "$AOT_DIR" 2>/dev/null || true
    fi
}
trap cleanup EXIT

have() { command -v "$1" >/dev/null 2>&1; }
pick_tool() {
    if have "$1"; then echo "$1"
    elif have dnx; then echo "dnx $1"
    else echo ""; fi
}

T_COUNTERS="$(pick_tool dotnet-counters)"
T_GCSTATS="$(pick_tool dotnet-gcstats)"
T_GCDUMP="$(pick_tool dotnet-gcdump)"
T_STACK="$(pick_tool dotnet-stack)"
T_DUMP="$(pick_tool dotnet-dump)"
T_SYMBOL="$(pick_tool dotnet-symbol)"

restore_proj() {
    local proj="$1"
    local lock_file
    lock_file="$(dirname "$proj")/packages.lock.json"
    if [ -f "$lock_file" ]; then
        "$DOTNET" restore "$proj" --locked-mode -v q --nologo
    else
        "$DOTNET" restore "$proj" -v q --nologo
    fi
}

build_release_bins() {
    local build_log_dir="$BASE_OUT_DIR/bare"
    mkdir -p "$build_log_dir"
    echo "=== [1/5] Build Release (TicTack + Corpus) ==="
    TICTACK_DIR="$REPO_ROOT/src/bin/Release/net11.0-windows"
    CORPUS_DLL="$REPO_ROOT/corpus/bin/Release/net11.0-windows/Corpus.dll"
    restore_proj "$REPO_ROOT/src/TicTack.csproj" >"$build_log_dir/build-tictack.log" 2>&1
    if ! "$DOTNET" build "$REPO_ROOT/src/TicTack.csproj" -c Release --no-restore -v q --nologo >>"$build_log_dir/build-tictack.log" 2>&1; then
        TICTACK_DIR="$BASE_OUT_DIR/bin-tt"
        "$DOTNET" build "$REPO_ROOT/src/TicTack.csproj" -c Release -p:RestoreLockedMode=true -p:BaseIntermediateOutputPath="$BASE_OUT_DIR/obj-tt/" -p:GenerateAssemblyInfo=false -p:GenerateTargetFrameworkAttribute=false -o "$TICTACK_DIR" -v q --nologo >"$build_log_dir/build-tictack.log" 2>&1
    fi
    TICTACK_DLL="$TICTACK_DIR/TicTackSv.dll"
    if [ ! -f "$TICTACK_DLL" ]; then
        echo "ERROR: TicTackSv.dll not built (see $build_log_dir/build-tictack.log)" >&2
        exit 1
    fi
    restore_proj "$REPO_ROOT/corpus/Corpus.csproj" >"$build_log_dir/build-corpus.log" 2>&1
    if ! "$DOTNET" build "$REPO_ROOT/corpus/Corpus.csproj" -c Release --no-restore -v q --nologo >>"$build_log_dir/build-corpus.log" 2>&1; then
        echo "ERROR: Corpus.csproj build failed (see $build_log_dir/build-corpus.log)" >&2
        exit 1
    fi
    if [ ! -f "$CORPUS_DLL" ]; then
        echo "ERROR: Corpus.dll not built (see $build_log_dir/build-corpus.log)" >&2
        exit 1
    fi
    WARN_COUNT=$(cat "$build_log_dir/build-tictack.log" "$build_log_dir/build-corpus.log" 2>/dev/null | grep -cE ': warning [A-Z]{2,}[0-9]+' || true)
    WARN_COUNT=${WARN_COUNT:-0}
    if [ "$WARN_COUNT" -gt 0 ]; then
        echo "WARN: $WARN_COUNT compiler warning(s) during Release build:" >&2
        grep -E ': warning [A-Z]{2,}[0-9]+' "$build_log_dir/build-tictack.log" "$build_log_dir/build-corpus.log" 2>/dev/null >&2 || true
    fi

    AOT_BIN=""
    if [ -x "$REPO_ROOT/service/linux/TicTackSv" ]; then
        AOT_BIN="$REPO_ROOT/service/linux/TicTackSv"
    else
        echo "=== [1b/5] Publish Linux NativeAOT ==="
        local src_lock="$REPO_ROOT/src/packages.lock.json"
        local src_lock_bak="$BASE_OUT_DIR/src.packages.lock.json.bak"
        local pub_rc=0
        if [ -f "$src_lock" ]; then cp -f "$src_lock" "$src_lock_bak"; fi
        "$DOTNET" publish "$REPO_ROOT/src/TicTack.csproj" -p:PublishProfile=Aot -r linux-x64 -o "$AOT_DIR" -v q --nologo >"$build_log_dir/build-tictack-aot.log" 2>&1 || pub_rc=$?
        if [ -f "$src_lock_bak" ]; then mv -f "$src_lock_bak" "$src_lock"; fi
        if [ "$pub_rc" -ne 0 ]; then
            echo "ERROR: Linux NativeAOT publish failed (see $build_log_dir/build-tictack-aot.log)" >&2
            exit 1
        fi
        AOT_BIN="$AOT_DIR/TicTackSv"
    fi
    if [ ! -x "$AOT_BIN" ]; then
        echo "ERROR: NativeAOT binary missing at $AOT_BIN" >&2
        exit 1
    fi
}

run_perf_tests() {
    local kind="$1" run_tests="$2"
    TESTS_FAILED=0
    if [ "$run_tests" -eq 1 ]; then
        echo "=== [2/5] ($kind) Category=Perf Tests (TicTack + Corpus) ==="
        restore_proj "$REPO_ROOT/tests/TicTack.Tests.csproj" >"$BARE_DIR/tictack-perf-tests.log" 2>&1 || TESTS_FAILED=$((TESTS_FAILED + 1))
        "$DOTNET" test "$REPO_ROOT/tests/TicTack.Tests.csproj" -c Release --no-restore --filter "Category=Perf&Category!=Windows" --logger "console;verbosity=detailed" -- xunit.parallelizeTestCollections=false >>"$BARE_DIR/tictack-perf-tests.log" 2>&1 || TESTS_FAILED=$((TESTS_FAILED + 1))
        restore_proj "$REPO_ROOT/corpus/tests/Corpus.Tests.csproj" >"$BARE_DIR/corpus-perf-tests.log" 2>&1 || TESTS_FAILED=$((TESTS_FAILED + 1))
        "$DOTNET" test "$REPO_ROOT/corpus/tests/Corpus.Tests.csproj" -c Release --no-restore --filter "Category=Perf" --logger "console;verbosity=detailed" -- xunit.parallelizeTestCollections=false >>"$BARE_DIR/corpus-perf-tests.log" 2>&1 || TESTS_FAILED=$((TESTS_FAILED + 1))
        grep -E 'Passed!|Failed!|\[FAIL\]|\[SKIP\]' "$BARE_DIR/tictack-perf-tests.log" "$BARE_DIR/corpus-perf-tests.log" 2>/dev/null || true
        if [ "$TESTS_FAILED" -gt 0 ]; then
            echo "WARN: $TESTS_FAILED Category=Perf test command(s) failed (see $BARE_DIR/*-perf-tests.log)" >&2
        fi
    fi

    python3 - <<PY >"$BARE_DIR/quality.json"
import json, os

def opt_int(name):
    val = os.environ.get(name, "").strip()
    return int(val) if val.isdigit() else None

print(json.dumps({
    "build_warnings": $WARN_COUNT,
    "tests_failed": $TESTS_FAILED,
    "semgrep_findings": opt_int("QUALITY_SEMGREP_FINDINGS"),
    "ast_grep_findings": opt_int("QUALITY_AST_GREP_FINDINGS"),
    "ripwire_gating": opt_int("QUALITY_RIPWIRE_GATING"),
}, indent=2))
PY
}

# Helper: run a background command with counters/gcstats/gcdump/stack & /proc telemetry
measure_proc() {
    local wid="$1" target="$2" name="$3" phase="$4" payload_bytes="$5" cmd="$6" depth="${7:-full}" timeout_sec="${8:-0}"
    local logf="$BARE_DIR/${wid}.log"
    local t0 t1 elapsed_ms pid c_pid="" g_pid="" s_pid="" peak_kb=0 peak_anon_kb=0 threads=0 fds=0 cpu_ticks=0 io_bytes=0 majflt=0 read_proc_io=0
    if [ "$(id -u)" -eq 0 ]; then read_proc_io=1; fi

    printf "  -> Running %s (%s)..." "$target" "$name"
    t0=$(date +%s%N)
    bash -c "exec $cmd" >"$logf" 2>&1 &
    pid=$!

    for _ in $(seq 1 20); do
        if [ ! -d "/proc/$pid" ]; then break; fi
        if ls -d /tmp/dotnet-diagnostic-"$pid"-* >/dev/null 2>&1; then break; fi
        sleep 0.05
    done

    if [ -n "$T_COUNTERS" ] && [ -d "/proc/$pid" ]; then
        local prov="System.Runtime,$target"
        if [ "$target" = "TicTackSv" ]; then prov="System.Runtime,TicTack"; fi
        $T_COUNTERS collect -p "$pid" --counters "$prov" --refresh-interval 1 --format json --duration 00:01:00 -o "$BARE_DIR/${wid}-counters.json" >/dev/null 2>&1 &
        c_pid=$!
    fi
    if [ "$depth" = "full" ] && [ -n "$T_GCSTATS" ] && [ -d "/proc/$pid" ]; then
        timeout -s INT 45 $T_GCSTATS "$pid" >"$BARE_DIR/${wid}-gcstats.txt" 2>&1 &
        g_pid=$!
    fi
    if [ "$depth" = "full" ] && [ "$MODE" = "lab" ] && [ -n "$T_GCDUMP" ] && [ -d "/proc/$pid" ]; then
        timeout 15 $T_GCDUMP collect -p "$pid" -o "$BARE_DIR/${wid}-base.gcdump" >/dev/null 2>&1 || true
    fi

    local stack_taken=0 dump_taken=0 timed_out=0
    while kill -0 "$pid" 2>/dev/null; do
        if [ -r "/proc/$pid/status" ]; then
            local status_vals rss anon th fd
            status_vals=$(awk '
                /^VmHWM:/{hwm=$2}
                /^VmRSS:/{rss=$2}
                /^RssAnon:/{anon=$2}
                /^Threads:/{th=$2}
                END{print (hwm>rss?hwm:rss)+0, anon+0, th+0}
            ' "/proc/$pid/status" 2>/dev/null || true)
            read -r rss anon th <<<"${status_vals:-0 0 0}"
            fd=$(ls "/proc/$pid/fd" 2>/dev/null | wc -l | tr -dc '0-9' || true)
            rss=${rss:-0}; anon=${anon:-0}; th=${th:-0}; fd=${fd:-0}
            if [ "$rss" -gt "$peak_kb" ]; then peak_kb=$rss; fi
            if [ "$anon" -gt "$peak_anon_kb" ]; then peak_anon_kb=$anon; fi
            if [ "$th" -gt "$threads" ]; then threads=$th; fi
            if [ "$fd" -gt "$fds" ]; then fds=$fd; fi
            local stat_vals st mf
            stat_vals=$(awk '{print $14+$15, $12; exit}' "/proc/$pid/stat" 2>/dev/null || true)
            read -r st mf <<<"${stat_vals:-0 0}"
            st=${st:-0}; mf=${mf:-0}
            if [ "$st" -gt "$cpu_ticks" ]; then cpu_ticks=$st; fi
            if [ "$mf" -gt "$majflt" ]; then majflt=$mf; fi
        fi
        # PR_SET_DUMPABLE=0 makes /proc/<pid>/io root-only after startup; skip non-root reads to avoid truncated startup faults.
        if [ "$read_proc_io" -eq 1 ] && [ -r "/proc/$pid/io" ]; then
            local iob
            iob=$(awk '/^(read_bytes|write_bytes):/{s+=$2} END{printf "%d", s+0}' "/proc/$pid/io" 2>/dev/null | tr -dc '0-9' || true)
            iob=${iob:-0}
            if [ "$iob" -gt "$io_bytes" ]; then io_bytes=$iob; fi
        fi
        if [ "$stack_taken" -eq 0 ]; then
            ps -L -p "$pid" -o lwp,stat,wchan:24,comm >"$BARE_DIR/${wid}-threads.txt" 2>/dev/null || true
            if [ "$depth" = "full" ] && [ -n "$T_STACK" ]; then
                timeout 15 $T_STACK report -p "$pid" >"$BARE_DIR/${wid}-stack.txt" 2>&1 &
                s_pid=$!
            fi
            stack_taken=1
        fi
        if [ "$MODE" = "lab" ] && [ "$dump_taken" -eq 0 ] && [ -n "$T_DUMP" ]; then
            local ptrace_scope
            ptrace_scope="$(cat /proc/sys/kernel/yama/ptrace_scope 2>/dev/null || echo 1)"
            if [ "$(id -u)" -eq 0 ] || [ "$ptrace_scope" -eq 0 ]; then
                local dmp="$WORK_ROOT/${wid}.dmp"
                $T_DUMP collect -p "$pid" -o "$dmp" >/dev/null 2>&1 || true
                if [ -s "$dmp" ]; then
                    if [ -n "$T_SYMBOL" ]; then $T_SYMBOL "$dmp" >/dev/null 2>&1 || true; fi
                    $T_DUMP analyze "$dmp" -c "clrthreads" -c "syncblk" -c "dumpheap -stat" -c "exit" >"$BARE_DIR/${wid}-dump.txt" 2>&1 || true
                    rm -f "$dmp"
                fi
            elif [ "${DUMP_SKIP_LOGGED:-0}" -eq 0 ]; then
                echo " SKIP: dotnet-dump disabled (non-root with yama ptrace_scope=$ptrace_scope)" >&2
                DUMP_SKIP_LOGGED=1
            fi
            dump_taken=1
        fi
        if [ "$timeout_sec" -gt 0 ]; then
            local now_ns elapsed_s
            now_ns=$(date +%s%N)
            elapsed_s=$(( (now_ns - t0) / 1000000000 ))
            if [ "$elapsed_s" -ge "$timeout_sec" ]; then
                timed_out=1
                kill -TERM "$pid" 2>/dev/null || true
                local grace=0
                while kill -0 "$pid" 2>/dev/null && [ "$grace" -lt 20 ]; do
                    sleep 0.1
                    grace=$((grace + 1))
                done
                if kill -0 "$pid" 2>/dev/null; then
                    kill -KILL "$pid" 2>/dev/null || true
                fi
                break
            fi
        fi
        sleep 0.02
    done

    local rc=0
    wait "$pid" || rc=$?
    t1=$(date +%s%N)
    if [ -n "$c_pid" ]; then kill -INT "$c_pid" 2>/dev/null || true; wait "$c_pid" 2>/dev/null || true; fi
    if [ -n "$g_pid" ]; then kill -INT "$g_pid" 2>/dev/null || true; wait "$g_pid" 2>/dev/null || true; fi
    if [ -n "$s_pid" ]; then wait "$s_pid" 2>/dev/null || true; fi

    if [ "$timed_out" -eq 1 ]; then
        if [ "$rc" -ne 0 ] && [ "$rc" -ne 143 ] && [ "$rc" -ne 137 ]; then
            echo " FAIL (exit $rc)" >&2
            if [ -s "$logf" ]; then tail -n 30 "$logf" >&2; fi
            return 1
        fi
    elif [ "$rc" -ne 0 ]; then
        echo " FAIL (exit $rc)" >&2
        if [ -s "$logf" ]; then tail -n 30 "$logf" >&2; fi
        return 1
    fi

    if [ -s "$logf" ] && grep -qE '\[WRN\]|\[ERR\]' "$logf"; then
        echo "" >&2
        grep -E '\[WRN\]|\[ERR\]' "$logf" | head -n 10 >&2 || true
    fi

    for gdf in base after; do
        if [ -s "$BARE_DIR/${wid}-${gdf}.gcdump" ] && [ -n "$T_GCDUMP" ]; then
            $T_GCDUMP report "$BARE_DIR/${wid}-${gdf}.gcdump" >"$BARE_DIR/${wid}-gcdump-${gdf}.txt" 2>&1 || echo "WARN: dotnet-gcdump report failed for $wid-$gdf" >&2
        fi
    done

    # Prune 0-byte, banner-only, or error-only diagnostic artifacts (report warning first).
    if [ -f "$BARE_DIR/${wid}-counters.json" ]; then
        if ! python3 -c "import json,sys;d=json.load(open(sys.argv[1]));sys.exit(0 if d.get('Events') else 1)" "$BARE_DIR/${wid}-counters.json" 2>/dev/null; then
            echo "WARN: $wid dotnet-counters captured 0 events (pruned)" >&2
            rm -f "$BARE_DIR/${wid}-counters.json"
        fi
    fi
    if [ -f "$BARE_DIR/${wid}-gcstats.txt" ]; then
        if ! grep -q '^_______#' "$BARE_DIR/${wid}-gcstats.txt" 2>/dev/null; then
            echo "WARN: $wid dotnet-gcstats produced no table (pruned)" >&2
            rm -f "$BARE_DIR/${wid}-gcstats.txt"
        fi
    fi
    if [ -f "$BARE_DIR/${wid}-stack.txt" ] && grep -qiE '^\[ERROR\]|Unable to connect|No matching process|ServerErrorException|ServerNotAvailableException' "$BARE_DIR/${wid}-stack.txt"; then
        echo "WARN: $wid dotnet-stack capture failed (pruned)" >&2
        rm -f "$BARE_DIR/${wid}-stack.txt"
    fi
    if [ -f "$BARE_DIR/${wid}-pstacks.txt" ] && grep -qiE '^Error:|Access to the path|unauthorized operation|Unhandled exception|Could not attach|not running' "$BARE_DIR/${wid}-pstacks.txt"; then
        echo "WARN: $wid pstacks capture failed (pruned)" >&2
        rm -f "$BARE_DIR/${wid}-pstacks.txt"
    fi
    for f in "$BARE_DIR/${wid}.log" "$BARE_DIR/${wid}-pstacks.txt" "$BARE_DIR/${wid}-stack.txt" "$BARE_DIR/${wid}-threads.txt" "$BARE_DIR/${wid}-gcdump-base.txt" "$BARE_DIR/${wid}-gcdump-after.txt" "$BARE_DIR/${wid}-base.gcdump" "$BARE_DIR/${wid}-after.gcdump"; do
        if [ -f "$f" ] && [ ! -s "$f" ]; then rm -f "$f"; fi
    done

    elapsed_ms=$(awk -v a="$t0" -v b="$t1" 'BEGIN{printf "%.2f", (b-a)/1e6}')
    local cpu_1c cpu_all peak_mb priv_mb mbps io_rate hf_bytes
    cpu_1c=$(awk -v t="$cpu_ticks" -v h="$HZ" -v ms="$elapsed_ms" 'BEGIN{printf "%.2f", (ms>0 ? (t/h)/(ms/1000.0)*100.0 : 0)}')
    cpu_all=$(awk -v c="$cpu_1c" -v n="$CORES" 'BEGIN{printf "%.2f", c/n}')
    peak_mb=$(awk -v k="$peak_kb" 'BEGIN{printf "%.1f", k/1024.0}')
    local priv_kb=$peak_anon_kb
    if [ "$priv_kb" -eq 0 ]; then priv_kb=$peak_kb; fi
    priv_mb=$(awk -v k="$priv_kb" 'BEGIN{printf "%.1f", k/1024.0}')
    hf_bytes=$((majflt * PAGE_SIZE))
    printf " done (%.1fs, %s MB RSS, %s threads)\n" "$(awk -v ms="$elapsed_ms" 'BEGIN{print ms/1000.0}')" "$peak_mb" "$threads"
    io_rate=$(awk -v b="$io_bytes" -v ms="$elapsed_ms" 'BEGIN{printf "%.1f", (ms>0 && b>0 ? (b/1048576.0)/(ms/1000.0) : 0)}')
    if [ "$payload_bytes" -gt 0 ]; then
        mbps=$(awk -v b="$payload_bytes" -v ms="$elapsed_ms" 'BEGIN{printf "%.1f", (ms>0 ? (b/1048576.0)/(ms/1000.0) : 0)}')
    else
        mbps="null"
    fi

    python3 - <<PY >>"$WORKLOADS_NDJSON"
import json
print(json.dumps({
    "id": "$wid",
    "target": "$target",
    "name": "$name",
    "phase": "$phase",
    "elapsed_ms": $elapsed_ms,
    "samples_ms": [$elapsed_ms],
    "cpu_1c_pct": $cpu_1c,
    "cpu_all_pct": $cpu_all,
    "private_mb": $priv_mb,
    "peak_ws_mb": $peak_mb,
    "io_bytes": $io_bytes if $read_proc_io == 1 else None,
    "io_rate_mbps": $io_rate if ($read_proc_io == 1 and $io_bytes > 0) else None,
    "hard_fault_bytes": $hf_bytes,
    "handles": $fds,
    "threads": $threads,
    "mbps": None if "$mbps" == "null" else float("$mbps"),
}))
PY
}

if [ "$MODE" = "lab" ]; then
    TT_IDLE_S=8; TT_FILES=3000; TT_DUR="full"; CP_MB=256
else
    TT_IDLE_S=5; TT_FILES=500; TT_DUR="full"; CP_MB=32
fi

prewarm_tictack() {
    local tt_cmd="$1" d="$WORK_ROOT/tt-prewarm"
    mkdir -p "$d/src" "$d/dst" "$d/state"
    cat >"$d/cfg.yaml" <<EOF
sources:
  - path: '$d/src'
    destination: '$d/dst'
    state_db_path: '$d/state'
    debounce_seconds: 1
logging:
  level: warning
  path: '$d/tictack.log'
  console: false
  os_notifications: false
  os_prompts: false
EOF
    chmod 700 "$d"
    chmod 600 "$d/cfg.yaml"
    bash -c "exec $tt_cmd --once --config '$d/cfg.yaml'" >/dev/null 2>&1 || { echo "ERROR: TicTack pre-warm failed" >&2; exit 1; }
    rm -rf "$d"
}

prewarm_corpus() {
    local src_vol="$1" d="$WORK_ROOT/cp-prewarm"
    mkdir -p "$d/store" "$d/state"
    head -c 4194304 "$src_vol" >"$d/vol.raw"
    cat >"$d/corpus.yaml" <<EOF
store_path: '$d/store'
state_db_path: '$d/state'
chunk_mib: 4
compression:
  level: 3
logging:
  level: info
  console: false
  os_notifications: false
  os_prompts: false
EOF
    chmod 700 "$d"
    chmod 600 "$d/corpus.yaml"
    "$DOTNET" "$CORPUS_DLL" --config "$d/corpus.yaml" --image --volume "$d/vol.raw" --name prewarm --inline --full >/dev/null 2>&1 || { echo "ERROR: Corpus pre-warm failed" >&2; exit 1; }
    rm -rf "$d"
}

run_tictack_workloads() {
    local kind="$1" tt_cmd="$2"
    echo "=== [4/5] ($kind) TicTack Idle + Active Max-Load ==="
TT_IDLE_DIR="$WORK_ROOT/tt-idle"
mkdir -p "$TT_IDLE_DIR/src" "$TT_IDLE_DIR/dst" "$TT_IDLE_DIR/state"
cat >"$TT_IDLE_DIR/cfg.yaml" <<EOF
sources:
  - path: '$TT_IDLE_DIR/src'
    destination: '$TT_IDLE_DIR/dst'
    state_db_path: '$TT_IDLE_DIR/state'
    debounce_seconds: 1
logging:
  level: warning
  path: '$TT_IDLE_DIR/tictack.log'
  console: false
  os_notifications: false
  os_prompts: false
EOF
chmod 700 "$TT_IDLE_DIR"
chmod 600 "$TT_IDLE_DIR/cfg.yaml"

TT_CMD="$tt_cmd"
prewarm_tictack "$TT_CMD"

measure_proc "tt-idle" "TicTackSv" "idle" "idle" 0 \
    "$TT_CMD --cli --config '$TT_IDLE_DIR/cfg.yaml'" "full" "$TT_IDLE_S"

TT_DIR="$WORK_ROOT/tt-load"
mkdir -p "$TT_DIR/src" "$TT_DIR/dst" "$TT_DIR/state"
python3 - <<PY
import os, sys
root = "$TT_DIR/src"
n = $TT_FILES
step = max(1, n // 20)
payload = b"TicTackMaxLoadPayload0123456789ABCDEF\n" * 64
for i in range(n):
    d = os.path.join(root, f"b{i // 500:03d}")
    os.makedirs(d, exist_ok=True)
    with open(os.path.join(d, f"f{i:06d}.dat"), "wb") as f:
        f.write(payload)
    if (i + 1) % step == 0 or (i + 1) == n:
        pct = int((i + 1) * 100 / n)
        bars = pct // 5
        sys.stdout.write(f"\r  Fixture [{'#' * bars}{'-' * (20 - bars)}] {pct:3d}% ({i + 1}/{n})")
        sys.stdout.flush()
print()
PY
TT_BYTES=$(du -sb "$TT_DIR/src" | cut -f1)
cat >"$TT_DIR/cfg.yaml" <<EOF
sources:
  - path: '$TT_DIR/src'
    destination: '$TT_DIR/dst'
    state_db_path: '$TT_DIR/state'
    debounce_seconds: 0
    sync:
      verification: date_and_size
      durability: $TT_DUR
      initial_sync_workers: 4
logging:
  level: info
  path: '$TT_DIR/tictack.log'
  console: false
  os_notifications: false
  os_prompts: false
EOF
cat >"$TT_DIR/cfg-hash.yaml" <<EOF
sources:
  - path: '$TT_DIR/src'
    destination: '$TT_DIR/dst'
    state_db_path: '$TT_DIR/state'
    debounce_seconds: 0
    sync:
      verification: hash
      durability: $TT_DUR
      initial_sync_workers: 4
logging:
  level: info
  path: '$TT_DIR/tictack.log'
  console: false
  os_notifications: false
  os_prompts: false
EOF
chmod 700 "$TT_DIR"
chmod 600 "$TT_DIR/cfg.yaml" "$TT_DIR/cfg-hash.yaml"

measure_proc "tt-cold" "TicTackSv" "cold-initial-${TT_FILES}" "load" "$TT_BYTES" \
    "$TT_CMD --once --config '$TT_DIR/cfg.yaml'" "full"
measure_proc "tt-warm" "TicTackSv" "warm-noop-${TT_FILES}" "load" 0 \
    "$TT_CMD --once --config '$TT_DIR/cfg.yaml'" "light"
if [ "$MODE" = "lab" ]; then
    rm -rf "$TT_DIR/dst" "$TT_DIR/state"
    measure_proc "tt-hash" "TicTackSv" "hash-verify-${TT_FILES}" "load" "$TT_BYTES" \
        "$TT_CMD --once --config '$TT_DIR/cfg-hash.yaml'" "light"
fi
}

run_corpus_workloads() {
    local kind="$1"
    echo "=== [5/5] ($kind) Corpus Max-Load (Full / Inc / GC / DeepVerify / VHDX / OVA) ==="
CP_DIR="$WORK_ROOT/corpus-load"
mkdir -p "$CP_DIR/store" "$CP_DIR/state" "$CP_DIR/out"
python3 - <<PY
import os
p = "$CP_DIR/vol.raw"
pattern = b"Windows\\\\System32\\\\ntoskrnl.exe - Corpus payload 0123456789ABCDEF\n"
block_text = (pattern * ((65536 // len(pattern)) + 1))[:65536]
block_zero = b"\x00" * 65536
with open(p, "wb") as f:
    for i in range($CP_MB * 16):
        if i % 4 == 0:
            f.write(block_zero)
        elif i % 4 == 3:
            f.write(os.urandom(65536))
        else:
            f.write(block_text)
PY
CP_BYTES=$((CP_MB * 1024 * 1024))
cat >"$CP_DIR/corpus.yaml" <<EOF
store_path: '$CP_DIR/store'
state_db_path: '$CP_DIR/state'
chunk_mib: 4
compression:
  level: 3
logging:
  level: info
  console: false
  os_notifications: false
  os_prompts: false
retention:
  keep_last: 2
EOF
chmod 700 "$CP_DIR"
chmod 600 "$CP_DIR/corpus.yaml"
prewarm_corpus "$CP_DIR/vol.raw"

measure_proc "cp-full" "Corpus" "image-full-${CP_MB}MiB" "load" "$CP_BYTES" \
    "'$DOTNET' '$CORPUS_DLL' --config '$CP_DIR/corpus.yaml' --image --volume '$CP_DIR/vol.raw' --name bench --inline --full" "full"
python3 -c "
p = '$CP_DIR/vol.raw'
with open(p, 'r+b') as f:
    f.seek(4 * 1024 * 1024)
    f.write(b'DIRTY' * 1024)
"
measure_proc "cp-inc" "Corpus" "image-inc-${CP_MB}MiB" "load" "$CP_BYTES" \
    "'$DOTNET' '$CORPUS_DLL' --config '$CP_DIR/corpus.yaml' --image --volume '$CP_DIR/vol.raw' --name bench --inline --incremental" "light"
measure_proc "cp-verify" "Corpus" "deep-verify" "load" "$CP_BYTES" \
    "'$DOTNET' '$CORPUS_DLL' --config '$CP_DIR/corpus.yaml' --deep-verify --snapshot 2" "light"
measure_proc "cp-vhdx" "Corpus" "export-vhdx-${CP_MB}MiB" "load" "$CP_BYTES" \
    "'$DOTNET' '$CORPUS_DLL' --config '$CP_DIR/corpus.yaml' --export-vhdx --snapshot 2 --out '$CP_DIR/out/disk.vhdx'" "light"
measure_proc "cp-ova" "Corpus" "export-ova-${CP_MB}MiB" "load" "$CP_BYTES" \
    "'$DOTNET' '$CORPUS_DLL' --config '$CP_DIR/corpus.yaml' --export-ova --snapshot 2 --out '$CP_DIR/out/disk.ova'" "light"
measure_proc "cp-gc" "Corpus" "gc-prune" "load" 0 \
    "'$DOTNET' '$CORPUS_DLL' --config '$CP_DIR/corpus.yaml' --gc --confirm" "light"
}

write_run_summary_meta() {
    local kind="$1"
    python3 - <<PY >"$BARE_DIR/workloads.json"
import json
rows = [json.loads(line) for line in open("$WORKLOADS_NDJSON") if line.strip()]
print(json.dumps(rows, indent=2))
PY

python3 - <<PY >"$BARE_DIR/meta.json"
import json, os, platform, subprocess
sha = "unknown"
try:
    sha = subprocess.check_output(["git", "-C", "$REPO_ROOT", "rev-parse", "--short", "HEAD"], text=True).strip()
except Exception:
    pass
print(json.dumps({
    "timestamp": "$TS",
    "os": "linux",
    "arch": platform.machine(),
    "cpus": os.cpu_count(),
    "mode": "$MODE",
    "runtime": "$kind",
    "git_sha": sha,
    "pmu": "locked" if open("/proc/sys/kernel/perf_event_paranoid").read().strip() not in ("-1", "0", "1") else "unlocked",
    "cache_dropped": False,
}, indent=2))
PY

# Prune empty build/static logs too
for f in "$BARE_DIR/ast-grep.log" "$BARE_DIR/semgrep.log"; do
    if [ -f "$f" ] && [ ! -s "$f" ]; then rm -f "$f"; fi
done
}

run_perf_body() {
    local kind="$1" tt_cmd="$2" run_corpus="$3" run_tests="$4"
    OUT_DIR="$PASS_BASE/$kind"
    BARE_DIR="$OUT_DIR/bare"
    WORK_ROOT="$OUT_DIR/scratch"
    mkdir -p "$OUT_DIR" "$BARE_DIR" "$WORK_ROOT"
    cp "$BASE_OUT_DIR/bare/build-tictack.log" "$BARE_DIR/" 2>/dev/null || true
    if [ "$kind" = "jit" ]; then
        cp "$BASE_OUT_DIR/bare/build-corpus.log" "$BARE_DIR/" 2>/dev/null || true
    else
        cp "$BASE_OUT_DIR/bare/build-tictack-aot.log" "$BARE_DIR/" 2>/dev/null || true
    fi
    run_perf_tests "$kind" "$run_tests"
    WORKLOADS_NDJSON="$BARE_DIR/workloads.ndjson"
    : >"$WORKLOADS_NDJSON"
    HZ=$(getconf CLK_TCK 2>/dev/null || echo 100)
    PAGE_SIZE=$(getconf PAGESIZE 2>/dev/null || echo 4096)
    CORES=$(nproc 2>/dev/null || echo 1)
    run_tictack_workloads "$kind" "$tt_cmd"
    if [ "$run_corpus" -eq 1 ]; then run_corpus_workloads "$kind"; fi
    write_run_summary_meta "$kind"
}

build_release_bins
PASS_BASE="$BASE_OUT_DIR"
jit_rc=0
run_tests_jit=0
[ "$MODE" != "lab" ] && run_tests_jit=1
for attempt in 1 2; do
    if [ "$attempt" -eq 2 ]; then
        PASS_BASE="${BASE_OUT_DIR}-confirm"
        mkdir -p "$PASS_BASE"
        ln -sfn "$PASS_BASE" "$REPO_ROOT/perf-out/latest"
    fi
    run_perf_body "jit" "'$DOTNET' '$TICTACK_DLL'" 1 "$run_tests_jit"
    python3 "$REPO_ROOT/perf/summarize.py" "$PASS_BASE/jit"
    set +e
    python3 "$REPO_ROOT/perf/delta.py" "$PASS_BASE/jit/perf-summary.json" "$BASELINE" --mode "$MODE"
    jit_rc=$?
    set -e
    if [ "$jit_rc" -eq 0 ] || [ "$MODE" != "ci" ] || [ ! -f "$BASELINE" ] || [ "$attempt" -eq 2 ]; then
        break
    fi
    SHOULD_RERUN="$(python3 - "$REPO_ROOT/perf" "$PASS_BASE/jit/perf-summary.json" "$BASELINE" <<'PY'
import sys
sys.path.insert(0, sys.argv[1])
import delta

_, regrs = delta.compare(sys.argv[2], sys.argv[3], "ci")
cur = delta.extract_metrics(delta.json.loads(open(sys.argv[2], encoding="utf-8").read()))
noisy_kinds = {"latency", "unit_latency", "unit_perf", "memory", "heap", "cycles", "ampl"}
if regrs and all(cur.get((s, m), (None, None))[1] in noisy_kinds for s, m, _, _, _ in regrs):
    print("1")
PY
)"
    if [ "$SHOULD_RERUN" != "1" ]; then
        break
    fi
    echo "WARN: Re-running TicTack JIT perf once for confirmation" >&2
done

PASS_BASE="$BASE_OUT_DIR"
aot_rc=0
run_perf_body "aot" "'$AOT_BIN'" 0 0
python3 "$REPO_ROOT/perf/summarize.py" "$BASE_OUT_DIR/aot"
set +e
python3 "$REPO_ROOT/perf/delta.py" "$BASE_OUT_DIR/aot/perf-summary.json" "$BASELINE" --mode "$MODE"
aot_rc=$?
set -e

if [ "$jit_rc" -ne 0 ] || [ "$aot_rc" -ne 0 ]; then
    exit 1
fi
exit 0
