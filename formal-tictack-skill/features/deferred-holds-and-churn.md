# deferred-holds-and-churn

Verify mass-deletion holds and `ChurnMonitor` circuit-breaker behavior.

## Steps

1. Seed `$VROOT/src` with files exceeding `delete_threshold_count` (or
   `delete_threshold_percent`) and run `--once`.
2. Delete the seeded files in `$VROOT/src` and run `--once` again.
3. Inspect holds via `"$TT_BIN" --deferred-list --all --config "$VROOT/sync.yaml"`
   and `"$TT_BIN" --deferred-check <stem>`.
4. Exercise both `--reprove <stem>` (alias `--deferred-cancel`) and
   `--deferred-approve <stem>`.

## Pass Criteria

- Destination files remain intact while held.
- `--deferred-list` reports the pending hold stem; `--deferred-check` exits `0`.
- `--reprove` cancels the hold without deleting destination data;
  `--deferred-approve` executes the approved deletion cleanly.
