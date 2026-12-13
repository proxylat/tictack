#!/usr/bin/env bash
# CI + local performance & telemetry harness for TicTack and Corpus.
# Wires dotnet-counters, dotnet-gcstats, dotnet-gcdump, dotnet-pstacks,
# OS resource counters, Category=Perf tests, and static/quality metrics,
# then runs perf/summarize.py + perf/delta.py.
set -uo pipefail
export TICTACK_DISABLE_ALERTS=1

ORIG_ARGS=("$@")
MODE="ci"
OUT_DIR=""
BASELINE=""
SKIP_TESTS=0
AOT_EXE=""
WITH_DUMP=0

while [ $# -gt 0 ]; do
    case "$1" in
        --mode) MODE="${2:-ci}"; shift ;;
        --out) OUT_DIR="${2:-}"; shift ;;
        --baseline) BASELINE="${2:-}"; shift ;;
        --skip-tests) SKIP_TESTS=1 ;;
        --aot-exe) AOT_EXE="${2:-}"; shift ;;
        --dump) WITH_DUMP=1 ;;
        -h|--help)
            echo "Usage: $0 [--mode ci|lab] [--out DIR] [--baseline JSON] [--skip-tests] [--aot-exe PATH] [--dump]"
            exit 0 ;;
        *) echo "Unknown flag: $1" >&2; exit 2 ;;
    esac
    shift
done

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="$(command -v dotnet || true)"
export PATH="$HOME/.dotnet/tools:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1

TS="$(date +%Y%m%d-%H%M%S)"
[ -z "$OUT_DIR" ] && OUT_DIR="$REPO_ROOT/perf-out/$TS-$MODE"
BARE_DIR="$OUT_DIR/bare"
mkdir -p "$OUT_DIR" "$BARE_DIR"
ln -sfn "$OUT_DIR" "$REPO_ROOT/perf-out/latest"
[ -z "$BASELINE" ] && BASELINE="$REPO_ROOT/perf/baselines/linux.json"

