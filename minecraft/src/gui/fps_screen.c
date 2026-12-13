// gui/fps_screen.c
#include "fps_screen.h"
#include <GLFW/glfw3.h>
#include <stdio.h>

extern void Minecraft_setScreen(Screen* screen);

static FpsScreen instance;

// index -> target fps; 0 = no limit
static const int FPS_VALUES[FPS_CHOICE_COUNT] = { 30, 60, 120, 240, 0 };
static const char* const FPS_LABELS[FPS_CHOICE_COUNT] = {
    "30 FPS", "60 FPS", "120 FPS", "240 FPS", "No limit"
};

static int currentIndex(const Options* o) {
    for (int i = 0; i < FPS_CHOICE_COUNT; ++i)
        if (FPS_VALUES[i] == o->fpsLimit) return i;
    return FPS_CHOICE_COUNT - 1; // unknown value -> No limit
}

// the active choice is greyed out so it reads as "this is the current one"
static void refreshChoices(FpsScreen* s) {
    int cur = currentIndex(s->options);
    for (int i = 0; i < FPS_CHOICE_COUNT; ++i) {
        Button* b = &s->buttons[i];
        snprintf(b->msg, sizeof b->msg, "%s", FPS_LABELS[i]);
        b->visible = true;
        b->enabled = (i != cur);
    }
}

static void FpsScreen_render(Screen* self, int xm, int ym) {
    FpsScreen* s = (FpsScreen*)self;
    Screen_fillGradient(0, 0, self->width, self->height, 0x60050500u, 0xA0303060u);
    Screen_drawCenteredString(self, "Framerate limit", self->width / 2, 20, 0xFFFFFFu);

    char line[48];
    int cur = currentIndex(s->options);
    if (FPS_VALUES[cur] == 0) snprintf(line, sizeof line, "Current: no limit");
    else                      snprintf(line, sizeof line, "Current: %d FPS", FPS_VALUES[cur]);
    Screen_drawCenteredString(self, line, self->width / 2, 30, 0xA0A0A0u);

    Screen_renderButtons(self, s->buttons, FPS_CHOICE_COUNT + 1, xm, ym);
}

static void FpsScreen_mouseClicked(Screen* self, int x, int y, int button) {
    FpsScreen* s = (FpsScreen*)self;
    if (button != 0) return;
    int id = Screen_buttonClickedAt(s->buttons, FPS_CHOICE_COUNT + 1, x, y);
    if (id < 0) return;

    if (id == 200) {
        Minecraft_setScreen(s->previousScreen);
        return;
    }
    if (id < FPS_CHOICE_COUNT) {
        Options_setFpsLimit(s->options, FPS_VALUES[id]);
        refreshChoices(s); // stay open so the selection is visible
    }
}

static void FpsScreen_keyPressed(Screen* self, char eventCharacter, int eventKey) {
    FpsScreen* s = (FpsScreen*)self;
    if (eventKey == GLFW_KEY_ESCAPE) {
        Minecraft_setScreen(s->previousScreen);
        return;
    }
    Screen_defaultKeyPressed(self, eventCharacter, eventKey);
}

void FpsScreen_open(Screen* previousScreen, Options* options) {
    FpsScreen* s = &instance;
    s->screen.width  = previousScreen->width;
    s->screen.height = previousScreen->height;
    s->screen.font   = previousScreen->font;
    s->screen.allowUserInput = false;
    s->screen.render       = FpsScreen_render;
    s->screen.init         = NULL;
    s->screen.tick         = NULL;
    s->screen.keyPressed   = FpsScreen_keyPressed;
    s->screen.mouseClicked = FpsScreen_mouseClicked;
    s->screen.destroy      = NULL;
    s->previousScreen = previousScreen;
    s->options        = options;

    int w = s->screen.width, h = s->screen.height;
    for (int i = 0; i < FPS_CHOICE_COUNT; ++i) {
        Button_init(&s->buttons[i], i, w / 2 - 100, h / 6 + 8 + 24 * i, 200, 20, "");
    }
    Button_init(&s->buttons[FPS_CHOICE_COUNT], 200, w / 2 - 100, h / 6 + 152, 200, 20, "Done");

    refreshChoices(s);
    Minecraft_setScreen((Screen*)s);
}