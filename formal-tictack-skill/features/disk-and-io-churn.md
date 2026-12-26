# disk-and-io-churn

Verify idle zero-write behavior, `StateDb` WAL bounds, and CI/lab perf gates.

## Steps

1. Run the CI perf gate in isolated output:
   `bash perf/run-perf.sh --mode ci --out "$VROOT/perf"`
2. Run perf pipeline unit tests:
   `python3 -m unittest discover -s perf/tests -v`
3. Inspect `$VROOT/perf/SUMMARY.md` and `perf-delta.json` against
   `perf/baselines/linux.json` (CI 3-tier noise-floored thresholds).

## Pass Criteria

- Idle TicTack writes remain `0 B/s` (no background heartbeat flushes).
- `perf/tests` pass completely with zero errors.
- `perf/delta.py` reports zero `REGR` rows (no skipped checks, no `--adopt` on dirty trees).
