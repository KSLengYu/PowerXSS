#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT_DIR"

dotnet publish src/PowerXSS.Windows/PowerXSS.Windows.csproj \
    -c Release \
    -r win-x64 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    -o dist/win-x64

EXE="$ROOT_DIR/dist/win-x64/PowerXSS.exe"
test -f "$EXE"
file "$EXE"
file "$EXE" | grep -qiE "x86-64"
ls -lh "$EXE"
