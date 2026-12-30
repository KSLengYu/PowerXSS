#include "../Helper/PowerXSSSafety.h"
#include <assert.h>
#include <stdio.h>
#include <string.h>

int main(void) {
    // 1. Strict SMC write allowlist tests
    const uint8_t chteOn[4]  = {1, 0, 0, 0};
    const uint8_t chteOff[4] = {0, 0, 0, 0};
    const uint8_t chteBad[4] = {2, 0, 0, 0};
    assert(pv_smc_write_allowed("CHTE", 4, chteOn) == 1);
    assert(pv_smc_write_allowed("CHTE", 4, chteOff) == 1);
    assert(pv_smc_write_allowed("CHTE", 4, chteBad) == 0);
    assert(pv_smc_write_allowed("CHTE", 1, chteOn) == 0);

    const uint8_t chieOn = 0x08, chieOff = 0x00, chieBad = 0x01;
    assert(pv_smc_write_allowed("CHIE", 1, &chieOn) == 1);
    assert(pv_smc_write_allowed("CHIE", 1, &chieOff) == 1);
    assert(pv_smc_write_allowed("CHIE", 1, &chieBad) == 0);

    const uint8_t aclcGreen = 0x02, aclcInvalid = 0x09;
    assert(pv_smc_write_allowed("ACLC", 1, &aclcGreen) == 1);
    assert(pv_smc_write_allowed("ACLC", 1, &aclcInvalid) == 0);
    assert(pv_smc_write_allowed("PSTR", 4, chteOff) == 0); // Read-only sensor rejected

    // Intel Mac CH0J & BCLM allowlist checks
    const uint8_t ch0jOn = 0x01, ch0jOff = 0x00, ch0jBad = 0x02;
    assert(pv_smc_write_allowed("CH0J", 1, &ch0jOn) == 1);
    assert(pv_smc_write_allowed("CH0J", 1, &ch0jOff) == 1);
    assert(pv_smc_write_allowed("CH0J", 1, &ch0jBad) == 0);
    const uint8_t bclm80 = 80, bclm19 = 19, bclm101 = 101;
    assert(pv_smc_write_allowed("BCLM", 1, &bclm80) == 1);
    assert(pv_smc_write_allowed("BCLM", 1, &bclm19) == 0);
    assert(pv_smc_write_allowed("BCLM", 1, &bclm101) == 0);

    // 2. Hard low-battery floor (<= 10%) forces re-enable of charging & adapter
    PVDesiredState want = { .inhibitCharge = 1, .inhibitAdapter = 1, .magSafeLED = 2, .allowSleepDischarge = 0, .bclmLimit = 80 };
    PVHardwareContext lowCtx = { .batteryPercent = 10, .cableAttached = 1, .systemSleeping = 0, .shuttingDown = 0 };
    PVSafetyDecision lowDec = pv_safety_evaluate(want, lowCtx);
    assert(lowDec.reason == PV_OVERRIDE_LOW_BATTERY);
    assert(lowDec.effective.inhibitCharge == 0);
    assert(lowDec.effective.inhibitAdapter == 0);
    assert(lowDec.effective.bclmLimit == 100);

    // 3. Unplugged cable releases everything cleanly
    PVHardwareContext unpCtx = { .batteryPercent = 75, .cableAttached = 0, .systemSleeping = 0, .shuttingDown = 0 };
    PVSafetyDecision unpDec = pv_safety_evaluate(want, unpCtx);
    assert(unpDec.reason == PV_OVERRIDE_UNPLUGGED);
    assert(unpDec.effective.inhibitCharge == 0);
    assert(unpDec.effective.inhibitAdapter == 0);
    assert(unpDec.effective.magSafeLED == 0);
    assert(unpDec.effective.bclmLimit == 100);

    // Shutdown also restores BCLM to 100%
    PVHardwareContext shutCtx = { .batteryPercent = 80, .cableAttached = 1, .systemSleeping = 0, .shuttingDown = 1 };
    PVSafetyDecision shutDec = pv_safety_evaluate(want, shutCtx);
    assert(shutDec.reason == PV_OVERRIDE_SHUTDOWN);
    assert(shutDec.effective.bclmLimit == 100);

    // 4. Sleep releases adapter disconnect unless clamshell discharge is explicitly enabled
    PVHardwareContext slpCtx = { .batteryPercent = 85, .cableAttached = 1, .systemSleeping = 1, .shuttingDown = 0 };
    PVSafetyDecision slpDec = pv_safety_evaluate(want, slpCtx);
    assert(slpDec.reason == PV_OVERRIDE_SLEEP_SAFETY);
    assert(slpDec.effective.inhibitAdapter == 0);
    assert(slpDec.effective.inhibitCharge == 1); // passthrough charge inhibit stays safe in sleep

    PVDesiredState clamshellWant = want;
    clamshellWant.allowSleepDischarge = 1;
    PVSafetyDecision clamDec = pv_safety_evaluate(clamshellWant, slpCtx);
    assert(clamDec.reason == PV_OVERRIDE_NONE);
    assert(clamDec.effective.inhibitAdapter == 1);

    printf("[PASS] C safety allowlist & hardware invariant tests (26 assertions)\n");
    return 0;
}
