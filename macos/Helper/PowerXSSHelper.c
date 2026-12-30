#include "PowerXSSSafety.h"

#include <CoreFoundation/CoreFoundation.h>
#include <IOKit/IOKitLib.h>
#include <IOKit/IOMessage.h>
#include <IOKit/pwr_mgt/IOPMLib.h>
#include <dispatch/dispatch.h>
#include <errno.h>
#include <grp.h>
#include <signal.h>
#include <stdatomic.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/time.h>
#include <sys/ucred.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>

#define PV_SOCK_PATH "/var/run/com.powerxss.helper.sock"
#define PV_HELPER_VERSION "v3"

typedef struct { uint8_t major, minor, build, reserved; uint16_t release; } pv_vers_t;
typedef struct { uint16_t version, length; uint32_t cpu, gpu, mem; } pv_plimit_t;
typedef struct { uint32_t dataSize, dataType; uint8_t dataAttributes; } pv_keyinfo_t;
typedef struct {
    uint32_t key;
    pv_vers_t vers;
    pv_plimit_t pLimit;
    pv_keyinfo_t keyInfo;
    uint8_t result, status, data8;
    uint32_t data32;
    uint8_t bytes[32];
} pv_smc_param_t;

_Static_assert(
    sizeof(pv_smc_param_t) == 80 &&
    offsetof(pv_smc_param_t, keyInfo) == 28 &&
    offsetof(pv_smc_param_t, result) == 40 &&
    offsetof(pv_smc_param_t, data8) == 42 &&
    offsetof(pv_smc_param_t, bytes) == 48,
    "SMC param struct ABI mismatch"
);

static io_connect_t g_smc = 0;
static PVDesiredState g_desired = {0, 0, 0, 0, 100};
static PVDesiredState g_applied = {0, 0, 0, 0, 100};
static int g_sleeping = 0;

static PVChannelStatus g_chgStatus = PV_CHAN_MISSING;
static int g_chgLegacyPair = 0; // 0 = CHTE, 1 = CH0B+CH0C, 2 = BCLM
static PVChannelStatus g_adpStatus = PV_CHAN_MISSING;
static int g_adpLegacy = 0;     // 0 = CHIE, 1 = CH0I, 2 = CH0J
static PVChannelStatus g_ledStatus = PV_CHAN_MISSING;

static const char *pv_chg_key_str(void) {
    if (g_chgStatus != PV_CHAN_OK) return "none";
    if (g_chgLegacyPair == 0) return "CHTE";
    if (g_chgLegacyPair == 1) return "CH0B";
    return "BCLM";
}

static const char *pv_adp_key_str(void) {
    if (g_adpStatus != PV_CHAN_OK) return "none";
    if (g_adpLegacy == 0) return "CHIE";
    if (g_adpLegacy == 1) return "CH0I";
    return "CH0J";
}

static io_connect_t g_powerRoot = 0;
static IONotificationPortRef g_notifyPort = NULL;
static io_object_t g_notifier = 0;
static dispatch_queue_t g_hwQueue = NULL;
static _Atomic int g_activeClients = 0;
#define PV_MAX_CONCURRENT_CLIENTS 8

static uint32_t pv_fourcc(const char *s) {
    return ((uint32_t)(uint8_t)s[0] << 24) | ((uint32_t)(uint8_t)s[1] << 16)
         | ((uint32_t)(uint8_t)s[2] << 8)  | ((uint32_t)(uint8_t)s[3]);
}

static int pv_smc_open(void) {
    if (g_smc != 0) return 0;
    io_service_t svc = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("AppleSMC"));
    if (!svc) return -1;
    kern_return_t kr = IOServiceOpen(svc, mach_task_self_, 0, &g_smc);
    IOObjectRelease(svc);
    return (kr == KERN_SUCCESS) ? 0 : -1;
}

