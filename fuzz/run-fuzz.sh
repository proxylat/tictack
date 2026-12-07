#!/usr/bin/env bash
set -euo pipefail

export PATH="$HOME/.dotnet/tools:$PATH"
FUZZ_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="${FUZZ_DIR}/bin/fuzz"

dotnet publish "${FUZZ_DIR}/TicTack.Fuzz.csproj" -c Release -o "${OUT_DIR}" --nologo
sharpfuzz "${OUT_DIR}/TicTackSv.dll"

if [[ "${1:-}" == "--smoke" ]]; then
  printf '*.log\nC:\\var\\log\\app.log' | dotnet "${OUT_DIR}/TicTack.Fuzz.dll"
  echo "SHARPFUZZ_SMOKE_OK"
else
  echo "Instrumented ${OUT_DIR}/TicTackSv.dll"
  echo "Run with AFL++: afl-fuzz -i corpus -o findings -- dotnet ${OUT_DIR}/TicTack.Fuzz.dll"
fi
