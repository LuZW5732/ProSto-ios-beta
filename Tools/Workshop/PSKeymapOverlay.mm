#import "PSKeymapOverlay.h"
#import "PSKeymapStore.h"
#import "UnityAppController.h"

#import <QuartzCore/QuartzCore.h>
#import <UIKit/UIKit.h>

#include <atomic>
#include <cmath>
#include <cstdint>

namespace {

static const NSUInteger PSKeymapMaxControls = 64;
static const NSInteger PSKeyCodeLeftShift = 304;

struct PSKeyDef {
    NSString *label;
    int code;
    CGFloat weight;
};

static UIColor *PSColorHex(uint32_t rgb, CGFloat alpha = 1.0)
{
    return [UIColor colorWithRed:((rgb >> 16) & 0xFF) / 255.0
                           green:((rgb >> 8) & 0xFF) / 255.0
                            blue:(rgb & 0xFF) / 255.0
                           alpha:alpha];
}

static CGFloat PSClampFloat(CGFloat value, CGFloat minVal, CGFloat maxVal)
{
    return value < minVal ? minVal : (value > maxVal ? maxVal : value);
}

static NSString *PSKeyDisplayName(int code)
{
    switch (code) {
        case 8: return @"⌫";
        case 9: return @"Tab";
        case 13: return @"Enter";
        case 27: return @"Esc";
        case 32: return @"Space";
        case 39: return @"'";
        case 44: return @",";
        case 45: return @"-";
        case 46: return @".";
        case 47: return @"/";
        case 59: return @";";
        case 61: return @"=";
        case 91: return @"[";
        case 92: return @"\\";
        case 93: return @"]";
        case 96: return @"`";
        case 127: return @"Del";
        case 273: return @"↑";
        case 274: return @"↓";
        case 275: return @"→";
        case 276: return @"←";
        case 277: return @"Ins";
        case 278: return @"Home";
        case 279: return @"End";
        case 280: return @"PgUp";
        case 281: return @"PgDn";
        case 301: return @"Caps";
        case 303: return @"RShift";
        case 304: return @"Shift";
        case 305: return @"RCtrl";
        case 306: return @"Ctrl";
        case 307: return @"RAlt";
        case 308: return @"Alt";
        default: break;
    }
    if (code >= 48 && code <= 57) {
        return [NSString stringWithFormat:@"%c", (char)code];
    }
    if (code >= 97 && code <= 122) {
        return [NSString stringWithFormat:@"%c", (char)(code - 32)];
    }
    if (code >= 282 && code <= 293) {
        return [NSString stringWithFormat:@"F%d", code - 281];
    }
    return [NSString stringWithFormat:@"K%d", code];
}

static NSString *PSComboLabelFromCodes(NSArray<NSNumber *> *codes)
{
    if (!codes.count) return @"";
    NSMutableArray<NSString *> *parts = [NSMutableArray arrayWithCapacity:codes.count];
    for (NSNumber *num in codes) {
        [parts addObject:PSKeyDisplayName(num.intValue)];
    }
    return [parts componentsJoinedByString:@"+"];
}

static UIViewController *PSTopViewController(void)
{
    UIViewController *vc = UnityGetGLViewController();
    if (!vc) {
        UIWindow *win = UnityGetMainWindow();
        vc = win.rootViewController;
    }
    while (vc.presentedViewController && !vc.presentedViewController.isBeingDismissed) {
        vc = vc.presentedViewController;
    }
    return vc;
}

static UIButton *PSStyledPillButton(NSString *title, uint32_t bgHex, CGFloat bgAlpha, uint32_t titleHex, CGFloat fontSize)
{
    UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
    [btn setTitle:title forState:UIControlStateNormal];
    [btn setTitleColor:PSColorHex(titleHex, 1.0) forState:UIControlStateNormal];
    btn.titleLabel.font = [UIFont systemFontOfSize:fontSize weight:UIFontWeightSemibold];
    btn.titleLabel.adjustsFontSizeToFitWidth = YES;
    btn.titleLabel.minimumScaleFactor = 0.7;
    btn.backgroundColor = PSColorHex(bgHex, bgAlpha);
    btn.layer.cornerRadius = 8.0;
    btn.contentEdgeInsets = UIEdgeInsetsMake(6, 12, 6, 12);
    return btn;
}

} // namespace

#pragma mark - Mouse Icon View

@interface PSKeymapMouseGlyphView : UIView
@property (nonatomic) NSInteger mouseButton; // 0=left, 1=right, 2=middle
@property (nonatomic) BOOL highlightedState;
@end

@implementation PSKeymapMouseGlyphView

- (instancetype)initWithFrame:(CGRect)frame
{
    self = [super initWithFrame:frame];
    if (self) {
        self.backgroundColor = UIColor.clearColor;
        self.userInteractionEnabled = NO;
        self.opaque = NO;
    }
    return self;
}

- (void)setMouseButton:(NSInteger)mouseButton
{
    _mouseButton = mouseButton;
    [self setNeedsDisplay];
}

- (void)setHighlightedState:(BOOL)highlightedState
{
    _highlightedState = highlightedState;
    [self setNeedsDisplay];
}

- (void)drawRect:(CGRect)rect
{
    CGContextRef ctx = UIGraphicsGetCurrentContext();
    if (!ctx) return;

    CGFloat w = CGRectGetWidth(rect);
    CGFloat h = CGRectGetHeight(rect);
    CGFloat bodyW = MIN(w * 0.62, h * 0.56);
    CGFloat bodyH = bodyW * 1.32;
    CGRect bodyRect = CGRectMake((w - bodyW) * 0.5, (h - bodyH) * 0.5, bodyW, bodyH);
    CGFloat radius = bodyW * 0.44;

    UIBezierPath *bodyPath = [UIBezierPath bezierPathWithRoundedRect:bodyRect cornerRadius:radius];
    CGContextSaveGState(ctx);
    [bodyPath addClip];

    // Base mouse body
    [PSColorHex(0xC5CBD6, 0.92) setFill];
    UIRectFill(bodyRect);

    // Highlighted left or right top quadrant
    CGFloat splitY = CGRectGetMinY(bodyRect) + bodyH * 0.46;
    CGFloat midX = CGRectGetMidX(bodyRect);
    UIColor *accent = _highlightedState ? PSColorHex(0x6BA6FF, 1.0) : PSColorHex(0x2F7CF6, 1.0);

    if (_mouseButton == 0) {
        [accent setFill];
        UIRectFill(CGRectMake(CGRectGetMinX(bodyRect), CGRectGetMinY(bodyRect), bodyW * 0.5, splitY - CGRectGetMinY(bodyRect)));
    } else if (_mouseButton == 1) {
        [accent setFill];
        UIRectFill(CGRectMake(midX, CGRectGetMinY(bodyRect), bodyW * 0.5, splitY - CGRectGetMinY(bodyRect)));
    }

    // Divider lines
    [PSColorHex(0x1E222B, 0.85) setStroke];
    UIBezierPath *dividers = [UIBezierPath bezierPath];
    dividers.lineWidth = 1.4;
    [dividers moveToPoint:CGPointMake(CGRectGetMinX(bodyRect), splitY)];
    [dividers addLineToPoint:CGPointMake(CGRectGetMaxX(bodyRect), splitY)];
    [dividers moveToPoint:CGPointMake(midX, CGRectGetMinY(bodyRect))];
    [dividers addLineToPoint:CGPointMake(midX, splitY)];
    [dividers stroke];

    // Scroll wheel pill
    CGFloat wheelW = MAX(3.0, bodyW * 0.16);
    CGFloat wheelH = MAX(6.0, bodyH * 0.22);
    CGRect wheelRect = CGRectMake(midX - wheelW * 0.5,
                                  CGRectGetMinY(bodyRect) + bodyH * 0.12,
                                  wheelW,
                                  wheelH);
    UIBezierPath *wheelPath = [UIBezierPath bezierPathWithRoundedRect:wheelRect cornerRadius:wheelW * 0.5];
    [(_mouseButton == 2 ? accent : PSColorHex(0x3B404C, 1.0)) setFill];
    [wheelPath fill];

    CGContextRestoreGState(ctx);

    [PSColorHex(0xFFFFFF, 0.35) setStroke];
    bodyPath.lineWidth = 1.0;
    [bodyPath stroke];
}

@end

#pragma mark - Control View

@interface PSKeymapControlView : UIView
@property (nonatomic, strong) PSKeymapControl *control;
@property (nonatomic) CGFloat overlayOpacity;
@property (nonatomic) CGFloat globalScale;
@property (nonatomic) BOOL editMode;
@property (nonatomic) BOOL selectedForEdit;
@property (nonatomic) BOOL hapticsEnabled;
@property (nonatomic, copy) void (^onInputChange)(int kind, int code, BOOL down);
@property (nonatomic, copy) void (^onScrollDelta)(int hundredths);
@property (nonatomic, copy) void (^onEditSelect)(PSKeymapControlView *view);
@property (nonatomic, copy) void (^onEditMove)(PSKeymapControlView *view, CGPoint center);

- (instancetype)initWithControl:(PSKeymapControl *)control;
- (CGSize)preferredSize;
- (void)refreshAppearance;
- (void)cancelActiveInteraction;
@end

@implementation PSKeymapControlView {
    UIView *_bodyView;
    UILabel *_titleLabel;
    PSKeymapMouseGlyphView *_mouseGlyph;
    CAShapeLayer *_selectionLayer;

    // Joystick subviews
    UIView *_knobView;
    CAShapeLayer *_sprintRingLayer;
    NSArray<UILabel *> *_dirLabels;
    BOOL _joyDirActive[4];
    BOOL _joySprintActive;

    // Scroll dual labels
    UILabel *_scrollUpLabel;
    UILabel *_scrollDotLabel;
    UILabel *_scrollDownLabel;
    CGFloat _scrollLastY;
    CGFloat _scrollAccum;
    BOOL _scrollDragged;

    // Interaction state
    UITouch *_activeTouch;
    BOOL _isPressed;
    CGPoint _dragOffset;
    UIImpactFeedbackGenerator *_haptics;
}

- (instancetype)initWithControl:(PSKeymapControl *)control
{
    self = [super initWithFrame:CGRectZero];
    if (!self) return nil;

    _control = control;
    _overlayOpacity = 0.65;
    _globalScale = 1.0;
    _hapticsEnabled = YES;
    self.multipleTouchEnabled = NO;
    self.exclusiveTouch = NO;
    self.backgroundColor = UIColor.clearColor;

    _haptics = [[UIImpactFeedbackGenerator alloc] initWithStyle:UIImpactFeedbackStyleLight];

    _bodyView = [[UIView alloc] initWithFrame:CGRectZero];
    _bodyView.userInteractionEnabled = NO;
    [self addSubview:_bodyView];

    _selectionLayer = [CAShapeLayer layer];
    _selectionLayer.fillColor = UIColor.clearColor.CGColor;
    _selectionLayer.strokeColor = PSColorHex(0x4A90FF, 0.95).CGColor;
    _selectionLayer.lineWidth = 2.0;
    _selectionLayer.lineDashPattern = @[@5, @4];
    _selectionLayer.hidden = YES;
    [self.layer addSublayer:_selectionLayer];

    [self buildKindSubviews];
    [self refreshAppearance];
    return self;
}

- (void)buildKindSubviews
{
    [_titleLabel removeFromSuperview];
    _titleLabel = nil;
    [_mouseGlyph removeFromSuperview];
    _mouseGlyph = nil;
    [_knobView removeFromSuperview];
    _knobView = nil;
    [_sprintRingLayer removeFromSuperlayer];
    _sprintRingLayer = nil;
    for (UILabel *lbl in _dirLabels) [lbl removeFromSuperview];
    _dirLabels = nil;
    [_scrollUpLabel removeFromSuperview];
    _scrollUpLabel = nil;
    [_scrollDotLabel removeFromSuperview];
    _scrollDotLabel = nil;
    [_scrollDownLabel removeFromSuperview];
    _scrollDownLabel = nil;

    switch (_control.kind) {
        case PSKeymapControlKindJoystick: {
            _sprintRingLayer = [CAShapeLayer layer];
            _sprintRingLayer.fillColor = UIColor.clearColor.CGColor;
            _sprintRingLayer.strokeColor = PSColorHex(0x4A90FF, 0.95).CGColor;
            _sprintRingLayer.lineWidth = 3.0;
            _sprintRingLayer.hidden = YES;
            [_bodyView.layer addSublayer:_sprintRingLayer];

            NSMutableArray<UILabel *> *labels = [NSMutableArray arrayWithCapacity:4];
            for (int i = 0; i < 4; ++i) {
                UILabel *lbl = [[UILabel alloc] initWithFrame:CGRectZero];
                lbl.textAlignment = NSTextAlignmentCenter;
                lbl.font = [UIFont systemFontOfSize:15 weight:UIFontWeightSemibold];
                lbl.textColor = PSColorHex(0xFFFFFF, 0.88);
                lbl.userInteractionEnabled = NO;
                [_bodyView addSubview:lbl];
                [labels addObject:lbl];
            }
            _dirLabels = [labels copy];

            _knobView = [[UIView alloc] initWithFrame:CGRectZero];
            _knobView.userInteractionEnabled = NO;
            _knobView.layer.borderWidth = 1.5;
            [_bodyView addSubview:_knobView];
            break;
        }
        case PSKeymapControlKindMouse: {
            _mouseGlyph = [[PSKeymapMouseGlyphView alloc] initWithFrame:CGRectZero];
            _mouseGlyph.mouseButton = _control.mouseButton;
            [_bodyView addSubview:_mouseGlyph];
            break;
        }
        case PSKeymapControlKindScroll: {
            if (_control.scrollMode == 0) {
                _scrollUpLabel = [[UILabel alloc] initWithFrame:CGRectZero];
                _scrollUpLabel.text = @"▲";
                _scrollUpLabel.textAlignment = NSTextAlignmentCenter;
                _scrollUpLabel.textColor = PSColorHex(0xFFFFFF, 0.9);
                _scrollUpLabel.font = [UIFont systemFontOfSize:11 weight:UIFontWeightBold];
                [_bodyView addSubview:_scrollUpLabel];

                _scrollDotLabel = [[UILabel alloc] initWithFrame:CGRectZero];
                _scrollDotLabel.text = @"●";
                _scrollDotLabel.textAlignment = NSTextAlignmentCenter;
                _scrollDotLabel.textColor = PSColorHex(0x4A90FF, 0.95);
                _scrollDotLabel.font = [UIFont systemFontOfSize:9 weight:UIFontWeightBold];
                [_bodyView addSubview:_scrollDotLabel];

                _scrollDownLabel = [[UILabel alloc] initWithFrame:CGRectZero];
                _scrollDownLabel.text = @"▼";
                _scrollDownLabel.textAlignment = NSTextAlignmentCenter;
                _scrollDownLabel.textColor = PSColorHex(0xFFFFFF, 0.9);
                _scrollDownLabel.font = [UIFont systemFontOfSize:11 weight:UIFontWeightBold];
                [_bodyView addSubview:_scrollDownLabel];
            } else {
                _titleLabel = [[UILabel alloc] initWithFrame:CGRectZero];
                _titleLabel.textAlignment = NSTextAlignmentCenter;
                _titleLabel.textColor = UIColor.whiteColor;
                _titleLabel.numberOfLines = 2;
                _titleLabel.adjustsFontSizeToFitWidth = YES;
                _titleLabel.minimumScaleFactor = 0.55;
                _titleLabel.font = [UIFont systemFontOfSize:13 weight:UIFontWeightSemibold];
                [_bodyView addSubview:_titleLabel];
            }
            break;
        }
        case PSKeymapControlKindKey:
        case PSKeymapControlKindCombo:
        default: {
            _titleLabel = [[UILabel alloc] initWithFrame:CGRectZero];
            _titleLabel.textAlignment = NSTextAlignmentCenter;
            _titleLabel.textColor = UIColor.whiteColor;
            _titleLabel.adjustsFontSizeToFitWidth = YES;
            _titleLabel.minimumScaleFactor = 0.5;
            _titleLabel.numberOfLines = 1;
            _titleLabel.font = [UIFont systemFontOfSize:14 weight:UIFontWeightSemibold];
            [_bodyView addSubview:_titleLabel];
            break;
        }
    }
}

