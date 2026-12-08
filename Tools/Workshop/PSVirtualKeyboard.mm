#import <UIKit/UIKit.h>
#import <os/lock.h>
#import "UnityAppController.h"
#import "PSVirtualKeyboard.h"

#include <atomic>
#include <cmath>

@interface PSKeyboardPanel : UIView <UIGestureRecognizerDelegate>
@property(nonatomic, strong, readonly) UIView *contentView;
@property(nonatomic, copy) void (^geometryChanged)(void);
@property(nonatomic, copy) void (^keyChanged)(int keyCode, BOOL down);
- (void)releaseKeys;
@end

namespace {
struct PSKey {
    NSString *label;
    int code;
    CGFloat width;
};

const PSKey mainKeys[][10] = {
    {{@"1", 49, 1}, {@"2", 50, 1}, {@"3", 51, 1}, {@"4", 52, 1}, {@"5", 53, 1},
     {@"6", 54, 1}, {@"7", 55, 1}, {@"8", 56, 1}, {@"9", 57, 1}, {@"0", 48, 1}},
    {{@"Q", 113, 1}, {@"W", 119, 1}, {@"E", 101, 1}, {@"R", 114, 1}, {@"T", 116, 1},
     {@"Y", 121, 1}, {@"U", 117, 1}, {@"I", 105, 1}, {@"O", 111, 1}, {@"P", 112, 1}},
    {{@"A", 97, 1}, {@"S", 115, 1}, {@"D", 100, 1}, {@"F", 102, 1}, {@"G", 103, 1},
     {@"H", 104, 1}, {@"J", 106, 1}, {@"K", 107, 1}, {@"L", 108, 1}, {@"⌫", 8, 1.35}},
    {{@"Z", 122, 1}, {@"X", 120, 1}, {@"C", 99, 1}, {@"V", 118, 1}, {@"B", 98, 1},
     {@"N", 110, 1}, {@"M", 109, 1}, {@"Space", 32, 1.8}, {@"Enter", 13, 1.55}},
};

const PSKey functionKeys[][10] = {
    {{@"-", 45, 1}, {@"=", 61, 1}, {@"[", 91, 1}, {@"]", 93, 1}, {@"\\", 92, 1},
     {@";", 59, 1}, {@"'", 39, 1}, {@",", 44, 1}, {@".", 46, 1}, {@"/", 47, 1}},
    {{@"F1", 282, 1}, {@"F2", 283, 1}, {@"F3", 284, 1}, {@"F4", 285, 1}, {@"Ins", 277, 1},
     {@"Home", 278, 1}, {@"PgUp", 280, 1}, {@"Esc", 27, 1}, {@"Tab", 9, 1}, {@"`", 96, 1}},
    {{@"F5", 286, 1}, {@"F6", 287, 1}, {@"F7", 288, 1}, {@"F8", 289, 1}, {@"Del", 127, 1},
     {@"End", 279, 1}, {@"PgDn", 281, 1}, {@"Caps", 301, 1}, {@"▲", 273, 1}},
    {{@"F9", 290, 1}, {@"F10", 291, 1}, {@"F11", 292, 1}, {@"F12", 293, 1},
     {@"◀", 276, 1}, {@"▼", 274, 1}, {@"▶", 275, 1}},
};

const PSKey modifierKeys[] = {
    {@"Ctrl", 306, 1}, {@"Shift", 304, 1}, {@"Alt", 308, 1}, {@"Esc", 27, 1},
};

UIColor *PSKeyboardColor(unsigned rgb)
{
    return [UIColor colorWithRed:((rgb >> 16) & 255) / 255.0
                           green:((rgb >> 8) & 255) / 255.0
                            blue:(rgb & 255) / 255.0
                           alpha:1];
}
}

@implementation PSKeyboardPanel {
    UIView *_header;
    UIButton *_close;
    UIView *_underline;
    NSArray<UIButton *> *_tabs;
    NSArray<UIButton *> *_indicators;
    UIButton *_combo;
    NSArray<UIButton *> *_modifiers;
    NSArray<UIView *> *_pages;
    NSArray<NSArray<NSArray<UIButton *> *> *> *_rows;
    NSMutableSet<UIButton *> *_held;
    NSMutableSet<UIButton *> *_latched;
    NSMutableDictionary<NSNumber *, NSNumber *> *_keyOwners;
    NSInteger _page;
    BOOL _comboEnabled;
}

