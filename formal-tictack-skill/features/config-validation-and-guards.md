# config-validation-and-guards

Verify YAML validation, duplicate-key rejection, overlapping-path rejection, and
permission guards without modifying backup data.

## Steps

1. Run `"$TT_BIN" --validate --config "$VROOT/valid.yaml"` with isolated
   `source`, `destination`, and `state_db_path` inside `$VROOT`.
2. Repeat with:
   - a duplicate YAML key;
   - overlapping `source` and `destination`;
   - missing required config file.
3. On Linux/Windows, set `strict_config_perms: true` on a world-readable config
   and re-run `--validate`.

## Pass Criteria

- Valid config exits `0` with zero errors.
- Duplicate key, overlap, missing file, and overly permissive config under
  `strict_config_perms: true` each exit `1` with a clear diagnostic.
- Zero destination files created or modified.