- (CGSize)preferredSize
{
    CGFloat factor = PSClampFloat(_control.scale * _globalScale, 0.42, 2.2);
    switch (_control.kind) {
        case PSKeymapControlKindJoystick: {
            CGFloat d = std::round(142.0 * factor);
            return CGSizeMake(d, d);
        }
        case PSKeymapControlKindScroll: {
            if (_control.scrollMode == 0) {
                return CGSizeMake(std::round(36.0 * factor), std::round(76.0 * factor));
            }
            CGFloat d = std::round(52.0 * factor);
            return CGSizeMake(d, d);
        }
        case PSKeymapControlKindMouse: {
            CGFloat d = std::round(54.0 * factor);
            return CGSizeMake(d, d);
        }
        case PSKeymapControlKindCombo: {
            CGFloat h = std::round(52.0 * factor);
            NSString *txt = _control.label.length ? _control.label : PSComboLabelFromCodes(_control.keyCodes);
            CGFloat w = h;
            if (txt.length > 4) {
                w = MIN(std::round(h * 2.1), MAX(h, std::round((CGFloat)txt.length * 9.5 * factor + 18.0)));
            }
            return CGSizeMake(w, h);
        }
        case PSKeymapControlKindKey:
        default: {
            CGFloat d = std::round(54.0 * factor);
            return CGSizeMake(d, d);
        }
    }
}

- (void)refreshAppearance
{
    CGFloat op = _editMode ? MAX(0.75, _overlayOpacity) : PSClampFloat(_overlayOpacity, 0.15, 1.0);
    _bodyView.alpha = op;

    if (_isPressed && !_editMode) {
        _bodyView.backgroundColor = PSColorHex(0x2F7CF6, 0.55);
        _bodyView.layer.borderColor = PSColorHex(0xFFFFFF, 0.85).CGColor;
        _bodyView.layer.borderWidth = 1.6;
    } else {
        uint32_t baseHex = (_control.kind == PSKeymapControlKindJoystick) ? 0x262B34 : 0x2B303A;
        CGFloat baseAlpha = (_control.kind == PSKeymapControlKindJoystick) ? 0.62 : 0.74;
        _bodyView.backgroundColor = PSColorHex(baseHex, baseAlpha);
        _bodyView.layer.borderColor = PSColorHex(0xFFFFFF, 0.28).CGColor;
        _bodyView.layer.borderWidth = 1.2;
    }

    if (_control.kind == PSKeymapControlKindJoystick) {
        NSArray<NSNumber *> *codes = _control.keyCodes;
        for (int i = 0; i < 4 && i < (int)_dirLabels.count; ++i) {
            int code = (i < (int)codes.count) ? codes[i].intValue : 0;
            _dirLabels[i].text = code > 0 ? PSKeyDisplayName(code) : @"";
            _dirLabels[i].textColor = _joyDirActive[i] ? PSColorHex(0x7AB8FF, 1.0) : PSColorHex(0xFFFFFF, 0.88);
        }
        _knobView.backgroundColor = _joySprintActive ? PSColorHex(0x2F7CF6, 0.65) : PSColorHex(0x3A404D, 0.82);
        _knobView.layer.borderColor = (_joySprintActive ? PSColorHex(0x88C0FF, 0.95) : PSColorHex(0xFFFFFF, 0.45)).CGColor;
        _sprintRingLayer.hidden = !_joySprintActive;
    } else if (_control.kind == PSKeymapControlKindMouse) {
        _mouseGlyph.mouseButton = _control.mouseButton;
        _mouseGlyph.highlightedState = _isPressed;
    } else if (_control.kind == PSKeymapControlKindScroll) {
        if (_control.scrollMode != 0) {
            NSString *fallback = _control.scrollMode > 0 ? @"▲\n上滚" : @"▼\n下滚";
            _titleLabel.text = _control.label.length ? _control.label : fallback;
        }
    } else {
        NSString *fallback = _control.kind == PSKeymapControlKindCombo
            ? PSComboLabelFromCodes(_control.keyCodes)
            : (_control.keyCodes.count ? PSKeyDisplayName(_control.keyCodes.firstObject.intValue) : @"?");
        _titleLabel.text = _control.label.length ? _control.label : fallback;
    }

    _selectionLayer.hidden = !(_editMode && _selectedForEdit);
    [self setNeedsLayout];
}

- (void)layoutSubviews
{
    [super layoutSubviews];
    CGRect b = self.bounds;
    _bodyView.frame = b;
    CGFloat minSide = MIN(CGRectGetWidth(b), CGRectGetHeight(b));
    _bodyView.layer.cornerRadius = minSide * 0.5;

    CGRect selRect = CGRectInset(b, -4.0, -4.0);
    _selectionLayer.frame = b;
    _selectionLayer.path = [UIBezierPath bezierPathWithRoundedRect:selRect cornerRadius:(minSide * 0.5 + 4.0)].CGPath;

    if (_control.kind == PSKeymapControlKindJoystick) {
        CGFloat w = CGRectGetWidth(b);
        CGFloat h = CGRectGetHeight(b);
        CGFloat r = MIN(w, h) * 0.5;
        CGFloat labelSize = MAX(18.0, r * 0.34);
        CGFloat offset = r * 0.72;
        CGPoint c = CGPointMake(w * 0.5, h * 0.5);

        // [0]=Up, [1]=Left, [2]=Down, [3]=Right
        CGPoint positions[4] = {
            CGPointMake(c.x, c.y - offset),
            CGPointMake(c.x - offset, c.y),
            CGPointMake(c.x, c.y + offset),
            CGPointMake(c.x + offset, c.y)
        };
        CGFloat fontSize = PSClampFloat(r * 0.24, 11.0, 20.0);
        for (int i = 0; i < 4 && i < (int)_dirLabels.count; ++i) {
            _dirLabels[i].font = [UIFont systemFontOfSize:fontSize weight:UIFontWeightSemibold];
            _dirLabels[i].bounds = CGRectMake(0, 0, labelSize * 1.4, labelSize);
            _dirLabels[i].center = positions[i];
        }

        CGFloat knobD = std::round(minSide * 0.36);
        _knobView.bounds = CGRectMake(0, 0, knobD, knobD);
        _knobView.layer.cornerRadius = knobD * 0.5;
        if (!_activeTouch || _editMode) {
            _knobView.center = c;
        }

        _sprintRingLayer.frame = b;
        _sprintRingLayer.path = [UIBezierPath bezierPathWithOvalInRect:CGRectInset(b, 2.0, 2.0)].CGPath;
    } else if (_control.kind == PSKeymapControlKindMouse) {
        _mouseGlyph.frame = CGRectInset(b, 6.0, 6.0);
    } else if (_control.kind == PSKeymapControlKindScroll && _control.scrollMode == 0) {
        CGFloat w = CGRectGetWidth(b);
        CGFloat h = CGRectGetHeight(b);
        _scrollUpLabel.frame = CGRectMake(0, h * 0.12, w, h * 0.24);
        _scrollDotLabel.frame = CGRectMake(0, h * 0.38, w, h * 0.24);
        _scrollDownLabel.frame = CGRectMake(0, h * 0.64, w, h * 0.24);
    } else if (_titleLabel) {
        _titleLabel.frame = CGRectInset(b, 6.0, 4.0);
        CGFloat fs = PSClampFloat(minSide * 0.27, 10.0, 18.0);
        _titleLabel.font = [UIFont systemFontOfSize:fs weight:UIFontWeightSemibold];
    }
}

- (void)triggerHaptic
{
    if (_hapticsEnabled && !_editMode) {
        [_haptics impactOccurred];
    }
}

- (void)setPressedVisual:(BOOL)pressed
{
    if (_isPressed == pressed) return;
    _isPressed = pressed;
    [self refreshAppearance];
    if (_control.kind != PSKeymapControlKindJoystick) {
        CGAffineTransform target = pressed ? CGAffineTransformMakeScale(0.92, 0.92) : CGAffineTransformIdentity;
        [UIView animateWithDuration:0.08 delay:0 options:UIViewAnimationOptionBeginFromCurrentState | UIViewAnimationOptionAllowUserInteraction animations:^{
            self->_bodyView.transform = target;
        } completion:nil];
    }
}

- (void)updateJoystickForPoint:(CGPoint)pt
{
    CGPoint center = CGPointMake(CGRectGetMidX(self.bounds), CGRectGetMidY(self.bounds));
    CGFloat outerR = MIN(CGRectGetWidth(self.bounds), CGRectGetHeight(self.bounds)) * 0.5;
    CGFloat knobR = CGRectGetWidth(_knobView.bounds) * 0.5;
    CGFloat maxTravel = MAX(8.0, outerR - knobR * 0.65);

    CGFloat dx = pt.x - center.x;
    CGFloat dy = pt.y - center.y;
    CGFloat dist = std::hypot(dx, dy);

    CGFloat clampedDist = MIN(dist, maxTravel);
    CGPoint knobPos = center;
    if (dist > 0.001) {
        knobPos = CGPointMake(center.x + (dx / dist) * clampedDist,
                              center.y + (dy / dist) * clampedDist);
    }
    _knobView.center = knobPos;

    BOOL nextDir[4] = {NO, NO, NO, NO};
    BOOL nextSprint = NO;
    CGFloat deadzone = maxTravel * 0.18;

    if (dist >= deadzone && dist > 0.001) {
        CGFloat nx = dx / dist;
        CGFloat ny = dy / dist;
        // 8-way activation using sin(22.5 deg) ~= 0.38268
        const CGFloat thresh = 0.38268;
        nextDir[0] = (ny < -thresh); // Up
        nextDir[1] = (nx < -thresh); // Left
        nextDir[2] = (ny > thresh);  // Down
        nextDir[3] = (nx > thresh);  // Right

        if (_control.sprintKeyCode > 0 && dist >= maxTravel * 0.85) {
            nextSprint = YES;
        }
    }

    NSArray<NSNumber *> *codes = _control.keyCodes;
    BOOL changed = NO;
    for (int i = 0; i < 4; ++i) {
        if (nextDir[i] != _joyDirActive[i]) {
            _joyDirActive[i] = nextDir[i];
            changed = YES;
            if (i < (int)codes.count && self.onInputChange) {
                self.onInputChange(0, codes[i].intValue, nextDir[i]);
            }
        }
    }
    if (nextSprint != _joySprintActive) {
        _joySprintActive = nextSprint;
        changed = YES;
        if (_control.sprintKeyCode > 0 && self.onInputChange) {
            self.onInputChange(0, (int)_control.sprintKeyCode, nextSprint);
        }
    }
    if (changed) {
        [self refreshAppearance];
    }
}

- (void)cancelActiveInteraction
{
    _activeTouch = nil;
    if (_control.kind == PSKeymapControlKindJoystick) {
        NSArray<NSNumber *> *codes = _control.keyCodes;
        for (int i = 0; i < 4; ++i) {
            if (_joyDirActive[i]) {
                _joyDirActive[i] = NO;
                if (i < (int)codes.count && self.onInputChange) {
                    self.onInputChange(0, codes[i].intValue, NO);
                }
            }
        }
        if (_joySprintActive) {
            _joySprintActive = NO;
            if (_control.sprintKeyCode > 0 && self.onInputChange) {
                self.onInputChange(0, (int)_control.sprintKeyCode, NO);
            }
        }
        CGPoint center = CGPointMake(CGRectGetMidX(self.bounds), CGRectGetMidY(self.bounds));
        [UIView animateWithDuration:0.12 delay:0 options:UIViewAnimationOptionBeginFromCurrentState animations:^{
            self->_knobView.center = center;
        } completion:nil];
        [self refreshAppearance];
        return;
    }

    if (_isPressed) {
        if (_control.kind == PSKeymapControlKindKey || _control.kind == PSKeymapControlKindCombo) {
            for (NSNumber *num in _control.keyCodes) {
                if (self.onInputChange) self.onInputChange(0, num.intValue, NO);
            }
        } else if (_control.kind == PSKeymapControlKindMouse) {
            if (self.onInputChange) self.onInputChange(1, (int)_control.mouseButton, NO);
        }
        [self setPressedVisual:NO];
    }
    _scrollDragged = NO;
    _scrollAccum = 0;
}

- (void)touchesBegan:(NSSet<UITouch *> *)touches withEvent:(UIEvent *)event
{
    UITouch *touch = touches.anyObject;
    if (!touch) return;

    if (_editMode) {
        _activeTouch = touch;
        CGPoint ptInSuper = [touch locationInView:self.superview];
        _dragOffset = CGPointMake(self.center.x - ptInSuper.x, self.center.y - ptInSuper.y);
        if (self.onEditSelect) self.onEditSelect(self);
        return;
    }

    if (_activeTouch) return;
    _activeTouch = touch;
    [self triggerHaptic];

    switch (_control.kind) {
        case PSKeymapControlKindJoystick: {
            CGPoint pt = [touch locationInView:self];
            [self updateJoystickForPoint:pt];
            break;
        }
        case PSKeymapControlKindKey:
        case PSKeymapControlKindCombo: {
            [self setPressedVisual:YES];
            for (NSNumber *num in _control.keyCodes) {
                if (self.onInputChange) self.onInputChange(0, num.intValue, YES);
            }
            break;
        }
        case PSKeymapControlKindMouse: {
            [self setPressedVisual:YES];
            if (self.onInputChange) self.onInputChange(1, (int)_control.mouseButton, YES);
            break;
        }
        case PSKeymapControlKindScroll: {
            [self setPressedVisual:YES];
            if (_control.scrollMode == 0) {
                _scrollLastY = [touch locationInView:self].y;
                _scrollAccum = 0;
                _scrollDragged = NO;
            } else {
                if (self.onScrollDelta) {
                    self.onScrollDelta(_control.scrollMode > 0 ? 100 : -100);
                }
            }
            break;
        }
    }
}

- (void)touchesMoved:(NSSet<UITouch *> *)touches withEvent:(UIEvent *)event
{
    if (!_activeTouch || ![touches containsObject:_activeTouch]) return;

    if (_editMode) {
        UIView *parent = self.superview;
        if (!parent) return;
        CGPoint ptInSuper = [_activeTouch locationInView:parent];
        CGFloat w = MAX(1.0, CGRectGetWidth(parent.bounds));
        CGFloat h = MAX(1.0, CGRectGetHeight(parent.bounds));
        CGFloat nx = PSClampFloat((ptInSuper.x + _dragOffset.x) / w, 0.04, 0.96);
        CGFloat ny = PSClampFloat((ptInSuper.y + _dragOffset.y) / h, 0.04, 0.96);
        CGPoint nextCenter = CGPointMake(nx * w, ny * h);
        self.center = nextCenter;
        if (self.onEditMove) self.onEditMove(self, nextCenter);
        return;
    }

    if (_control.kind == PSKeymapControlKindJoystick) {
        [self updateJoystickForPoint:[_activeTouch locationInView:self]];
    } else if (_control.kind == PSKeymapControlKindScroll && _control.scrollMode == 0) {
        CGFloat curY = [_activeTouch locationInView:self].y;
        CGFloat deltaY = _scrollLastY - curY; // drag up = scroll up (+)
        _scrollLastY = curY;
        _scrollAccum += deltaY;
        if (std::fabs(_scrollAccum) >= 6.0) {
            _scrollDragged = YES;
            int hundredths = (int)std::round((_scrollAccum / 18.0) * 100.0);
            if (hundredths != 0) {
                _scrollAccum = 0;
                if (self.onScrollDelta) self.onScrollDelta(hundredths);
            }
        }
    }
}

