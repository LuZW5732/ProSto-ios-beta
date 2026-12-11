#pragma once

#ifdef __OBJC__
#import <Foundation/Foundation.h>
#import <CoreGraphics/CoreGraphics.h>

NS_ASSUME_NONNULL_BEGIN

typedef NS_ENUM(NSInteger, PSKeymapControlKind) {
    PSKeymapControlKindKey = 0,
    PSKeymapControlKindCombo = 1,
    PSKeymapControlKindJoystick = 2,
    PSKeymapControlKindMouse = 3,
    PSKeymapControlKindScroll = 4
};

@interface PSKeymapControl : NSObject <NSCopying>
@property (nonatomic, copy) NSString *controlId;
@property (nonatomic) PSKeymapControlKind kind;
@property (nonatomic, copy) NSString *label;
@property (nonatomic, copy) NSArray<NSNumber *> *keyCodes;
@property (nonatomic) NSInteger sprintKeyCode;
@property (nonatomic) NSInteger mouseButton;
@property (nonatomic) NSInteger scrollMode;
@property (nonatomic) CGFloat x;
@property (nonatomic) CGFloat y;
@property (nonatomic) CGFloat scale;
@end

@interface PSKeymapPreset : NSObject <NSCopying>
@property (nonatomic, copy) NSString *presetId;
@property (nonatomic, copy) NSString *name;
@property (nonatomic) BOOL isBuiltIn;
@property (nonatomic, strong) NSMutableArray<PSKeymapControl *> *controls;
@end

@interface PSKeymapSettings : NSObject <NSCopying>
@property (nonatomic) CGFloat opacity;
@property (nonatomic) CGFloat globalScale;
@property (nonatomic) BOOL hapticsEnabled;
@property (nonatomic, copy) NSString *activePresetId;
@end

FOUNDATION_EXPORT NSNotificationName const PSKeymapStoreDidChangeNotification;

// Reads and successful writes return detached copies. Writes return NO or nil
// on failure. The notification is delivered on the main thread after saving.
@interface PSKeymapStore : NSObject
+ (instancetype)sharedStore;
- (NSArray<PSKeymapPreset *> *)presets;
- (nullable PSKeymapPreset *)presetWithId:(NSString *)presetId;
- (PSKeymapPreset *)activePreset;
- (PSKeymapSettings *)settings;
- (BOOL)setActivePresetId:(NSString *)presetId;
- (BOOL)updateSettings:(PSKeymapSettings *)settings;
- (BOOL)savePreset:(PSKeymapPreset *)preset;
- (nullable PSKeymapPreset *)createPresetWithName:(NSString *)name copyFromPresetId:(nullable NSString *)presetId;
- (nullable PSKeymapPreset *)duplicatePresetWithId:(NSString *)presetId;
- (BOOL)renamePresetWithId:(NSString *)presetId toName:(NSString *)name;
- (BOOL)deletePresetWithId:(NSString *)presetId;
- (BOOL)resetBuiltInDefaultPreset;
- (nullable NSString *)exportPresetJSONWithId:(NSString *)presetId;
- (nullable PSKeymapPreset *)importPresetFromJSON:(NSString *)jsonString
                                           error:(NSString * _Nullable * _Nullable)outError;
@end

NS_ASSUME_NONNULL_END
#endif

#ifdef __cplusplus
extern "C" {
#endif

// Kind 0: Unity KeyCode. Kind 1: mouse button (0–2). Both use
// value 0 for release, 1 for press, and 2 for a one-frame pulse.
// Kind 2: code 0, value in hundredths of a scroll step.
void PSKeymapEnqueueEvent(int kind, int code, int value);
int PSKeymapPollEvent(int *outKind, int *outCode, int *outValue);
void PSKeymapClearPendingEvents(void);

#ifdef __cplusplus
}
#endif
