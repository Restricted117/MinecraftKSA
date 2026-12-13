// renderer/textures.c
#include "textures.h"
#include "paths.h"
#include <GL/glew.h>
#include <stdbool.h>
#include <stdio.h>
#include <string.h>

#define STB_IMAGE_IMPLEMENTATION
#include "stb_image.h"

static bool gAnaglyph = false;

#define MAX_TEXTURES 64
// path is the RESOLVED absolute path, so a caller passing "resources/x.png"
// and one passing the already-resolved absolute path share a single entry.
static struct {
    char   path[MC_PATH_MAX];
    GLuint id;
    GLint  filter;
} gTextures[MAX_TEXTURES];
static int gTextureCount = 0;

// Textures.setupTexture. path is already resolved by loadTexture.
static bool upload(const char* path, GLuint tex, GLint filter) {
    int w, h, ch;
    unsigned char* img = stbi_load(path, &w, &h, &ch, STBI_rgb_alpha);
    if (!img) { fprintf(stderr, "Failed to load texture %s\n", path); return false; }
    if (w < 1 || h < 1) {
        // a 0x0 glTexImage2D is GL_INVALID_VALUE (1281)
        fprintf(stderr, "Texture has invalid size %dx%d: %s\n", w, h, path);
        stbi_image_free(img);
        return false;
    }

    glBindTexture(GL_TEXTURE_2D, tex);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, filter);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, filter);

    if (gAnaglyph) {
        for (int i = 0; i < w * h; ++i) {
            unsigned char* px = img + i * 4;
            int r = px[0], g = px[1], b = px[2];
            px[0] = (unsigned char)((r * 30 + g * 59 + b * 11) / 100);
            px[1] = (unsigned char)((r * 30 + g * 70) / 100);
            px[2] = (unsigned char)((r * 30 + b * 70) / 100);
        }
    }

    glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, w, h, 0, GL_RGBA, GL_UNSIGNED_BYTE, img);
    stbi_image_free(img);
    return true;
}

void Textures_setAnaglyph(bool enabled) {
    if (gAnaglyph == enabled) return;
    gAnaglyph = enabled;
    for (int i = 0; i < gTextureCount; ++i)
        upload(gTextures[i].path, gTextures[i].id, gTextures[i].filter);
}

bool Textures_anaglyph(void) {
    return gAnaglyph;
}

GLuint loadTexture(const char* path, int filterMode) {
    // Resolve here, not at the call sites: level_renderer.c, sound.c and anything
    // else that passes a relative path would otherwise hit the host's CWD, which
    // KSA sets to its own install directory.
    char resolved[MC_PATH_MAX];
    Paths_resource(path, resolved, sizeof resolved);

    for (int i = 0; i < gTextureCount; ++i) {
        if (strcmp(gTextures[i].path, resolved) == 0) return gTextures[i].id;
    }

    GLuint tex = 0;
    glGenTextures(1, &tex);
    if (!tex) { fprintf(stderr, "Failed to generate texture id\n"); return 0; }

    // clouds pass GL_LINEAR (9729), everything else GL_NEAREST
    GLint filter = (filterMode == GL_LINEAR || filterMode == GL_NEAREST)
                 ? (GLint)filterMode : GL_NEAREST;

    if (!upload(resolved, tex, filter)) {
        // renderHand/renderRain retry every frame while the id is 0; without this
        // a missing file leaks one texture name per frame.
        glDeleteTextures(1, &tex);
        return 0;
    }

    if (gTextureCount < MAX_TEXTURES) {
        snprintf(gTextures[gTextureCount].path, sizeof gTextures[0].path, "%s", resolved);
        gTextures[gTextureCount].id = tex;
        gTextures[gTextureCount].filter = filter;
        gTextureCount++;
    }
    return tex;
}