static int pv_smc_raw(const char *key, uint8_t cmd, uint32_t size, const uint8_t *inBytes, pv_smc_param_t *out) {
    if (pv_smc_open() != 0) return -1;
    pv_smc_param_t in;
    memset(&in, 0, sizeof(in));
    memset(out, 0, sizeof(*out));
    in.key = pv_fourcc(key);
    in.data8 = cmd;
    in.keyInfo.dataSize = size;
    if (inBytes && size > 0 && size <= 32) {
        memcpy(in.bytes, inBytes, size);
    }
    size_t outSz = sizeof(*out);
    kern_return_t kr = IOConnectCallStructMethod(g_smc, 2, &in, sizeof(in), out, &outSz);
    if (kr != KERN_SUCCESS) {
        if ((kr & 0x3fff) == 0x2c1) return 0x2c1; // kIOReturnNotPrivileged
        if (kr == MACH_SEND_INVALID_DEST || kr == kIOReturnNotOpen || kr == kIOReturnNotAttached) {
            IOServiceClose(g_smc);
            g_smc = 0;
        }
        return -1;
    }
    return (int)out->result;
}

static PVChannelStatus pv_probe_key(const char *key, uint32_t expectedSize) {
    pv_smc_param_t out;
    int rc = pv_smc_raw(key, 9, 0, NULL, &out);
    if (rc != 0) return pv_classify_smc_code(rc);
    if (out.keyInfo.dataSize != expectedSize) return PV_CHAN_ERROR;
    int r2 = pv_smc_raw(key, 5, expectedSize, NULL, &out);
    return pv_classify_smc_code(r2);
}

static void pv_probe_capabilities(void) {
    g_chgStatus = pv_probe_key("CHTE", 4);
    g_chgLegacyPair = 0;
    if (g_chgStatus == PV_CHAN_MISSING) {
        PVChannelStatus b = pv_probe_key("CH0B", 1);
        PVChannelStatus c = pv_probe_key("CH0C", 1);
        if (b == PV_CHAN_OK && c == PV_CHAN_OK) {
            g_chgStatus = PV_CHAN_OK;
            g_chgLegacyPair = 1;
        } else {
            PVChannelStatus bclm = pv_probe_key("BCLM", 1);
            if (bclm == PV_CHAN_OK) {
                g_chgStatus = PV_CHAN_OK;
                g_chgLegacyPair = 2;
            }
        }
    }

    g_adpStatus = pv_probe_key("CHIE", 1);
    g_adpLegacy = 0;
    if (g_adpStatus == PV_CHAN_MISSING) {
        PVChannelStatus i = pv_probe_key("CH0I", 1);
        if (i == PV_CHAN_OK) {
            g_adpStatus = PV_CHAN_OK;
            g_adpLegacy = 1;
        } else {
            PVChannelStatus j = pv_probe_key("CH0J", 1);
            if (j == PV_CHAN_OK) {
                g_adpStatus = PV_CHAN_OK;
                g_adpLegacy = 2;
            }
        }
    }

    g_ledStatus = pv_probe_key("ACLC", 1);
}

static int pv_write_key_safe(const char *key, uint32_t size, const uint8_t *bytes) {
    if (!pv_smc_write_allowed(key, size, bytes)) return -3;
    pv_smc_param_t out;
    return pv_smc_raw(key, 6, size, bytes, &out);
}

