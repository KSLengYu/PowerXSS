#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

enum ntasi_smc_charge_result {
    NTASI_SMC_CHARGE_OK = 0,
    NTASI_SMC_CHARGE_ERR_ARGUMENT = -1,
    NTASI_SMC_CHARGE_ERR_UNSUPPORTED = -2,
    NTASI_SMC_CHARGE_ERR_WIDTH = -3,
};

#ifdef PXS_USE_PATCH_PLAN
#include "patch_plan_extracted.h"
#else
enum ntasi_smc_power_inhibit_kind {
    NTASI_SMC_INHIBIT_NONE = 0,
    NTASI_SMC_INHIBIT_CHTE = 1,
    NTASI_SMC_INHIBIT_CH0B = 2,
    NTASI_SMC_INHIBIT_CHIE = 3,
    NTASI_SMC_INHIBIT_CH0I = 4,
    NTASI_SMC_LED_ACLC     = 5,
};

struct ntasi_smc_key_write_plan {
    enum ntasi_smc_power_inhibit_kind kind;
    uint8_t value[4];
    uint8_t write_size;
    bool write_ch0c;
    uint32_t applied_value;
};

static int ntasi_smc_plan_charge_inhibit(uint32_t inhibit,
                                         bool chte_present, uint8_t chte_size,
                                         bool ch0b_present, uint8_t ch0b_size,
                                         bool ch0c_present, uint8_t ch0c_size,
                                         struct ntasi_smc_key_write_plan *out) {
    if (out == NULL || inhibit > 1u) return NTASI_SMC_CHARGE_ERR_ARGUMENT;
    memset(out, 0, sizeof(*out));
    if (chte_present) {
        if (chte_size != 4u) return NTASI_SMC_CHARGE_ERR_WIDTH;
        out->kind = NTASI_SMC_INHIBIT_CHTE;
        out->value[0] = inhibit ? 0x01u : 0x00u;
        out->write_size = 4u;
        out->applied_value = inhibit;
        return NTASI_SMC_CHARGE_OK;
    }
    if (ch0b_present && ch0c_present) {
        if (ch0b_size != 1u || ch0c_size != 1u) return NTASI_SMC_CHARGE_ERR_WIDTH;
        out->kind = NTASI_SMC_INHIBIT_CH0B;
        out->value[0] = inhibit ? 0x02u : 0x00u;
        out->write_size = 1u;
        out->write_ch0c = true;
        out->applied_value = inhibit;
        return NTASI_SMC_CHARGE_OK;
    }
    return NTASI_SMC_CHARGE_ERR_UNSUPPORTED;
}

static int ntasi_smc_plan_adapter_inhibit(uint32_t inhibit,
                                          bool chie_present, uint8_t chie_size,
                                          bool ch0i_present, uint8_t ch0i_size,
                                          struct ntasi_smc_key_write_plan *out) {
    if (out == NULL || inhibit > 1u) return NTASI_SMC_CHARGE_ERR_ARGUMENT;
    memset(out, 0, sizeof(*out));
    if (chie_present) {
        if (chie_size != 1u) return NTASI_SMC_CHARGE_ERR_WIDTH;
        out->kind = NTASI_SMC_INHIBIT_CHIE;
        out->value[0] = inhibit ? 0x08u : 0x00u;
        out->write_size = 1u;
        out->applied_value = inhibit;
        return NTASI_SMC_CHARGE_OK;
    }
    if (ch0i_present) {
        if (ch0i_size != 1u) return NTASI_SMC_CHARGE_ERR_WIDTH;
        out->kind = NTASI_SMC_INHIBIT_CH0I;
        out->value[0] = inhibit ? 0x01u : 0x00u;
        out->write_size = 1u;
        out->applied_value = inhibit;
        return NTASI_SMC_CHARGE_OK;
    }
    return NTASI_SMC_CHARGE_ERR_UNSUPPORTED;
}

static int ntasi_smc_plan_magsafe_led(uint32_t mode,
                                      bool aclc_present, uint8_t aclc_size,
                                      struct ntasi_smc_key_write_plan *out) {
    if (out == NULL || mode > 3u) return NTASI_SMC_CHARGE_ERR_ARGUMENT;
    memset(out, 0, sizeof(*out));
    if (!aclc_present) return NTASI_SMC_CHARGE_ERR_UNSUPPORTED;
    if (aclc_size != 1u) return NTASI_SMC_CHARGE_ERR_WIDTH;
    out->kind = NTASI_SMC_LED_ACLC;
    out->value[0] = (uint8_t)mode;
    out->write_size = 1u;
    out->applied_value = mode;
    return NTASI_SMC_CHARGE_OK;
}
#endif

