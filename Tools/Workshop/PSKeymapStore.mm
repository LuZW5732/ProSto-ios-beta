#import "PSKeymapStore.h"

#import <CoreFoundation/CoreFoundation.h>
#import <dispatch/dispatch.h>

#include <cmath>
#include <deque>
#include <mutex>

NSNotificationName const PSKeymapStoreDidChangeNotification = @"PSKeymapStoreDidChangeNotification";

static NSString *const PSBuiltInPresetId = @"builtin-default";
static const NSUInteger PSMaxControls = 64;
static const NSInteger PSSchemaVersion = 1;

@implementation PSKeymapControl

- (instancetype)init
{
    self = [super init];
    if (self) {
        _controlId = NSUUID.UUID.UUIDString;
        _label = @"";
        _keyCodes = @[];
        _x = _y = 0.5;
        _scale = 1.0;
    }
    return self;
}

- (id)copyWithZone:(NSZone *)zone
{
    PSKeymapControl *copy = [[PSKeymapControl allocWithZone:zone] init];
    copy.controlId = self.controlId;
    copy.kind = self.kind;
    copy.label = self.label;
    copy.keyCodes = self.keyCodes;
    copy.sprintKeyCode = self.sprintKeyCode;
    copy.mouseButton = self.mouseButton;
    copy.scrollMode = self.scrollMode;
    copy.x = self.x;
    copy.y = self.y;
    copy.scale = self.scale;
    return copy;
}

@end

@implementation PSKeymapPreset

- (instancetype)init
{
    self = [super init];
    if (self) {
        _presetId = NSUUID.UUID.UUIDString;
        _name = @"";
        _controls = [NSMutableArray array];
    }
    return self;
}

- (id)copyWithZone:(NSZone *)zone
{
    PSKeymapPreset *copy = [[PSKeymapPreset allocWithZone:zone] init];
    copy.presetId = self.presetId;
    copy.name = self.name;
    copy.isBuiltIn = self.isBuiltIn;
    copy.controls = [[NSMutableArray alloc] initWithArray:self.controls copyItems:YES];
    return copy;
}

@end

@implementation PSKeymapSettings

- (instancetype)init
{
    self = [super init];
    if (self) {
        _opacity = 0.65;
        _globalScale = 1.0;
        _hapticsEnabled = YES;
        _activePresetId = PSBuiltInPresetId;
    }
    return self;
}

- (id)copyWithZone:(NSZone *)zone
{
    PSKeymapSettings *copy = [[PSKeymapSettings allocWithZone:zone] init];
    copy.opacity = self.opacity;
    copy.globalScale = self.globalScale;
    copy.hapticsEnabled = self.hapticsEnabled;
    copy.activePresetId = self.activePresetId;
    return copy;
}

@end