- (void)touchesEnded:(NSSet<UITouch *> *)touches withEvent:(UIEvent *)event
{
    if (!_activeTouch || ![touches containsObject:_activeTouch]) return;

    if (_editMode) {
        _activeTouch = nil;
        return;
    }

    if (_control.kind == PSKeymapControlKindScroll && _control.scrollMode == 0 && !_scrollDragged) {
        CGFloat y = [_activeTouch locationInView:self].y;
        int delta = (y < CGRectGetHeight(self.bounds) * 0.5) ? 100 : -100;
        if (self.onScrollDelta) self.onScrollDelta(delta);
    }

    [self cancelActiveInteraction];
}

- (void)touchesCancelled:(NSSet<UITouch *> *)touches withEvent:(UIEvent *)event
{
    if (!_activeTouch || ![touches containsObject:_activeTouch]) return;
    if (_editMode) {
        _activeTouch = nil;
        return;
    }
    [self cancelActiveInteraction];
}

@end

#pragma mark - Add-Key Picker Sheet

@interface PSKeymapPickerView : UIView
@property (nonatomic) BOOL replaceMode;
@property (nonatomic, copy) void (^onAddControl)(PSKeymapControl *control);
@property (nonatomic, copy) void (^onClose)(void);

- (void)selectTab:(NSInteger)tabIndex;
- (void)showToast:(NSString *)message;
@end

@implementation PSKeymapPickerView {
    UIView *_headerView;
    UIButton *_backButton;
    UILabel *_headerTitle;
    UIView *_tabBarView;
    NSArray<UIButton *> *_tabButtons;
    UIView *_tabIndicator;
    NSInteger _activeTab;

    UIView *_contentArea;
    UIView *_keyboardPage;
    NSArray<NSArray<UIButton *> *> *_keyboardRows;
    NSArray<NSArray<NSNumber *> *> *_keyboardWeights;

    UIScrollView *_mouseJoyPage;
    NSMutableArray<UIView *> *_mouseJoyCards;

    UIView *_comboPage;
    UILabel *_comboPreviewLabel;
    UIButton *_comboClearBtn;
    UIButton *_comboAddBtn;
    UIScrollView *_comboGridScroll;
    NSMutableArray<UIButton *> *_comboKeyButtons;
    NSMutableArray<NSNumber *> *_selectedComboCodes;

    UILabel *_toastLabel;
    NSUInteger _toastSeq;
}

- (instancetype)initWithFrame:(CGRect)frame
{
    self = [super initWithFrame:frame];
    if (!self) return nil;

    self.backgroundColor = PSColorHex(0x111318, 0.97);
    _selectedComboCodes = [NSMutableArray array];

    [self buildHeader];
    [self buildTabBar];
    [self buildContentPages];

    _toastLabel = [[UILabel alloc] initWithFrame:CGRectZero];
    _toastLabel.backgroundColor = PSColorHex(0x2F7CF6, 0.95);
    _toastLabel.textColor = UIColor.whiteColor;
    _toastLabel.font = [UIFont systemFontOfSize:13 weight:UIFontWeightSemibold];
    _toastLabel.textAlignment = NSTextAlignmentCenter;
    _toastLabel.layer.cornerRadius = 14.0;
    _toastLabel.clipsToBounds = YES;
    _toastLabel.alpha = 0.0;
    _toastLabel.userInteractionEnabled = NO;
    [self addSubview:_toastLabel];

    [self selectTab:0];
    return self;
}

- (void)buildHeader
{
    _headerView = [[UIView alloc] initWithFrame:CGRectZero];
    _headerView.backgroundColor = PSColorHex(0x0B0D11, 1.0);
    [self addSubview:_headerView];

    _backButton = [UIButton buttonWithType:UIButtonTypeSystem];
    [_backButton setTitle:@"‹" forState:UIControlStateNormal];
    [_backButton setTitleColor:UIColor.whiteColor forState:UIControlStateNormal];
    _backButton.titleLabel.font = [UIFont systemFontOfSize:26 weight:UIFontWeightRegular];
    _backButton.backgroundColor = PSColorHex(0x1D2028, 1.0);
    _backButton.layer.cornerRadius = 17.0;
    _backButton.layer.borderWidth = 1.0;
    _backButton.layer.borderColor = PSColorHex(0xFFFFFF, 0.14).CGColor;
    [_backButton addTarget:self action:@selector(closeTapped) forControlEvents:UIControlEventTouchUpInside];
    [_headerView addSubview:_backButton];

    _headerTitle = [[UILabel alloc] initWithFrame:CGRectZero];
    _headerTitle.textAlignment = NSTextAlignmentCenter;
    NSMutableAttributedString *attr = [[NSMutableAttributedString alloc]
        initWithString:@"点击下方按键 添加对应按键 到主屏"
            attributes:@{
                NSForegroundColorAttributeName: PSColorHex(0xC8CDD6, 1.0),
                NSFontAttributeName: [UIFont systemFontOfSize:14 weight:UIFontWeightMedium]
            }];
    NSRange blueRange = [attr.string rangeOfString:@"添加对应按键"];
    if (blueRange.location != NSNotFound) {
        [attr addAttribute:NSForegroundColorAttributeName value:PSColorHex(0x4A90FF, 1.0) range:blueRange];
    }
    _headerTitle.attributedText = attr;
    [_headerView addSubview:_headerTitle];
}

- (void)buildTabBar
{
    _tabBarView = [[UIView alloc] initWithFrame:CGRectZero];
    _tabBarView.backgroundColor = PSColorHex(0x191C23, 1.0);
    [self addSubview:_tabBarView];

    NSArray<NSString *> *titles = @[@"主键盘", @"鼠标按键与轮盘", @"组合键"];
    NSMutableArray<UIButton *> *tabs = [NSMutableArray arrayWithCapacity:titles.count];
    for (NSInteger i = 0; i < (NSInteger)titles.count; ++i) {
        UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
        btn.tag = i;
        [btn setTitle:titles[i] forState:UIControlStateNormal];
        btn.titleLabel.font = [UIFont systemFontOfSize:14 weight:UIFontWeightSemibold];
        [btn addTarget:self action:@selector(tabTapped:) forControlEvents:UIControlEventTouchUpInside];
        [_tabBarView addSubview:btn];
        [tabs addObject:btn];
    }
    _tabButtons = [tabs copy];

    _tabIndicator = [[UIView alloc] initWithFrame:CGRectZero];
    _tabIndicator.backgroundColor = PSColorHex(0x2F7CF6, 1.0);
    _tabIndicator.layer.cornerRadius = 1.5;
    [_tabBarView addSubview:_tabIndicator];
}

- (void)buildContentPages
{
    _contentArea = [[UIView alloc] initWithFrame:CGRectZero];
    [self addSubview:_contentArea];

    [self buildKeyboardPage];
    [self buildMouseJoystickPage];
    [self buildComboPage];
}

- (void)buildKeyboardPage
{
    _keyboardPage = [[UIView alloc] initWithFrame:CGRectZero];
    [_contentArea addSubview:_keyboardPage];

    static const PSKeyDef row0[] = {
        {@"Esc", 27, 1.2}, {@"F1", 282, 1}, {@"F2", 283, 1}, {@"F3", 284, 1}, {@"F4", 285, 1},
        {@"F5", 286, 1}, {@"F6", 287, 1}, {@"F7", 288, 1}, {@"F8", 289, 1}, {@"F9", 290, 1},
        {@"F10", 291, 1}, {@"F11", 292, 1}, {@"F12", 293, 1}, {@"Ins", 277, 1.1}, {@"Home", 278, 1.2}, {@"PgUp", 280, 1.2}
    };
    static const PSKeyDef row1[] = {
        {@"`", 96, 1}, {@"1", 49, 1}, {@"2", 50, 1}, {@"3", 51, 1}, {@"4", 52, 1}, {@"5", 53, 1},
        {@"6", 54, 1}, {@"7", 55, 1}, {@"8", 56, 1}, {@"9", 57, 1}, {@"0", 48, 1}, {@"-", 45, 1},
        {@"=", 61, 1}, {@"⌫", 8, 1.6}, {@"Del", 127, 1.1}, {@"End", 279, 1.1}, {@"PgDn", 281, 1.2}
    };
    static const PSKeyDef row2[] = {
        {@"Tab", 9, 1.4}, {@"Q", 113, 1}, {@"W", 119, 1}, {@"E", 101, 1}, {@"R", 114, 1}, {@"T", 116, 1},
        {@"Y", 121, 1}, {@"U", 117, 1}, {@"I", 105, 1}, {@"O", 111, 1}, {@"P", 112, 1}, {@"[", 91, 1},
        {@"]", 93, 1}, {@"\\", 92, 1.4}
    };
    static const PSKeyDef row3[] = {
        {@"Caps", 301, 1.6}, {@"A", 97, 1}, {@"S", 115, 1}, {@"D", 100, 1}, {@"F", 102, 1}, {@"G", 103, 1},
        {@"H", 104, 1}, {@"J", 106, 1}, {@"K", 107, 1}, {@"L", 108, 1}, {@";", 59, 1}, {@"'", 39, 1},
        {@"Enter", 13, 1.8}, {@"↑", 273, 1.2}
    };
    static const PSKeyDef row4[] = {
        {@"Shift", 304, 1.8}, {@"Z", 122, 1}, {@"X", 120, 1}, {@"C", 99, 1}, {@"V", 118, 1}, {@"B", 98, 1},
        {@"N", 110, 1}, {@"M", 109, 1}, {@",", 44, 1}, {@".", 46, 1}, {@"/", 47, 1}, {@"RShift", 303, 1.4},
        {@"←", 276, 1.0}, {@"↓", 274, 1.0}, {@"→", 275, 1.0}
    };
    static const PSKeyDef row5[] = {
        {@"Ctrl", 306, 1.5}, {@"Alt", 308, 1.4}, {@"Space", 32, 6.2}, {@"RAlt", 307, 1.4}, {@"RCtrl", 305, 1.5}
    };

    const PSKeyDef *rowsPtr[] = {row0, row1, row2, row3, row4, row5};
    const size_t rowCounts[] = {
        sizeof(row0) / sizeof(row0[0]),
        sizeof(row1) / sizeof(row1[0]),
        sizeof(row2) / sizeof(row2[0]),
        sizeof(row3) / sizeof(row3[0]),
        sizeof(row4) / sizeof(row4[0]),
        sizeof(row5) / sizeof(row5[0])
    };

    NSMutableArray<NSArray<UIButton *> *> *allRows = [NSMutableArray arrayWithCapacity:6];
    NSMutableArray<NSArray<NSNumber *> *> *allWeights = [NSMutableArray arrayWithCapacity:6];

    for (size_t r = 0; r < 6; ++r) {
        NSMutableArray<UIButton *> *btns = [NSMutableArray arrayWithCapacity:rowCounts[r]];
        NSMutableArray<NSNumber *> *weights = [NSMutableArray arrayWithCapacity:rowCounts[r]];
        for (size_t c = 0; c < rowCounts[r]; ++c) {
            const PSKeyDef &def = rowsPtr[r][c];
            UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
            btn.tag = def.code;
            [btn setTitle:def.label forState:UIControlStateNormal];
            [btn setTitleColor:UIColor.whiteColor forState:UIControlStateNormal];
            btn.titleLabel.font = [UIFont systemFontOfSize:13 weight:UIFontWeightMedium];
            btn.titleLabel.adjustsFontSizeToFitWidth = YES;
            btn.titleLabel.minimumScaleFactor = 0.55;
            btn.backgroundColor = PSColorHex(0x282C35, 1.0);
            btn.layer.cornerRadius = 6.0;
            [btn addTarget:self action:@selector(singleKeyTapped:) forControlEvents:UIControlEventTouchUpInside];
            [_keyboardPage addSubview:btn];
            [btns addObject:btn];
            [weights addObject:@(def.weight)];
        }
        [allRows addObject:btns];
        [allWeights addObject:weights];
    }
    _keyboardRows = [allRows copy];
    _keyboardWeights = [allWeights copy];
}

- (UIButton *)makeJoystickCardWithTag:(NSInteger)tag dirs:(NSArray<NSString *> *)dirs subtitle:(NSString *)subtitle
{
    UIButton *card = [UIButton buttonWithType:UIButtonTypeCustom];
    card.tag = tag;
    card.backgroundColor = PSColorHex(0x242832, 1.0);
    card.layer.cornerRadius = 12.0;
    [card addTarget:self action:@selector(mouseJoyCardTapped:) forControlEvents:UIControlEventTouchUpInside];

    UIView *ring = [[UIView alloc] initWithFrame:CGRectZero];
    ring.tag = 1001;
    ring.userInteractionEnabled = NO;
    ring.backgroundColor = PSColorHex(0x1B1F27, 0.9);
    ring.layer.borderColor = PSColorHex(0xFFFFFF, 0.22).CGColor;
    ring.layer.borderWidth = 1.2;
    [card addSubview:ring];

    UIView *knob = [[UIView alloc] initWithFrame:CGRectZero];
    knob.tag = 1002;
    knob.userInteractionEnabled = NO;
    knob.backgroundColor = PSColorHex(0x343944, 1.0);
    knob.layer.borderColor = PSColorHex(0xFFFFFF, 0.25).CGColor;
    knob.layer.borderWidth = 1.2;
    [ring addSubview:knob];

    for (NSInteger i = 0; i < 4; ++i) {
        UILabel *lbl = [[UILabel alloc] initWithFrame:CGRectZero];
        lbl.tag = 1010 + i;
        lbl.text = dirs[i];
        lbl.textColor = PSColorHex(0xD8DEE9, 1.0);
        lbl.textAlignment = NSTextAlignmentCenter;
        lbl.font = [UIFont systemFontOfSize:14 weight:UIFontWeightSemibold];
        lbl.userInteractionEnabled = NO;
        [ring addSubview:lbl];
    }

    UILabel *sub = [[UILabel alloc] initWithFrame:CGRectZero];
    sub.tag = 1020;
    sub.text = subtitle;
    sub.textColor = PSColorHex(0xA4ACB9, 1.0);
    sub.textAlignment = NSTextAlignmentCenter;
    sub.font = [UIFont systemFontOfSize:12 weight:UIFontWeightMedium];
    sub.userInteractionEnabled = NO;
    [card addSubview:sub];

    return card;
}

- (UIButton *)makeMouseOrScrollCardWithTag:(NSInteger)tag title:(NSString *)title mouseBtn:(NSInteger)mouseBtn scrollIcon:(nullable NSString *)scrollIcon
{
    UIButton *card = [UIButton buttonWithType:UIButtonTypeCustom];
    card.tag = tag;
    card.backgroundColor = PSColorHex(0x242832, 1.0);
    card.layer.cornerRadius = 12.0;
    [card addTarget:self action:@selector(mouseJoyCardTapped:) forControlEvents:UIControlEventTouchUpInside];

    if (mouseBtn >= 0) {
        PSKeymapMouseGlyphView *glyph = [[PSKeymapMouseGlyphView alloc] initWithFrame:CGRectZero];
        glyph.tag = 2001;
        glyph.mouseButton = mouseBtn;
        [card addSubview:glyph];
    } else if (scrollIcon) {
        UILabel *icon = [[UILabel alloc] initWithFrame:CGRectZero];
        icon.tag = 2002;
        icon.text = scrollIcon;
        icon.numberOfLines = 3;
        icon.textAlignment = NSTextAlignmentCenter;
        icon.textColor = PSColorHex(0x4A90FF, 1.0);
        icon.backgroundColor = PSColorHex(0x3A404D, 0.85);
        icon.layer.cornerRadius = 12.0;
        icon.clipsToBounds = YES;
        icon.font = [UIFont systemFontOfSize:10 weight:UIFontWeightBold];
        icon.userInteractionEnabled = NO;
        [card addSubview:icon];
    }

    UILabel *lbl = [[UILabel alloc] initWithFrame:CGRectZero];
    lbl.tag = 2003;
    lbl.text = title;
    lbl.textColor = UIColor.whiteColor;
    lbl.textAlignment = NSTextAlignmentCenter;
    lbl.font = [UIFont systemFontOfSize:13 weight:UIFontWeightMedium];
    lbl.userInteractionEnabled = NO;
    [card addSubview:lbl];

    return card;
}