static void pv_read_hw_context(PVHardwareContext *ctx) {
    ctx->batteryPercent = -1;
    ctx->cableAttached = 0;
    ctx->systemSleeping = g_sleeping;
    ctx->shuttingDown = 0;

    // Check AC-W in SMC first (stays > 0 even when CHIE disconnects adapter)
    pv_smc_param_t out;
    if (pv_smc_raw("AC-W", 5, 1, NULL, &out) == 0) {
        if ((int8_t)out.bytes[0] > 0) ctx->cableAttached = 1;
    }

    io_service_t bat = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("AppleSmartBattery"));
    if (bat) {
        int cur = -1, max = -1;
        CFTypeRef v;
        if ((v = IORegistryEntryCreateCFProperty(bat, CFSTR("CurrentCapacity"), kCFAllocatorDefault, 0))) {
            if (CFGetTypeID(v) == CFNumberGetTypeID()) CFNumberGetValue(v, kCFNumberIntType, &cur);
            CFRelease(v);
        }
        if ((v = IORegistryEntryCreateCFProperty(bat, CFSTR("MaxCapacity"), kCFAllocatorDefault, 0))) {
            if (CFGetTypeID(v) == CFNumberGetTypeID()) CFNumberGetValue(v, kCFNumberIntType, &max);
            CFRelease(v);
        }
        if ((v = IORegistryEntryCreateCFProperty(bat, CFSTR("AdapterDetails"), kCFAllocatorDefault, 0))) {
            if (CFGetTypeID(v) == CFDictionaryGetTypeID()) {
                CFDictionaryRef adp = (CFDictionaryRef)v;
                int watts = 0, fam = 0, volt = 0;
                CFTypeRef fv;
                if ((fv = CFDictionaryGetValue(adp, CFSTR("Watts"))) && CFGetTypeID(fv) == CFNumberGetTypeID()) {
                    CFNumberGetValue((CFNumberRef)fv, kCFNumberIntType, &watts);
                }
                if ((fv = CFDictionaryGetValue(adp, CFSTR("FamilyCode"))) && CFGetTypeID(fv) == CFNumberGetTypeID()) {
                    CFNumberGetValue((CFNumberRef)fv, kCFNumberIntType, &fam);
                }
                if ((fv = CFDictionaryGetValue(adp, CFSTR("AdapterVoltage"))) && CFGetTypeID(fv) == CFNumberGetTypeID()) {
                    CFNumberGetValue((CFNumberRef)fv, kCFNumberIntType, &volt);
                }
                if (watts > 0 || fam != 0 || volt > 0) {
                    ctx->cableAttached = 1;
                }
            }
            CFRelease(v);
        }
        if (!ctx->cableAttached && (v = IORegistryEntryCreateCFProperty(bat, CFSTR("ExternalConnected"), kCFAllocatorDefault, 0))) {
            if (CFGetTypeID(v) == CFBooleanGetTypeID() && CFBooleanGetValue((CFBooleanRef)v)) {
                ctx->cableAttached = 1;
            }
            CFRelease(v);
        }
        IOObjectRelease(bat);
        if (cur >= 0 && max > 0) {
            ctx->batteryPercent = (int)((cur * 100.0) / max + 0.5);
        }
    }
}

static int pv_apply_hardware(PVDesiredState target, PVSafetyOverrideReason *outReason) {
    PVHardwareContext ctx;
    pv_read_hw_context(&ctx);
    PVSafetyDecision dec = pv_safety_evaluate(target, ctx);
    if (outReason) *outReason = dec.reason;

    int err = 0;

    // 1. Adapter disconnect (CHIE / CH0I / CH0J)
    if (g_adpStatus == PV_CHAN_OK) {
        if (g_adpLegacy == 0) {
            uint8_t b = dec.effective.inhibitAdapter ? 0x08 : 0x00;
            int rc = pv_write_key_safe("CHIE", 1, &b);
            if (rc == 0x86 || rc == 0x2c1) g_adpStatus = PV_CHAN_GATED;
            if (rc != 0) err = rc;
            else g_applied.inhibitAdapter = dec.effective.inhibitAdapter;
        } else {
            const char *key = (g_adpLegacy == 1) ? "CH0I" : "CH0J";
            uint8_t b = dec.effective.inhibitAdapter ? 0x01 : 0x00;
            int rc = pv_write_key_safe(key, 1, &b);
            if (rc != 0) err = rc;
            else g_applied.inhibitAdapter = dec.effective.inhibitAdapter;
        }
    }

    // 2. Charge inhibit (CHTE / CH0B+CH0C / BCLM)
    if (g_chgStatus == PV_CHAN_OK) {
        if (g_chgLegacyPair == 0) {
            uint8_t b[4] = { dec.effective.inhibitCharge ? 0x01 : 0x00, 0x00, 0x00, 0x00 };
            int rc = pv_write_key_safe("CHTE", 4, b);
            if (rc == 0x86 || rc == 0x2c1) g_chgStatus = PV_CHAN_GATED;
            if (rc != 0) err = rc;
            else g_applied.inhibitCharge = dec.effective.inhibitCharge;
        } else if (g_chgLegacyPair == 1) {
            uint8_t b = dec.effective.inhibitCharge ? 0x02 : 0x00;
            int r1 = pv_write_key_safe("CH0B", 1, &b);
            int r2 = pv_write_key_safe("CH0C", 1, &b);
            if (r1 != 0 || r2 != 0) err = (r1 != 0) ? r1 : r2;
            else g_applied.inhibitCharge = dec.effective.inhibitCharge;
        } else {
            uint8_t lim = dec.effective.inhibitCharge ? (uint8_t)dec.effective.bclmLimit : 100;
            int rc = pv_write_key_safe("BCLM", 1, &lim);
            if (rc != 0) err = rc;
            else {
                g_applied.inhibitCharge = dec.effective.inhibitCharge;
                g_applied.bclmLimit = (int)lim;
            }
        }
    }

    // 3. MagSafe LED (ACLC)
    if (g_ledStatus == PV_CHAN_OK) {
        if (dec.effective.magSafeLED != g_applied.magSafeLED || dec.effective.magSafeLED != 0) {
            uint8_t b = (uint8_t)dec.effective.magSafeLED;
            int rc = pv_write_key_safe("ACLC", 1, &b);
            if (rc == 0) g_applied.magSafeLED = dec.effective.magSafeLED;
        }
    }

    return err;
}