static NSString *PSTrimmedString(id value)
{
    if (![value isKindOfClass:NSString.class]) return nil;
    return [value stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
}

static BOOL PSIsBoolean(id value)
{
    return [value isKindOfClass:NSNumber.class] &&
        CFGetTypeID((__bridge CFTypeRef)value) == CFBooleanGetTypeID();
}

static BOOL PSReadNumber(id value, double *result)
{
    if (![value isKindOfClass:NSNumber.class] || PSIsBoolean(value)) return NO;
    *result = [value doubleValue];
    return std::isfinite(*result);
}

static BOOL PSReadInteger(id value, NSInteger min, NSInteger max, NSInteger *result)
{
    double number;
    if (!PSReadNumber(value, &number) || number < min || number > max ||
        std::trunc(number) != number) return NO;
    *result = (NSInteger)number;
    return YES;
}

static CGFloat PSClamp(double value, double min, double max)
{
    return (CGFloat)std::fmax(min, std::fmin(value, max));
}

static BOOL PSIsUnityKeyCode(NSInteger code)
{
    // Nonzero values from the UnityEngine.KeyCode enum used by the port.
    return code == 8 || code == 9 || code == 12 || code == 13 || code == 19 || code == 27 ||
        (code >= 32 && code <= 64) || (code >= 91 && code <= 127) ||
        (code >= 256 && code <= 296) || (code >= 300 && code <= 313) ||
        (code >= 315 && code <= 319) || (code >= 323 && code <= 509);
}

static NSString *PSCanonicalUUID(id value)
{
    if (![value isKindOfClass:NSString.class]) return nil;
    return [[NSUUID alloc] initWithUUIDString:value].UUIDString;
}

static NSDictionary *PSControlJSON(PSKeymapControl *control)
{
    return @{
        @"controlId": control.controlId ?: @"", @"kind": @(control.kind),
        @"label": control.label ?: @"", @"keyCodes": control.keyCodes ?: @[],
        @"sprintKeyCode": @(control.sprintKeyCode), @"mouseButton": @(control.mouseButton),
        @"scrollMode": @(control.scrollMode), @"x": @(control.x), @"y": @(control.y),
        @"scale": @(control.scale)
    };
}

static NSDictionary *PSPresetJSON(PSKeymapPreset *preset)
{
    NSMutableArray *controls = [NSMutableArray arrayWithCapacity:preset.controls.count];
    for (PSKeymapControl *control in preset.controls) [controls addObject:PSControlJSON(control)];
    return @{@"presetId": preset.presetId, @"name": preset.name,
             @"isBuiltIn": @(preset.isBuiltIn), @"controls": controls};
}

static NSDictionary *PSSettingsJSON(PSKeymapSettings *settings)
{
    return @{@"opacity": @(settings.opacity), @"globalScale": @(settings.globalScale),
             @"hapticsEnabled": @(settings.hapticsEnabled), @"activePresetId": settings.activePresetId};
}

static PSKeymapControl *PSReadControl(id raw)
{
    if (![raw isKindOfClass:NSDictionary.class]) return nil;
    NSDictionary *json = raw;
    NSInteger kind, sprint, mouse, scroll;
    double x, y, scale;
    if (!PSReadInteger(json[@"kind"], PSKeymapControlKindKey, PSKeymapControlKindScroll, &kind) ||
        !PSReadInteger(json[@"sprintKeyCode"] ?: @0, 0, 509, &sprint) ||
        !PSReadInteger(json[@"mouseButton"] ?: @0, 0, 2, &mouse) ||
        !PSReadInteger(json[@"scrollMode"] ?: @0, -1, 1, &scroll) ||
        !PSReadNumber(json[@"x"] ?: @0.5, &x) || !PSReadNumber(json[@"y"] ?: @0.5, &y) ||
        !PSReadNumber(json[@"scale"] ?: @1.0, &scale)) return nil;
    if (sprint && (kind != PSKeymapControlKindJoystick || !PSIsUnityKeyCode(sprint))) return nil;
    if ((mouse && kind != PSKeymapControlKindMouse) || (scroll && kind != PSKeymapControlKindScroll)) return nil;

    NSString *label = PSTrimmedString(json[@"label"] ?: @"");
    id controlId = json[@"controlId"];
    if (!label || (controlId && ![controlId isKindOfClass:NSString.class])) return nil;
    id keys = json[@"keyCodes"] ?: @[];
    if (![keys isKindOfClass:NSArray.class]) return nil;
    NSUInteger count = [keys count];
    switch (kind) {
        case PSKeymapControlKindKey: if (count != 1) return nil; break;
        case PSKeymapControlKindCombo: if (count < 1 || count > 4) return nil; break;
        case PSKeymapControlKindJoystick: if (count != 4) return nil; break;
        default: if (count != 0) return nil; break;
    }
    NSMutableArray<NSNumber *> *codes = [NSMutableArray arrayWithCapacity:count];
    for (id item in keys) {
        NSInteger code;
        if (!PSReadInteger(item, 1, 509, &code) || !PSIsUnityKeyCode(code)) return nil;
        [codes addObject:@(code)];
    }

    PSKeymapControl *control = [[PSKeymapControl alloc] init];
    control.controlId = PSCanonicalUUID(controlId) ?: control.controlId;
    control.kind = (PSKeymapControlKind)kind;
    control.label = label;
    control.keyCodes = codes;
    control.sprintKeyCode = sprint;
    control.mouseButton = mouse;
    control.scrollMode = scroll;
    control.x = PSClamp(x, 0.04, 0.96);
    control.y = PSClamp(y, 0.04, 0.96);
    control.scale = PSClamp(scale, 0.6, 1.6);
    return control;
}

static PSKeymapPreset *PSPresetError(NSString **error, NSString *message)
{
    if (error) *error = message;
    return nil;
}

static PSKeymapPreset *PSReadPreset(id raw, BOOL importing, NSString **error)
{
    if (![raw isKindOfClass:NSDictionary.class]) return PSPresetError(error, @"方案必须是 JSON 对象。");
    NSDictionary *json = raw;
    id rawName = json[@"name"];
    NSString *name = PSTrimmedString(rawName);
    if (rawName && !name) return PSPresetError(error, @"方案名称必须是字符串。");
    if (!importing && !name.length) return nil;
    id rawId = json[@"presetId"];
    if (rawId && ![rawId isKindOfClass:NSString.class]) return PSPresetError(error, @"方案 ID 必须是字符串。");
    NSString *presetId = [rawId isEqual:PSBuiltInPresetId] ? PSBuiltInPresetId : PSCanonicalUUID(rawId);
    if (!importing && !presetId) return nil;
    if (json[@"isBuiltIn"] && !PSIsBoolean(json[@"isBuiltIn"])) {
        return PSPresetError(error, @"内置方案标志必须是布尔值。");
    }

    id rawControls = json[@"controls"];
    if (![rawControls isKindOfClass:NSArray.class]) return PSPresetError(error, @"控件列表必须是数组。");
    NSArray *controls = rawControls;
    if (controls.count > PSMaxControls) return PSPresetError(error, @"每个方案最多包含 64 个控件。");

    PSKeymapPreset *preset = [[PSKeymapPreset alloc] init];
    if (!importing) preset.presetId = presetId;
    preset.name = name.length ? name : @"导入方案";
    preset.isBuiltIn = [preset.presetId isEqualToString:PSBuiltInPresetId];
    NSMutableSet<NSString *> *ids = [NSMutableSet setWithCapacity:controls.count];
    for (id item in controls) {
        PSKeymapControl *control = PSReadControl(item);
        if (!control) {
            return PSPresetError(error, [NSString stringWithFormat:@"第 %lu 个控件的数据无效，请检查类型、键码及数值。",
                                        (unsigned long)preset.controls.count + 1]);
        }
        while ([ids containsObject:control.controlId]) control.controlId = NSUUID.UUID.UUIDString;
        [ids addObject:control.controlId];
        [preset.controls addObject:control];
    }
    return preset;
}

static PSKeymapPreset *PSDefaultPreset(void)
{
    PSKeymapPreset *preset = [[PSKeymapPreset alloc] init];
    preset.presetId = PSBuiltInPresetId;
    preset.name = @"默认方案";
    preset.isBuiltIn = YES;
    NSArray<NSDictionary *> *controls = @[
        @{@"kind": @2, @"label": @"WASD", @"keyCodes": @[@119, @97, @115, @100],
          @"sprintKeyCode": @304, @"x": @0.14, @"y": @0.76},
        @{@"kind": @0, @"label": @"Esc", @"keyCodes": @[@27], @"x": @0.08, @"y": @0.16},
        @{@"kind": @4, @"label": @"滚轮", @"x": @0.08, @"y": @0.46},
        @{@"kind": @0, @"label": @"E", @"keyCodes": @[@101], @"x": @0.88, @"y": @0.62},
        @{@"kind": @0, @"label": @"V", @"keyCodes": @[@118], @"x": @0.78, @"y": @0.56},
        @{@"kind": @0, @"label": @"B", @"keyCodes": @[@98], @"x": @0.78, @"y": @0.70},
        @{@"kind": @0, @"label": @"Space", @"keyCodes": @[@32], @"x": @0.80, @"y": @0.86},
        @{@"kind": @0, @"label": @"Enter", @"keyCodes": @[@13], @"x": @0.90, @"y": @0.86},
        @{@"kind": @3, @"label": @"右键", @"mouseButton": @1, @"x": @0.88, @"y": @0.44}
    ];
    for (NSDictionary *item in controls) {
        PSKeymapControl *control = PSReadControl(item);
        control.controlId = [NSString stringWithFormat:@"00000000-0000-4000-8000-%012lu",
                             (unsigned long)preset.controls.count + 1];
        [preset.controls addObject:control];
    }
    return preset;
}

static NSUInteger PSIndexOfPreset(NSArray<PSKeymapPreset *> *presets, NSString *presetId)
{
    if (!presetId.length) return NSNotFound;
    for (NSUInteger index = 0; index < presets.count; index++) {
        if ([presets[index].presetId isEqualToString:presetId]) return index;
    }
    return NSNotFound;
}

@implementation PSKeymapStore {
    NSArray<PSKeymapPreset *> *_presets;
    PSKeymapSettings *_settings;
    NSURL *_fileURL;
}

+ (instancetype)sharedStore
{
    static PSKeymapStore *store;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        store = [[PSKeymapStore alloc] init];
    });
    return store;
}

