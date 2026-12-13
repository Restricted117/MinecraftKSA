// gui/fov_screen.c
#include "fov_screen.h"
#include <stdio.h>
#include <GLFW/glfw3.h>
extern void Minecraft_setScreen(Screen* screen);
extern void Minecraft_setFov(int fov);
extern int  Minecraft_getFov(void);

static FovScreen instance;
static const int   FOV_VALUES[6] = { 60, 70, 80, 90, 100, 110 };
static const char* FOV_LABELS[6] = { "60", "70", "80", "90", "100", "110" };

static void FovScreen_render(Screen* self, int xm, int ym) {
    FovScreen* fs = (FovScreen*)self;
    Screen_fillGradient(0, 0, self->width, self->height, 0x60050500u, 0xA0303060u);
    Screen_drawCenteredString(self, "Field of view", self->width / 2, 20, 0xFFFFFFu);
    char line[48];
    snprintf(line, sizeof line, "Current: %d", Minecraft_getFov());
    Screen_drawCenteredString(self, line, self->width / 2, 32, 0xA0A0A0u);
    Screen_renderButtons(self, fs->buttons, 7, xm, ym);
}

static void FovScreen_mouseClicked(Screen* self, int x, int y, int button) {
    FovScreen* fs = (FovScreen*)self;
    if (button != 0) return;
    int id = Screen_buttonClickedAt(fs->buttons, 7, x, y);
    if (id >= 0 && id < 6) {
        Minecraft_setFov(FOV_VALUES[id]);   // subtitle redraws from getFov()
    } else if (id == 6) {
        Minecraft_setScreen(fs->parent);
    }
}

// ESC returns to Options, not straight to the game
static void FovScreen_keyPressed(Screen* self, char ch, int key) {
    FovScreen* fs = (FovScreen*)self;
    if (key == GLFW_KEY_ESCAPE) {
        Minecraft_setScreen(fs->parent);
        return;
    }
    Screen_defaultKeyPressed(self, ch, key);
}

void FovScreen_open(Screen* parent) {
    FovScreen* fs = &instance;
    fs->screen.width  = parent->width;
    fs->screen.height = parent->height;
    fs->screen.font   = parent->font;
    fs->screen.render = FovScreen_render;
    fs->screen.init = NULL;
    fs->screen.tick = NULL;
    fs->screen.keyPressed   = FovScreen_keyPressed;
    fs->screen.mouseClicked = FovScreen_mouseClicked;
    fs->screen.destroy = NULL;
    fs->parent = parent;

    int w = fs->screen.width, h = fs->screen.height;
    for (int i = 0; i < 6; ++i) {
        Button_init(&fs->buttons[i], i,
                    w / 2 - 155 + (i % 2) * 160, h / 6 + 24 * (i / 2), 150, 20,
                    FOV_LABELS[i]);
    }
    Button_init(&fs->buttons[6], 6, w / 2 - 100, h / 6 + 132, 200, 20, "Done");
    Minecraft_setScreen((Screen*)fs);
}