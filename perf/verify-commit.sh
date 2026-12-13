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

echo "=== [1/2] Parallel Build/Tests & Static/CVE/Fuzz Gates ==="
require_tool dotnet >/dev/null

(
  dotnet build src/TicTack.csproj -c Release --no-incremental -v q --nologo
  dotnet build tests/TicTack.Tests.csproj -c Release --no-incremental -v q --nologo
  dotnet test tests/TicTack.Tests.csproj -c Release --no-build --filter "Category!=Windows&Category!=Perf"
) >"$LOG_DIR/tictack.log" 2>&1 &
pid_tt=$!

(
  dotnet build corpus/Corpus.csproj -c Release --no-incremental -v q --nologo
  dotnet build corpus/tests/Corpus.Tests.csproj -c Release --no-incremental -v q --nologo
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
  for proj in src/TicTack.csproj corpus/Corpus.csproj; do
    out="$(dotnet list "$proj" package --vulnerable --include-transitive 2>&1)"
    echo "$out"
    if echo "$out" | grep -qE '^\s*>\s'; then
      echo "ERROR: vulnerable NuGet package in $proj:"
      echo "$out"
      exit 1
    fi
  done
) >"$LOG_DIR/nuget.log" 2>&1 &
pid_ng=$!

(
  for proj in src/TicTack.csproj corpus/Corpus.csproj tests/TicTack.Tests.csproj corpus/tests/Corpus.Tests.csproj fuzz/TicTack.Fuzz.csproj; do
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
    ripwire . --quality-delta --scope="src/**,corpus/**" --legend=compact || true
  fi
) >"$LOG_DIR/ripwire.log" 2>&1 &
pid_rw=$!

(
  if require_tool ruff; then
    ruff check perf/*.py
  fi
  if require_tool bandit; then
    bandit -q -ll perf/*.py
  fi
) >"$LOG_DIR/pylint.log" 2>&1 &
pid_py=$!

(
  if [ -x fuzz/run-fuzz.sh ] && command -v sharpfuzz >/dev/null 2>&1; then
    bash fuzz/run-fuzz.sh --smoke
  fi
) >"$LOG_DIR/fuzz.log" 2>&1 &
pid_fz=$!

set +e
wait "$pid_tt"; rc_tt=$?
wait "$pid_co"; rc_co=$?
wait "$pid_ut"; rc_ut=$?
wait "$pid_ng"; rc_ng=$?
wait "$pid_fmt"; rc_fmt=$?
wait "$pid_ag"; rc_ag=$?
wait "$pid_sg"; rc_sg=$?
wait "$pid_rw"; rc_rw=$?
wait "$pid_py"; rc_py=$?
wait "$pid_fz"; rc_fz=$?
set -e

for pair in "TicTack:$LOG_DIR/tictack.log" "Corpus:$LOG_DIR/corpus.log" "Unittest:$LOG_DIR/unittest.log" "NuGet:$LOG_DIR/nuget.log" "Format:$LOG_DIR/format.log" "AstGrep:$LOG_DIR/astgrep.log" "Semgrep:$LOG_DIR/semgrep.log" "Ripwire:$LOG_DIR/ripwire.log" "PyLint:$LOG_DIR/pylint.log" "Fuzz:$LOG_DIR/fuzz.log"; do
  name="${pair%%:*}"
  file="${pair#*:}"
  echo "--- $name ---"
  cat "$file"
done

[ "$rc_tt" -eq 0 ] && [ "$rc_co" -eq 0 ] && [ "$rc_ut" -eq 0 ] && [ "$rc_ng" -eq 0 ] && \
  [ "$rc_fmt" -eq 0 ] && [ "$rc_ag" -eq 0 ] && [ "$rc_sg" -eq 0 ] && [ "$rc_rw" -eq 0 ] && \
  [ "$rc_py" -eq 0 ] && [ "$rc_fz" -eq 0 ] || exit 1

echo "=== [2/2] Perf + Delta Gate ==="
bash perf/run-perf.sh --mode ci --skip-tests