- (instancetype)init
{
    self = [super init];
    if (!self) return nil;

    NSURL *documents = [NSFileManager.defaultManager URLsForDirectory:NSDocumentDirectory
                                                            inDomains:NSUserDomainMask].firstObject;
    NSURL *directory = [documents URLByAppendingPathComponent:@"PortKeymaps" isDirectory:YES];
    _fileURL = [directory URLByAppendingPathComponent:@"presets.json"];
    NSMutableArray<PSKeymapPreset *> *presets = [NSMutableArray arrayWithObject:PSDefaultPreset()];
    _presets = presets;
    _settings = [[PSKeymapSettings alloc] init];

    NSData *data = _fileURL ? [NSData dataWithContentsOfURL:_fileURL] : nil;
    id raw = data ? [NSJSONSerialization JSONObjectWithData:data options:0 error:nullptr] : nil;
    if (![raw isKindOfClass:NSDictionary.class]) return self;
    NSDictionary *json = raw;
    NSInteger version;
    if (!PSReadInteger(json[@"schemaVersion"], PSSchemaVersion, PSSchemaVersion, &version)) return self;
    id saved = json[@"presets"];
    if ([saved isKindOfClass:NSArray.class]) {
        for (id item in saved) {
            PSKeymapPreset *preset = PSReadPreset(item, NO, nullptr);
            if (!preset) continue;
            if (preset.isBuiltIn) presets[0] = preset;
            else if (PSIndexOfPreset(presets, preset.presetId) == NSNotFound) [presets addObject:preset];
        }
    }
    id savedSettings = json[@"settings"];
    if ([savedSettings isKindOfClass:NSDictionary.class]) {
        NSDictionary *settings = savedSettings;
        double value;
        if (PSReadNumber(settings[@"opacity"], &value)) _settings.opacity = PSClamp(value, 0.15, 1.0);
        if (PSReadNumber(settings[@"globalScale"], &value)) _settings.globalScale = PSClamp(value, 0.6, 1.5);
        if (PSIsBoolean(settings[@"hapticsEnabled"])) _settings.hapticsEnabled = [settings[@"hapticsEnabled"] boolValue];
        NSString *activeId = PSTrimmedString(settings[@"activePresetId"]);
        if (PSIndexOfPreset(presets, activeId) != NSNotFound) _settings.activePresetId = activeId;
    }
    _presets = [presets copy];
    return self;
}

