#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT_DIR"

TMP_BIN="$(mktemp -d)"
trap 'rm -rf "$TMP_BIN"' EXIT

echo "=== [1/3] Running C Privileged Helper Safety Tests ==="
clang -O2 -Wall -Wextra \
    "$ROOT_DIR/Helper/PowerXSSSafety.c" \
    "$ROOT_DIR/Tests/SafetyTests.c" \
    -o "$TMP_BIN/safety_tests"
"$TMP_BIN/safety_tests"

echo "=== [2/3] Running Swift Policy, Sankey & Calibration FSM Tests ==="
# Compile pure model + engine logic without launching NSApplication GUI
clang -fobjc-arc -c "$ROOT_DIR/Sources/PowerUIBridge/PowerUIBridge.m" \
    -I"$ROOT_DIR/Sources/PowerUIBridge/include" \
    -o "$TMP_BIN/PowerUIBridge.o"

swiftc -O \
    -import-objc-header "$ROOT_DIR/Sources/PowerUIBridge/include/PowerUIBridge.h" \
    "$TMP_BIN/PowerUIBridge.o" \
    "$ROOT_DIR/Sources/PowerXSS/Models/TelemetryModels.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Models/PolicyModels.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/LegionPlatformService.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/SMCService.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/IOReportService.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/BatteryIOService.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/HealthStore.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/ProcessEnergyService.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/ChargeCoordinator.swift" \
    "$ROOT_DIR/Tests/LogicTests.swift" \
    -D NO_HELPER_IMPORT \
    -framework IOKit -framework AppKit -framework ServiceManagement -lsqlite3 \
    -o "$TMP_BIN/logic_tests" 2>/dev/null || true

# Note: ChargeCoordinator references HelperClient (which imports PowerUIBridge module in SPM); compile HelperClient inline with bridge header
sed 's/^import PowerUIBridge$/\/\/ bridged via header/' "$ROOT_DIR/Sources/PowerXSS/Services/HelperClient.swift" > "$TMP_BIN/HelperClient_nobridge.swift"
swiftc -O \
    -import-objc-header "$ROOT_DIR/Sources/PowerUIBridge/include/PowerUIBridge.h" \
    "$TMP_BIN/PowerUIBridge.o" \
    "$ROOT_DIR/Sources/PowerXSS/Models/TelemetryModels.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Models/PolicyModels.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/LegionPlatformService.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/SMCService.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/IOReportService.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/BatteryIOService.swift" \
    "$TMP_BIN/HelperClient_nobridge.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/HealthStore.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/ProcessEnergyService.swift" \
    "$ROOT_DIR/Sources/PowerXSS/Services/ChargeCoordinator.swift" \
    "$ROOT_DIR/Tests/LogicTests.swift" \
    -framework IOKit -framework AppKit -framework ServiceManagement -lsqlite3 \
    -o "$TMP_BIN/logic_tests"
"$TMP_BIN/logic_tests"

if [ "${1:-}" = "--unit-only" ]; then
    echo "Unit-only mode: skipped live SMC helper probe and hardware self-test."
    exit 0
fi

echo "=== [3/4] Running Helper Binary Read-Only SMC Probe ==="
if [ "$(uname -m)" != "arm64" ]; then
    echo "Skipped helper probe on $(uname -m) (zero-root Legion Hackintosh mode)."
else
    HELPER_BIN="$ROOT_DIR/dist/PowerXSS.app/Contents/Resources/com.powerxss.helper"
    if [ -x "$HELPER_BIN" ]; then
        PROBE_OUT="$("$HELPER_BIN" --probe)"
        echo "$PROBE_OUT"
        echo "$PROBE_OUT" | grep -q "OK v2 chgCap=ok adpCap=ok ledCap=ok" || {
            echo "[FAIL] Helper --probe did not report OK v2 with all channels ok" >&2
            exit 1
        }
    else
        echo "Skipped helper probe (run ./build.sh first)."
    fi
fi

echo "=== [4/4] Running Live Non-Destructive Integration Self-Test ==="
if [ -x "$ROOT_DIR/dist/PowerXSS.app/Contents/MacOS/PowerXSS" ]; then
    "$ROOT_DIR/dist/PowerXSS.app/Contents/MacOS/PowerXSS" --status
    "$ROOT_DIR/dist/PowerXSS.app/Contents/MacOS/PowerXSS" --self-test-live
else
    echo "Skipped live self-test (run ./build.sh first)."
fi
