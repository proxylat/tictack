# Security Policy

## Reporting a Vulnerability

Do not open a public GitHub issue for security vulnerabilities. Report them privately via [GitHub Security Advisories](https://github.com/proxylat/tictack/security/advisories/new).

Include reproduction steps, affected version/platform, and impact. We acknowledge reports within 72 hours.

## Code Signing Policy

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- **Signing scope:** Official Windows release binaries (`TicTackSv.exe`, `TicTackSetup-*.exe`, `Corpus.exe`) built exclusively from tagged commits (`tictack-v*` for TicTack, `corpus-v*` for Corpus) by GitHub Actions workflows in `proxylat/tictack`.
- **Roles:** Committers and approvers are the repository maintainers (`proxylat`). No third-party or unreviewed artifacts are signed.
- **Provenance & integrity:** Every release publishes `SHA256SUMS.txt` and GitHub build provenance attestations (`actions/attest-build-provenance`).
- **Privacy:** TicTack and Corpus do not collect telemetry or transmit user data to any external server.

## Automated Security & Structural Quality Guards

Every commit and PR is gated by:
- Zero-warning Release builds (`Meziantou.Analyzer` + `TreatWarningsAsErrors=true`)
- `ast-grep` banked security & structural rules (`rules/`: `no-gc-collect`, `no-sync-over-async-result`, `no-sync-over-async-wait`, `no-pragma-warning-disable`, `no-secret-log`, `no-not-implemented`, `no-tls-bypass`, `no-process-shell-exec`)
- `semgrep --config r/csharp`
- NuGet transitive vulnerability audit (`dotnet list package --vulnerable --include-transitive`)
- `ripwire --quality-delta` structural regression gate
- CodeQL static analysis on every push and schedule
