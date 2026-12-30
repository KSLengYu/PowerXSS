#include "PowerXSSSafety.h"
#include <string.h>

PVSafetyDecision pv_safety_evaluate(PVDesiredState desired, PVHardwareContext ctx) {
    PVSafetyDecision out;
    out.effective = desired;
    out.reason = PV_OVERRIDE_NONE;

    // Sanitize LED code & BCLM target
    if (out.effective.magSafeLED < 0 || out.effective.magSafeLED > 4) {
        out.effective.magSafeLED = 0;
    }
    if (out.effective.inhibitCharge) {
        if (out.effective.bclmLimit < 20 || out.effective.bclmLimit > 100) {
            out.effective.bclmLimit = 80;
        }
    } else {
        out.effective.bclmLimit = 100;
    }

    // 1. Shutdown -> release everything back to firmware default
    if (ctx.shuttingDown) {
        out.effective.inhibitCharge = 0;
        out.effective.inhibitAdapter = 0;
        out.effective.magSafeLED = 0;
        out.effective.bclmLimit = 100;
        out.reason = PV_OVERRIDE_SHUTDOWN;
        return out;
    }

    // 2. Physical cable unplugged -> release everything
    if (!ctx.cableAttached) {
        if (desired.inhibitCharge || desired.inhibitAdapter || desired.magSafeLED != 0) {
            out.reason = PV_OVERRIDE_UNPLUGGED;
        }
        out.effective.inhibitCharge = 0;
        out.effective.inhibitAdapter = 0;
        out.effective.magSafeLED = 0;
        out.effective.bclmLimit = 100;
        return out;
    }

    // 3. Unreadable battery percentage -> fail safe: release inhibit & discharge
    if (ctx.batteryPercent < 0 || ctx.batteryPercent > 100) {
        out.effective.inhibitCharge = 0;
        out.effective.inhibitAdapter = 0;
        out.effective.magSafeLED = 0;
        out.effective.bclmLimit = 100;
        out.reason = PV_OVERRIDE_BATTERY_UNKNOWN;
        return out;
    }

    // 4. Hard critical battery floor (<= 10%) -> unconditionally re-enable adapter and charging
    if (ctx.batteryPercent <= PV_HARD_FLOOR_PERCENT) {
        if (desired.inhibitCharge || desired.inhibitAdapter) {
            out.reason = PV_OVERRIDE_LOW_BATTERY;
        }
        out.effective.inhibitCharge = 0;
        out.effective.inhibitAdapter = 0;
        out.effective.bclmLimit = 100;
        if (out.effective.magSafeLED == 2) {
            out.effective.magSafeLED = 3; // charging amber
        }
        return out;
    }

    // 5. Entering system sleep -> release adapter disconnect unless explicitly permitted
    if (ctx.systemSleeping && out.effective.inhibitAdapter && !out.effective.allowSleepDischarge) {
        out.effective.inhibitAdapter = 0;
        out.reason = PV_OVERRIDE_SLEEP_SAFETY;
    }

    return out;
}

int pv_smc_write_allowed(const char *key, uint32_t size, const uint8_t *bytes) {
    if (!key || !bytes || strlen(key) != 4) return 0;

    // 1. Modern Apple Silicon charge inhibit: CHTE (4 bytes LE: 01 00 00 00 or 00 00 00 00)
    if (strcmp(key, "CHTE") == 0 && size == 4) {
        static const uint8_t on[4]  = {0x01, 0x00, 0x00, 0x00};
        static const uint8_t off[4] = {0x00, 0x00, 0x00, 0x00};
        return memcmp(bytes, on, 4) == 0 || memcmp(bytes, off, 4) == 0;
    }

    // 2. Legacy M1 / early firmware charge inhibit pair: CH0B / CH0C (1 byte: 0x02 or 0x00)
    if ((strcmp(key, "CH0B") == 0 || strcmp(key, "CH0C") == 0) && size == 1) {
        return bytes[0] == 0x00 || bytes[0] == 0x02;
    }

    // 3. Modern Apple Silicon adapter disconnect (force discharge): CHIE (1 byte: 0x08 or 0x00)
    if (strcmp(key, "CHIE") == 0 && size == 1) {
        return bytes[0] == 0x00 || bytes[0] == 0x08;
    }

    // 4. Legacy adapter disconnect: CH0I / CH0J (1 byte: 0x01 or 0x00)
    if ((strcmp(key, "CH0I") == 0 || strcmp(key, "CH0J") == 0) && size == 1) {
        return bytes[0] == 0x00 || bytes[0] == 0x01;
    }

    // 5. Intel Mac hardware charge ceiling: BCLM (1 byte: 20..100)
    if (strcmp(key, "BCLM") == 0 && size == 1) {
        return bytes[0] >= 20 && bytes[0] <= 100;
    }

    // 6. MagSafe 3 LED indicator: ACLC (1 byte: 0x00 auto, 0x01 off, 0x02 green, 0x03 amber, 0x04 blink)
    if (strcmp(key, "ACLC") == 0 && size == 1) {
        return bytes[0] <= 0x04;
    }

    return 0;
}

PVChannelStatus pv_classify_smc_code(int code) {
    if (code == 0) return PV_CHAN_OK;
    if (code == 0x84) return PV_CHAN_MISSING;
    if (code == 0x86 || code == 0x2c1) return PV_CHAN_GATED;
    return PV_CHAN_ERROR;
}

const char *pv_channel_status_str(PVChannelStatus st) {
    switch (st) {
        case PV_CHAN_OK: return "ok";
        case PV_CHAN_MISSING: return "missing";
        case PV_CHAN_GATED: return "gated";
        default: return "error";
    }
}