- (UIButton *)buttonWithTitle:(NSString *)title action:(SEL)action
{
    UIButton *button = [UIButton buttonWithType:UIButtonTypeCustom];
    button.exclusiveTouch = NO;
    [button setTitle:title forState:UIControlStateNormal];
    [button setTitleColor:UIColor.whiteColor forState:UIControlStateNormal];
    button.titleLabel.font = [UIFont systemFontOfSize:13 weight:UIFontWeightSemibold];
    button.titleLabel.adjustsFontSizeToFitWidth = YES;
    button.titleLabel.minimumScaleFactor = 0.55;
    if (action) {
        [button addTarget:self action:action forControlEvents:UIControlEventTouchUpInside];
    }
    return button;
}

- (UIButton *)buttonForKey:(const PSKey &)key
{
    UIButton *button = [self buttonWithTitle:key.label action:NULL];
    button.tag = key.code;
    button.layer.cornerRadius = 6;
    button.backgroundColor = PSKeyboardColor(0x282C34);
    [button addTarget:self action:@selector(keyDown:) forControlEvents:UIControlEventTouchDown];
    [button addTarget:self action:@selector(keyUpInside:) forControlEvents:UIControlEventTouchUpInside];
    [button addTarget:self action:@selector(cancelKey:)
     forControlEvents:UIControlEventTouchUpOutside | UIControlEventTouchCancel];
    return button;
}

- (instancetype)initWithFrame:(CGRect)frame
{
    self = [super initWithFrame:frame];
    if (!self) return nil;

    self.multipleTouchEnabled = YES;
    self.clipsToBounds = YES;
    // Keep the panel's hit area anchored while its contents slide. Touches
    // in that area stay out of Unity until the close animation has finished.
    _contentView = [[UIView alloc] init];
    _contentView.backgroundColor = PSKeyboardColor(0x0D0F13);
    _contentView.multipleTouchEnabled = YES;
    [self addSubview:_contentView];
    _held = [NSMutableSet set];
    _latched = [NSMutableSet set];
    _keyOwners = [NSMutableDictionary dictionary];

    _header = [[UIView alloc] init];
    _header.backgroundColor = PSKeyboardColor(0x24262B);
    [_contentView addSubview:_header];
    _tabs = @[[self buttonWithTitle:@"主键盘" action:@selector(selectPage:)],
              [self buttonWithTitle:@"功能键" action:@selector(selectPage:)]];
    for (NSInteger index = 0; index < _tabs.count; ++index) {
        _tabs[index].tag = index;
        _tabs[index].titleLabel.font = [UIFont systemFontOfSize:14 weight:UIFontWeightSemibold];
        [_header addSubview:_tabs[index]];
    }
    _underline = [[UIView alloc] init];
    _underline.userInteractionEnabled = NO;
    _underline.backgroundColor = PSKeyboardColor(0x58A6FF);
    [_header addSubview:_underline];
    _close = [self buttonWithTitle:@"×" action:@selector(closePanel)];
    _close.backgroundColor = PSKeyboardColor(0x282C34);
    _close.layer.cornerRadius = 12;
    _close.titleLabel.font = [UIFont systemFontOfSize:21 weight:UIFontWeightMedium];
    _close.accessibilityLabel = @"关闭键盘";
    [_header addSubview:_close];

    _combo = [self buttonWithTitle:nil action:@selector(toggleCombo)];
    _combo.backgroundColor = PSKeyboardColor(0x282C34);
    _combo.layer.cornerRadius = 6;
    [_contentView addSubview:_combo];
    [self refreshComboTitle];

    NSMutableArray<UIButton *> *modifiers = [NSMutableArray array];
    for (const PSKey &key : modifierKeys) {
        UIButton *button = [self buttonForKey:key];
        [modifiers addObject:button];
        [_contentView addSubview:button];
    }
    _modifiers = [modifiers copy];

    NSMutableArray<UIView *> *pages = [NSMutableArray array];
    NSMutableArray<NSArray<NSArray<UIButton *> *> *> *allRows = [NSMutableArray array];
    NSMutableArray<UIButton *> *indicators = [NSMutableArray array];
    for (NSInteger index = 0; index < 2; ++index) {
        UIView *page = [[UIView alloc] init];
        page.multipleTouchEnabled = YES;
        const PSKey (*definitions)[10] = index == 0 ? mainKeys : functionKeys;
        NSMutableArray<NSArray<UIButton *> *> *rows = [NSMutableArray array];
        for (NSInteger row = 0; row < 4; ++row) {
            NSMutableArray<UIButton *> *buttons = [NSMutableArray array];
            for (const PSKey &key : definitions[row]) {
                if (!key.label) break;
                UIButton *button = [self buttonForKey:key];
                [page addSubview:button];
                [buttons addObject:button];
            }
            [rows addObject:[buttons copy]];
        }
        [allRows addObject:[rows copy]];
        [pages addObject:page];
        [_contentView addSubview:page];
        UIButton *indicator = [self buttonWithTitle:nil action:@selector(selectPage:)];
        indicator.tag = index;
        indicator.accessibilityLabel = [_tabs[index] titleForState:UIControlStateNormal];
        UIView *pill = [[UIView alloc] init];
        pill.userInteractionEnabled = NO;
        pill.layer.cornerRadius = 2;
        [indicator addSubview:pill];
        [indicators addObject:indicator];
        [_contentView addSubview:indicator];
    }
    _pages = [pages copy];
    _rows = [allRows copy];
    _indicators = [indicators copy];
    [self addSwipe:UISwipeGestureRecognizerDirectionLeft];
    [self addSwipe:UISwipeGestureRecognizerDirectionRight];
    [self refreshPage];
    return self;
}

