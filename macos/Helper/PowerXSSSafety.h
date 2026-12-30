#ifndef POWERXSS_SAFETY_H
#define POWERXSS_SAFETY_H

#include <stdint.h>
#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

#define PV_HARD_FLOOR_PERCENT 10
#define PV_MAX_KEY_BYTES 4

typedef enum {
    PV_CHAN_OK = 0,
    PV_CHAN_MISSING = 1,
    PV_CHAN_GATED = 2,
    PV_CHAN_ERROR = 3
} PVChannelStatus;

typedef struct {
    int inhibitCharge;    // 1 = pause charging (passthrough), 0 = normal
    int inhibitAdapter;   // 1 = force battery discharge while plugged in, 0 = normal
    int magSafeLED;       // 0 = auto, 1 = off, 2 = green, 3 = amber, 4 = blink amber
    int allowSleepDischarge; // 1 = keep adapter inhibited across sleep (clamshell), 0 = release on sleep
    int bclmLimit;        // 0 or 20..100 for Intel Mac BCLM fallback
} PVDesiredState;

typedef struct {
    int batteryPercent;   // 0..100, or -1 if unreadable
    int cableAttached;    // 1 if AC-W > 0 or AdapterDetails present
    int systemSleeping;   // 1 if entering sleep
    int shuttingDown;     // 1 if daemon terminating
} PVHardwareContext;

typedef enum {
    PV_OVERRIDE_NONE = 0,
    PV_OVERRIDE_LOW_BATTERY = 1,
    PV_OVERRIDE_BATTERY_UNKNOWN = 2,
    PV_OVERRIDE_UNPLUGGED = 3,
    PV_OVERRIDE_SLEEP_SAFETY = 4,
    PV_OVERRIDE_SHUTDOWN = 5
} PVSafetyOverrideReason;

typedef struct {
    PVDesiredState effective;
    PVSafetyOverrideReason reason;
} PVSafetyDecision;

/// Evaluates desired state against hardware safety invariants (pure function, unit-tested).
PVSafetyDecision pv_safety_evaluate(PVDesiredState desired, PVHardwareContext ctx);

/// Strict byte-level SMC write allowlist. Returns 1 ONLY for exact known safe key + size + byte payload.
int pv_smc_write_allowed(const char *key, uint32_t size, const uint8_t *bytes);

/// Classifies raw SMC/IOKit error codes into ok/missing/gated/error.
PVChannelStatus pv_classify_smc_code(int code);
const char *pv_channel_status_str(PVChannelStatus st);

#ifdef __cplusplus
}
#endif

#endif
