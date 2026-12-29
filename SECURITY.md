# Security policy

## Reporting a vulnerability

Do not open a public GitHub issue for security bugs. Report them privately through [GitHub Security Advisories](https://github.com/proxylat/tictack/security/advisories/new).

Include reproduction steps, the affected version and platform, and the impact. Reports get an answer within 72 hours.

## Code signing

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Official Windows release binaries (`TicTackSv.exe`, `TicTackSetup-*.exe`, `Corpus.exe`) are signed only when built by GitHub Actions from tagged commits (`tictack-v*` or `corpus-v*`).
- Committers and approvers are the repository maintainers (`proxylat`).
- Every release ships `SHA256SUMS.txt` and GitHub build provenance attestations.
- Neither TicTack nor Corpus collects telemetry or sends user data to external servers.

## Automated checks

Pull requests run these checks (secret scans and commit policy also run on direct pushes to `main`):

- Zero-warning Release builds and formatting verification.
- 12 structural rules via `ast-grep` (blocks warning suppressions, shell execution, TLS bypasses, TLS 1.2, banned elliptic curves, secret logging, sync-over-async calls, explicit GC calls, uncompiled regexes, slow hex formatting, and unfinished stubs).
- Semgrep security scan on C# code with inline ignores disabled.
- Secret scans (Gitleaks and TruffleHog) and commit policy.
- Workflow security and SHA-pin verification (`zizmor` and `pinact`).
- NuGet vulnerability checks on build and `osv-scanner` in CI.
- SharpFuzz smoke harness and Stryker.NET mutation testing (80% minimum score).
- Microsoft BinSkim PE/ELF binary hardening checks on NativeAOT release binaries (`release.yml`).
- Windows Application Verifier (`perf/windows/run-appverif.ps1`) runtime handle, heap, lock, and TLS checks in the Windows 11 lab.
- Local security, policy, and code-structure delta checks via `./perf/verify-commit.sh` (delegates to `lab-check --full` + `--project-only`; perf runs via `lab-check --perf-only`).