- (void)addSwipe:(UISwipeGestureRecognizerDirection)direction
{
    UISwipeGestureRecognizer *gesture =
        [[UISwipeGestureRecognizer alloc] initWithTarget:self action:@selector(swipe:)];
    gesture.direction = direction;
    gesture.delegate = self;
    [_contentView addGestureRecognizer:gesture];
}

- (BOOL)gestureRecognizer:(UIGestureRecognizer *)gesture shouldReceiveTouch:(UITouch *)touch
{
    // Let a touch that begins on a key send Down immediately. Start page
    // swipes in the gaps or the open area on either side of the page indicators.
    if ([touch locationInView:gesture.view].y < CGRectGetMaxY(_header.frame)) return NO;
    for (UIView *view = touch.view; view && view != _contentView; view = view.superview) {
        if ([view isKindOfClass:UIControl.class]) return NO;
    }
    return YES;
}

- (void)closePanel
{
    PSVirtualKeyboardHide();
}

- (void)swipe:(UISwipeGestureRecognizer *)gesture
{
    [self showPage:gesture.direction == UISwipeGestureRecognizerDirectionLeft ? 1 : 0];
}

- (void)selectPage:(UIButton *)sender
{
    [self showPage:sender.tag];
}

- (void)showPage:(NSInteger)page
{
    if (page == _page) return;
    for (UIButton *button in [_held allObjects]) {
        if (button.superview == _pages[_page]) [self cancelKey:button];
    }
    _page = page;
    [self refreshPage];
    [self setNeedsLayout];
}

- (void)refreshPage
{
    for (NSInteger index = 0; index < _pages.count; ++index) {
        BOOL selected = index == _page;
        _pages[index].hidden = !selected;
        [_tabs[index] setTitleColor:PSKeyboardColor(selected ? 0x58A6FF : 0xD0D4DC)
                           forState:UIControlStateNormal];
        _indicators[index].subviews.firstObject.backgroundColor =
            PSKeyboardColor(selected ? 0x58A6FF : 0x4A5262);
        UIAccessibilityTraits traits = UIAccessibilityTraitButton;
        if (selected) traits |= UIAccessibilityTraitSelected;
        _tabs[index].accessibilityTraits = traits;
        _indicators[index].accessibilityTraits = traits;
    }
}

