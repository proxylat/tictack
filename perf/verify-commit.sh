#!/usr/bin/env bash
# Mandatory pre-push verification gate for TicTack & Corpus:
#   Standalone: delegates to `lab-check --full --all` (runs global secrets/zizmor/pinact/policy + this script)
#   1. Parallel: 0-warning Release builds + tests || Static, CVE & structural gates
#   2. Public perf harness + aligned summary + 3-tier baseline delta gate
#   3. SharpFuzz smoke (when sharpfuzz installed)
set -euo pipefail
export TICTACK_DISABLE_ALERTS=1
export PATH="$HOME/.dotnet/tools:$PATH"

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

if [ "${LAB_CHECK_ACTIVE:-0}" != "1" ] && command -v lab-check >/dev/null 2>&1; then
  exec lab-check --full --all
fi

ALLOW_PARTIAL="${TICTACK_ALLOW_PARTIAL:-0}"

if [ -t 1 ] && [ -z "${NO_COLOR:-}" ]; then
  C_DIM=$'\033[2m'; C_GREEN=$'\033[32m'
  C_YELLOW=$'\033[33m'; C_RED=$'\033[31m'; C_RESET=$'\033[0m'
else
  C_DIM=""; C_GREEN=""; C_YELLOW=""; C_RED=""; C_RESET=""
fi

SUB_PASS=0 SUB_WARN=0 SUB_FAIL=0

print_subbox() {
  local color="$1" badge="$2" name="$3" meta="$4" log_file="$5" empty_msg="$6"
  printf '\n%s┌─ [%s] %s%s ────────────────────────────────────────%s\n' \
    "$color" "$badge" "$name" "$meta" "$C_RESET"
  if [ -n "$log_file" ] && [ -s "$log_file" ]; then
    sed "s/^/${color}│${C_RESET} /" "$log_file"
  else
    printf '%s│%s %s\n' "$color" "$C_RESET" "$empty_msg"
  fi
  printf '%s└────────────────────────────────────────────────────────────%s\n' "$color" "$C_RESET"
}

report_subcheck() {
  local name="$1" rc="$2" log_file="$3"
  if [ "$rc" -ne 0 ]; then
    SUB_FAIL=$((SUB_FAIL + 1))
    print_subbox "$C_RED" "FAIL" "$name" " (exit ${rc})" "$log_file" "(no output — exit ${rc})"
    return 0
  fi
  if [ -s "$log_file" ] && grep -qE '(^|[[:space:]])(WARN:|WARN[[:space:]]|warning\[)' "$log_file" 2>/dev/null; then
    SUB_WARN=$((SUB_WARN + 1))
    print_subbox "$C_YELLOW" "WARN" "$name" "" "$log_file" "(warning — exit 0)"
    return 0
  fi
  SUB_PASS=$((SUB_PASS + 1))
  print_subbox "$C_GREEN" "PASS" "$name" "" "$log_file" "(clean — 0 findings, exit 0)"
}

require_tool() {
  local tool="$1"
  if command -v "$tool" >/dev/null 2>&1; then
    return 0
  fi
  if [ "$ALLOW_PARTIAL" = "1" ]; then
    echo "WARN: required tool missing: $tool; skipping (TICTACK_ALLOW_PARTIAL=1)" >&2
    return 1
  fi
  echo "ERROR: required tool missing: $tool (set TICTACK_ALLOW_PARTIAL=1 to bypass)" >&2
  exit 1
}

LOG_DIR="${REPO_ROOT}/.git/verify-logs"
mkdir -p "$LOG_DIR"
trap 'rm -rf "$LOG_DIR"' EXIT

echo "=== [1/2] Restore + Parallel Build/Tests & Static/Fuzz Gates ==="
require_tool dotnet >/dev/null

RESTORE_PROJS=(
  src/TicTack.csproj
  tests/TicTack.Tests.csproj
  tests/CrashWorker/CrashWorker.csproj
  corpus/Corpus.csproj
  corpus/tests/Corpus.Tests.csproj
  fuzz/TicTack.Fuzz.csproj
  perf/benchmarks/TicTack.Benchmarks.csproj
)
for proj in "${RESTORE_PROJS[@]}"; do
  dotnet restore "$proj" --locked-mode -v q --nologo
done

(
  dotnet build src/TicTack.csproj -c Release --no-restore --no-incremental -v q --nologo
  dotnet build tests/TicTack.Tests.csproj -c Release --no-restore --no-incremental -v q --nologo
  dotnet test tests/TicTack.Tests.csproj -c Release --no-build --filter "Category!=Windows&Category!=Perf"
) >"$LOG_DIR/tictack.log" 2>&1 &
pid_tt=$!

(
  dotnet build corpus/Corpus.csproj -c Release --no-restore --no-incremental -v q --nologo
  dotnet build corpus/tests/Corpus.Tests.csproj -c Release --no-restore --no-incremental -v q --nologo
  dotnet test corpus/tests/Corpus.Tests.csproj -c Release --no-build --filter "Category!=Perf"
) >"$LOG_DIR/corpus.log" 2>&1 &
pid_co=$!