WORK_ROOT="$OUT_DIR/scratch"
mkdir -p "$WORK_ROOT"
cleanup() {
    pkill -P $$ 2>/dev/null || true
    rm -rf "$WORK_ROOT" "$OUT_DIR/bin-tt" "$OUT_DIR/obj-tt" 2>/dev/null || true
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

echo "=== [1/5] Build Release (TicTack + Corpus) ==="
TICTACK_DIR="$REPO_ROOT/src/bin/Release/net10.0-windows"
if ! "$DOTNET" build "$REPO_ROOT/src/TicTack.csproj" -c Release -v q --nologo >"$BARE_DIR/build-tictack.log" 2>&1; then
    TICTACK_DIR="$OUT_DIR/bin-tt"
    "$DOTNET" build "$REPO_ROOT/src/TicTack.csproj" -c Release -p:BaseIntermediateOutputPath="$OUT_DIR/obj-tt/" -p:GenerateAssemblyInfo=false -p:GenerateTargetFrameworkAttribute=false -o "$TICTACK_DIR" -v q --nologo >"$BARE_DIR/build-tictack.log" 2>&1 || true
fi
if ! "$DOTNET" build "$REPO_ROOT/corpus/Corpus.csproj" -c Release -v q --nologo >"$BARE_DIR/build-corpus.log" 2>&1; then
    echo "ERROR: Corpus.csproj build failed (see $BARE_DIR/build-corpus.log)" >&2
    exit 1
fi
WARN_COUNT=$(cat "$BARE_DIR/build-tictack.log" "$BARE_DIR/build-corpus.log" 2>/dev/null | grep -cE ': warning [A-Z]{2,}[0-9]+' || true)
WARN_COUNT=${WARN_COUNT:-0}

TICTACK_DLL="$TICTACK_DIR/TicTackSv.dll"
CORPUS_DLL="$REPO_ROOT/corpus/bin/Release/net10.0-windows/Corpus.dll"
if [ ! -f "$TICTACK_DLL" ]; then
    echo "ERROR: TicTackSv.dll not built (see $BARE_DIR/build-tictack.log)" >&2
    exit 1
fi
if [ ! -f "$CORPUS_DLL" ]; then
    echo "ERROR: Corpus.dll not built (see $BARE_DIR/build-corpus.log)" >&2
    exit 1
fi

TESTS_FAILED=0
if [ "$SKIP_TESTS" -eq 0 ]; then
    echo "=== [2/5] Category=Perf Tests (TicTack + Corpus) ==="
    "$DOTNET" test "$REPO_ROOT/tests/TicTack.Tests.csproj" -c Release --filter "Category=Perf&Category!=Windows" --logger "console;verbosity=detailed" -- xunit.parallelizeTestCollections=false >"$BARE_DIR/tictack-perf-tests.log" 2>&1 || TESTS_FAILED=$((TESTS_FAILED + 1))
    "$DOTNET" test "$REPO_ROOT/corpus/tests/Corpus.Tests.csproj" -c Release --filter "Category=Perf" --logger "console;verbosity=detailed" -- xunit.parallelizeTestCollections=false >"$BARE_DIR/corpus-perf-tests.log" 2>&1 || TESTS_FAILED=$((TESTS_FAILED + 1))
fi

python3 - <<PY >"$BARE_DIR/quality.json"
import json
print(json.dumps({
    "build_warnings": $WARN_COUNT,
    "tests_failed": $TESTS_FAILED,
    "semgrep_findings": None,
    "ast_grep_findings": None,
    "ripwire_gating": None,
}, indent=2))
PY

WORKLOADS_NDJSON="$BARE_DIR/workloads.ndjson"
: >"$WORKLOADS_NDJSON"
HZ=$(getconf CLK_TCK 2>/dev/null || echo 100)
PAGE_SIZE=$(getconf PAGESIZE 2>/dev/null || echo 4096)
CORES=$(nproc 2>/dev/null || echo 1)

# Helper: run a background command with counters/gcstats/gcdump/stack & /proc telemetry
measure_proc() {
    local wid="$1" target="$2" name="$3" phase="$4" payload_bytes="$5" cmd="$6" depth="${7:-full}"
    local logf="$BARE_DIR/${wid}.log"
    local t0 t1 elapsed_ms pid c_pid g_pid peak_kb=0 peak_anon_kb=0 threads=0 fds=0 cpu_ticks=0 io_bytes=0 majflt=0

    printf "  -> Running %s (%s)..." "$target" "$name"
    t0=$(date +%s%N)
    bash -c "exec $cmd" >"$logf" 2>&1 &
    pid=$!

    for _ in $(seq 1 20); do
        [ -d "/proc/$pid" ] || break
        ls -d /tmp/dotnet-diagnostic-"$pid"-* >/dev/null 2>&1 && break
        sleep 0.05
    done

    if [ -n "$T_COUNTERS" ] && [ -d "/proc/$pid" ]; then
        local prov="System.Runtime,$target"
        [ "$target" = "TicTackSv" ] && prov="System.Runtime,TicTack"
        $T_COUNTERS collect -p "$pid" --counters "$prov" --refresh-interval 1 --format json --duration 00:01:00 -o "$BARE_DIR/${wid}-counters.json" >/dev/null 2>&1 &
        c_pid=$!
    fi
    if [ "$depth" = "full" ] && [ -n "$T_GCSTATS" ] && [ -d "/proc/$pid" ]; then
        timeout -s INT 45 $T_GCSTATS "$pid" >"$BARE_DIR/${wid}-gcstats.txt" 2>&1 &
        g_pid=$!
    fi
    if [ "$depth" = "full" ] && { [ "$MODE" = "lab" ] || [ "$WITH_DUMP" -eq 1 ]; } && [ -n "$T_GCDUMP" ] && [ -d "/proc/$pid" ]; then
        timeout 15 $T_GCDUMP collect -p "$pid" -o "$BARE_DIR/${wid}-base.gcdump" >/dev/null 2>&1 || true
    fi

    local stack_taken=0 dump_taken=0
    while kill -0 "$pid" 2>/dev/null; do
        if [ -r "/proc/$pid/status" ]; then
            local rss anon th fd
            rss=$(awk '/^VmRSS:/{print $2; exit}' "/proc/$pid/status" 2>/dev/null | tr -dc '0-9')
            anon=$(awk '/^RssAnon:/{print $2; exit}' "/proc/$pid/status" 2>/dev/null | tr -dc '0-9')
            th=$(awk '/^Threads:/{print $2; exit}' "/proc/$pid/status" 2>/dev/null | tr -dc '0-9')
            fd=$(ls "/proc/$pid/fd" 2>/dev/null | wc -l | tr -dc '0-9')
            rss=${rss:-0}; anon=${anon:-0}; th=${th:-0}; fd=${fd:-0}
            [ "$rss" -gt "$peak_kb" ] && peak_kb=$rss
            [ "$anon" -gt "$peak_anon_kb" ] && peak_anon_kb=$anon
            [ "$th" -gt "$threads" ] && threads=$th
            [ "$fd" -gt "$fds" ] && fds=$fd
            local st mf
            st=$(awk '{print $14+$15; exit}' "/proc/$pid/stat" 2>/dev/null | tr -dc '0-9')
            mf=$(awk '{print $12; exit}' "/proc/$pid/stat" 2>/dev/null | tr -dc '0-9')
            st=${st:-0}; mf=${mf:-0}
            [ "$st" -gt "$cpu_ticks" ] && cpu_ticks=$st
            [ "$mf" -gt "$majflt" ] && majflt=$mf
        fi
        if [ -r "/proc/$pid/io" ]; then
            local iob
            iob=$(awk '/^(read_bytes|write_bytes):/{s+=$2} END{printf "%d", s+0}' "/proc/$pid/io" 2>/dev/null | tr -dc '0-9')
            iob=${iob:-0}
            [ "$iob" -gt "$io_bytes" ] && io_bytes=$iob
        fi
        if [ "$stack_taken" -eq 0 ]; then
            ps -L -p "$pid" -o lwp,stat,wchan:24,comm >"$BARE_DIR/${wid}-threads.txt" 2>/dev/null || true
            if [ "$depth" = "full" ] && [ -n "$T_STACK" ]; then
                timeout 15 $T_STACK report -p "$pid" >"$BARE_DIR/${wid}-stack.txt" 2>&1 || true
            fi
            stack_taken=1
        fi
        if [ "$WITH_DUMP" -eq 1 ] && [ "$dump_taken" -eq 0 ] && [ -n "$T_DUMP" ]; then
            local dmp="$WORK_ROOT/${wid}.dmp"
            $T_DUMP collect -p "$pid" -o "$dmp" >/dev/null 2>&1 || true
            if [ -s "$dmp" ]; then
                [ -n "$T_SYMBOL" ] && $T_SYMBOL "$dmp" >/dev/null 2>&1 || true
                $T_DUMP analyze "$dmp" -c "clrthreads" -c "syncblk" -c "dumpheap -stat" -c "exit" >"$BARE_DIR/${wid}-dump.txt" 2>&1 || true
                rm -f "$dmp"
            fi
            dump_taken=1
        fi
        sleep 0.2
    done

    wait "$pid" || true
    t1=$(date +%s%N)
    [ -n "${c_pid:-}" ] && kill -INT "$c_pid" 2>/dev/null && wait "$c_pid" 2>/dev/null || true
    [ -n "${g_pid:-}" ] && kill -INT "$g_pid" 2>/dev/null && wait "$g_pid" 2>/dev/null || true

    for gdf in base after; do
        if [ -s "$BARE_DIR/${wid}-${gdf}.gcdump" ] && [ -n "$T_GCDUMP" ]; then
            $T_GCDUMP report "$BARE_DIR/${wid}-${gdf}.gcdump" >"$BARE_DIR/${wid}-gcdump-${gdf}.txt" 2>&1 || true
        fi
    done

    # Prune 0-byte, banner-only, or error-only diagnostic artifacts.
    if [ -f "$BARE_DIR/${wid}-counters.json" ]; then
        python3 -c "import json,sys;d=json.load(open(sys.argv[1]));sys.exit(0 if d.get('Events') else 1)" "$BARE_DIR/${wid}-counters.json" 2>/dev/null \
            || rm -f "$BARE_DIR/${wid}-counters.json"
    fi
    if [ -f "$BARE_DIR/${wid}-gcstats.txt" ]; then
        grep -q '^_______#' "$BARE_DIR/${wid}-gcstats.txt" 2>/dev/null || rm -f "$BARE_DIR/${wid}-gcstats.txt"
    fi
    [ -f "$BARE_DIR/${wid}-stack.txt" ] && grep -qiE '^\[ERROR\]|Unable to connect|No matching process|ServerErrorException|ServerNotAvailableException' "$BARE_DIR/${wid}-stack.txt" && rm -f "$BARE_DIR/${wid}-stack.txt"
    [ -f "$BARE_DIR/${wid}-pstacks.txt" ] && grep -qiE '^Error:|Access to the path|unauthorized operation|Unhandled exception|Could not attach|not running' "$BARE_DIR/${wid}-pstacks.txt" && rm -f "$BARE_DIR/${wid}-pstacks.txt"
    for f in "$BARE_DIR/${wid}.log" "$BARE_DIR/${wid}-pstacks.txt" "$BARE_DIR/${wid}-stack.txt" "$BARE_DIR/${wid}-threads.txt" "$BARE_DIR/${wid}-gcdump-base.txt" "$BARE_DIR/${wid}-gcdump-after.txt" "$BARE_DIR/${wid}-base.gcdump" "$BARE_DIR/${wid}-after.gcdump"; do
        [ -f "$f" ] && [ ! -s "$f" ] && rm -f "$f"
    done

    elapsed_ms=$(awk -v a="$t0" -v b="$t1" 'BEGIN{printf "%.2f", (b-a)/1e6}')
    local cpu_1c cpu_all peak_mb priv_mb mbps io_rate hf_bytes
    cpu_1c=$(awk -v t="$cpu_ticks" -v h="$HZ" -v ms="$elapsed_ms" 'BEGIN{printf "%.2f", (ms>0 ? (t/h)/(ms/1000.0)*100.0 : 0)}')
    cpu_all=$(awk -v c="$cpu_1c" -v n="$CORES" 'BEGIN{printf "%.2f", c/n}')
    peak_mb=$(awk -v k="$peak_kb" 'BEGIN{printf "%.1f", k/1024.0}')
    local priv_kb=$peak_anon_kb
    [ "$priv_kb" -eq 0 ] && priv_kb=$peak_kb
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
    "io_bytes": $io_bytes,
    "io_rate_mbps": $io_rate if $io_bytes > 0 else None,
    "hard_fault_bytes": $hf_bytes,
    "handles": $fds,
    "threads": $threads,
    "mbps": None if "$mbps" == "null" else float("$mbps"),
}))
PY
}