- (BOOL)isModifier:(UIButton *)button
{
    return button.superview == _contentView && button.tag != 27;
}

- (void)refreshComboTitle
{
    [_combo setTitle:_comboEnabled ? @"☑ 组合键模式" : @"☐ 组合键模式"
            forState:UIControlStateNormal];
    _combo.accessibilityTraits = UIAccessibilityTraitButton |
        (_comboEnabled ? UIAccessibilityTraitSelected : UIAccessibilityTraitNone);
}

- (void)toggleCombo
{
    for (UIButton *button in _modifiers) {
        if ([self isModifier:button]) [self cancelKey:button];
    }
    _comboEnabled = !_comboEnabled;
    if (!_comboEnabled) {
        for (UIButton *button in [_latched allObjects]) {
            [_latched removeObject:button];
            [self changeOwnersForKey:(int)button.tag down:NO];
            [self refreshKey:button];
        }
    }
    [self refreshComboTitle];
}

- (void)changeOwnersForKey:(int)code down:(BOOL)down
{
    NSNumber *key = @(code);
    NSInteger owners = _keyOwners[key].integerValue;
    if (down) {
        _keyOwners[key] = @(owners + 1);
        if (!owners && self.keyChanged) self.keyChanged(code, YES);
    } else if (owners == 1) {
        [_keyOwners removeObjectForKey:key];
        if (self.keyChanged) self.keyChanged(code, NO);
    } else if (owners > 1) {
        _keyOwners[key] = @(owners - 1);
    }
}

- (void)refreshKey:(UIButton *)button
{
    unsigned color = [_held containsObject:button] ? 0x4A5262 : 0x282C34;
    if ([_latched containsObject:button]) color = 0x2F6FED;
    button.backgroundColor = PSKeyboardColor(color);
}

- (void)keyDown:(UIButton *)button
{
    if (button.superview.hidden || [_held containsObject:button]) return;
    [_held addObject:button];
    if (!(_comboEnabled && [self isModifier:button])) {
        [self changeOwnersForKey:(int)button.tag down:YES];
    }
    [self refreshKey:button];
}

- (void)keyUpInside:(UIButton *)button
{
    if (![_held containsObject:button]) return;
    if (_comboEnabled && [self isModifier:button]) {
        [_held removeObject:button];
        BOOL latch = ![_latched containsObject:button];
        if (latch) {
            [_latched addObject:button];
        } else {
            [_latched removeObject:button];
        }
        [self changeOwnersForKey:(int)button.tag down:latch];
        [self refreshKey:button];
    } else {
        [self cancelKey:button];
    }
}

- (void)cancelKey:(UIButton *)button
{
    if (![_held containsObject:button]) return;
    [_held removeObject:button];
    if (!(_comboEnabled && [self isModifier:button])) {
        [self changeOwnersForKey:(int)button.tag down:NO];
    }
    [self refreshKey:button];
}

- (void)releaseKeys
{
    NSArray<UIButton *> *held = [_held allObjects];
    NSArray<UIButton *> *latched = [_latched allObjects];
    NSArray<NSNumber *> *keys = [_keyOwners allKeys];
    [_held removeAllObjects];
    [_latched removeAllObjects];
    [_keyOwners removeAllObjects];
    for (UIButton *button in held) [self refreshKey:button];
    for (UIButton *button in latched) [self refreshKey:button];
    for (NSNumber *key in keys) {
        if (self.keyChanged) self.keyChanged(key.intValue, NO);
    }
}

