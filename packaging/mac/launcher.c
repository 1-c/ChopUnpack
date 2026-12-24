/* ChopUnpack universal launcher.
 *
 * The app bundle holds two complete, self-contained .NET builds: Contents/Resources/arm64 (Apple silicon) and
 * Contents/Resources/x64 (Intel). This small program is compiled for both architectures and merged with lipo, so
 * macOS runs the half that matches the Mac (or the one that matches the Rosetta mode the app was started in).
 * Each half starts the .NET runtime of its own architecture inside this same process, so the app keeps its
 * normal identity (bundle, icon, high-resolution mode).
 *
 * Build: clang -arch arm64 -DARCH_DIR='"arm64"' ...   and   clang -arch x86_64 -DARCH_DIR='"x64"' ...
 */
#include <dlfcn.h>
#include <libgen.h>
#include <limits.h>
#include <mach-o/dyld.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#ifndef ARCH_DIR
#error "ARCH_DIR must be defined"
#endif

typedef int (*hostfxr_main_startupinfo_fn)(int argc, const char *argv[], const char *host_path,
                                           const char *dotnet_root, const char *app_path);

int main(int argc, char *argv[])
{
    char exe[PATH_MAX];
    uint32_t size = sizeof(exe);
    if (_NSGetExecutablePath(exe, &size) != 0) {
        fprintf(stderr, "ChopUnpack: cannot find its own location\n");
        return 1;
    }
    char real[PATH_MAX];
    if (!realpath(exe, real)) {
        fprintf(stderr, "ChopUnpack: cannot resolve its own location\n");
        return 1;
    }
    char tmp[PATH_MAX];
    strlcpy(tmp, real, sizeof(tmp));
    const char *dir = dirname(tmp);

    char root[PATH_MAX], fxr[PATH_MAX], app[PATH_MAX], host[PATH_MAX];
    char rel[PATH_MAX];
    snprintf(rel, sizeof(rel), "%s/../Resources/%s", dir, ARCH_DIR);
    if (!realpath(rel, root)) {
        fprintf(stderr, "ChopUnpack: missing %s\n", rel);
        return 1;
    }
    snprintf(fxr, sizeof(fxr), "%s/libhostfxr.dylib", root);
    snprintf(app, sizeof(app), "%s/ChopUnpack.dll", root);
    snprintf(host, sizeof(host), "%s/ChopUnpack", root);

    void *lib = dlopen(fxr, RTLD_LAZY | RTLD_LOCAL);
    if (lib) {
        hostfxr_main_startupinfo_fn run = (hostfxr_main_startupinfo_fn)dlsym(lib, "hostfxr_main_startupinfo");
        if (run) {
            return run(argc, (const char **)argv, host, root, app);
        }
    }

    /* Fallback: start the architecture's own app host as a separate image. */
    execv(host, argv);
    fprintf(stderr, "ChopUnpack: could not start %s\n", host);
    return 1;
}
