#!/usr/bin/env bash
set -euo pipefail

export PATH="$HOME/.dotnet/tools:$PATH"
FUZZ_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="${FUZZ_DIR}/bin/fuzz"

rm -rf "${OUT_DIR}"
dotnet publish "${FUZZ_DIR}/TicTack.Fuzz.csproj" -c Release -o "${OUT_DIR}" --nologo
DOTNET_ROLL_FORWARD=Major sharpfuzz "${OUT_DIR}/TicTackSv.dll"

if [[ "${1:-}" == "--smoke" ]]; then
  shopt -s nullglob
  seeds=("${FUZZ_DIR}"/corpus/*)
  if [ ${#seeds[@]} -eq 0 ]; then
    echo "ERROR: no seed files in ${FUZZ_DIR}/corpus" >&2
    exit 1
  fi
  for seed in "${seeds[@]}"; do
    [ -f "$seed" ] || continue
    timeout 10 dotnet "${OUT_DIR}/TicTack.Fuzz.dll" < "$seed"
  done
  echo "SHARPFUZZ_SMOKE_OK"
else
  echo "Instrumented ${OUT_DIR}/TicTackSv.dll"
  echo "Run with AFL++: afl-fuzz -i corpus -o findings -- dotnet ${OUT_DIR}/TicTack.Fuzz.dll"
fi
