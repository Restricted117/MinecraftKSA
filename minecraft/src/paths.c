// paths.c
#if !defined(_WIN32) && !defined(__APPLE__)
#  ifndef _GNU_SOURCE
#    define _GNU_SOURCE      /* dladdr under -std=c99 */
#  endif
#endif

#include "paths.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <errno.h>

#ifdef _WIN32
#  ifndef WIN32_LEAN_AND_MEAN
#    define WIN32_LEAN_AND_MEAN
#  endif
#  include <windows.h>
#  include <direct.h>
#else
#  include <dlfcn.h>
#  include <sys/stat.h>
#  include <sys/types.h>
#endif

static char gResourceDir[MC_PATH_MAX] = "resources";
static char gDataDir[MC_PATH_MAX]     = ".";
static int  gResourceSet = 0;
static int  gDataSet     = 0;

/* --- helpers ------------------------------------------------------------- */

static int isAbsolute(const char* p) {
    if (!p || !p[0]) return 0;
#ifdef _WIN32
    if (p[0] == '/' || p[0] == '\\') return 1;
    if (((p[0] >= 'A' && p[0] <= 'Z') || (p[0] >= 'a' && p[0] <= 'z')) && p[1] == ':') return 1;
    return 0;
#else
    return p[0] == '/';
#endif
}

static const char* join(const char* dir, const char* rel, char* out, size_t outSize) {
    if (!rel) rel = "";
    if (isAbsolute(rel) || !dir[0] || strcmp(dir, ".") == 0) {
        snprintf(out, outSize, "%s", rel);
        return out;
    }
    snprintf(out, outSize, "%s/%s", dir, rel);   /* Win32 CRT accepts '/' */
    return out;
}

int Paths_ensureDir(const char* dir) {
    if (!dir || !dir[0]) return 0;
    char tmp[MC_PATH_MAX];
    snprintf(tmp, sizeof tmp, "%s", dir);
    size_t n = strlen(tmp);
    while (n > 1 && (tmp[n - 1] == '/' || tmp[n - 1] == '\\')) tmp[--n] = '\0';

    for (size_t i = 1; i < n; ++i) {
        if (tmp[i] != '/' && tmp[i] != '\\') continue;
        char save = tmp[i];
        tmp[i] = '\0';
#ifdef _WIN32
        _mkdir(tmp);
#else
        mkdir(tmp, 0755);
#endif
        tmp[i] = save;
    }
#ifdef _WIN32
    return _mkdir(tmp) == 0 || errno == EEXIST;
#else
    return mkdir(tmp, 0755) == 0 || errno == EEXIST;
#endif
}

/* directory containing this module, "" on failure */
static void moduleDir(void* addr, char* out, size_t outSize) {
    out[0] = '\0';
    char full[MC_PATH_MAX];
    full[0] = '\0';

#ifdef _WIN32
    HMODULE mod = NULL;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                            GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            (LPCWSTR)addr, &mod) || !mod) return;
    wchar_t wbuf[MC_PATH_MAX];
    DWORD n = GetModuleFileNameW(mod, wbuf, (DWORD)(sizeof wbuf / sizeof wbuf[0]));
    if (n == 0 || n >= sizeof wbuf / sizeof wbuf[0]) return;
    if (WideCharToMultiByte(CP_UTF8, 0, wbuf, -1, full, (int)sizeof full, NULL, NULL) <= 0) return;
#else
    Dl_info info;
    memset(&info, 0, sizeof info);
    if (!dladdr(addr, &info) || !info.dli_fname) return;
    snprintf(full, sizeof full, "%s", info.dli_fname);
#endif

    char* a = strrchr(full, '/');
    char* b = strrchr(full, '\\');
    char* cut = (b > a) ? b : a;
    if (!cut) return;
    *cut = '\0';
    snprintf(out, outSize, "%s", full);
}

static void userDataDir(char* out, size_t outSize) {
#ifdef _WIN32
    const char* appdata = getenv("APPDATA");
    if (appdata && appdata[0]) { snprintf(out, outSize, "%s/mc-classic-c", appdata); return; }
#elif defined(__APPLE__)
    const char* home = getenv("HOME");
    if (home && home[0]) {
        snprintf(out, outSize, "%s/Library/Application Support/mc-classic-c", home);
        return;
    }
#else
    const char* xdg = getenv("XDG_DATA_HOME");
    if (xdg && xdg[0]) { snprintf(out, outSize, "%s/mc-classic-c", xdg); return; }
    const char* home = getenv("HOME");
    if (home && home[0]) { snprintf(out, outSize, "%s/.local/share/mc-classic-c", home); return; }
#endif
    snprintf(out, outSize, ".");
}

/* --- public -------------------------------------------------------------- */

void Paths_initStandalone(void) {
    snprintf(gResourceDir, sizeof gResourceDir, "resources");
    snprintf(gDataDir, sizeof gDataDir, ".");
    gResourceSet = gDataSet = 1;
}

void Paths_initEmbedded(void* moduleAddr) {
    if (!gResourceSet) {
        char dir[MC_PATH_MAX];
        moduleDir(moduleAddr, dir, sizeof dir);
        if (dir[0]) snprintf(gResourceDir, sizeof gResourceDir, "%s/resources", dir);
        else        snprintf(gResourceDir, sizeof gResourceDir, "resources");
        gResourceSet = 1;
    }
    if (!gDataSet) {
        userDataDir(gDataDir, sizeof gDataDir);
        Paths_ensureDir(gDataDir);
        gDataSet = 1;
    }
}

void Paths_setResourceDir(const char* dir) {
    if (!dir || !dir[0]) return;
    snprintf(gResourceDir, sizeof gResourceDir, "%s", dir);
    gResourceSet = 1;
}

void Paths_setDataDir(const char* dir) {
    if (!dir || !dir[0]) return;
    snprintf(gDataDir, sizeof gDataDir, "%s", dir);
    Paths_ensureDir(gDataDir);
    gDataSet = 1;
}

const char* Paths_resourceDir(void) { return gResourceDir; }
const char* Paths_dataDir(void)     { return gDataDir; }

const char* Paths_resource(const char* rel, char* out, size_t outSize) {
    if (rel) {
        if (strncmp(rel, "resources/", 10) == 0) rel += 10;
        else if (strncmp(rel, "resources\\", 10) == 0) rel += 10;
    }
    return join(gResourceDir, rel, out, outSize);
}

const char* Paths_data(const char* rel, char* out, size_t outSize) {
    return join(gDataDir, rel, out, outSize);
}