- (void)layoutSubviews
{
    [super layoutSubviews];
    UIEdgeInsets safe = self.superview.safeAreaInsets;
    CGFloat width = CGRectGetWidth(self.bounds);
    CGFloat height = CGRectGetHeight(self.bounds);
    _contentView.bounds = CGRectMake(0, 0, width, height);
    _contentView.center = CGPointMake(width / 2, height / 2);
    CGFloat left = safe.left + 8;
    CGFloat right = width - safe.right - 8;
    CGFloat usableWidth = MAX(0, right - left);
    CGFloat center = left + usableWidth / 2;
    CGFloat bodyBottom = MAX(34, height - safe.bottom);

    _header.frame = CGRectMake(0, 0, width, 34);
    CGFloat tabWidth = MIN(88, usableWidth / 3);
    _tabs[0].frame = CGRectMake(center - tabWidth, 0, tabWidth, 34);
    _tabs[1].frame = CGRectMake(center, 0, tabWidth, 34);
    CGFloat underlineWidth = MIN(48, tabWidth);
    _underline.frame = CGRectMake(CGRectGetMidX(_tabs[_page].frame) - underlineWidth / 2,
                                  32, underlineWidth, 2);
    _close.frame = CGRectMake(MAX(left, right - 24), 5, 24, 24);

    CGFloat gap = 4;
    CGFloat pageTop = 39;
    CGFloat rowHeight = MAX(0, (bodyBottom - 14 - pageTop - 5 * gap) / 5);
    CGFloat comboWidth = MIN(120, usableWidth / 3);
    CGFloat modifierWidth = MAX(0, (usableWidth - comboWidth - 4 * gap) / 4);
    _combo.frame = CGRectMake(left, pageTop, comboWidth, rowHeight);
    for (NSInteger index = 0; index < _modifiers.count; ++index) {
        CGFloat x = left + comboWidth + gap + index * (modifierWidth + gap);
        _modifiers[index].frame = CGRectMake(x, pageTop, modifierWidth, rowHeight);
    }

    CGFloat keysTop = pageTop + rowHeight + gap;
    for (NSInteger index = 0; index < _pages.count; ++index) {
        _pages[index].frame = CGRectMake(left, keysTop, usableWidth,
                                          MAX(0, bodyBottom - 14 - keysTop));
        const PSKey (*definitions)[10] = index == 0 ? mainKeys : functionKeys;
        for (NSInteger row = 0; row < 4; ++row) {
            NSArray<UIButton *> *buttons = _rows[index][row];
            CGFloat weights = 0;
            for (NSInteger column = 0; column < buttons.count; ++column) {
                weights += definitions[row][column].width;
            }
            CGFloat unit = MAX(0, usableWidth - (buttons.count - 1) * gap) / weights;
            CGFloat x = 0;
            for (NSInteger column = 0; column < buttons.count; ++column) {
                CGFloat keyWidth = definitions[row][column].width * unit;
                buttons[column].frame = CGRectMake(x, row * (rowHeight + gap), keyWidth, rowHeight);
                x += keyWidth + gap;
            }
        }
        UIButton *indicator = _indicators[index];
        indicator.frame = CGRectMake(center - 24 + index * 24, bodyBottom - 14, 24, 14);
        indicator.subviews.firstObject.frame = CGRectMake(5, 5, 14, 4);
    }

    if (self.geometryChanged) self.geometryChanged();
}

- (void)safeAreaInsetsDidChange
{
    [super safeAreaInsetsDidChange];
    [self setNeedsLayout];
    if (self.geometryChanged) self.geometryChanged();
}

- (void)setCenter:(CGPoint)center
{
    BOOL moved = !CGPointEqualToPoint(center, self.center);
    [super setCenter:center];
    if (moved) [self setNeedsLayout];
}
@end