- (void)buildMouseJoystickPage
{
    _mouseJoyPage = [[UIScrollView alloc] initWithFrame:CGRectZero];
    _mouseJoyPage.showsHorizontalScrollIndicator = NO;
    [_contentArea addSubview:_mouseJoyPage];

    _mouseJoyCards = [NSMutableArray array];
    // Tag mapping:
    // 1: WASD joystick, 2: Arrow joystick
    // 3: Left click, 4: Right click, 5: Middle click
    // 6: Scroll up, 7: Scroll down, 8: Dual scroll
    [_mouseJoyCards addObject:[self makeJoystickCardWithTag:1 dirs:@[@"W", @"A", @"S", @"D"] subtitle:@"WASD 摇杆"]];
    [_mouseJoyCards addObject:[self makeJoystickCardWithTag:2 dirs:@[@"↑", @"←", @"↓", @"→"] subtitle:@"方向键摇杆"]];
    [_mouseJoyCards addObject:[self makeMouseOrScrollCardWithTag:3 title:@"左键" mouseBtn:0 scrollIcon:nil]];
    [_mouseJoyCards addObject:[self makeMouseOrScrollCardWithTag:4 title:@"右键" mouseBtn:1 scrollIcon:nil]];
    [_mouseJoyCards addObject:[self makeMouseOrScrollCardWithTag:5 title:@"中键" mouseBtn:2 scrollIcon:nil]];
    [_mouseJoyCards addObject:[self makeMouseOrScrollCardWithTag:6 title:@"上滚轮" mouseBtn:-1 scrollIcon:@"▲\n▲"]];
    [_mouseJoyCards addObject:[self makeMouseOrScrollCardWithTag:7 title:@"下滚轮" mouseBtn:-1 scrollIcon:@"▼\n▼"]];
    [_mouseJoyCards addObject:[self makeMouseOrScrollCardWithTag:8 title:@"双向滚轮" mouseBtn:-1 scrollIcon:@"▲\n●\n▼"]];

    for (UIView *card in _mouseJoyCards) {
        [_mouseJoyPage addSubview:card];
    }
}

- (void)buildComboPage
{
    _comboPage = [[UIView alloc] initWithFrame:CGRectZero];
    [_contentArea addSubview:_comboPage];

    _comboPreviewLabel = [[UILabel alloc] initWithFrame:CGRectZero];
    _comboPreviewLabel.backgroundColor = PSColorHex(0x1D2028, 1.0);
    _comboPreviewLabel.textColor = PSColorHex(0x9BA3B0, 1.0);
    _comboPreviewLabel.font = [UIFont systemFontOfSize:14 weight:UIFontWeightSemibold];
    _comboPreviewLabel.textAlignment = NSTextAlignmentCenter;
    _comboPreviewLabel.layer.cornerRadius = 8.0;
    _comboPreviewLabel.clipsToBounds = YES;
    _comboPreviewLabel.text = @"请选择 1–4 个按键组合";
    [_comboPage addSubview:_comboPreviewLabel];

    _comboClearBtn = PSStyledPillButton(@"清空", 0x2E333E, 1.0, 0xD0D5DE, 13);
    [_comboClearBtn addTarget:self action:@selector(comboClearTapped) forControlEvents:UIControlEventTouchUpInside];
    [_comboPage addSubview:_comboClearBtn];

    _comboAddBtn = PSStyledPillButton(@"添加到主屏", 0x2F7CF6, 1.0, 0xFFFFFF, 13);
    [_comboAddBtn addTarget:self action:@selector(comboAddTapped) forControlEvents:UIControlEventTouchUpInside];
    _comboAddBtn.enabled = NO;
    _comboAddBtn.alpha = 0.45;
    [_comboPage addSubview:_comboAddBtn];

    _comboGridScroll = [[UIScrollView alloc] initWithFrame:CGRectZero];
    [_comboPage addSubview:_comboGridScroll];

    static const int comboCodes[] = {
        306, 304, 308, 305, 303, 307, 27, 9, 32, 13, 8, 127,
        97, 98, 99, 100, 101, 102, 103, 104, 105, 106, 107, 108, 109,
        110, 111, 112, 113, 114, 115, 116, 117, 118, 119, 120, 121, 122,
        49, 50, 51, 52, 53, 54, 55, 56, 57, 48,
        282, 283, 284, 285, 286, 287, 288, 289, 290, 291, 292, 293,
        273, 274, 276, 275
    };
    _comboKeyButtons = [NSMutableArray array];
    for (size_t i = 0; i < sizeof(comboCodes) / sizeof(comboCodes[0]); ++i) {
        int code = comboCodes[i];
        UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
        btn.tag = code;
        [btn setTitle:PSKeyDisplayName(code) forState:UIControlStateNormal];
        [btn setTitleColor:UIColor.whiteColor forState:UIControlStateNormal];
        btn.titleLabel.font = [UIFont systemFontOfSize:13 weight:UIFontWeightMedium];
        btn.backgroundColor = PSColorHex(0x282C35, 1.0);
        btn.layer.cornerRadius = 6.0;
        [btn addTarget:self action:@selector(comboKeyTapped:) forControlEvents:UIControlEventTouchUpInside];
        [_comboGridScroll addSubview:btn];
        [_comboKeyButtons addObject:btn];
    }
}

- (void)selectTab:(NSInteger)tabIndex
{
    _activeTab = MAX(0, MIN(2, tabIndex));
    _keyboardPage.hidden = (_activeTab != 0);
    _mouseJoyPage.hidden = (_activeTab != 1);
    _comboPage.hidden = (_activeTab != 2);

    for (NSInteger i = 0; i < (NSInteger)_tabButtons.count; ++i) {
        BOOL sel = (i == _activeTab);
        [_tabButtons[i] setTitleColor:(sel ? PSColorHex(0x4A90FF, 1.0) : PSColorHex(0x9BA3B0, 1.0))
                             forState:UIControlStateNormal];
    }
    [self setNeedsLayout];
}

- (void)tabTapped:(UIButton *)sender
{
    [self selectTab:sender.tag];
}

- (void)closeTapped
{
    if (self.onClose) self.onClose();
}

- (void)showToast:(NSString *)message
{
    _toastSeq++;
    NSUInteger seq = _toastSeq;
    _toastLabel.text = message;
    CGSize sz = [_toastLabel sizeThatFits:CGSizeMake(300, 28)];
    CGFloat w = MAX(120.0, sz.width + 28.0);
    _toastLabel.frame = CGRectMake((CGRectGetWidth(self.bounds) - w) * 0.5,
                                   CGRectGetMaxY(_headerView.frame) + 8.0,
                                   w, 28.0);
    [UIView animateWithDuration:0.15 animations:^{
        self->_toastLabel.alpha = 1.0;
    }];
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(1.1 * NSEC_PER_SEC)), dispatch_get_main_queue(), ^{
        if (self->_toastSeq != seq) return;
        [UIView animateWithDuration:0.25 animations:^{
            self->_toastLabel.alpha = 0.0;
        }];
    });
}

- (void)singleKeyTapped:(UIButton *)sender
{
    int code = (int)sender.tag;
    PSKeymapControl *ctrl = [[PSKeymapControl alloc] init];
    ctrl.kind = PSKeymapControlKindKey;
    ctrl.label = PSKeyDisplayName(code);
    ctrl.keyCodes = @[@(code)];
    if (self.onAddControl) self.onAddControl(ctrl);
}

- (void)mouseJoyCardTapped:(UIButton *)sender
{
    PSKeymapControl *ctrl = [[PSKeymapControl alloc] init];
    switch (sender.tag) {
        case 1:
            ctrl.kind = PSKeymapControlKindJoystick;
            ctrl.label = @"WASD";
            ctrl.keyCodes = @[@119, @97, @115, @100];
            ctrl.sprintKeyCode = PSKeyCodeLeftShift;
            break;
        case 2:
            ctrl.kind = PSKeymapControlKindJoystick;
            ctrl.label = @"方向键";
            ctrl.keyCodes = @[@273, @276, @274, @275];
            ctrl.sprintKeyCode = PSKeyCodeLeftShift;
            break;
        case 3:
            ctrl.kind = PSKeymapControlKindMouse;
            ctrl.label = @"左键";
            ctrl.mouseButton = 0;
            break;
        case 4:
            ctrl.kind = PSKeymapControlKindMouse;
            ctrl.label = @"右键";
            ctrl.mouseButton = 1;
            break;
        case 5:
            ctrl.kind = PSKeymapControlKindMouse;
            ctrl.label = @"中键";
            ctrl.mouseButton = 2;
            break;
        case 6:
            ctrl.kind = PSKeymapControlKindScroll;
            ctrl.label = @"上滚";
            ctrl.scrollMode = 1;
            break;
        case 7:
            ctrl.kind = PSKeymapControlKindScroll;
            ctrl.label = @"下滚";
            ctrl.scrollMode = -1;
            break;
        case 8:
        default:
            ctrl.kind = PSKeymapControlKindScroll;
            ctrl.label = @"滚轮";
            ctrl.scrollMode = 0;
            break;
    }
    if (self.onAddControl) self.onAddControl(ctrl);
}

- (void)refreshComboState
{
    for (UIButton *btn in _comboKeyButtons) {
        BOOL sel = [_selectedComboCodes containsObject:@(btn.tag)];
        btn.backgroundColor = sel ? PSColorHex(0x2F7CF6, 1.0) : PSColorHex(0x282C35, 1.0);
    }
    if (_selectedComboCodes.count > 0) {
        _comboPreviewLabel.text = PSComboLabelFromCodes(_selectedComboCodes);
        _comboPreviewLabel.textColor = UIColor.whiteColor;
        _comboAddBtn.enabled = YES;
        _comboAddBtn.alpha = 1.0;
    } else {
        _comboPreviewLabel.text = @"请选择 1–4 个按键组合";
        _comboPreviewLabel.textColor = PSColorHex(0x9BA3B0, 1.0);
        _comboAddBtn.enabled = NO;
        _comboAddBtn.alpha = 0.45;
    }
}

- (void)comboKeyTapped:(UIButton *)sender
{
    NSNumber *code = @(sender.tag);
    if ([_selectedComboCodes containsObject:code]) {
        [_selectedComboCodes removeObject:code];
    } else {
        if (_selectedComboCodes.count >= 4) {
            [self showToast:@"组合键最多支持 4 个按键"];
            return;
        }
        [_selectedComboCodes addObject:code];
    }
    [self refreshComboState];
}

- (void)comboClearTapped
{
    [_selectedComboCodes removeAllObjects];
    [self refreshComboState];
}

- (void)comboAddTapped
{
    if (!_selectedComboCodes.count) return;
    PSKeymapControl *ctrl = [[PSKeymapControl alloc] init];
    ctrl.kind = PSKeymapControlKindCombo;
    ctrl.keyCodes = [_selectedComboCodes copy];
    ctrl.label = PSComboLabelFromCodes(ctrl.keyCodes);
    [_selectedComboCodes removeAllObjects];
    [self refreshComboState];
    if (self.onAddControl) self.onAddControl(ctrl);
}

- (void)safeAreaInsetsDidChange
{
    [super safeAreaInsetsDidChange];
    [self setNeedsLayout];
}

- (void)layoutSubviews
{
    [super layoutSubviews];
    UIEdgeInsets safe = self.safeAreaInsets;
    CGFloat w = CGRectGetWidth(self.bounds);
    CGFloat h = CGRectGetHeight(self.bounds);
    CGFloat left = safe.left + 12.0;
    CGFloat right = w - safe.right - 12.0;
    CGFloat usableW = MAX(100.0, right - left);

    CGFloat headerH = 48.0;
    _headerView.frame = CGRectMake(0, safe.top, w, headerH);
    _backButton.frame = CGRectMake(left, 7.0, 34.0, 34.0);
    _headerTitle.frame = CGRectMake(left + 44.0, 0, MAX(80.0, usableW - 88.0), headerH);

    CGFloat tabH = 38.0;
    _tabBarView.frame = CGRectMake(0, CGRectGetMaxY(_headerView.frame), w, tabH);
    CGFloat tabX = left;
    for (NSInteger i = 0; i < (NSInteger)_tabButtons.count; ++i) {
        UIButton *btn = _tabButtons[i];
        CGFloat btnW = (i == 1) ? 124.0 : 76.0;
        btn.frame = CGRectMake(tabX, 0, btnW, tabH);
        if (i == _activeTab) {
            _tabIndicator.frame = CGRectMake(tabX + btnW * 0.2, tabH - 3.0, btnW * 0.6, 3.0);
        }
        tabX += btnW + 12.0;
    }

    CGFloat contentTop = CGRectGetMaxY(_tabBarView.frame) + 8.0;
    CGFloat contentH = MAX(80.0, h - safe.bottom - contentTop - 8.0);
    _contentArea.frame = CGRectMake(left, contentTop, usableW, contentH);

    // Keyboard page
    _keyboardPage.frame = _contentArea.bounds;
    CGFloat gap = 5.0;
    CGFloat rowH = MAX(24.0, (contentH - gap * 5.0) / 6.0);
    for (NSInteger r = 0; r < (NSInteger)_keyboardRows.count; ++r) {
        NSArray<UIButton *> *btns = _keyboardRows[r];
        NSArray<NSNumber *> *weights = _keyboardWeights[r];
        CGFloat totalWeight = 0;
        for (NSNumber *wt in weights) totalWeight += wt.doubleValue;
        CGFloat unit = MAX(10.0, (usableW - gap * ((CGFloat)btns.count - 1.0)) / MAX(1.0, totalWeight));
        CGFloat x = 0;
        for (NSInteger c = 0; c < (NSInteger)btns.count; ++c) {
            CGFloat bw = weights[c].doubleValue * unit;
            btns[c].frame = CGRectMake(x, r * (rowH + gap), bw, rowH);
            x += bw + gap;
        }
    }

    // Mouse & Joystick page
    _mouseJoyPage.frame = _contentArea.bounds;
    BOOL landscape = usableW > 520.0;
    CGFloat cardGap = 10.0;
    if (landscape) {
        CGFloat joySize = MIN(contentH - 8.0, (usableW * 0.44 - cardGap) * 0.5);
        joySize = MAX(120.0, joySize);
        CGFloat joyY = MAX(0.0, (contentH - joySize) * 0.5);
        for (int i = 0; i < 2; ++i) {
            UIView *card = _mouseJoyCards[i];
            card.frame = CGRectMake(i * (joySize + cardGap), joyY, joySize, joySize);
            [self layoutJoystickCard:card];
        }
        CGFloat gridX = joySize * 2.0 + cardGap * 2.0;
        CGFloat gridW = MAX(180.0, usableW - gridX);
        CGFloat cellW = (gridW - cardGap * 2.0) / 3.0;
        CGFloat cellH = MIN(joySize * 0.5 - cardGap * 0.5, (contentH - cardGap) * 0.5);
        cellH = MAX(72.0, cellH);
        CGFloat gridY = MAX(0.0, (contentH - (cellH * 2.0 + cardGap)) * 0.5);
        for (int idx = 0; idx < 6; ++idx) {
            UIView *card = _mouseJoyCards[2 + idx];
            int row = idx / 3;
            int col = idx % 3;
            card.frame = CGRectMake(gridX + col * (cellW + cardGap),
                                    gridY + row * (cellH + cardGap),
                                    cellW, cellH);
            [self layoutMouseScrollCard:card];
        }
        _mouseJoyPage.contentSize = CGSizeMake(usableW, MAX(contentH, joySize + 12.0));
    } else {
        CGFloat joySize = (usableW - cardGap) * 0.5;
        for (int i = 0; i < 2; ++i) {
            UIView *card = _mouseJoyCards[i];
            card.frame = CGRectMake(i * (joySize + cardGap), 0, joySize, joySize);
            [self layoutJoystickCard:card];
        }
        CGFloat gridTop = joySize + cardGap;
        CGFloat cellW = (usableW - cardGap * 2.0) / 3.0;
        CGFloat cellH = 88.0;
        for (int idx = 0; idx < 6; ++idx) {
            UIView *card = _mouseJoyCards[2 + idx];
            int row = idx / 3;
            int col = idx % 3;
            card.frame = CGRectMake(col * (cellW + cardGap),
                                    gridTop + row * (cellH + cardGap),
                                    cellW, cellH);
            [self layoutMouseScrollCard:card];
        }
        _mouseJoyPage.contentSize = CGSizeMake(usableW, gridTop + cellH * 2.0 + cardGap * 2.0);
    }

    // Combo page
    _comboPage.frame = _contentArea.bounds;
    CGFloat barH = 38.0;
    CGFloat addW = 104.0;
    CGFloat clearW = 64.0;
    _comboAddBtn.frame = CGRectMake(usableW - addW, 0, addW, barH);
    _comboClearBtn.frame = CGRectMake(usableW - addW - clearW - 8.0, 0, clearW, barH);
    _comboPreviewLabel.frame = CGRectMake(0, 0, MAX(80.0, usableW - addW - clearW - 16.0), barH);

    CGFloat gridTop = barH + 10.0;
    _comboGridScroll.frame = CGRectMake(0, gridTop, usableW, MAX(40.0, contentH - gridTop));
    int cols = landscape ? 12 : 6;
    CGFloat cGap = 6.0;
    CGFloat btnW = (usableW - cGap * (cols - 1)) / cols;
    CGFloat btnH = 36.0;
    for (NSInteger i = 0; i < (NSInteger)_comboKeyButtons.count; ++i) {
        int r = (int)(i / cols);
        int c = (int)(i % cols);
        _comboKeyButtons[i].frame = CGRectMake(c * (btnW + cGap), r * (btnH + cGap), btnW, btnH);
    }
    int totalRows = (int)((_comboKeyButtons.count + cols - 1) / cols);
    _comboGridScroll.contentSize = CGSizeMake(usableW, totalRows * (btnH + cGap) + 8.0);
}

