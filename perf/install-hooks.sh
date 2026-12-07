#!/usr/bin/env bash
# Install git hooks from .githooks/ via core.hooksPath.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
chmod +x "$REPO_ROOT/.githooks/"* "$REPO_ROOT/perf/verify-commit.sh" "$REPO_ROOT/perf/run-perf.sh" "$REPO_ROOT/perf/linux/capture-lab.sh"
git -C "$REPO_ROOT" config --local core.hooksPath .githooks
echo "Configured core.hooksPath=.githooks"
