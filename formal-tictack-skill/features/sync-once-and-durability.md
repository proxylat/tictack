# sync-once-and-durability

Verify copy architecture, one-shot mirroring (`--once`), verification modes (`date_and_size` / `hash`), durability modes (`full`, `fdatasync`, `rename-only`; `write-through` is rejected as an invalid config value), and crash-safe atomic replacement.

## Steps

1. Seed `$VROOT/src` with small, large, sparse, and Unicode-named files.
2. Run `"$TT_BIN" --once --config "$VROOT/sync.yaml"` with `durability: full`.
3. Modify one file, add one file, and re-run `--once` with `verification: hash`.
4. Confirm copy architecture on the private lab:
   - Linux: verify `fsync`/`fdatasync` ordering and latency via `bpftrace` / `strace` in `./perf/linux/capture-lab.sh`.
   - Windows: verify flush-and-rename I/O and write amplification via WPR/WPA and Procmon in `.\perf\windows\capture-lab.ps1`.
5. Compare `sha256sum` across `$VROOT/src` and `$VROOT/dst`.

## Pass Criteria

- Every source file matches its destination `sha256sum` byte-for-byte.
- Writes stream to a temp file, flush data and directory metadata before atomic swap, and never overwrite destination files in place.
- No stray temporary or `.resume` files remain in `$VROOT/dst`.
- Re-running `--once` with no changes performs zero redundant copies and `0 B/s` idle disk writes.
- Check logs for errors because `--once` exits `0` on per-file failures.