- (void)layoutJoystickCard:(UIView *)card
{
    CGFloat w = CGRectGetWidth(card.bounds);
    CGFloat h = CGRectGetHeight(card.bounds);
    CGFloat subH = 20.0;
    CGFloat ringD = MAX(50.0, MIN(w - 20.0, h - subH - 18.0));
    UIView *ring = [card viewWithTag:1001];
    ring.frame = CGRectMake((w - ringD) * 0.5, (h - subH - ringD) * 0.5 + 2.0, ringD, ringD);
    ring.layer.cornerRadius = ringD * 0.5;

    UIView *knob = [ring viewWithTag:1002];
    CGFloat knobD = ringD * 0.36;
    knob.frame = CGRectMake((ringD - knobD) * 0.5, (ringD - knobD) * 0.5, knobD, knobD);
    knob.layer.cornerRadius = knobD * 0.5;

    CGFloat c = ringD * 0.5;
    CGFloat off = ringD * 0.35;
    CGPoint pts[4] = {
        CGPointMake(c, c - off), CGPointMake(c - off, c),
        CGPointMake(c, c + off), CGPointMake(c + off, c)
    };
    for (int i = 0; i < 4; ++i) {
        UIView *lbl = [ring viewWithTag:1010 + i];
        lbl.bounds = CGRectMake(0, 0, 24, 18);
        lbl.center = pts[i];
    }

    UIView *sub = [card viewWithTag:1020];
    sub.frame = CGRectMake(4, h - subH - 4, w - 8, subH);
}

- (void)layoutMouseScrollCard:(UIView *)card
{
    CGFloat w = CGRectGetWidth(card.bounds);
    CGFloat h = CGRectGetHeight(card.bounds);
    CGFloat lblH = 20.0;
    UIView *glyph = [card viewWithTag:2001];
    if (glyph) {
        CGFloat gSize = MIN(w - 16.0, h - lblH - 12.0);
        glyph.frame = CGRectMake((w - gSize) * 0.5, (h - lblH - gSize) * 0.5 + 2.0, gSize, gSize);
    }
    UIView *scrollIcon = [card viewWithTag:2002];
    if (scrollIcon) {
        CGFloat iw = 24.0;
        CGFloat ih = MIN(42.0, h - lblH - 12.0);
        scrollIcon.frame = CGRectMake((w - iw) * 0.5, (h - lblH - ih) * 0.5 + 2.0, iw, ih);
    }
    UIView *lbl = [card viewWithTag:2003];
    lbl.frame = CGRectMake(4, h - lblH - 5, w - 8, lblH);
}

@end

#pragma mark - Settings Drawer

@interface PSKeymapSettingsDrawerView : UIView
@property (nonatomic, copy) void (^onPreviewSettings)(PSKeymapSettings *settings);
@property (nonatomic, copy) void (^onCommitSettings)(PSKeymapSettings *settings);
@property (nonatomic, copy) void (^onSelectPreset)(NSString *presetId);
@property (nonatomic, copy) void (^onClose)(void);

- (void)reloadWithSettings:(PSKeymapSettings *)settings presets:(NSArray<PSKeymapPreset *> *)presets;
@end

@implementation PSKeymapSettingsDrawerView {
    UIControl *_backdrop;
    UIView *_panel;
    UIButton *_backBtn;
    UILabel *_titleLabel;
    UIScrollView *_scrollView;

    UILabel *_basicHeader;
    UIView *_basicCard;
    UILabel *_opacityTitle;
    UILabel *_opacityValue;
    UISlider *_opacitySlider;
    UILabel *_scaleTitle;
    UILabel *_scaleValue;
    UISlider *_scaleSlider;

    UILabel *_feedbackHeader;
    UIView *_feedbackCard;
    UILabel *_hapticsTitle;
    UISwitch *_hapticsSwitch;

    UILabel *_presetHeader;
    UIView *_presetCard;
    NSMutableArray<UIButton *> *_presetButtons;

    PSKeymapSettings *_workingSettings;
    NSArray<PSKeymapPreset *> *_presets;
    BOOL _dirty;
}

- (instancetype)initWithFrame:(CGRect)frame
{
    self = [super initWithFrame:frame];
    if (!self) return nil;

    _backdrop = [[UIControl alloc] initWithFrame:CGRectZero];
    _backdrop.backgroundColor = PSColorHex(0x000000, 0.32);
    [_backdrop addTarget:self action:@selector(closeTapped) forControlEvents:UIControlEventTouchUpInside];
    [self addSubview:_backdrop];

    _panel = [[UIView alloc] initWithFrame:CGRectZero];
    _panel.backgroundColor = PSColorHex(0x1D2027, 0.95);
    [self addSubview:_panel];

    _backBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    [_backBtn setTitle:@"‹" forState:UIControlStateNormal];
    [_backBtn setTitleColor:UIColor.whiteColor forState:UIControlStateNormal];
    _backBtn.titleLabel.font = [UIFont systemFontOfSize:28 weight:UIFontWeightRegular];
    [_backBtn addTarget:self action:@selector(closeTapped) forControlEvents:UIControlEventTouchUpInside];
    [_panel addSubview:_backBtn];

    _titleLabel = [[UILabel alloc] initWithFrame:CGRectZero];
    _titleLabel.text = @"其他设置";
    _titleLabel.textColor = UIColor.whiteColor;
    _titleLabel.textAlignment = NSTextAlignmentCenter;
    _titleLabel.font = [UIFont systemFontOfSize:16 weight:UIFontWeightSemibold];
    [_panel addSubview:_titleLabel];

    _scrollView = [[UIScrollView alloc] initWithFrame:CGRectZero];
    [_panel addSubview:_scrollView];

    _basicHeader = [self makeSectionLabel:@"基础设置"];
    [_scrollView addSubview:_basicHeader];

    _basicCard = [self makeCardView];
    [_scrollView addSubview:_basicCard];

    _opacityTitle = [self makeRowLabel:@"按键透明度"];
    [_basicCard addSubview:_opacityTitle];
    _opacityValue = [self makeValueLabel];
    [_basicCard addSubview:_opacityValue];
    _opacitySlider = [[UISlider alloc] initWithFrame:CGRectZero];
    _opacitySlider.minimumValue = 0.15f;
    _opacitySlider.maximumValue = 1.0f;
    _opacitySlider.minimumTrackTintColor = PSColorHex(0x2F7CF6, 1.0);
    _opacitySlider.maximumTrackTintColor = PSColorHex(0x16181E, 1.0);
    [_opacitySlider addTarget:self action:@selector(sliderChanged:) forControlEvents:UIControlEventValueChanged];
    [_opacitySlider addTarget:self action:@selector(sliderFinished:)
             forControlEvents:UIControlEventTouchUpInside | UIControlEventTouchUpOutside | UIControlEventTouchCancel];
    [_basicCard addSubview:_opacitySlider];

    _scaleTitle = [self makeRowLabel:@"按键放大"];
    [_basicCard addSubview:_scaleTitle];
    _scaleValue = [self makeValueLabel];
    [_basicCard addSubview:_scaleValue];
    _scaleSlider = [[UISlider alloc] initWithFrame:CGRectZero];
    _scaleSlider.minimumValue = 0.60f;
    _scaleSlider.maximumValue = 1.50f;
    _scaleSlider.minimumTrackTintColor = PSColorHex(0x2F7CF6, 1.0);
    _scaleSlider.maximumTrackTintColor = PSColorHex(0x16181E, 1.0);
    [_scaleSlider addTarget:self action:@selector(sliderChanged:) forControlEvents:UIControlEventValueChanged];
    [_scaleSlider addTarget:self action:@selector(sliderFinished:)
           forControlEvents:UIControlEventTouchUpInside | UIControlEventTouchUpOutside | UIControlEventTouchCancel];
    [_basicCard addSubview:_scaleSlider];

    _feedbackHeader = [self makeSectionLabel:@"操作反馈"];
    [_scrollView addSubview:_feedbackHeader];

    _feedbackCard = [self makeCardView];
    [_scrollView addSubview:_feedbackCard];

    _hapticsTitle = [self makeRowLabel:@"点击按键时震动"];
    [_feedbackCard addSubview:_hapticsTitle];
    _hapticsSwitch = [[UISwitch alloc] initWithFrame:CGRectZero];
    _hapticsSwitch.onTintColor = PSColorHex(0x2F7CF6, 1.0);
    [_hapticsSwitch addTarget:self action:@selector(hapticsToggled:) forControlEvents:UIControlEventValueChanged];
    [_feedbackCard addSubview:_hapticsSwitch];

    _presetHeader = [self makeSectionLabel:@"当前方案"];
    [_scrollView addSubview:_presetHeader];

    _presetCard = [self makeCardView];
    [_scrollView addSubview:_presetCard];
    _presetButtons = [NSMutableArray array];

    return self;
}

- (UILabel *)makeSectionLabel:(NSString *)text
{
    UILabel *lbl = [[UILabel alloc] initWithFrame:CGRectZero];
    lbl.text = text;
    lbl.textColor = PSColorHex(0x9BA3B0, 1.0);
    lbl.font = [UIFont systemFontOfSize:12 weight:UIFontWeightMedium];
    return lbl;
}

- (UILabel *)makeRowLabel:(NSString *)text
{
    UILabel *lbl = [[UILabel alloc] initWithFrame:CGRectZero];
    lbl.text = text;
    lbl.textColor = UIColor.whiteColor;
    lbl.font = [UIFont systemFontOfSize:14 weight:UIFontWeightMedium];
    return lbl;
}

- (UILabel *)makeValueLabel
{
    UILabel *lbl = [[UILabel alloc] initWithFrame:CGRectZero];
    lbl.textColor = PSColorHex(0x8FB8FF, 1.0);
    lbl.textAlignment = NSTextAlignmentRight;
    lbl.font = [UIFont monospacedDigitSystemFontOfSize:12 weight:UIFontWeightSemibold];
    return lbl;
}

- (UIView *)makeCardView
{
    UIView *v = [[UIView alloc] initWithFrame:CGRectZero];
    v.backgroundColor = PSColorHex(0x2C3039, 1.0);
    v.layer.cornerRadius = 12.0;
    return v;
}

- (void)reloadWithSettings:(PSKeymapSettings *)settings presets:(NSArray<PSKeymapPreset *> *)presets
{
    _workingSettings = [settings copy];
    _presets = presets ?: @[];
    if (!_opacitySlider.isTracking) {
        _opacitySlider.value = (float)_workingSettings.opacity;
    }
    if (!_scaleSlider.isTracking) {
        _scaleSlider.value = (float)_workingSettings.globalScale;
    }
    _hapticsSwitch.on = _workingSettings.hapticsEnabled;
    [self updateReadouts];

    for (UIButton *b in _presetButtons) [b removeFromSuperview];
    [_presetButtons removeAllObjects];

    for (NSInteger i = 0; i < (NSInteger)_presets.count; ++i) {
        PSKeymapPreset *p = _presets[i];
        BOOL active = [p.presetId isEqualToString:_workingSettings.activePresetId];
        UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
        btn.tag = i;
        btn.contentHorizontalAlignment = UIControlContentHorizontalAlignmentLeft;
        btn.contentEdgeInsets = UIEdgeInsetsMake(0, 14, 0, 14);
        NSString *title = active ? [NSString stringWithFormat:@"✓  %@", p.name] : [NSString stringWithFormat:@"    %@", p.name];
        [btn setTitle:title forState:UIControlStateNormal];
        [btn setTitleColor:(active ? PSColorHex(0x5DA0FF, 1.0) : UIColor.whiteColor) forState:UIControlStateNormal];
        btn.titleLabel.font = [UIFont systemFontOfSize:14 weight:(active ? UIFontWeightSemibold : UIFontWeightRegular)];
        btn.backgroundColor = active ? PSColorHex(0x2F7CF6, 0.16) : UIColor.clearColor;
        btn.layer.cornerRadius = 8.0;
        [btn addTarget:self action:@selector(presetTapped:) forControlEvents:UIControlEventTouchUpInside];
        [_presetCard addSubview:btn];
        [_presetButtons addObject:btn];
    }
    [self setNeedsLayout];
}

- (void)updateReadouts
{
    _opacityValue.text = [NSString stringWithFormat:@"%d%%", (int)std::round(_opacitySlider.value * 100.0)];
    _scaleValue.text = [NSString stringWithFormat:@"%d%%", (int)std::round(_scaleSlider.value * 100.0)];
}

- (void)sliderChanged:(UISlider *)sender
{
    _workingSettings.opacity = _opacitySlider.value;
    _workingSettings.globalScale = _scaleSlider.value;
    _dirty = YES;
    [self updateReadouts];
    if (self.onPreviewSettings) self.onPreviewSettings([_workingSettings copy]);
}

- (void)sliderFinished:(UISlider *)sender
{
    if (_dirty) {
        _dirty = NO;
        if (self.onCommitSettings) self.onCommitSettings([_workingSettings copy]);
    }
}

