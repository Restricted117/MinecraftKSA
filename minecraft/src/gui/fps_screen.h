// gui/fps_screen.h: framerate limit submenu
#ifndef FPS_SCREEN_H
#define FPS_SCREEN_H
#include "screen.h"
#include "button.h"
#include "../options.h"

#define FPS_CHOICE_COUNT 5

typedef struct {
    Screen screen;
    Button buttons[FPS_CHOICE_COUNT + 1]; // 5 choices + "Done"
    Screen* previousScreen;
    Options* options;
} FpsScreen;

void FpsScreen_open(Screen* previousScreen, Options* options);
#endif