// Call under the store lock. Publish the new snapshot only after the atomic write.
- (BOOL)persistPresets:(NSArray<PSKeymapPreset *> *)presets settings:(PSKeymapSettings *)settings
{
    if (!_fileURL) return NO;
    NSError *error = nil;
    NSMutableArray *serialized = [NSMutableArray arrayWithCapacity:presets.count];
    for (PSKeymapPreset *preset in presets) [serialized addObject:PSPresetJSON(preset)];
    NSDictionary *json = @{@"schemaVersion": @(PSSchemaVersion), @"presets": serialized,
                           @"settings": PSSettingsJSON(settings)};
    NSData *data = [NSJSONSerialization dataWithJSONObject:json options:NSJSONWritingPrettyPrinted error:&error];
    if (!data ||
        ![NSFileManager.defaultManager createDirectoryAtURL:_fileURL.URLByDeletingLastPathComponent
                               withIntermediateDirectories:YES attributes:nil error:&error] ||
        ![data writeToURL:_fileURL options:NSDataWritingAtomic error:&error]) {
        NSLog(@"Could not save keymap presets: %@", error.localizedDescription);
        return NO;
    }
    _presets = [presets copy];
    _settings = settings;
    dispatch_async(dispatch_get_main_queue(), ^{
        [NSNotificationCenter.defaultCenter postNotificationName:PSKeymapStoreDidChangeNotification object:self];
    });
    return YES;
}

