#!/usr/bin/env bash
set -euo pipefail
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
HOOK="$REPO_ROOT/.git/hooks/pre-push"
cat >"$HOOK" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
exec bash "$(git rev-parse --show-toplevel)/perf/verify-commit.sh"
EOF
chmod +x "$HOOK" "$REPO_ROOT/perf/verify-commit.sh" "$REPO_ROOT/perf/run-perf.sh" "$REPO_ROOT/perf/linux/capture-lab.sh"
echo "Installed pre-push hook at $HOOK"