static void pv_reset_all(void) {
    g_desired.inhibitCharge = 0;
    g_desired.inhibitAdapter = 0;
    g_desired.magSafeLED = 0;
    g_desired.allowSleepDischarge = 0;
    g_desired.bclmLimit = 100;

    if (g_adpStatus == PV_CHAN_OK) {
        uint8_t z = 0x00;
        const char *adpKey = (g_adpLegacy == 0) ? "CHIE" : ((g_adpLegacy == 1) ? "CH0I" : "CH0J");
        pv_write_key_safe(adpKey, 1, &z);
    }
    if (g_chgStatus == PV_CHAN_OK) {
        if (g_chgLegacyPair == 0) {
            uint8_t z4[4] = {0, 0, 0, 0};
            pv_write_key_safe("CHTE", 4, z4);
        } else if (g_chgLegacyPair == 1) {
            uint8_t z = 0x00;
            pv_write_key_safe("CH0B", 1, &z);
            pv_write_key_safe("CH0C", 1, &z);
        } else {
            uint8_t full = 100;
            pv_write_key_safe("BCLM", 1, &full);
        }
    }
    if (g_ledStatus == PV_CHAN_OK) {
        uint8_t z = 0x00;
        pv_write_key_safe("ACLC", 1, &z);
    }
    memset(&g_applied, 0, sizeof(g_applied));
    g_applied.bclmLimit = 100;
}

static int pv_run_pmset(const char *flag, const char *val) {
    pid_t pid = fork();
    if (pid < 0) return -1;
    if (pid == 0) {
        char *const argv[] = { "/usr/bin/pmset", "-a", (char *)flag, (char *)val, NULL };
        execv("/usr/bin/pmset", argv);
        _exit(127);
    }
    int st = 0;
    waitpid(pid, &st, 0);
    return (WIFEXITED(st) && WEXITSTATUS(st) == 0) ? 0 : -1;
}

static int pv_set_powermode(const char *mode) {
    // Allowlisted arguments only:
    // - low  -> lowpowermode 1
    // - auto -> lowpowermode 0 (+ best-effort powermode 0 for Macs with High Power Mode)
    // - high -> clear lowpowermode 0 best-effort, then powermode 2
    if (strcmp(mode, "low") == 0) {
        return pv_run_pmset("lowpowermode", "1");
    } else if (strcmp(mode, "auto") == 0) {
        int rc = pv_run_pmset("lowpowermode", "0");
        if (rc != 0) return rc;
        (void)pv_run_pmset("powermode", "0");
        return 0;
    } else if (strcmp(mode, "high") == 0) {
        (void)pv_run_pmset("lowpowermode", "0");
        return pv_run_pmset("powermode", "2");
    }
    return -1;
}

static void pv_power_callback(void *refcon, io_service_t service, natural_t msgType, void *msgArg) {
    (void)refcon; (void)service;
    switch (msgType) {
        case kIOMessageCanSystemSleep:
            IOAllowPowerChange(g_powerRoot, (long)msgArg);
            break;
        case kIOMessageSystemWillSleep:
            g_sleeping = 1;
            pv_apply_hardware(g_desired, NULL);
            IOAllowPowerChange(g_powerRoot, (long)msgArg);
            break;
        case kIOMessageSystemHasPoweredOn:
            g_sleeping = 0;
            pv_apply_hardware(g_desired, NULL);
            break;
        default:
            break;
    }
}

static int pv_uid_authorized(uid_t peerUid, uid_t consoleUid) {
    if (peerUid == 0) return 1;
    return (consoleUid >= 501 && peerUid == consoleUid);
}

