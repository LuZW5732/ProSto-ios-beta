#pragma once

#ifdef __cplusplus
extern "C" {
#endif

void PSVirtualKeyboardShow(void);
void PSVirtualKeyboardHide(void);
void PSVirtualKeyboardToggle(void);
int PSVirtualKeyboardIsVisible(void);

// Returns 1 on success, or 0 if empty. Events carry a UnityEngine.KeyCode.
// Event types: 0 = KeyUp, 1 = KeyDown, 2 = Pulse (single frame press).
int PSVirtualKeyboardPollEvent(int *outKeyCode, int *outEventType);

#ifdef __cplusplus
}
#endif
