#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT_DIR"

dotnet run --project tests/PowerXSS.Tests/PowerXSS.Tests.csproj -c Release

TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT
python3 - <<'PY' "$TMP_DIR/patch_plan_extracted.h"
import sys
from pathlib import Path

patch_lines = Path("driver-patch/applesmcgpio-powerxss-v4.patch").read_text().splitlines()
out = []
section = None
capture = False
for line in patch_lines:
    if line.startswith("--- a/"):
        section = line
        capture = False
        continue
    if line.startswith("@@ ") or line.startswith("+++ "):
        continue
    if section and "AppleSmcGpioCore.h" in section and line.startswith("+"):
        raw = line[1:]
        if raw.startswith("enum ntasi_smc_power_inhibit_kind"):
            capture = True
        if capture:
            if raw.startswith("int ntasi_smc_plan_"):
                capture = False
                continue
            out.append(raw)
    elif section and "AppleSmcGpioCore.c" in section:
        raw = line[1:] if line.startswith(("+", " ")) else None
        if raw is None:
            continue
        if raw.startswith("int ntasi_smc_plan_"):
            capture = True
        if capture:
            out.append(raw)
            if raw == "}":
                capture = False

Path(sys.argv[1]).write_text("\n".join(out) + "\n")
PY
clang -O2 -Wall -Wextra -Werror -DPXS_USE_PATCH_PLAN -I"$TMP_DIR" driver-patch/powerxss_driver_core_test.c -o "$TMP_DIR/driver_test"
"$TMP_DIR/driver_test"

dotnet build src/PowerXSS.Windows/PowerXSS.Windows.csproj -c Release --nologo