int main(void) {
    struct ntasi_smc_key_write_plan p;
    int checks = 0;

    assert(ntasi_smc_plan_charge_inhibit(1, true, 4, false, 0, false, 0, &p) == NTASI_SMC_CHARGE_OK); checks++;
    assert(p.kind == NTASI_SMC_INHIBIT_CHTE && p.write_size == 4 && p.value[0] == 0x01 && p.value[1] == 0 && !p.write_ch0c); checks++;
    assert(ntasi_smc_plan_charge_inhibit(0, true, 4, false, 0, false, 0, &p) == NTASI_SMC_CHARGE_OK && p.value[0] == 0x00); checks++;
    assert(ntasi_smc_plan_charge_inhibit(1, true, 1, false, 0, false, 0, &p) == NTASI_SMC_CHARGE_ERR_WIDTH); checks++;
    assert(ntasi_smc_plan_charge_inhibit(1, false, 0, true, 1, true, 1, &p) == NTASI_SMC_CHARGE_OK && p.kind == NTASI_SMC_INHIBIT_CH0B && p.value[0] == 0x02 && p.write_ch0c); checks++;
    assert(ntasi_smc_plan_charge_inhibit(1, false, 0, true, 1, false, 0, &p) == NTASI_SMC_CHARGE_ERR_UNSUPPORTED); checks++;
    assert(ntasi_smc_plan_charge_inhibit(1, false, 0, true, 1, true, 4, &p) == NTASI_SMC_CHARGE_ERR_WIDTH); checks++;
    assert(ntasi_smc_plan_charge_inhibit(1, false, 0, false, 0, false, 0, &p) == NTASI_SMC_CHARGE_ERR_UNSUPPORTED); checks++;
    assert(ntasi_smc_plan_charge_inhibit(2, true, 4, false, 0, false, 0, &p) == NTASI_SMC_CHARGE_ERR_ARGUMENT); checks++;

    assert(ntasi_smc_plan_adapter_inhibit(1, true, 1, false, 0, &p) == NTASI_SMC_CHARGE_OK); checks++;
    assert(p.kind == NTASI_SMC_INHIBIT_CHIE && p.write_size == 1 && p.value[0] == 0x08); checks++;
    assert(ntasi_smc_plan_adapter_inhibit(0, true, 1, false, 0, &p) == NTASI_SMC_CHARGE_OK && p.value[0] == 0x00); checks++;
    assert(ntasi_smc_plan_adapter_inhibit(1, true, 4, false, 0, &p) == NTASI_SMC_CHARGE_ERR_WIDTH); checks++;
    assert(ntasi_smc_plan_adapter_inhibit(1, false, 0, true, 1, &p) == NTASI_SMC_CHARGE_OK && p.kind == NTASI_SMC_INHIBIT_CH0I && p.value[0] == 0x01); checks++;
    assert(ntasi_smc_plan_adapter_inhibit(1, false, 0, false, 0, &p) == NTASI_SMC_CHARGE_ERR_UNSUPPORTED); checks++;
    assert(ntasi_smc_plan_adapter_inhibit(5, true, 1, false, 0, &p) == NTASI_SMC_CHARGE_ERR_ARGUMENT); checks++;

    assert(ntasi_smc_plan_magsafe_led(2, true, 1, &p) == NTASI_SMC_CHARGE_OK && p.kind == NTASI_SMC_LED_ACLC && p.value[0] == 2); checks++;
    assert(ntasi_smc_plan_magsafe_led(3, true, 1, &p) == NTASI_SMC_CHARGE_OK && p.value[0] == 3); checks++;
    assert(ntasi_smc_plan_magsafe_led(4, true, 1, &p) == NTASI_SMC_CHARGE_ERR_ARGUMENT); checks++;
    assert(ntasi_smc_plan_magsafe_led(1, true, 2, &p) == NTASI_SMC_CHARGE_ERR_WIDTH); checks++;
    assert(ntasi_smc_plan_magsafe_led(1, false, 0, &p) == NTASI_SMC_CHARGE_ERR_UNSUPPORTED); checks++;

    printf("[PASS] AppleSmcGpio v4 planner safety tests (%d assertions)\n", checks);
    return 0;
}
