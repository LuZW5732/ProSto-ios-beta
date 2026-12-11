#pragma once

#ifdef __cplusplus
extern "C" {
#endif

// A real overlay must release active controls on Hide and when UIKit cancels
// a touch. Track shared key bindings so only the last owner releases a key.
void PSKeymapOverlayShow(void);
void PSKeymapOverlayHide(void);
void PSKeymapOverlayToggle(void);
int PSKeymapOverlayIsVisible(void);
void PSKeymapOverlayOpenEditor(void);
void PSKeymapOverlayOpenSettings(void);

#ifdef __cplusplus
}
#endif