- (void)hapticsToggled:(UISwitch *)sender
{
    _workingSettings.hapticsEnabled = sender.isOn;
    if (self.onCommitSettings) self.onCommitSettings([_workingSettings copy]);
}

- (void)presetTapped:(UIButton *)sender
{
    if (sender.tag < 0 || sender.tag >= (NSInteger)_presets.count) return;
    PSKeymapPreset *p = _presets[sender.tag];
    if (self.onSelectPreset) self.onSelectPreset(p.presetId);
}

- (void)closeTapped
{
    if (_dirty) {
        _dirty = NO;
        if (self.onCommitSettings) self.onCommitSettings([_workingSettings copy]);
    }
    if (self.onClose) self.onClose();
}

- (void)safeAreaInsetsDidChange
{
    [super safeAreaInsetsDidChange];
    [self setNeedsLayout];
}

- (void)layoutSubviews
{
    [super layoutSubviews];
    UIEdgeInsets safe = self.safeAreaInsets;
    CGFloat w = CGRectGetWidth(self.bounds);
    CGFloat h = CGRectGetHeight(self.bounds);
    _backdrop.frame = self.bounds;

    CGFloat drawerW = (w > h)
        ? PSClampFloat(w * 0.42, 280.0, 360.0) + safe.right
        : MIN(340.0, w * 0.86);
    _panel.frame = CGRectMake(w - drawerW, 0, drawerW, h);

    CGFloat innerW = drawerW - safe.right - 28.0;
    CGFloat topY = safe.top + 8.0;
    _backBtn.frame = CGRectMake(8.0, topY, 36.0, 36.0);
    _titleLabel.frame = CGRectMake(44.0, topY, MAX(80.0, innerW - 44.0), 36.0);

    CGFloat scrollTop = topY + 42.0;
    _scrollView.frame = CGRectMake(14.0, scrollTop, innerW, MAX(80.0, h - scrollTop - safe.bottom - 8.0));

    CGFloat y = 4.0;
    _basicHeader.frame = CGRectMake(4.0, y, innerW - 8.0, 20.0);
    y += 24.0;

    _basicCard.frame = CGRectMake(0, y, innerW, 108.0);
    _opacityTitle.frame = CGRectMake(14.0, 14.0, 96.0, 22.0);
    _opacityValue.frame = CGRectMake(innerW - 56.0, 14.0, 42.0, 22.0);
    _opacitySlider.frame = CGRectMake(112.0, 10.0, MAX(60.0, innerW - 172.0), 30.0);

    _scaleTitle.frame = CGRectMake(14.0, 64.0, 96.0, 22.0);
    _scaleValue.frame = CGRectMake(innerW - 56.0, 64.0, 42.0, 22.0);
    _scaleSlider.frame = CGRectMake(112.0, 60.0, MAX(60.0, innerW - 172.0), 30.0);
    y += 120.0;

    _feedbackHeader.frame = CGRectMake(4.0, y, innerW - 8.0, 20.0);
    y += 24.0;

    _feedbackCard.frame = CGRectMake(0, y, innerW, 54.0);
    _hapticsTitle.frame = CGRectMake(14.0, 16.0, innerW - 84.0, 22.0);
    CGSize swSize = _hapticsSwitch.intrinsicContentSize;
    _hapticsSwitch.frame = CGRectMake(innerW - swSize.width - 14.0, (54.0 - swSize.height) * 0.5, swSize.width, swSize.height);
    y += 66.0;

    _presetHeader.frame = CGRectMake(4.0, y, innerW - 8.0, 20.0);
    y += 24.0;

    CGFloat rowH = 40.0;
    CGFloat cardH = MAX(48.0, (CGFloat)_presetButtons.count * rowH + 12.0);
    _presetCard.frame = CGRectMake(0, y, innerW, cardH);
    for (NSInteger i = 0; i < (NSInteger)_presetButtons.count; ++i) {
        _presetButtons[i].frame = CGRectMake(6.0, 6.0 + i * rowH, innerW - 12.0, rowH - 2.0);
    }
    y += cardH + 16.0;

    _scrollView.contentSize = CGSizeMake(innerW, y);
}

@end

#pragma mark - Root Pass-Through Overlay View

@interface PSKeymapOverlayView : UIView
- (void)reloadFromStore;
- (void)enterEditMode;
- (void)exitEditModeAndDiscard:(BOOL)discard;
- (void)openSettingsDrawer;
- (void)closeSettingsDrawer;
- (void)releaseAllActiveInputs;
@end

@implementation PSKeymapOverlayView {
    PSKeymapSettings *_settings;
    PSKeymapPreset *_activePreset;
    PSKeymapPreset *_workingPreset;

    BOOL _editMode;
    BOOL _miniBarExpanded;
    BOOL _settingsVisible;
    BOOL _pickerVisible;
    NSUInteger _addStaggerIndex;

    UIView *_controlsCanvas;
    NSMutableArray<PSKeymapControlView *> *_controlViews;
    NSMutableDictionary<NSNumber *, NSNumber *> *_activeHoldCounts;

    // Play-mode compact floating mini-bar
    UIView *_miniBarContainer;
    UIButton *_miniToggleBtn;
    UIButton *_miniEditBtn;
    UIButton *_miniSettingsBtn;
    UIButton *_miniPresetBtn;
    UIButton *_miniHideBtn;

    // Edit-mode top bar
    UIScrollView *_editTopBar;
    UIButton *_editRenameBtn;
    UIButton *_editAddKeyBtn;
    UIButton *_editAddComboBtn;
    UIButton *_editAddMouseJoyBtn;
    UIButton *_editClearBtn;
    UIButton *_editCancelBtn;
    UIButton *_editSaveBtn;

    // Edit-mode bottom inspector pill
    UIView *_inspectorPill;
    UILabel *_inspectorNameLabel;
    UISlider *_inspectorScaleSlider;
    UILabel *_inspectorScaleReadout;
    UIButton *_inspectorEditBindingBtn;
    UIButton *_inspectorSprintBtn;
    UIButton *_inspectorDeleteBtn;
    __weak PSKeymapControlView *_selectedControlView;

    // Modals
    PSKeymapPickerView *_pickerView;
    PSKeymapSettingsDrawerView *_settingsDrawer;
    id _storeObserver;
}

- (instancetype)initWithFrame:(CGRect)frame
{
    self = [super initWithFrame:frame];
    if (!self) return nil;

    self.backgroundColor = UIColor.clearColor;
    self.multipleTouchEnabled = YES;

    _controlViews = [NSMutableArray array];
    _activeHoldCounts = [NSMutableDictionary dictionary];

    _controlsCanvas = [[UIView alloc] initWithFrame:CGRectZero];
    _controlsCanvas.backgroundColor = UIColor.clearColor;
    _controlsCanvas.multipleTouchEnabled = YES;
    [self addSubview:_controlsCanvas];

    UITapGestureRecognizer *deselectTap = [[UITapGestureRecognizer alloc] initWithTarget:self action:@selector(canvasTapped:)];
    deselectTap.cancelsTouchesInView = NO;
    [_controlsCanvas addGestureRecognizer:deselectTap];

    [self buildMiniBar];
    [self buildEditBars];
    [self buildModals];
    [self reloadFromStore];

    __weak __typeof__(self) weakSelf = self;
    _storeObserver = [NSNotificationCenter.defaultCenter
        addObserverForName:PSKeymapStoreDidChangeNotification
                    object:nil
                     queue:NSOperationQueue.mainQueue
                usingBlock:^(NSNotification * _Nonnull note) {
                    __strong __typeof__(weakSelf) strongSelf = weakSelf;
                    if (strongSelf) {
                        [strongSelf handleStoreDidChange];
                    }
                }];

    return self;
}

- (void)dealloc
{
    if (_storeObserver) {
        [NSNotificationCenter.defaultCenter removeObserver:_storeObserver];
        _storeObserver = nil;
    }
}

#pragma mark - Pass-Through Hit Testing

- (UIView *)hitTest:(CGPoint)point withEvent:(UIEvent *)event
{
    if (!self.userInteractionEnabled || self.hidden || self.alpha < 0.01) {
        return nil;
    }
    if (_pickerVisible || _settingsVisible) {
        return [super hitTest:point withEvent:event];
    }
    if (_editMode) {
        return [super hitTest:point withEvent:event];
    }

    // Play mode: only intercept touches that land on mini-bar or an actual control view.
    if (!_miniBarContainer.hidden) {
        CGPoint ptInMini = [_miniBarContainer convertPoint:point fromView:self];
        UIView *hit = [_miniBarContainer hitTest:ptInMini withEvent:event];
        if (hit) return hit;
    }

    for (NSInteger i = (NSInteger)_controlViews.count - 1; i >= 0; --i) {
        PSKeymapControlView *cv = _controlViews[i];
        CGPoint ptInControl = [cv convertPoint:point fromView:self];
        if ([cv pointInside:ptInControl withEvent:event]) {
            return cv;
        }
    }
    return nil;
}

#pragma mark - Reference-Counted Input Dispatch

- (void)handleControlInputKind:(int)kind code:(int)code down:(BOOL)down
{
    if (_editMode || _pickerVisible || _settingsVisible) return;
    NSNumber *token = @(((int64_t)kind << 16) | (code & 0xFFFF));
    NSInteger count = _activeHoldCounts[token].integerValue;
    if (down) {
        _activeHoldCounts[token] = @(count + 1);
        if (count == 0) {
            PSKeymapEnqueueEvent(kind, code, 1);
        }
    } else {
        if (count == 1) {
            [_activeHoldCounts removeObjectForKey:token];
            PSKeymapEnqueueEvent(kind, code, 0);
        } else if (count > 1) {
            _activeHoldCounts[token] = @(count - 1);
        }
    }
}

- (void)releaseAllActiveInputs
{
    for (PSKeymapControlView *cv in _controlViews) {
        [cv cancelActiveInteraction];
    }
    NSArray<NSNumber *> *remaining = [_activeHoldCounts allKeys];
    [_activeHoldCounts removeAllObjects];
    for (NSNumber *token in remaining) {
        int64_t raw = token.longLongValue;
        int kind = (int)(raw >> 16);
        int code = (int)(raw & 0xFFFF);
        PSKeymapEnqueueEvent(kind, code, 0);
    }
}

#pragma mark - UI Construction

- (void)buildMiniBar
{
    _miniBarContainer = [[UIView alloc] initWithFrame:CGRectZero];
    _miniBarContainer.backgroundColor = PSColorHex(0x14171D, 0.72);
    _miniBarContainer.layer.cornerRadius = 15.0;
    _miniBarContainer.layer.borderWidth = 1.0;
    _miniBarContainer.layer.borderColor = PSColorHex(0xFFFFFF, 0.18).CGColor;
    _miniBarContainer.clipsToBounds = YES;
    [self addSubview:_miniBarContainer];

    _miniToggleBtn = [self makeMiniBtn:@"键位" color:0xFFFFFF action:@selector(toggleMiniBar)];
    _miniEditBtn = [self makeMiniBtn:@"编辑" color:0x7AB8FF action:@selector(enterEditMode)];
    _miniSettingsBtn = [self makeMiniBtn:@"设置" color:0xD5DAE3 action:@selector(openSettingsDrawer)];
    _miniPresetBtn = [self makeMiniBtn:@"方案" color:0xD5DAE3 action:@selector(openQuickPresetMenu)];
    _miniHideBtn = [self makeMiniBtn:@"隐藏" color:0xFF8A8A action:@selector(hideOverlayTapped)];

    [_miniBarContainer addSubview:_miniToggleBtn];
    [_miniBarContainer addSubview:_miniEditBtn];
    [_miniBarContainer addSubview:_miniSettingsBtn];
    [_miniBarContainer addSubview:_miniPresetBtn];
    [_miniBarContainer addSubview:_miniHideBtn];
}

- (UIButton *)makeMiniBtn:(NSString *)title color:(uint32_t)hex action:(SEL)action
{
    UIButton *btn = [UIButton buttonWithType:UIButtonTypeSystem];
    [btn setTitle:title forState:UIControlStateNormal];
    [btn setTitleColor:PSColorHex(hex, 1.0) forState:UIControlStateNormal];
    btn.titleLabel.font = [UIFont systemFontOfSize:12 weight:UIFontWeightSemibold];
    [btn addTarget:self action:action forControlEvents:UIControlEventTouchUpInside];
    return btn;
}

- (void)buildEditBars
{
    _editTopBar = [[UIScrollView alloc] initWithFrame:CGRectZero];
    _editTopBar.backgroundColor = PSColorHex(0x111318, 0.86);
    _editTopBar.showsHorizontalScrollIndicator = NO;
    _editTopBar.hidden = YES;
    [self addSubview:_editTopBar];

    _editRenameBtn = PSStyledPillButton(@"默认方案 ✎", 0x2A2F3A, 0.95, 0xFFFFFF, 13);
    [_editRenameBtn addTarget:self action:@selector(renameWorkingPresetTapped) forControlEvents:UIControlEventTouchUpInside];

    _editAddKeyBtn = PSStyledPillButton(@"+ 单个按键", 0x2A2F3A, 0.95, 0xFFFFFF, 13);
    [_editAddKeyBtn addTarget:self action:@selector(openAddKeyPicker) forControlEvents:UIControlEventTouchUpInside];

    _editAddComboBtn = PSStyledPillButton(@"+ 组合键", 0x2A2F3A, 0.95, 0xFFFFFF, 13);
    [_editAddComboBtn addTarget:self action:@selector(openAddComboPicker) forControlEvents:UIControlEventTouchUpInside];

    _editAddMouseJoyBtn = PSStyledPillButton(@"+ 摇杆/鼠标", 0x2A2F3A, 0.95, 0xFFFFFF, 13);
    [_editAddMouseJoyBtn addTarget:self action:@selector(openAddMouseJoyPicker) forControlEvents:UIControlEventTouchUpInside];

    _editClearBtn = PSStyledPillButton(@"清空", 0x2A2F3A, 0.95, 0xE6EAEF, 13);
    [_editClearBtn addTarget:self action:@selector(clearControlsTapped) forControlEvents:UIControlEventTouchUpInside];

    _editCancelBtn = PSStyledPillButton(@"取消", 0x2A2F3A, 0.95, 0xE6EAEF, 13);
    [_editCancelBtn addTarget:self action:@selector(cancelEditTapped) forControlEvents:UIControlEventTouchUpInside];

    _editSaveBtn = PSStyledPillButton(@"保存", 0x2F7CF6, 1.0, 0xFFFFFF, 13);
    [_editSaveBtn addTarget:self action:@selector(saveEditTapped) forControlEvents:UIControlEventTouchUpInside];

    for (UIView *b in @[_editRenameBtn, _editAddKeyBtn, _editAddComboBtn, _editAddMouseJoyBtn,
                        _editClearBtn, _editCancelBtn, _editSaveBtn]) {
        [_editTopBar addSubview:b];
    }

    // Bottom floating inspector pill
    _inspectorPill = [[UIView alloc] initWithFrame:CGRectZero];
    _inspectorPill.backgroundColor = PSColorHex(0x161920, 0.92);
    _inspectorPill.layer.cornerRadius = 16.0;
    _inspectorPill.layer.borderWidth = 1.0;
    _inspectorPill.layer.borderColor = PSColorHex(0xFFFFFF, 0.16).CGColor;
    _inspectorPill.hidden = YES;
    [self addSubview:_inspectorPill];

    _inspectorNameLabel = [[UILabel alloc] initWithFrame:CGRectZero];
    _inspectorNameLabel.textColor = UIColor.whiteColor;
    _inspectorNameLabel.font = [UIFont systemFontOfSize:12 weight:UIFontWeightSemibold];
    _inspectorNameLabel.textAlignment = NSTextAlignmentCenter;
    [_inspectorPill addSubview:_inspectorNameLabel];

    _inspectorScaleSlider = [[UISlider alloc] initWithFrame:CGRectZero];
    _inspectorScaleSlider.minimumValue = 0.6f;
    _inspectorScaleSlider.maximumValue = 1.6f;
    _inspectorScaleSlider.minimumTrackTintColor = PSColorHex(0x2F7CF6, 1.0);
    [_inspectorScaleSlider addTarget:self action:@selector(inspectorScaleChanged:) forControlEvents:UIControlEventValueChanged];
    [_inspectorPill addSubview:_inspectorScaleSlider];

    _inspectorScaleReadout = [[UILabel alloc] initWithFrame:CGRectZero];
    _inspectorScaleReadout.textColor = PSColorHex(0x8FB8FF, 1.0);
    _inspectorScaleReadout.font = [UIFont monospacedDigitSystemFontOfSize:11 weight:UIFontWeightSemibold];
    _inspectorScaleReadout.textAlignment = NSTextAlignmentRight;
    [_inspectorPill addSubview:_inspectorScaleReadout];

    _inspectorEditBindingBtn = PSStyledPillButton(@"改名/改键", 0x2B303C, 1.0, 0xFFFFFF, 12);
    _inspectorEditBindingBtn.contentEdgeInsets = UIEdgeInsetsMake(4, 10, 4, 10);
    [_inspectorEditBindingBtn addTarget:self action:@selector(inspectorEditBindingTapped) forControlEvents:UIControlEventTouchUpInside];
    [_inspectorPill addSubview:_inspectorEditBindingBtn];

    _inspectorSprintBtn = PSStyledPillButton(@"外圈冲刺", 0x2B303C, 1.0, 0xFFFFFF, 12);
    _inspectorSprintBtn.contentEdgeInsets = UIEdgeInsetsMake(4, 10, 4, 10);
    [_inspectorSprintBtn addTarget:self action:@selector(inspectorToggleSprintTapped) forControlEvents:UIControlEventTouchUpInside];
    [_inspectorPill addSubview:_inspectorSprintBtn];

    _inspectorDeleteBtn = PSStyledPillButton(@"×", 0xE5484D, 1.0, 0xFFFFFF, 16);
    _inspectorDeleteBtn.contentEdgeInsets = UIEdgeInsetsZero;
    _inspectorDeleteBtn.layer.cornerRadius = 14.0;
    [_inspectorDeleteBtn addTarget:self action:@selector(inspectorDeleteTapped) forControlEvents:UIControlEventTouchUpInside];
    [_inspectorPill addSubview:_inspectorDeleteBtn];
}

