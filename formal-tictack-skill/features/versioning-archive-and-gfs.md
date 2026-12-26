# versioning-archive-and-gfs

Verify `.versions` / `.archive` rotation, pinning, listing, and GFS retention
pruning.

## Steps

1. Sync a file twice with different contents to create a version entry.
2. Run `"$TT_BIN" --versions-list --json --config "$VROOT/sync.yaml"`.
3. Pin a version with `--versions-pin <spec>`, run `--forget --dry-run`, then
   `--forget` and confirm the pinned entry survives.
4. Unpin with `--versions-unpin <spec>` (alias `--unpin`) and re-run
   `--archive-forget --dry-run` / `--clean-all`.

## Pass Criteria

- `--versions-list --json` outputs valid JSON matching created versions.
- `--forget --dry-run` and `--archive-forget --dry-run` delete nothing.
- Pinned versions survive `--forget` until explicitly unpinned.
- Unpinned expired versions/archives are pruned according to `keep_*` rules.
