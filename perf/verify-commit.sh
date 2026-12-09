#!/usr/bin/env bash
# Mandatory pre-push verification gate for TicTack & Corpus:
#   1. Parallel: 0-warning Release builds + tests || Static, CVE & structural gates
#   2. Public perf harness + aligned summary + 3-tier baseline delta gate
#   3. SharpFuzz smoke (when sharpfuzz installed)
set -euo pipefail
export TICTACK_DISABLE_ALERTS=1

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

ALLOW_PARTIAL="${TICTACK_ALLOW_PARTIAL:-0}"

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

echo "=== [1/3] Parallel Build/Tests & Static/CVE Gates ==="
require_tool dotnet >/dev/null
(
  dotnet build src/TicTack.csproj -c Release --no-incremental -v q --nologo
  dotnet build corpus/Corpus.csproj -c Release --no-incremental -v q --nologo
  dotnet build tests/TicTack.Tests.csproj -c Release --no-incremental -v q --nologo
  dotnet build corpus/tests/Corpus.Tests.csproj -c Release --no-incremental -v q --nologo
  dotnet test tests/TicTack.Tests.csproj -c Release --no-build --filter "Category!=Windows&Category!=Perf"
  dotnet test corpus/tests/Corpus.Tests.csproj -c Release --no-build --filter "Category!=Perf"
) >"$LOG_DIR/build-test.log" 2>&1 &
pid_bt=$!

(
  if require_tool python3; then
    python3 -m unittest discover -s perf/tests -v
  fi
  for proj in src/TicTack.csproj corpus/Corpus.csproj; do
    out="$(dotnet list "$proj" package --vulnerable --include-transitive 2>&1)"
    echo "$out"
    if echo "$out" | grep -qE '^\s*>\s'; then
      echo "ERROR: vulnerable NuGet package in $proj:"
      echo "$out"
      exit 1
    fi
  done
  if require_tool ast-grep; then
    ast-grep scan
  fi
  if require_tool semgrep; then
    semgrep --config r/csharp --metrics off --severity ERROR --exclude-rule csharp.lang.security.sqli.csharp-sqli.csharp-sqli --error src corpus
  fi
  if require_tool ripwire; then
    ripwire . --quality-delta --scope="src/**,corpus/**" --legend=compact || true
  fi
) >"$LOG_DIR/static.log" 2>&1 &
pid_st=$!

set +e
wait "$pid_bt"; rc_bt=$?
wait "$pid_st"; rc_st=$?
set -e

echo "--- Build & Tests ---"
cat "$LOG_DIR/build-test.log"
echo "--- Static, CVE & Structural ---"
cat "$LOG_DIR/static.log"
[ "$rc_bt" -eq 0 ] && [ "$rc_st" -eq 0 ] || exit 1

echo "=== [2/3] Perf + Delta Gate ==="
bash perf/run-perf.sh --mode ci --skip-tests

if [ -x fuzz/run-fuzz.sh ] && command -v sharpfuzz >/dev/null 2>&1; then
  echo "=== [3/3] SharpFuzz Smoke ==="
  bash fuzz/run-fuzz.sh --smoke
fi