- (void)buildModals
{
    __weak __typeof__(self) weakSelf = self;

    _pickerView = [[PSKeymapPickerView alloc] initWithFrame:CGRectZero];
    _pickerView.hidden = YES;
    _pickerView.onAddControl = ^(PSKeymapControl *ctrl) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (strongSelf) [strongSelf handlePickerControl:ctrl];
    };
    _pickerView.onClose = ^{
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (strongSelf) [strongSelf closePicker];
    };
    [self addSubview:_pickerView];

    _settingsDrawer = [[PSKeymapSettingsDrawerView alloc] initWithFrame:CGRectZero];
    _settingsDrawer.hidden = YES;
    _settingsDrawer.onPreviewSettings = ^(PSKeymapSettings *settings) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (strongSelf) {
            strongSelf->_settings = settings;
            [strongSelf applySettingsToControls];
        }
    };
    _settingsDrawer.onCommitSettings = ^(PSKeymapSettings *settings) {
        [[PSKeymapStore sharedStore] updateSettings:settings];
    };
    _settingsDrawer.onSelectPreset = ^(NSString *presetId) {
        [[PSKeymapStore sharedStore] setActivePresetId:presetId];
    };
    _settingsDrawer.onClose = ^{
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (strongSelf) [strongSelf closeSettingsDrawer];
    };
    [self addSubview:_settingsDrawer];
}

#pragma mark - Store Sync & Canvas Building

- (void)reloadFromStore
{
    PSKeymapStore *store = [PSKeymapStore sharedStore];
    _settings = [store settings];
    _activePreset = [store activePreset];
    if (!_editMode) {
        [self rebuildControlViewsForPreset:_activePreset];
    }
    if (_settingsVisible) {
        [_settingsDrawer reloadWithSettings:_settings presets:[store presets]];
    }
}

- (void)handleStoreDidChange
{
    PSKeymapStore *store = [PSKeymapStore sharedStore];
    _settings = [store settings];
    _activePreset = [store activePreset];
    if (!_editMode) {
        [self releaseAllActiveInputs];
        [self rebuildControlViewsForPreset:_activePreset];
    } else {
        [self applySettingsToControls];
    }
    if (_settingsVisible) {
        [_settingsDrawer reloadWithSettings:_settings presets:[store presets]];
    }
}

- (void)rebuildControlViewsForPreset:(PSKeymapPreset *)preset
{
    [self releaseAllActiveInputs];
    for (PSKeymapControlView *cv in _controlViews) {
        [cv removeFromSuperview];
    }
    [_controlViews removeAllObjects];
    _selectedControlView = nil;

    __weak __typeof__(self) weakSelf = self;
    for (PSKeymapControl *ctrl in preset.controls) {
        PSKeymapControlView *cv = [self makeControlViewForControl:ctrl weakSelf:weakSelf];
        [_controlsCanvas addSubview:cv];
        [_controlViews addObject:cv];
    }
    [self refreshInspector];
    [self setNeedsLayout];
}

- (PSKeymapControlView *)makeControlViewForControl:(PSKeymapControl *)ctrl weakSelf:(__weak PSKeymapOverlayView *)weakSelf
{
    PSKeymapControlView *cv = [[PSKeymapControlView alloc] initWithControl:ctrl];
    cv.overlayOpacity = _settings.opacity;
    cv.globalScale = _settings.globalScale;
    cv.hapticsEnabled = _settings.hapticsEnabled;
    cv.editMode = _editMode;

    cv.onInputChange = ^(int kind, int code, BOOL down) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (strongSelf) [strongSelf handleControlInputKind:kind code:code down:down];
    };
    cv.onScrollDelta = ^(int hundredths) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (strongSelf && !strongSelf->_editMode && !strongSelf->_pickerVisible && !strongSelf->_settingsVisible) {
            PSKeymapEnqueueEvent(2, 0, hundredths);
        }
    };
    cv.onEditSelect = ^(PSKeymapControlView *view) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (strongSelf) [strongSelf selectControlViewForEdit:view];
    };
    cv.onEditMove = ^(PSKeymapControlView *view, CGPoint center) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (!strongSelf) return;
        CGFloat w = MAX(1.0, CGRectGetWidth(strongSelf->_controlsCanvas.bounds));
        CGFloat h = MAX(1.0, CGRectGetHeight(strongSelf->_controlsCanvas.bounds));
        view.control.x = PSClampFloat(center.x / w, 0.04, 0.96);
        view.control.y = PSClampFloat(center.y / h, 0.04, 0.96);
    };
    return cv;
}

- (void)applySettingsToControls
{
    for (PSKeymapControlView *cv in _controlViews) {
        cv.overlayOpacity = _settings.opacity;
        cv.globalScale = _settings.globalScale;
        cv.hapticsEnabled = _settings.hapticsEnabled;
        [cv refreshAppearance];
    }
    [self setNeedsLayout];
}

#pragma mark - Mini-Bar Actions

- (void)toggleMiniBar
{
    _miniBarExpanded = !_miniBarExpanded;
    [UIView animateWithDuration:0.18 animations:^{
        [self setNeedsLayout];
        [self layoutIfNeeded];
    }];
}

- (void)hideOverlayTapped
{
    PSKeymapOverlayHide();
}

- (void)openQuickPresetMenu
{
    UIViewController *vc = PSTopViewController();
    if (!vc) return;
    NSArray<PSKeymapPreset *> *presets = [[PSKeymapStore sharedStore] presets];
    UIAlertController *sheet = [UIAlertController alertControllerWithTitle:@"切换键位方案"
                                                                   message:nil
                                                            preferredStyle:UIAlertControllerStyleActionSheet];
    for (PSKeymapPreset *p in presets) {
        BOOL active = [p.presetId isEqualToString:_settings.activePresetId];
        NSString *title = active ? [NSString stringWithFormat:@"✓ %@", p.name] : p.name;
        [sheet addAction:[UIAlertAction actionWithTitle:title style:UIAlertActionStyleDefault handler:^(UIAlertAction * _Nonnull action) {
            [[PSKeymapStore sharedStore] setActivePresetId:p.presetId];
        }]];
    }
    [sheet addAction:[UIAlertAction actionWithTitle:@"取消" style:UIAlertActionStyleCancel handler:nil]];
    if (sheet.popoverPresentationController) {
        sheet.popoverPresentationController.sourceView = _miniPresetBtn;
        sheet.popoverPresentationController.sourceRect = _miniPresetBtn.bounds;
    }
    [vc presentViewController:sheet animated:YES completion:nil];
}

#pragma mark - Edit Mode

- (void)enterEditMode
{
    if (_editMode) return;
    [self closeSettingsDrawer];
    [self releaseAllActiveInputs];

    _editMode = YES;
    _miniBarExpanded = NO;
    _miniBarContainer.hidden = YES;
    _editTopBar.hidden = NO;
    _workingPreset = [[PSKeymapStore sharedStore] activePreset];
    [_editRenameBtn setTitle:[NSString stringWithFormat:@"%@ ✎", _workingPreset.name] forState:UIControlStateNormal];

    [self rebuildControlViewsForPreset:_workingPreset];
    [self setNeedsLayout];
}

- (void)exitEditModeAndDiscard:(BOOL)discard
{
    if (!_editMode) return;
    [self closePicker];
    _editMode = NO;
    _selectedControlView = nil;
    _inspectorPill.hidden = YES;
    _editTopBar.hidden = YES;
    _miniBarContainer.hidden = NO;

    if (!discard && _workingPreset) {
        [[PSKeymapStore sharedStore] savePreset:_workingPreset];
    }
    _workingPreset = nil;
    [self reloadFromStore];
    [self setNeedsLayout];
}

- (void)cancelEditTapped
{
    [self exitEditModeAndDiscard:YES];
}

- (void)saveEditTapped
{
    [self exitEditModeAndDiscard:NO];
}

- (void)canvasTapped:(UITapGestureRecognizer *)tap
{
    if (!_editMode) return;
    CGPoint pt = [tap locationInView:_controlsCanvas];
    for (PSKeymapControlView *cv in _controlViews) {
        if (CGRectContainsPoint(cv.frame, pt)) return;
    }
    [self selectControlViewForEdit:nil];
}

- (void)selectControlViewForEdit:(nullable PSKeymapControlView *)view
{
    if (_selectedControlView == view) return;
    _selectedControlView.selectedForEdit = NO;
    [_selectedControlView refreshAppearance];
    _selectedControlView = view;
    _selectedControlView.selectedForEdit = YES;
    [_selectedControlView refreshAppearance];
    if (_selectedControlView) {
        [_controlsCanvas bringSubviewToFront:_selectedControlView];
    }
    [self refreshInspector];
}

- (void)refreshInspector
{
    PSKeymapControlView *cv = _selectedControlView;
    if (!_editMode || !cv) {
        _inspectorPill.hidden = YES;
        return;
    }
    _inspectorPill.hidden = NO;
    PSKeymapControl *ctrl = cv.control;
    _inspectorNameLabel.text = ctrl.label.length ? ctrl.label : @"按键";
    _inspectorScaleSlider.value = (float)ctrl.scale;
    _inspectorScaleReadout.text = [NSString stringWithFormat:@"%d%%", (int)std::round(ctrl.scale * 100.0)];

    BOOL isJoy = (ctrl.kind == PSKeymapControlKindJoystick);
    _inspectorSprintBtn.hidden = !isJoy;
    if (isJoy) {
        BOOL hasSprint = ctrl.sprintKeyCode > 0;
        _inspectorSprintBtn.backgroundColor = hasSprint ? PSColorHex(0x2F7CF6, 1.0) : PSColorHex(0x2B303C, 1.0);
        [_inspectorSprintBtn setTitle:(hasSprint ? @"冲刺:开" : @"冲刺:关") forState:UIControlStateNormal];
    }
    [self setNeedsLayout];
}

- (void)inspectorScaleChanged:(UISlider *)sender
{
    PSKeymapControlView *cv = _selectedControlView;
    if (!cv) return;
    cv.control.scale = PSClampFloat(sender.value, 0.6, 1.6);
    _inspectorScaleReadout.text = [NSString stringWithFormat:@"%d%%", (int)std::round(cv.control.scale * 100.0)];
    [self setNeedsLayout];
}

- (void)inspectorToggleSprintTapped
{
    PSKeymapControlView *cv = _selectedControlView;
    if (!cv || cv.control.kind != PSKeymapControlKindJoystick) return;
    cv.control.sprintKeyCode = (cv.control.sprintKeyCode > 0) ? 0 : PSKeyCodeLeftShift;
    [self refreshInspector];
}

- (void)inspectorDeleteTapped
{
    PSKeymapControlView *cv = _selectedControlView;
    if (!cv || !_workingPreset) return;
    [_workingPreset.controls removeObject:cv.control];
    [_controlViews removeObject:cv];
    [cv removeFromSuperview];
    _selectedControlView = nil;
    [self refreshInspector];
}

- (void)inspectorEditBindingTapped
{
    PSKeymapControlView *cv = _selectedControlView;
    UIViewController *vc = PSTopViewController();
    if (!cv || !vc) return;

    UIAlertController *sheet = [UIAlertController alertControllerWithTitle:@"修改按键"
                                                                   message:nil
                                                            preferredStyle:UIAlertControllerStyleActionSheet];
    __weak __typeof__(self) weakSelf = self;
    [sheet addAction:[UIAlertAction actionWithTitle:@"修改显示名称" style:UIAlertActionStyleDefault handler:^(UIAlertAction * _Nonnull action) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (strongSelf) [strongSelf promptRenameControl:cv];
    }]];
    [sheet addAction:[UIAlertAction actionWithTitle:@"重新绑定按键/类型" style:UIAlertActionStyleDefault handler:^(UIAlertAction * _Nonnull action) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (!strongSelf) return;
        NSInteger tab = 0;
        if (cv.control.kind == PSKeymapControlKindJoystick ||
            cv.control.kind == PSKeymapControlKindMouse ||
            cv.control.kind == PSKeymapControlKindScroll) {
            tab = 1;
        } else if (cv.control.kind == PSKeymapControlKindCombo) {
            tab = 2;
        }
        [strongSelf openPickerAtTab:tab replaceMode:YES];
    }]];
    [sheet addAction:[UIAlertAction actionWithTitle:@"取消" style:UIAlertActionStyleCancel handler:nil]];
    if (sheet.popoverPresentationController) {
        sheet.popoverPresentationController.sourceView = _inspectorEditBindingBtn;
        sheet.popoverPresentationController.sourceRect = _inspectorEditBindingBtn.bounds;
    }
    [vc presentViewController:sheet animated:YES completion:nil];
}

