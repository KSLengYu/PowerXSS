#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

@interface PVNativeChargeBridge : NSObject

/// Reads macOS 26.4+ native Charge Limit state via PowerUI.framework.
/// Keys on success: @"supported" (BOOL), @"limit" (NSNumber 80..100), @"enabled" (BOOL), @"steps" (NSArray<NSNumber *>)
/// Keys on failure: @"supported": @NO, @"error": NSString
+ (NSDictionary<NSString *, id> *)readState;

/// Applies a macOS 26.4+ native Charge Limit (typically 80, 85, 90, 95, or 100) without root privileges.
+ (NSDictionary<NSString *, id> *)applyLimit:(uint8_t)limit;

@end

NS_ASSUME_NONNULL_END