echo "=== [4/5] TicTack Idle + Active Max-Load ==="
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
EOF

if [ -n "$AOT_EXE" ] && [ -x "$AOT_EXE" ]; then
    TT_CMD="'$AOT_EXE'"
else
    TT_CMD="'$DOTNET' '$TICTACK_DLL'"
fi

if [ "$MODE" = "lab" ]; then
    TT_IDLE_S=8; TT_FILES=3000; TT_DUR="full"; CP_MB=256
else
    TT_IDLE_S=5; TT_FILES=500; TT_DUR="full"; CP_MB=32
fi

measure_proc "tt-idle" "TicTackSv" "idle" "idle" 0 \
    "timeout -k 2 -s TERM $TT_IDLE_S $TT_CMD --cli --config '$TT_IDLE_DIR/cfg.yaml'" "full"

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
EOF

measure_proc "tt-cold" "TicTackSv" "cold-initial-${TT_FILES}" "load" "$TT_BYTES" \
    "$TT_CMD --once --config '$TT_DIR/cfg.yaml'" "full"
measure_proc "tt-warm" "TicTackSv" "warm-noop-${TT_FILES}" "load" 0 \
    "$TT_CMD --once --config '$TT_DIR/cfg.yaml'" "light"
if [ "$MODE" = "lab" ]; then
    rm -rf "$TT_DIR/dst" "$TT_DIR/state"
    measure_proc "tt-hash" "TicTackSv" "hash-verify-${TT_FILES}" "load" "$TT_BYTES" \
        "$TT_CMD --once --config '$TT_DIR/cfg-hash.yaml'" "light"
