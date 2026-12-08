#!/usr/bin/env bash
# Mandatory commit/pre-push verification gate:
#   1. 0-warning Release builds (src, corpus, tests)
#   2. Full unit + soak tests
#   3. Static + structural quality gates (semgrep, ast-grep, ripwire --quality-delta)
#   4. Public perf harness + aligned summary + baseline delta gate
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

echo "=== [1/4] 0-Warning Release Builds ==="
require_tool dotnet >/dev/null
dotnet build src/TicTack.csproj -c Release --no-incremental -v q --nologo
dotnet build corpus/Corpus.csproj -c Release --no-incremental -v q --nologo
dotnet build tests/TicTack.Tests.csproj -c Release --no-incremental -v q --nologo
dotnet build corpus/tests/Corpus.Tests.csproj -c Release --no-incremental -v q --nologo

echo "=== [2/4] Unit + Soak Tests ==="
dotnet test tests/TicTack.Tests.csproj -c Release --no-build --filter "Category!=Windows&Category!=Perf"
dotnet test corpus/tests/Corpus.Tests.csproj -c Release --no-build --filter "Category!=Perf"

echo "=== [3/4] Static, CVE & Structural Quality ==="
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
  # r/csharp structured-logging (INFO) targets MEL; csharp-sqli flags const/parameterized CommandText.
  semgrep --config r/csharp --metrics off --severity ERROR --exclude-rule csharp.lang.security.sqli.csharp-sqli.csharp-sqli --error src corpus
fi
if require_tool ripwire; then
  ripwire . --quality-delta --scope="src/**,corpus/**" --legend=compact
fi

echo "=== [4/4] Perf + Delta Gate ==="
bash perf/run-perf.sh --mode ci --skip-tests

if [ -x fuzz/run-fuzz.sh ] && command -v sharpfuzz >/dev/null 2>&1; then
  echo "=== [5/5] SharpFuzz Smoke ==="
  bash fuzz/run-fuzz.sh --smoke
fi