static int pv_peer_authorized(int clientFd) {
    struct xucred cred;
    socklen_t len = sizeof(cred);
    if (getsockopt(clientFd, SOL_LOCAL, LOCAL_PEERCRED, &cred, &len) != 0) {
        return 0;
    }
    if (cred.cr_version != XUCRED_VERSION) return 0;
    struct stat cst;
    uid_t consoleUid = 0;
    if (stat("/dev/console", &cst) == 0) {
        consoleUid = cst.st_uid;
    }
    return pv_uid_authorized(cred.cr_uid, consoleUid);
}

static void pv_handle_client(int clientFd) {
    struct timeval tv = { .tv_sec = 0, .tv_usec = 500000 };
    setsockopt(clientFd, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));
    setsockopt(clientFd, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof(tv));

    if (!pv_peer_authorized(clientFd)) {
        const char *msg = "ERR 403 unauthorized\n";
        (void)write(clientFd, msg, strlen(msg));
        close(clientFd);
        return;
    }

    char buf[256] = {0};
    ssize_t n = read(clientFd, buf, sizeof(buf) - 1);
    if (n <= 0) {
        close(clientFd);
        return;
    }
    buf[strcspn(buf, "\r\n")] = 0;

    char reply[256] = {0};
    char *replyPtr = reply;
    size_t replyCap = sizeof(reply);
    char *cmd = buf;
    dispatch_sync(g_hwQueue, ^{
        if (strcmp(cmd, "PING") == 0) {
            snprintf(replyPtr, replyCap,
                "OK " PV_HELPER_VERSION " chgCap=%s adpCap=%s ledCap=%s chgKey=%s adpKey=%s chg=%d adp=%d led=%d\n",
                pv_channel_status_str(g_chgStatus),
                pv_channel_status_str(g_adpStatus),
                pv_channel_status_str(g_ledStatus),
                pv_chg_key_str(),
                pv_adp_key_str(),
                g_applied.inhibitCharge,
                g_applied.inhibitAdapter,
                g_applied.magSafeLED);
        } else if (strcmp(cmd, "RESET") == 0) {
            pv_reset_all();
            snprintf(replyPtr, replyCap, "OK reset chg=0 adp=0 led=0\n");
        } else if (strncmp(cmd, "APPLY ", 6) == 0) {
            int chg = 0, adp = 0, led = 0, sleepAdp = 0, limit = 100;
            if (sscanf(cmd + 6, "chg=%d adp=%d led=%d sleep_adp=%d limit=%d", &chg, &adp, &led, &sleepAdp, &limit) >= 3) {
                g_desired.inhibitCharge = chg ? 1 : 0;
                g_desired.inhibitAdapter = adp ? 1 : 0;
                g_desired.magSafeLED = led;
                g_desired.allowSleepDischarge = sleepAdp ? 1 : 0;
                g_desired.bclmLimit = limit;
                PVSafetyOverrideReason reason = PV_OVERRIDE_NONE;
                int rc = pv_apply_hardware(g_desired, &reason);
                snprintf(replyPtr, replyCap,
                    "OK ver=" PV_HELPER_VERSION " rc=%d override=%d chg=%d adp=%d led=%d chgCap=%s adpCap=%s ledCap=%s chgKey=%s adpKey=%s\n",
                    rc, (int)reason,
                    g_applied.inhibitCharge, g_applied.inhibitAdapter, g_applied.magSafeLED,
                    pv_channel_status_str(g_chgStatus), pv_channel_status_str(g_adpStatus),
                    pv_channel_status_str(g_ledStatus),
                    pv_chg_key_str(),
                    pv_adp_key_str());
            } else {
                snprintf(replyPtr, replyCap, "ERR 400 invalid_apply_syntax\n");
            }
        } else if (strncmp(cmd, "POWERMODE ", 10) == 0) {
            int rc = pv_set_powermode(cmd + 10);
            if (rc == 0) snprintf(replyPtr, replyCap, "OK powermode=%s\n", cmd + 10);
            else snprintf(replyPtr, replyCap, "ERR 500 pmset_failed\n");
        } else {
            snprintf(replyPtr, replyCap, "ERR 400 unknown_command\n");
        }
    });

    (void)write(clientFd, reply, strlen(reply));
    close(clientFd);
}

