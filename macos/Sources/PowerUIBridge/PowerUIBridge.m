#import "PowerUIBridge.h"
#import <objc/runtime.h>
#import <dlfcn.h>
#import <unistd.h>

@interface NSObject (PVPowerUISmartChargeClient)
- (instancetype)initWithClientName:(NSString *)name;
- (BOOL)isMCLSupported;
- (NSUInteger)isMCLCurrentlyEnabled:(NSError **)error;
- (unsigned char)getMCLLimitWithError:(NSError **)error;
- (id)availableChargeLimitsWithError:(NSError **)error;
- (NSUInteger)currentChargeLimit:(NSError **)error;
- (BOOL)setMCLLimit:(unsigned char)limit error:(NSError **)error;
@end

static BOOL pv_hasMethod(Class cls, NSString *selName, const char *encoding) {
    Method m = class_getInstanceMethod(cls, NSSelectorFromString(selName));
    return m != NULL && strcmp(method_getTypeEncoding(m), encoding) == 0;
}

static id pv_makeClient(void) {
    static void *handle = NULL;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        handle = dlopen("/System/Library/PrivateFrameworks/PowerUI.framework/PowerUI", RTLD_LAZY);
    });
    if (!handle) return nil;

    Class cls = NSClassFromString(@"PowerUISmartChargeClient");
    if (!cls) return nil;
    if (!pv_hasMethod(cls, @"initWithClientName:", "@24@0:8@16") ||
        !pv_hasMethod(cls, @"isMCLSupported", "B16@0:8") ||
        !pv_hasMethod(cls, @"isMCLCurrentlyEnabled:", "Q24@0:8^@16") ||
        !pv_hasMethod(cls, @"getMCLLimitWithError:", "C24@0:8^@16") ||
        !pv_hasMethod(cls, @"availableChargeLimitsWithError:", "@24@0:8^@16")) {
        return nil;
    }
    return [[cls alloc] initWithClientName:@"PowerXSS"];
}

@implementation PVNativeChargeBridge

+ (NSDictionary<NSString *, id> *)readState {
    @autoreleasepool {
        id client = pv_makeClient();
        if (!client || ![client isMCLSupported]) {
            return @{@"supported": @NO, @"error": @"当前 macOS 版本未提供原生充电上限接口"};
        }
        NSError *err = nil;
        unsigned char limit = [client getMCLLimitWithError:&err];
        if (err || limit < 50 || limit > 100) {
            return @{@"supported": @NO, @"error": err.localizedDescription ?: @"无法读取系统充电上限"};
        }
        err = nil;
        id steps = [client availableChargeLimitsWithError:&err];
        if (err || ![steps isKindOfClass:[NSArray class]] || [(NSArray *)steps count] == 0) {
            steps = @[@80, @85, @90, @95, @100];
        }
        err = nil;
        NSUInteger enabledRaw = [client isMCLCurrentlyEnabled:&err];
        BOOL enabled = (err == nil) ? (enabledRaw != 0 && limit < 100) : (limit < 100);
        return @{
            @"supported": @YES,
            @"limit": @(limit),
            @"enabled": @(enabled),
            @"steps": steps
        };
    }
}

+ (NSDictionary<NSString *, id> *)applyLimit:(uint8_t)limit {
    @autoreleasepool {
        id client = pv_makeClient();
        NSDictionary *current = [self readState];
        if (![current[@"supported"] boolValue]) {
            return current;
        }
        NSArray *steps = current[@"steps"];
        if (![steps containsObject:@(limit)]) {
            return @{@"supported": @YES, @"ok": @NO, @"error": [NSString stringWithFormat:@"系统原生上限仅支持档位：%@", [steps componentsJoinedByString:@"/"]]};
        }
        if (!pv_hasMethod([client class], @"setMCLLimit:error:", "B28@0:8C16^@20")) {
            return @{@"supported": @YES, @"ok": @NO, @"error": @"系统未开放 setMCLLimit 接口"};
        }
        NSError *err = nil;
        BOOL ok = [client setMCLLimit:limit error:&err];
        if (!ok || err) {
            return @{@"supported": @YES, @"ok": @NO, @"error": err.localizedDescription ?: @"系统拒绝修改充电上限"};
        }
        for (int i = 0; i < 16; i++) {
            NSDictionary *verify = [self readState];
            if ([verify[@"supported"] boolValue] && [verify[@"limit"] unsignedCharValue] == limit) {
                NSMutableDictionary *res = [verify mutableCopy];
                res[@"ok"] = @YES;
                return res;
            }
            usleep(120000);
        }
        return @{@"supported": @YES, @"ok": @NO, @"verified": @NO, @"limit": @(limit), @"error": @"系统充电上限校验超时，未读到目标档位"};
    }
}

@end