- (void)promptRenameControl:(PSKeymapControlView *)cv
{
    UIViewController *vc = PSTopViewController();
    if (!vc || !cv) return;
    UIAlertController *alert = [UIAlertController alertControllerWithTitle:@"修改按键名称"
                                                                   message:nil
                                                            preferredStyle:UIAlertControllerStyleAlert];
    [alert addTextFieldWithConfigurationHandler:^(UITextField * _Nonnull textField) {
        textField.text = cv.control.label;
        textField.placeholder = @"输入显示文字";
    }];
    __weak __typeof__(self) weakSelf = self;
    [alert addAction:[UIAlertAction actionWithTitle:@"取消" style:UIAlertActionStyleCancel handler:nil]];
    [alert addAction:[UIAlertAction actionWithTitle:@"确定" style:UIAlertActionStyleDefault handler:^(UIAlertAction * _Nonnull action) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        NSString *text = [alert.textFields.firstObject.text
            stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
        if (text.length && strongSelf) {
            cv.control.label = text;
            [cv refreshAppearance];
            [strongSelf refreshInspector];
        }
    }]];
    [vc presentViewController:alert animated:YES completion:nil];
}

- (void)renameWorkingPresetTapped
{
    UIViewController *vc = PSTopViewController();
    if (!vc || !_workingPreset) return;
    UIAlertController *alert = [UIAlertController alertControllerWithTitle:@"重命名方案"
                                                                   message:nil
                                                            preferredStyle:UIAlertControllerStyleAlert];
    NSString *currentName = _workingPreset.name;
    [alert addTextFieldWithConfigurationHandler:^(UITextField * _Nonnull textField) {
        textField.text = currentName;
        textField.placeholder = @"方案名称";
    }];
    __weak __typeof__(self) weakSelf = self;
    [alert addAction:[UIAlertAction actionWithTitle:@"取消" style:UIAlertActionStyleCancel handler:nil]];
    [alert addAction:[UIAlertAction actionWithTitle:@"确定" style:UIAlertActionStyleDefault handler:^(UIAlertAction * _Nonnull action) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        NSString *name = [alert.textFields.firstObject.text
            stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
        if (name.length && strongSelf && strongSelf->_workingPreset) {
            strongSelf->_workingPreset.name = name;
            [strongSelf->_editRenameBtn setTitle:[NSString stringWithFormat:@"%@ ✎", name]
                                        forState:UIControlStateNormal];
            [strongSelf setNeedsLayout];
        }
    }]];
    [vc presentViewController:alert animated:YES completion:nil];
}

- (void)clearControlsTapped
{
    UIViewController *vc = PSTopViewController();
    if (!vc || !_workingPreset) return;
    UIAlertController *alert = [UIAlertController alertControllerWithTitle:@"清空所有按键"
                                                                   message:@"确定要移除当前编辑方案中的全部按键吗？（点击「保存」后才会生效）"
                                                            preferredStyle:UIAlertControllerStyleAlert];
    __weak __typeof__(self) weakSelf = self;
    [alert addAction:[UIAlertAction actionWithTitle:@"取消" style:UIAlertActionStyleCancel handler:nil]];
    [alert addAction:[UIAlertAction actionWithTitle:@"清空" style:UIAlertActionStyleDestructive handler:^(UIAlertAction * _Nonnull action) {
        __strong __typeof__(weakSelf) strongSelf = weakSelf;
        if (!strongSelf || !strongSelf->_workingPreset) return;
        [strongSelf->_workingPreset.controls removeAllObjects];
        [strongSelf rebuildControlViewsForPreset:strongSelf->_workingPreset];
    }]];
    [vc presentViewController:alert animated:YES completion:nil];
}

#pragma mark - Picker & Settings Modals

- (void)openAddKeyPicker { [self openPickerAtTab:0 replaceMode:NO]; }
- (void)openAddMouseJoyPicker { [self openPickerAtTab:1 replaceMode:NO]; }
- (void)openAddComboPicker { [self openPickerAtTab:2 replaceMode:NO]; }

- (void)openPickerAtTab:(NSInteger)tab replaceMode:(BOOL)replace
{
    _pickerView.replaceMode = replace;
    [_pickerView selectTab:tab];
    _pickerVisible = YES;
    _pickerView.hidden = NO;
    [self bringSubviewToFront:_pickerView];
    [self setNeedsLayout];
}

- (void)closePicker
{
    _pickerVisible = NO;
    _pickerView.hidden = YES;
}

- (void)handlePickerControl:(PSKeymapControl *)newCtrl
{
    if (!_workingPreset) return;

    if (_pickerView.replaceMode && _selectedControlView) {
        PSKeymapControl *oldCtrl = _selectedControlView.control;
        newCtrl.controlId = oldCtrl.controlId;
        newCtrl.x = oldCtrl.x;
        newCtrl.y = oldCtrl.y;
        newCtrl.scale = oldCtrl.scale;
        NSUInteger idx = [_workingPreset.controls indexOfObject:oldCtrl];
        if (idx != NSNotFound) {
            _workingPreset.controls[idx] = newCtrl;
        }
        [self rebuildControlViewsForPreset:_workingPreset];
        for (PSKeymapControlView *cv in _controlViews) {
            if (cv.control == newCtrl) {
                [self selectControlViewForEdit:cv];
                break;
            }
        }
        [self closePicker];
        return;
    }

    if (_workingPreset.controls.count >= PSKeymapMaxControls) {
        [_pickerView showToast:@"每个方案最多包含 64 个控件"];
        return;
    }

    // Stagger new controls gently around screen center so multiple additions remain distinct
    NSUInteger step = _addStaggerIndex++ % 9;
    CGFloat offX = ((NSInteger)(step % 3) - 1) * 0.07;
    CGFloat offY = ((NSInteger)(step / 3) - 1) * 0.08;
    newCtrl.x = PSClampFloat(0.5 + offX, 0.12, 0.88);
    newCtrl.y = PSClampFloat(0.52 + offY, 0.20, 0.84);
    newCtrl.scale = 1.0;

    [_workingPreset.controls addObject:newCtrl];
    __weak __typeof__(self) weakSelf = self;
    PSKeymapControlView *cv = [self makeControlViewForControl:newCtrl weakSelf:weakSelf];
    [_controlsCanvas addSubview:cv];
    [_controlViews addObject:cv];
    [self selectControlViewForEdit:cv];
    [self setNeedsLayout];
    [_pickerView showToast:[NSString stringWithFormat:@"已添加: %@", newCtrl.label]];
}

- (void)openSettingsDrawer
{
    if (_editMode) {
        [self exitEditModeAndDiscard:YES];
    }
    [self releaseAllActiveInputs];
    _miniBarExpanded = NO;
    _miniBarContainer.hidden = YES;
    _settingsVisible = YES;
    PSKeymapStore *store = [PSKeymapStore sharedStore];
    [_settingsDrawer reloadWithSettings:[store settings] presets:[store presets]];
    _settingsDrawer.hidden = NO;
    [self bringSubviewToFront:_settingsDrawer];
    [self setNeedsLayout];
}

- (void)closeSettingsDrawer
{
    if (!_settingsVisible) return;
    _settingsVisible = NO;
    _settingsDrawer.hidden = YES;
    if (!_editMode) {
        _miniBarContainer.hidden = NO;
    }
}

#pragma mark - Layout

- (void)safeAreaInsetsDidChange
{
    [super safeAreaInsetsDidChange];
    [self setNeedsLayout];
}

- (void)layoutSubviews
{
    [super layoutSubviews];
    CGRect b = self.bounds;
    UIEdgeInsets safe = self.safeAreaInsets;
    CGFloat w = CGRectGetWidth(b);
    CGFloat h = CGRectGetHeight(b);

    _controlsCanvas.frame = b;

    for (PSKeymapControlView *cv in _controlViews) {
        CGSize sz = [cv preferredSize];
        cv.bounds = CGRectMake(0, 0, sz.width, sz.height);
        cv.center = CGPointMake(cv.control.x * w, cv.control.y * h);
    }

    // Mini-bar (top-right safe area)
    CGFloat miniH = 30.0;
    CGFloat miniTop = safe.top + 10.0;
    CGFloat miniRight = w - safe.right - 10.0;
    if (_miniBarExpanded) {
        CGFloat btnW = 46.0;
        CGFloat totalW = btnW * 5.0 + 8.0;
        _miniBarContainer.frame = CGRectMake(MAX(safe.left + 8.0, miniRight - totalW), miniTop, totalW, miniH);
        _miniEditBtn.hidden = NO;
        _miniSettingsBtn.hidden = NO;
        _miniPresetBtn.hidden = NO;
        _miniHideBtn.hidden = NO;
        _miniEditBtn.frame = CGRectMake(4.0, 0, btnW, miniH);
        _miniSettingsBtn.frame = CGRectMake(4.0 + btnW, 0, btnW, miniH);
        _miniPresetBtn.frame = CGRectMake(4.0 + btnW * 2.0, 0, btnW, miniH);
        _miniHideBtn.frame = CGRectMake(4.0 + btnW * 3.0, 0, btnW, miniH);
        _miniToggleBtn.frame = CGRectMake(4.0 + btnW * 4.0, 0, btnW, miniH);
        [_miniToggleBtn setTitle:@"收起" forState:UIControlStateNormal];
    } else {
        CGFloat collapsedW = 54.0;
        _miniBarContainer.frame = CGRectMake(miniRight - collapsedW, miniTop, collapsedW, miniH);
        _miniEditBtn.hidden = YES;
        _miniSettingsBtn.hidden = YES;
        _miniPresetBtn.hidden = YES;
        _miniHideBtn.hidden = YES;
        _miniToggleBtn.frame = CGRectMake(0, 0, collapsedW, miniH);
        [_miniToggleBtn setTitle:@"键位" forState:UIControlStateNormal];
    }

    // Edit top bar
    CGFloat editBarH = 44.0;
    _editTopBar.frame = CGRectMake(0, safe.top, w, editBarH);
    NSArray<UIButton *> *editBtns = @[
        _editRenameBtn, _editAddKeyBtn, _editAddComboBtn, _editAddMouseJoyBtn,
        _editClearBtn, _editCancelBtn, _editSaveBtn
    ];
    CGFloat ex = safe.left + 10.0;
    CGFloat btnH = 32.0;
    CGFloat btnY = (editBarH - btnH) * 0.5;
    for (UIButton *btn in editBtns) {
        [btn sizeToFit];
        CGFloat bw = MAX(62.0, CGRectGetWidth(btn.bounds));
        btn.frame = CGRectMake(ex, btnY, bw, btnH);
        ex += bw + 8.0;
    }
    _editTopBar.contentSize = CGSizeMake(ex + safe.right + 4.0, editBarH);

    // Bottom inspector pill
    if (!_inspectorPill.hidden) {
        BOOL showSprint = !_inspectorSprintBtn.hidden;
        CGFloat pillH = 44.0;
        CGFloat nameW = 56.0;
        CGFloat sliderW = MIN(130.0, MAX(76.0, w * 0.16));
        CGFloat readoutW = 38.0;
        CGFloat editW = 74.0;
        CGFloat sprintW = showSprint ? 68.0 : 0.0;
        CGFloat delW = 28.0;
        CGFloat pad = 10.0;
        CGFloat gap = 8.0;

        CGFloat totalW = pad * 2.0 + nameW + gap + sliderW + gap + readoutW + gap + editW +
                         (showSprint ? (gap + sprintW) : 0.0) + gap + delW;
        totalW = MIN(w - safe.left - safe.right - 16.0, totalW);
        _inspectorPill.frame = CGRectMake((w - totalW) * 0.5, h - safe.bottom - pillH - 12.0, totalW, pillH);

        CGFloat ix = pad;
        _inspectorNameLabel.frame = CGRectMake(ix, 0, nameW, pillH);
        ix += nameW + gap;
        CGFloat availSliderW = MAX(48.0, totalW - (ix + readoutW + gap + editW + (showSprint ? (gap + sprintW) : 0.0) + gap + delW + pad + gap));
        _inspectorScaleSlider.frame = CGRectMake(ix, (pillH - 30.0) * 0.5, availSliderW, 30.0);
        ix += availSliderW + gap;
        _inspectorScaleReadout.frame = CGRectMake(ix, 0, readoutW, pillH);
        ix += readoutW + gap;
        _inspectorEditBindingBtn.frame = CGRectMake(ix, (pillH - 28.0) * 0.5, editW, 28.0);
        ix += editW + gap;
        if (showSprint) {
            _inspectorSprintBtn.frame = CGRectMake(ix, (pillH - 28.0) * 0.5, sprintW, 28.0);
            ix += sprintW + gap;
        }
        _inspectorDeleteBtn.frame = CGRectMake(ix, (pillH - delW) * 0.5, delW, delW);
    }

    _pickerView.frame = b;
    _settingsDrawer.frame = b;
}

@end

#pragma mark - C API Bridge

namespace {

static std::atomic<int> PSKeymapVisible{0};
static PSKeymapOverlayView *PSOverlayInstance = nil;

static void PSRunKeymapOnMain(dispatch_block_t block)
{
    if (NSThread.isMainThread) {
        block();
    } else {
        dispatch_async(dispatch_get_main_queue(), block);
    }
}

static PSKeymapOverlayView *PSEnsureOverlayOnMain(void)
{
    UIView *unityView = (UIView *)UnityGetGLView();
    UIView *host = unityView.superview ?: UnityGetMainWindow();
    if (!host) return nil;

    if (PSOverlayInstance && PSOverlayInstance.superview != host) {
        [PSOverlayInstance releaseAllActiveInputs];
        [PSOverlayInstance removeFromSuperview];
        PSOverlayInstance = nil;
    }

    if (!PSOverlayInstance) {
        PSOverlayInstance = [[PSKeymapOverlayView alloc] initWithFrame:host.bounds];
        PSOverlayInstance.translatesAutoresizingMaskIntoConstraints = NO;
        [host addSubview:PSOverlayInstance];
        [NSLayoutConstraint activateConstraints:@[
            [PSOverlayInstance.leadingAnchor constraintEqualToAnchor:host.leadingAnchor],
            [PSOverlayInstance.trailingAnchor constraintEqualToAnchor:host.trailingAnchor],
            [PSOverlayInstance.topAnchor constraintEqualToAnchor:host.topAnchor],
            [PSOverlayInstance.bottomAnchor constraintEqualToAnchor:host.bottomAnchor]
        ]];
        [host layoutIfNeeded];
    } else {
        [host bringSubviewToFront:PSOverlayInstance];
    }
    return PSOverlayInstance;
}

static void PSShowOverlayOnMain(void)
{
    PSKeymapOverlayView *overlay = PSEnsureOverlayOnMain();
    if (!overlay) return;
    overlay.hidden = NO;
    [overlay reloadFromStore];
    PSKeymapVisible.store(1);
}

static void PSHideOverlayOnMain(void)
{
    PSKeymapVisible.store(0);
    if (!PSOverlayInstance) return;
    [PSOverlayInstance releaseAllActiveInputs];
    [PSOverlayInstance closeSettingsDrawer];
    [PSOverlayInstance exitEditModeAndDiscard:YES];
    PSOverlayInstance.hidden = YES;
}

} // namespace

extern "C" void PSKeymapOverlayShow(void)
{
    PSRunKeymapOnMain(^{
        PSShowOverlayOnMain();
    });
}

extern "C" void PSKeymapOverlayHide(void)
{
    PSRunKeymapOnMain(^{
        PSHideOverlayOnMain();
    });
}

extern "C" void PSKeymapOverlayToggle(void)
{
    PSRunKeymapOnMain(^{
        if (PSKeymapVisible.load()) {
            PSHideOverlayOnMain();
        } else {
            PSShowOverlayOnMain();
        }
    });
}

extern "C" int PSKeymapOverlayIsVisible(void)
{
    return PSKeymapVisible.load();
}

extern "C" void PSKeymapOverlayOpenEditor(void)
{
    PSRunKeymapOnMain(^{
        PSShowOverlayOnMain();
        [PSOverlayInstance enterEditMode];
    });
}

extern "C" void PSKeymapOverlayOpenSettings(void)
{
    PSRunKeymapOnMain(^{
        PSShowOverlayOnMain();
        [PSOverlayInstance openSettingsDrawer];
    });
}