(
  if require_tool python3; then
    python3 -m unittest discover -s perf/tests -v
  fi
) >"$LOG_DIR/unittest.log" 2>&1 &
pid_ut=$!

(
  for proj in "${RESTORE_PROJS[@]}"; do
    dotnet format "$proj" --verify-no-changes --no-restore
  done
) >"$LOG_DIR/format.log" 2>&1 &
pid_fmt=$!

(
  if require_tool ast-grep; then
    ast-grep scan
  fi
) >"$LOG_DIR/astgrep.log" 2>&1 &
pid_ag=$!

(
  if require_tool semgrep; then
    semgrep --config r/csharp --metrics off --severity ERROR --severity WARNING --disable-version-check --disable-nosem \
      --exclude-rule csharp.lang.security.sqli.csharp-sqli.csharp-sqli \
      --exclude-rule csharp.dotnet-core.path-traversal.runtime-req-file-taint-grpc.runtime-req-file-taint-grpc \
      --exclude-rule csharp.dotnet-core.path-traversal.runtime-req-file-taint.runtime-req-file-taint \
      --exclude-rule csharp.httplistener.path-traversal.runtime-taint.runtime-taint \
      --exclude-rule csharp.dotnet-core.xpath-injection.xpath-taint.xpath-taint \
      --error src corpus
  fi
) >"$LOG_DIR/semgrep.log" 2>&1 &
pid_sg=$!

(
  if require_tool ripwire; then
    ripwire . --quality-delta --scope="src/**,corpus/**" --legend=compact
  fi
) >"$LOG_DIR/ripwire.log" 2>&1 &
pid_rw=$!

pid_py=""
if [ "${LAB_CHECK_ACTIVE:-0}" != "1" ]; then
  (
    if require_tool ruff; then
      ruff check perf/
    fi
    if require_tool bandit; then
      bandit -q -ll -r perf/ -x perf/tests
    fi
  ) >"$LOG_DIR/pylint.log" 2>&1 &
  pid_py=$!
fi

(
  if [ -x fuzz/run-fuzz.sh ] && require_tool sharpfuzz; then
    bash fuzz/run-fuzz.sh --smoke
  fi
) >"$LOG_DIR/fuzz.log" 2>&1 &
pid_fz=$!

set +e
wait "$pid_tt"; rc_tt=$?
wait "$pid_co"; rc_co=$?
wait "$pid_ut"; rc_ut=$?
wait "$pid_fmt"; rc_fmt=$?
wait "$pid_ag"; rc_ag=$?
wait "$pid_sg"; rc_sg=$?
wait "$pid_rw"; rc_rw=$?
rc_py=0
if [ -n "$pid_py" ]; then wait "$pid_py"; rc_py=$?; fi
wait "$pid_fz"; rc_fz=$?
set -e

report_subcheck "TicTack" "$rc_tt" "$LOG_DIR/tictack.log"
report_subcheck "Corpus" "$rc_co" "$LOG_DIR/corpus.log"
report_subcheck "perf-unittest" "$rc_ut" "$LOG_DIR/unittest.log"
report_subcheck "dotnet-format" "$rc_fmt" "$LOG_DIR/format.log"
report_subcheck "ast-grep" "$rc_ag" "$LOG_DIR/astgrep.log"
report_subcheck "semgrep" "$rc_sg" "$LOG_DIR/semgrep.log"
report_subcheck "ripwire" "$rc_rw" "$LOG_DIR/ripwire.log"
if [ -n "$pid_py" ]; then
  report_subcheck "py-lint" "$rc_py" "$LOG_DIR/pylint.log"
fi
report_subcheck "SharpFuzz" "$rc_fz" "$LOG_DIR/fuzz.log"

[ "$SUB_FAIL" -eq 0 ] || exit 1

echo "  [2/2] Perf + Delta Gate..."
set +e
bash perf/run-perf.sh --mode ci >"$LOG_DIR/perf.log" 2>&1
rc_perf=$?
set -e
if [ "$rc_perf" -ne 0 ]; then
  SUB_FAIL=$((SUB_FAIL + 1))
  print_subbox "$C_RED" "FAIL" "perf-delta" " (exit ${rc_perf})" "$LOG_DIR/perf.log" "(no output — exit ${rc_perf})"
  exit 1
elif grep -qE '(^|[[:space:]])WARN\b' "$LOG_DIR/perf.log" 2>/dev/null; then
  SUB_WARN=$((SUB_WARN + 1))
  print_subbox "$C_YELLOW" "WARN" "perf-delta" "" "$LOG_DIR/perf.log" "(warning — exit 0)"
else
  SUB_PASS=$((SUB_PASS + 1))
  print_subbox "$C_GREEN" "PASS" "perf-delta" "" "$LOG_DIR/perf.log" "(clean — exit 0)"
fi

printf '  %sTicTack verify: %s passed · %s warn · %s failed%s\n' \
  "$C_DIM" "$SUB_PASS" "$SUB_WARN" "$SUB_FAIL" "$C_RESET"