- (NSArray<PSKeymapPreset *> *)presets
{
    @synchronized (self) {
        return [[NSArray alloc] initWithArray:_presets copyItems:YES];
    }
}

- (PSKeymapPreset *)presetWithId:(NSString *)presetId
{
    @synchronized (self) {
        NSUInteger index = PSIndexOfPreset(_presets, presetId);
        return index == NSNotFound ? nil : [_presets[index] copy];
    }
}

- (PSKeymapPreset *)activePreset
{
    @synchronized (self) {
        NSUInteger index = PSIndexOfPreset(_presets, _settings.activePresetId);
        return [_presets[index == NSNotFound ? 0 : index] copy];
    }
}

- (PSKeymapSettings *)settings
{
    @synchronized (self) {
        return [_settings copy];
    }
}

- (BOOL)setActivePresetId:(NSString *)presetId
{
    @synchronized (self) {
        if (PSIndexOfPreset(_presets, presetId) == NSNotFound) return NO;
        if ([_settings.activePresetId isEqualToString:presetId]) return YES;
        PSKeymapSettings *settings = [_settings copy];
        settings.activePresetId = presetId;
        return [self persistPresets:_presets settings:settings];
    }
}

- (BOOL)updateSettings:(PSKeymapSettings *)settings
{
    if (!settings) return NO;
    PSKeymapSettings *copy = [settings copy];
    if (!std::isfinite(copy.opacity) || !std::isfinite(copy.globalScale)) return NO;
    copy.opacity = PSClamp(copy.opacity, 0.15, 1.0);
    copy.globalScale = PSClamp(copy.globalScale, 0.6, 1.5);
    @synchronized (self) {
        if (PSIndexOfPreset(_presets, copy.activePresetId) == NSNotFound) return NO;
        return [self persistPresets:_presets settings:copy];
    }
}

- (BOOL)savePreset:(PSKeymapPreset *)preset
{
    if (!preset.presetId.length || !preset.name.length || !preset.controls ||
        preset.controls.count > PSMaxControls) return NO;
    PSKeymapPreset *validated = PSReadPreset(PSPresetJSON(preset), NO, nullptr);
    if (!validated) return NO;
    @synchronized (self) {
        NSMutableArray *next = [_presets mutableCopy];
        NSUInteger index = PSIndexOfPreset(next, validated.presetId);
        if (index == NSNotFound) [next addObject:validated];
        else next[index] = validated;
        return [self persistPresets:next settings:_settings];
    }
}

// Call under the store lock to assign an unused ID and append the new preset.
- (PSKeymapPreset *)insertPreset:(PSKeymapPreset *)preset
{
    do {
        preset.presetId = NSUUID.UUID.UUIDString;
    } while (PSIndexOfPreset(_presets, preset.presetId) != NSNotFound);
    preset.isBuiltIn = NO;
    NSArray *next = [_presets arrayByAddingObject:preset];
    return [self persistPresets:next settings:_settings] ? [preset copy] : nil;
}

- (PSKeymapPreset *)createPresetWithName:(NSString *)name copyFromPresetId:(NSString *)presetId
{
    NSString *trimmed = PSTrimmedString(name);
    if (!trimmed.length) return nil;
    @synchronized (self) {
        NSUInteger index = PSIndexOfPreset(_presets, presetId);
        if (presetId && index == NSNotFound) return nil;
        PSKeymapPreset *preset = presetId ? [_presets[index] copy] : [[PSKeymapPreset alloc] init];
        preset.name = trimmed;
        return [self insertPreset:preset];
    }
}

- (PSKeymapPreset *)duplicatePresetWithId:(NSString *)presetId
{
    @synchronized (self) {
        NSUInteger index = PSIndexOfPreset(_presets, presetId);
        if (index == NSNotFound) return nil;
        PSKeymapPreset *preset = [_presets[index] copy];
        preset.name = [preset.name stringByAppendingString:@" 副本"];
        return [self insertPreset:preset];
    }
}