fi

echo "=== [5/5] Corpus Max-Load (Full / Inc / GC / DeepVerify / VHDX / OVA) ==="
CP_DIR="$WORK_ROOT/corpus-load"
mkdir -p "$CP_DIR/store" "$CP_DIR/state" "$CP_DIR/out"
python3 - <<PY
import os
p = "$CP_DIR/vol.raw"
pattern = b"Windows\\System32\\ntoskrnl.exe - Corpus payload 0123456789ABCDEF\n"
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
retention:
  keep_last: 2
EOF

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
    "git_sha": sha,
    "pmu": "locked" if open("/proc/sys/kernel/perf_event_paranoid").read().strip() not in ("-1", "0", "1") else "unlocked",
    "cache_dropped": False,
}, indent=2))
PY

# Prune empty build/static logs too
for f in "$BARE_DIR/ast-grep.log" "$BARE_DIR/semgrep.log"; do
    [ -f "$f" ] && [ ! -s "$f" ] && rm -f "$f"
done

python3 "$REPO_ROOT/perf/summarize.py" "$OUT_DIR"
RATCHET_FLAG=""
[ -z "${CI:-}" ] && [ -z "${GITHUB_ACTIONS:-}" ] && RATCHET_FLAG="--auto-ratchet"
set +e
python3 "$REPO_ROOT/perf/delta.py" "$OUT_DIR/perf-summary.json" "$BASELINE" --mode "$MODE" $RATCHET_FLAG
delta_rc=$?
set -e
if [ "$delta_rc" -ne 0 ] && [ "$MODE" = "ci" ] && [ -f "$BASELINE" ] && [ "${TICTACK_PERF_CONFIRMED:-0}" -eq 0 ]; then
    SHOULD_RERUN="$(python3 - "$REPO_ROOT/perf" "$OUT_DIR/perf-summary.json" "$BASELINE" <<'PY'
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
    if [ "$SHOULD_RERUN" = "1" ]; then
        echo "WARN: Re-running TicTack perf once for confirmation" >&2
        exec env TICTACK_PERF_CONFIRMED=1 bash "$0" "${ORIG_ARGS[@]}"
    fi
fi
exit "$delta_rc"