namespace {
enum PSKeyEventType { PSKeyUp = 0, PSKeyDown = 1 };
struct PSKeyEvent {
    int keyCode;
    PSKeyEventType type;
};

constexpr unsigned eventCapacity = 128;
constexpr int keyCodeCount = 309; // Highest key in the panel is LeftAlt (308).
os_unfair_lock eventLock = OS_UNFAIR_LOCK_INIT;
PSKeyEvent events[eventCapacity];
unsigned eventHead = 0;
unsigned eventCount = 0;
bool pressedKeys[keyCodeCount];
bool deliveredKeys[keyCodeCount];
bool reconcileKeys = false;

static void PSQueueKey(int keyCode, BOOL down)
{
    if (keyCode <= 0 || keyCode >= keyCodeCount) return;
    os_unfair_lock_lock(&eventLock);
    if (pressedKeys[keyCode] != static_cast<bool>(down)) {
        pressedKeys[keyCode] = down;
        if (eventCount == eventCapacity) {
            // Recover to the actual held state if Unity stopped consuming events.
            // Dropping only the oldest edge could leave a key stuck indefinitely.
            reconcileKeys = true;
            eventHead = eventCount = 0;
        }
        if (!reconcileKeys) {
            events[(eventHead + eventCount) % eventCapacity] = { keyCode, down ? PSKeyDown : PSKeyUp };
            ++eventCount;
        }
    }
    os_unfair_lock_unlock(&eventLock);
}

// UIKit objects and transitions are owned by the main thread.
std::atomic<bool> keyboardVisible(false);
PSKeyboardPanel *keyboardPanel;
__weak UIView *shiftedUnityView;
NSLayoutConstraint *keyboardHeight;
id orientationObserver;
NSUInteger transition = 0;
bool layoutPending = false;
constexpr NSTimeInterval animationDuration = 0.22;
const UIViewAnimationOptions animationOptions = UIViewAnimationOptionCurveEaseOut |
    UIViewAnimationOptionBeginFromCurrentState | UIViewAnimationOptionAllowUserInteraction;

static CGFloat PSKeyboardHeight(UIView *host)
{
    return MIN(268.0, MAX(186.0, std::round(CGRectGetHeight(host.bounds) * 0.46))) +
        host.safeAreaInsets.bottom;
}

static CGAffineTransform PSUnityKeyboardTransform(CGFloat height)
{
    return CGAffineTransformMakeTranslation(0, -std::round(height * 0.68));
}

static void PSScheduleKeyboardLayout(void)
{
    if (layoutPending || !keyboardVisible.load()) return;
    layoutPending = true;
    dispatch_async(dispatch_get_main_queue(), ^{
        layoutPending = false;
        UIView *host = keyboardPanel.superview;
        UIView *unityView = shiftedUnityView;
        if (!keyboardVisible.load() || !host || !unityView) return;
        CGFloat height = PSKeyboardHeight(host);
        CGAffineTransform translation = PSUnityKeyboardTransform(height);
        if (height == keyboardHeight.constant && CGAffineTransformEqualToTransform(unityView.transform, translation)) return;
        keyboardHeight.constant = height;
        [UIView animateWithDuration:animationDuration delay:0 options:animationOptions animations:^{
            [host layoutIfNeeded];
            unityView.transform = translation;
        } completion:nil];
    });
}

static void PSShowKeyboardOnMain(void)
{
    if (keyboardVisible.load()) return;
    UIView *unityView = (UIView *)UnityGetGLView();
    UIView *host = unityView.superview ?: UnityGetMainWindow();
    if (!unityView || !host) return;
    CGFloat height = PSKeyboardHeight(host);

    if (keyboardPanel && (keyboardPanel.superview != host || shiftedUnityView != unityView)) {
        [keyboardPanel releaseKeys];
        shiftedUnityView.transform = CGAffineTransformIdentity;
        [keyboardPanel removeFromSuperview];
        keyboardPanel = nil;
    }
    if (!keyboardPanel) {
        keyboardPanel = [[PSKeyboardPanel alloc] initWithFrame:CGRectZero];
        keyboardPanel.translatesAutoresizingMaskIntoConstraints = NO;
        keyboardPanel.geometryChanged = ^{ PSScheduleKeyboardLayout(); };
        keyboardPanel.keyChanged = ^(int keyCode, BOOL down) {
            if (!down || keyboardVisible.load()) PSQueueKey(keyCode, down);
        };
        [host addSubview:keyboardPanel];
        keyboardHeight = [keyboardPanel.heightAnchor constraintEqualToConstant:height];
        [NSLayoutConstraint activateConstraints:@[
            [keyboardPanel.leadingAnchor constraintEqualToAnchor:host.leadingAnchor],
            [keyboardPanel.trailingAnchor constraintEqualToAnchor:host.trailingAnchor],
            [keyboardPanel.bottomAnchor constraintEqualToAnchor:host.bottomAnchor],
            keyboardHeight
        ]];
        [host layoutIfNeeded];
        keyboardPanel.contentView.transform = CGAffineTransformMakeTranslation(0, height);
    } else {
        // A show can interrupt the closing animation. Finish releasing its keys
        // before the new presentation accepts input.
        [keyboardPanel releaseKeys];
        keyboardHeight.constant = height;
    }

    shiftedUnityView = unityView;
    ++transition;
    keyboardVisible.store(true);
    if (!orientationObserver) {
        orientationObserver = [NSNotificationCenter.defaultCenter
            addObserverForName:UIDeviceOrientationDidChangeNotification object:nil
            queue:NSOperationQueue.mainQueue usingBlock:^(NSNotification *) {
                PSScheduleKeyboardLayout();
            }];
        [UIDevice.currentDevice beginGeneratingDeviceOrientationNotifications];
    }
    PSKeyboardPanel *panel = keyboardPanel;
    [UIView animateWithDuration:animationDuration delay:0 options:animationOptions animations:^{
        [host layoutIfNeeded];
        unityView.transform = PSUnityKeyboardTransform(height);
        panel.contentView.transform = CGAffineTransformIdentity;
    } completion:nil];
}

static void PSHideKeyboardOnMain(void)
{
    if (!keyboardVisible.exchange(false)) return;
    NSUInteger closingTransition = ++transition;
    PSKeyboardPanel *panel = keyboardPanel;
    UIView *unityView = shiftedUnityView;
    CGFloat height = CGRectGetHeight(panel.bounds);
    [UIView animateWithDuration:animationDuration delay:0 options:animationOptions animations:^{
        unityView.transform = CGAffineTransformIdentity;
        panel.contentView.transform = CGAffineTransformMakeTranslation(0, height);
    } completion:^(BOOL) {
        if (transition != closingTransition) return;
        [panel releaseKeys];
        [panel removeFromSuperview];
        keyboardPanel = nil;
        keyboardHeight = nil;
        shiftedUnityView = nil;
        [NSNotificationCenter.defaultCenter removeObserver:orientationObserver];
        orientationObserver = nil;
        [UIDevice.currentDevice endGeneratingDeviceOrientationNotifications];
    }];
}

static void PSRunKeyboardOnMain(dispatch_block_t operation)
{
    if (NSThread.isMainThread) operation();
    else dispatch_async(dispatch_get_main_queue(), operation);
}
}