int main(int argc, char **argv) {
    if (argc == 2 && strcmp(argv[1], "--probe") == 0) {
        pv_probe_capabilities();
        printf("OK " PV_HELPER_VERSION " chgCap=%s adpCap=%s ledCap=%s chgKey=%s adpKey=%s\n",
               pv_channel_status_str(g_chgStatus),
               pv_channel_status_str(g_adpStatus),
               pv_channel_status_str(g_ledStatus),
               pv_chg_key_str(),
               pv_adp_key_str());
        if (g_smc) IOServiceClose(g_smc);
        return 0;
    }
    if (argc == 2 && strcmp(argv[1], "--reset-now") == 0) {
        pv_probe_capabilities();
        pv_reset_all();
        if (g_smc) IOServiceClose(g_smc);
        return 0;
    }

    signal(SIGPIPE, SIG_IGN);
    pv_probe_capabilities();

    unlink(PV_SOCK_PATH);
    int srv = socket(AF_UNIX, SOCK_STREAM, 0);
    if (srv < 0) {
        perror("socket");
        return 1;
    }

    struct sockaddr_un addr;
    memset(&addr, 0, sizeof(addr));
    addr.sun_family = AF_UNIX;
    strncpy(addr.sun_path, PV_SOCK_PATH, sizeof(addr.sun_path) - 1);

    if (bind(srv, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        perror("bind");
        close(srv);
        return 1;
    }
    struct group *staff = getgrnam("staff");
    if (staff) {
        (void)chown(PV_SOCK_PATH, 0, staff->gr_gid);
    }
    chmod(PV_SOCK_PATH, 0660);
    if (listen(srv, 16) != 0) {
        perror("listen");
        close(srv);
        return 1;
    }

    dispatch_queue_t q = dispatch_queue_create("com.powerxss.helper.q", DISPATCH_QUEUE_SERIAL);
    dispatch_queue_t ipcQueue = dispatch_queue_create("com.powerxss.helper.ipc", DISPATCH_QUEUE_CONCURRENT);
    g_hwQueue = q;

    // System sleep/wake observer
    g_powerRoot = IORegisterForSystemPower(NULL, &g_notifyPort, pv_power_callback, &g_notifier);
    if (g_powerRoot && g_notifyPort) {
        IONotificationPortSetDispatchQueue(g_notifyPort, q);
    }

    // Socket accept source (reads/writes execute on bounded concurrent ipcQueue so silent clients cannot stall q)
    dispatch_source_t acceptSrc = dispatch_source_create(DISPATCH_SOURCE_TYPE_READ, (uintptr_t)srv, 0, q);
    dispatch_source_set_event_handler(acceptSrc, ^{
        int cfd = accept(srv, NULL, NULL);
        if (cfd < 0) return;
        int cur = atomic_fetch_add(&g_activeClients, 1);
        if (cur >= PV_MAX_CONCURRENT_CLIENTS) {
            atomic_fetch_sub(&g_activeClients, 1);
            close(cfd);
            return;
        }
        dispatch_async(ipcQueue, ^{
            pv_handle_client(cfd);
            atomic_fetch_sub(&g_activeClients, 1);
        });
    });
    dispatch_resume(acceptSrc);

    // 5-second autonomous hardware safety watchdog
    dispatch_source_t timer = dispatch_source_create(DISPATCH_SOURCE_TYPE_TIMER, 0, 0, q);
    dispatch_source_set_timer(timer, dispatch_time(DISPATCH_TIME_NOW, 5 * NSEC_PER_SEC), 5 * NSEC_PER_SEC, 1 * NSEC_PER_SEC);
    dispatch_source_set_event_handler(timer, ^{
        if (g_desired.inhibitCharge || g_desired.inhibitAdapter) {
            pv_apply_hardware(g_desired, NULL);
        }
    });
    dispatch_resume(timer);

    // Graceful shutdown handler -> release all SMC inhibits
    signal(SIGTERM, SIG_IGN);
    signal(SIGINT, SIG_IGN);
    dispatch_source_t sigTerm = dispatch_source_create(DISPATCH_SOURCE_TYPE_SIGNAL, SIGTERM, 0, q);
    dispatch_source_t sigInt = dispatch_source_create(DISPATCH_SOURCE_TYPE_SIGNAL, SIGINT, 0, q);
    void (^cleanup)(void) = ^{
        pv_reset_all();
        unlink(PV_SOCK_PATH);
        if (g_smc) IOServiceClose(g_smc);
        exit(0);
    };
    dispatch_source_set_event_handler(sigTerm, cleanup);
    dispatch_source_set_event_handler(sigInt, cleanup);
    dispatch_resume(sigTerm);
    dispatch_resume(sigInt);

    dispatch_main();
    return 0;
}
