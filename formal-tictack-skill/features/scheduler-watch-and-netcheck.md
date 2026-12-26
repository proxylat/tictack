# scheduler-watch-and-netcheck

Verify `jobs:` scheduling, `watch:` / `inherit:`, `jobs.db` tracking, and
`net_check` defaults (`net_check_samples: 3`, `net_check_max_ms: 500`,
`net_check_wait_seconds: 0`, `net_check_icmp: true`).

## Steps

1. Validate a config defining `jobs_defaults:` and a job using `inherit:` and
   `watch:` via `"$TT_BIN" --validate`.
2. Verify `net_check_host` inheritance does **not** implicitly enable
   `net_check` when `net_check: false`.
3. Run scheduler/watch/net-check unit tests:
   `dotnet test tests/TicTack.Tests.csproj -c Release --filter "FullyQualifiedName~Scheduler|FullyQualifiedName~NetCheck"`.

## Pass Criteria

- Config validation succeeds with explicit defaults (`3` / `500ms` / `0s`).
- `Category!=Windows&Category!=Perf` scheduler and `NetCheck` tests pass with
  zero failures.
