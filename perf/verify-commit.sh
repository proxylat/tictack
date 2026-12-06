#!/usr/bin/env bash
# Mandatory commit/pre-push verification gate:
#   1. 0-warning Release builds (src, corpus, tests)
#   2. Full unit + soak tests
#   3. Static + structural quality gates (semgrep, ast-grep, ripwire --quality-delta)
#   4. Public perf harness + aligned summary + baseline delta gate
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

echo "=== [1/4] 0-Warning Release Builds ==="
dotnet build corpus/Corpus.csproj -c Release --no-incremental -v q --nologo
dotnet build tests/TicTack.Tests.csproj -c Release --no-incremental -v q --nologo
dotnet build corpus/tests/Corpus.Tests.csproj -c Release --no-incremental -v q --nologo

echo "=== [2/4] Unit + Soak Tests ==="
dotnet test tests/TicTack.Tests.csproj -c Release --no-build --filter "Category!=Windows&Category!=Perf"
dotnet test corpus/tests/Corpus.Tests.csproj -c Release --no-build --filter "Category!=Perf"

echo "=== [3/4] Static, CVE & Structural Quality ==="
python3 -m unittest discover -s perf/tests -v
for proj in src/TicTack.csproj corpus/Corpus.csproj; do
    out="$(dotnet list "$proj" package --vulnerable --include-transitive 2>&1 || true)"
    if echo "$out" | grep -qE '^\s*>\s'; then
        echo "ERROR: vulnerable NuGet package in $proj:"
        echo "$out"
        exit 1
    fi
done
command -v ast-grep >/dev/null 2>&1 && ast-grep scan
command -v semgrep >/dev/null 2>&1 && semgrep --config r/csharp --metrics off --json -o /dev/null src corpus
command -v ripwire >/dev/null 2>&1 && ripwire . --quality-delta --scope="src/**,corpus/**" --legend=compact

echo "=== [4/4] Perf + Delta Gate ==="
bash perf/run-perf.sh --mode ci --skip-tests
