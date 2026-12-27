#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT_DIR"

dotnet publish src/PowerXSS.Windows/PowerXSS.Windows.csproj \
    -c Release \
    -r win-arm64 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -o dist/win-arm64

EXE="$ROOT_DIR/dist/win-arm64/PowerXSS.exe"
test -f "$EXE"
file "$EXE"
ls -lh "$EXE"