- (BOOL)renamePresetWithId:(NSString *)presetId toName:(NSString *)name
{
    NSString *trimmed = PSTrimmedString(name);
    if (!trimmed.length) return NO;
    @synchronized (self) {
        NSUInteger index = PSIndexOfPreset(_presets, presetId);
        if (index == NSNotFound) return NO;
        PSKeymapPreset *preset = [_presets[index] copy];
        if ([preset.name isEqualToString:trimmed]) return YES;
        preset.name = trimmed;
        NSMutableArray *next = [_presets mutableCopy];
        next[index] = preset;
        return [self persistPresets:next settings:_settings];
    }
}

- (BOOL)deletePresetWithId:(NSString *)presetId
{
    @synchronized (self) {
        NSUInteger index = PSIndexOfPreset(_presets, presetId);
        if (index == NSNotFound || _presets[index].isBuiltIn) return NO;
        NSMutableArray *next = [_presets mutableCopy];
        [next removeObjectAtIndex:index];
        PSKeymapSettings *settings = [_settings copy];
        if ([settings.activePresetId isEqualToString:presetId]) settings.activePresetId = PSBuiltInPresetId;
        return [self persistPresets:next settings:settings];
    }
}

- (BOOL)resetBuiltInDefaultPreset
{
    return [self savePreset:PSDefaultPreset()];
}

- (NSString *)exportPresetJSONWithId:(NSString *)presetId
{
    PSKeymapPreset *preset = [self presetWithId:presetId];
    if (!preset) return nil;
    NSDictionary *json = @{@"schemaVersion": @(PSSchemaVersion), @"preset": PSPresetJSON(preset)};
    NSData *data = [NSJSONSerialization dataWithJSONObject:json options:NSJSONWritingPrettyPrinted error:nullptr];
    return data ? [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding] : nil;
}

- (PSKeymapPreset *)importPresetFromJSON:(NSString *)jsonString error:(NSString **)outError
{
    if (outError) *outError = nil;
    NSData *data = [jsonString dataUsingEncoding:NSUTF8StringEncoding];
    if (!data.length) return PSPresetError(outError, @"请输入有效的 UTF-8 JSON。");
    id raw = [NSJSONSerialization JSONObjectWithData:data options:0 error:nullptr];
    if (![raw isKindOfClass:NSDictionary.class]) return PSPresetError(outError, @"无法读取 JSON 方案对象。");
    NSDictionary *root = raw;
    if (root[@"schemaVersion"] || root[@"preset"]) {
        NSInteger version;
        if (!PSReadInteger(root[@"schemaVersion"], PSSchemaVersion, PSSchemaVersion, &version)) {
            return PSPresetError(outError, @"不支持此方案的 JSON 版本。");
        }
        raw = root[@"preset"];
    }
    PSKeymapPreset *preset = PSReadPreset(raw, YES, outError);
    if (!preset) return nil;
    @synchronized (self) {
        PSKeymapPreset *saved = [self insertPreset:preset];
        return saved ?: PSPresetError(outError, @"无法保存导入的方案，请检查设备储存空间。");
    }
}

@end

struct PSKeymapEvent {
    int kind;
    int code;
    int value;
};

static std::mutex PSKeymapEventMutex;
// Keep all edges in FIFO order so a burst cannot drop a release event.
static std::deque<PSKeymapEvent> PSKeymapEvents;

void PSKeymapEnqueueEvent(int kind, int code, int value)
{
    std::lock_guard<std::mutex> lock(PSKeymapEventMutex);
    PSKeymapEvents.push_back({kind, code, value});
}

int PSKeymapPollEvent(int *outKind, int *outCode, int *outValue)
{
    if (!outKind || !outCode || !outValue) return 0;
    std::lock_guard<std::mutex> lock(PSKeymapEventMutex);
    if (PSKeymapEvents.empty()) return 0;
    const PSKeymapEvent event = PSKeymapEvents.front();
    PSKeymapEvents.pop_front();
    *outKind = event.kind;
    *outCode = event.code;
    *outValue = event.value;
    return 1;
}

void PSKeymapClearPendingEvents(void)
{
    std::lock_guard<std::mutex> lock(PSKeymapEventMutex);
    PSKeymapEvents.clear();
}
