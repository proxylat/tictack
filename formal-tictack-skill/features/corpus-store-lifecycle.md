# corpus-store-lifecycle

Verify the deduplicated chunk store, verification passes, VM image builds (`VHDX`, `WIM/ESD`, `VMDK/OVF/OVA`), bare-metal restore, and GC safety guards. Live VSS, disk, and Hyper-V verbs require Windows 10/11 Admin.

## Steps

1. Validate `config_corpus.yaml` with `Corpus --validate`.
2. Run cross-platform lifecycle tests:
   `dotnet test corpus/tests/Corpus.Tests.csproj -c Release --filter "Category!=Perf"`.
3. On the Windows private lab (Admin), against a disposable store in `$VROOT`:
   - Deduplicated chunk store: run `--image --inline --full`, `--incremental`, `--differential`, `--verify --chain`, `--deep-verify`, `--gc --dry-run`, bare `--gc`, and `--optimize-to-fit`.
   - VHDX build: `--export-vhdx --layout <gen>` (and storeless `--to-vhdx`), then `--boot-verify --vhdx <path> --generation <1|2>` (also test `--skip-fs-check`).
   - WIM/ESD build: `--to-wim`, `--to-esd`, `--wim-info`, `--convert`, `--mount`/`--unmount`, `--apply`, and `--split-swm` / `--merge-swm`.
   - VMDK/OVF/OVA build: `--export-vmdk`, `--export-ovf`, and `--export-ova` (`--controller ahci|lsisas|nvme|scsi`), verifying tar/SHA256 manifests.
   - Restore: `--restore-disk --layout <gen> --target <vhdx> --dry-run` (and `--shrink-to-fit` / `--repair-boot` on a disposable target disk).

## Pass Criteria

- Bare `--gc` refuses deletion and asks for `--confirm` (exits `1`).
- `--gc --dry-run` exits `0` without deleting packs.
- `--verify` and `--deep-verify` exit `0` on healthy stores and `1` on corrupted packs.
- Incremental and differential captures reuse unchanged chunks and match full restore `sha256sum`.
- `VHDX`, `WIM/ESD`, and `VMDK/OVF/OVA` exports validate cleanly and boot/apply without errors.
- `--generation`, `--skip-fs-check`, and `--shrink-to-fit` are wired and pass CLI help and option checks.
