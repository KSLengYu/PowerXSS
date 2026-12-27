#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT_DIR"

dotnet run --project tests/PowerXSS.Tests/PowerXSS.Tests.csproj -c Release

TEST_BIN="$(mktemp)"
clang -O2 -Wall -Wextra -Werror driver-patch/powerxss_driver_core_test.c -o "$TEST_BIN"
"$TEST_BIN"
rm -f "$TEST_BIN"

dotnet build src/PowerXSS.Windows/PowerXSS.Windows.csproj -c Release --nologo
