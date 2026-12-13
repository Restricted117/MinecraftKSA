// gui/fov_screen.h
#ifndef FOV_SCREEN_H
#define FOV_SCREEN_H
#include "screen.h"
#include "button.h"
typedef struct {
    Screen screen;      // must be first so FovScreen* can be used as Screen*
    Button buttons[7];  // 6 FOV choices + Done
    Screen* parent;     // the options screen to return to
} FovScreen;
void FovScreen_open(Screen* parent);
#endif