// paths.h: two roots so the embedded build never depends on the process CWD.
//   resourceDir - read-only assets, next to the exe or the DLL
//   dataDir     - writable saves/options
#ifndef MC_PATHS_H
#define MC_PATHS_H

#include <stddef.h>

#define MC_PATH_MAX 1024

/* Standalone: resourceDir="resources", dataDir="." — both CWD-relative,
   exactly the original behaviour. Forces both roots. */
void Paths_initStandalone(void);

/* Embedded: resourceDir=<module dir>/resources, dataDir=<per-user data dir>.
   moduleAddr is any function address inside this DLL (e.g. &mc_init).
   Roots already set via the setters below are left alone. */
void Paths_initEmbedded(void* moduleAddr);

/* Host overrides. Call before mc_init(). NULL or "" is ignored. */
void Paths_setResourceDir(const char* dir);
void Paths_setDataDir(const char* dir);   /* created if missing */

const char* Paths_resourceDir(void);
const char* Paths_dataDir(void);

/* Resolve into out. Absolute `rel` passes through untouched.
   Paths_resource also strips a leading "resources/" so existing call-site
   string literals keep working. Returns out. */
const char* Paths_resource(const char* rel, char* out, size_t outSize);
const char* Paths_data(const char* rel, char* out, size_t outSize);

int Paths_ensureDir(const char* dir);   /* mkdir -p, 1 on success/exists */

#endif