extern "C" void PSVirtualKeyboardShow(void)
{
    PSRunKeyboardOnMain(^{ PSShowKeyboardOnMain(); });
}

extern "C" void PSVirtualKeyboardHide(void)
{
    PSRunKeyboardOnMain(^{ PSHideKeyboardOnMain(); });
}

extern "C" void PSVirtualKeyboardToggle(void)
{
    PSRunKeyboardOnMain(^{
        if (keyboardVisible.load()) PSHideKeyboardOnMain();
        else PSShowKeyboardOnMain();
    });
}

extern "C" int PSVirtualKeyboardIsVisible(void)
{
    return keyboardVisible.load() ? 1 : 0;
}

extern "C" int PSVirtualKeyboardPollEvent(int *outKeyCode, int *outEventType)
{
    if (!outKeyCode || !outEventType) return 0;
    PSKeyEvent event = {};
    os_unfair_lock_lock(&eventLock);
    if (reconcileKeys) {
        for (int key = 1; key < keyCodeCount; ++key) {
            if (pressedKeys[key] != deliveredKeys[key]) {
                event = { key, pressedKeys[key] ? PSKeyDown : PSKeyUp };
                break;
            }
        }
        if (!event.keyCode) reconcileKeys = false;
    } else if (eventCount) {
        event = events[eventHead];
        eventHead = (eventHead + 1) % eventCapacity;
        --eventCount;
    }
    if (event.keyCode) deliveredKeys[event.keyCode] = event.type == PSKeyDown;
    os_unfair_lock_unlock(&eventLock);

    if (!event.keyCode) return 0;
    *outKeyCode = event.keyCode;
    *outEventType = event.type;
    return 1;
}
