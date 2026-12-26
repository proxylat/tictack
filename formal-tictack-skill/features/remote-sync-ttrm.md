# remote-sync-ttrm

Verify `TTRM` v1 `--remote-agent` TLS + mutual PSK authentication, path jail
enforcement, and sandbox isolation.

## Steps

1. Generate a test PSK in `$VROOT/psk.key` and bind `--remote-agent` on
   `127.0.0.1` inside `$VROOT/remote-root`.
2. Attempt connection with:
   - wrong PSK (must reject);
   - path traversal outside `root` (must reject);
   - valid PSK + allowed IP (must sync cleanly).
3. Repeat 5 consecutive invalid attempts and confirm the 60s ban triggers.

## Pass Criteria

- Wrong PSK and traversal attempts fail closed without touching files outside `root`.
- Valid mutual-PSK TLS session mirrors allowed files cleanly.
- Automated unit coverage: `dotnet test tests/TicTack.Tests.csproj -c Release --filter "FullyQualifiedName~Remote"`.
