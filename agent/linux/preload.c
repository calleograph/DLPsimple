#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/prctl.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/types.h>
#include <time.h>
#include <unistd.h>

/* Transparent preloader for Linux file operation visibility. Writes JSON lines for the agent. */
static __thread int busy = 0;
static char log_path[PATH_MAX] = "/var/run/dlpsimple/preload.log";
static char filter_roots[16][PATH_MAX];
static int filter_count = 0;

static int (*real_open)(const char *, int, ...);
static int (*real_open64)(const char *, int, ...);
static int (*real_openat)(int, const char *, int, ...);
static int (*real_openat64)(int, const char *, int, ...);
static int (*real_creat)(const char *, mode_t);
static int (*real_unlink)(const char *);
static int (*real_unlinkat)(int, const char *, int);
static int (*real_rename)(const char *, const char *);
static int (*real_renameat)(int, const char *, int, const char *);

static void init_hooks(void)
{
    if (real_open)
        return;
    busy = 1;
    real_open = dlsym(RTLD_NEXT, "open");
    real_open64 = dlsym(RTLD_NEXT, "open64");
    real_openat = dlsym(RTLD_NEXT, "openat");
    real_openat64 = dlsym(RTLD_NEXT, "openat64");
    real_creat = dlsym(RTLD_NEXT, "creat");
    real_unlink = dlsym(RTLD_NEXT, "unlink");
    real_unlinkat = dlsym(RTLD_NEXT, "unlinkat");
    real_rename = dlsym(RTLD_NEXT, "rename");
    real_renameat = dlsym(RTLD_NEXT, "renameat");
    const char *configured = getenv("DLPSIMPLE_PRELOAD_LOG");
    if (configured && configured[0] == '/' && strlen(configured) < sizeof(log_path))
        snprintf(log_path, sizeof(log_path), "%s", configured);
    const char *filter = getenv("DLPSIMPLE_PRELOAD_FILTER");
    if (filter && filter[0]) {
        FILE *file = fopen(filter, "r");
        if (file) {
            while (filter_count < 16 && fgets(filter_roots[filter_count], PATH_MAX, file)) {
                size_t len = strlen(filter_roots[filter_count]);
                while (len > 1 && (filter_roots[filter_count][len - 1] == '\n' || filter_roots[filter_count][len - 1] == '\r'))
                    filter_roots[filter_count][--len] = 0;
                if (len > 1)
                    filter_count++;
            }
            fclose(file);
        }
    }
    busy = 0;
}

static int allowed_path(const char *path)
{
    if (!path || path[0] != '/')
        return 0;
    if (!strcmp(path, log_path))
        return 0;
    if (!strncmp(path, "/proc/", 6) || !strncmp(path, "/sys/", 5) || !strncmp(path, "/dev/", 5))
        return 0;
    if (!strncmp(path, "/run/dlpsimple/", 15))
        return 0;
    if (filter_count > 0) {
        for (int i = 0; i < filter_count; i++) {
            size_t len = strlen(filter_roots[i]);
            if (!strncmp(path, filter_roots[i], len) && (path[len] == 0 || path[len] == '/'))
                return 1;
        }
        return 0;
    }
    return 1;
}

static void json_escape(char *out, size_t out_size, const char *value)
{
    size_t used = 0;
    if (!value)
        value = "";
    for (const unsigned char *p = (const unsigned char *)value; *p && used + 2 < out_size; p++) {
        if (*p == '"' || *p == '\\') {
            if (used + 3 >= out_size)
                break;
            out[used++] = '\\';
            out[used++] = (char)*p;
        } else if (*p < 32 || *p == 127) {
            if (used + 7 >= out_size)
                break;
            used += (size_t)snprintf(out + used, out_size - used, "\\u%04x", *p);
        } else {
            out[used++] = (char)*p;
        }
    }
    out[used] = 0;
}

static void log_event(const char *action, const char *path, const char *old_path)
{
    if (busy || !path || !allowed_path(path))
        return;
    if (old_path && !allowed_path(old_path))
        old_path = NULL;
    busy = 1;
    char escaped_path[PATH_MAX * 2];
    char escaped_old[PATH_MAX * 2];
    char escaped_app[512];
    char app[64] = "";
    prctl(PR_GET_NAME, app, 0, 0, 0);
    app[sizeof(app) - 1] = 0;
    json_escape(escaped_path, sizeof(escaped_path), path);
    json_escape(escaped_old, sizeof(escaped_old), old_path ? old_path : "");
    json_escape(escaped_app, sizeof(escaped_app), app);
    char line[PATH_MAX * 4 + 512];
    int length;
    if (old_path)
        length = snprintf(line, sizeof(line),
            "{\"ts\":%ld,\"pid\":%d,\"uid\":%d,\"action\":\"%s\",\"path\":\"%s\",\"oldPath\":\"%s\",\"application\":\"%s\"}\n",
            (long)time(NULL), (int)getpid(), (int)getuid(), action, escaped_path, escaped_old, escaped_app);
    else
        length = snprintf(line, sizeof(line),
            "{\"ts\":%ld,\"pid\":%d,\"uid\":%d,\"action\":\"%s\",\"path\":\"%s\",\"application\":\"%s\"}\n",
            (long)time(NULL), (int)getpid(), (int)getuid(), action, escaped_path, escaped_app);
    if (length > 0 && (size_t)length < sizeof(line)) {
        int fd = (int)syscall(SYS_openat, AT_FDCWD, log_path, O_WRONLY | O_CREAT | O_APPEND | O_CLOEXEC, 0666);
        if (fd >= 0) {
            ssize_t ignored = syscall(SYS_write, fd, line, (size_t)length);
            (void)ignored;
            syscall(SYS_close, fd);
        }
    }
    busy = 0;
}

static void log_open(const char *path, int flags)
{
    if (!allowed_path(path))
        return;
    int exists = (syscall(SYS_faccessat, AT_FDCWD, path, F_OK, 0) == 0);
    if ((flags & O_CREAT) && (!exists || (flags & O_EXCL)))
        log_event("created", path, NULL);
    else if (flags & (O_WRONLY | O_RDWR | O_APPEND | O_TRUNC | O_CREAT))
        log_event("written", path, NULL);
    else
        log_event("opened", path, NULL);
}

int open(const char *path, int flags, ...)
{
    mode_t mode = 0;
    if (flags & O_CREAT) {
        va_list args;
        va_start(args, flags);
        mode = (mode_t)va_arg(args, int);
        va_end(args);
    }
    init_hooks();
    if (!real_open)
        return (int)syscall(SYS_openat, AT_FDCWD, path, flags, mode);
    log_open(path, flags);
    return real_open(path, flags, mode);
}

int open64(const char *path, int flags, ...)
{
    mode_t mode = 0;
    if (flags & O_CREAT) {
        va_list args;
        va_start(args, flags);
        mode = (mode_t)va_arg(args, int);
        va_end(args);
    }
    init_hooks();
    if (!real_open64)
        return (int)syscall(SYS_openat, AT_FDCWD, path, flags, mode);
    log_open(path, flags);
    return real_open64(path, flags, mode);
}

int openat(int dirfd, const char *path, int flags, ...)
{
    mode_t mode = 0;
    if (flags & O_CREAT) {
        va_list args;
        va_start(args, flags);
        mode = (mode_t)va_arg(args, int);
        va_end(args);
    }
    init_hooks();
    if (!real_openat)
        return (int)syscall(SYS_openat, dirfd, path, flags, mode);
    if (path && path[0] == '/')
        log_open(path, flags);
    return real_openat(dirfd, path, flags, mode);
}

int openat64(int dirfd, const char *path, int flags, ...)
{
    mode_t mode = 0;
    if (flags & O_CREAT) {
        va_list args;
        va_start(args, flags);
        mode = (mode_t)va_arg(args, int);
        va_end(args);
    }
    init_hooks();
    if (!real_openat64)
        return (int)syscall(SYS_openat, dirfd, path, flags, mode);
    if (path && path[0] == '/')
        log_open(path, flags);
    return real_openat64(dirfd, path, flags, mode);
}

int creat(const char *path, mode_t mode)
{
    init_hooks();
    log_event("created", path, NULL);
    if (!real_creat)
        return (int)syscall(SYS_openat, AT_FDCWD, path, O_CREAT | O_WRONLY | O_TRUNC, mode);
    return real_creat(path, mode);
}

int unlink(const char *path)
{
    init_hooks();
    if (!real_unlink)
        return (int)syscall(SYS_unlinkat, AT_FDCWD, path, 0);
    log_event("deleted", path, NULL);
    return real_unlink(path);
}

int unlinkat(int dirfd, const char *path, int flags)
{
    init_hooks();
    if (!real_unlinkat)
        return (int)syscall(SYS_unlinkat, dirfd, path, flags);
    if (path && path[0] == '/')
        log_event("deleted", path, NULL);
    return real_unlinkat(dirfd, path, flags);
}

int rename(const char *old_path, const char *new_path)
{
    init_hooks();
    if (!real_rename)
        return (int)syscall(SYS_renameat, AT_FDCWD, old_path, AT_FDCWD, new_path);
    log_event("renamed", new_path, old_path);
    return real_rename(old_path, new_path);
}

int renameat(int old_dirfd, const char *old_path, int new_dirfd, const char *new_path)
{
    init_hooks();
    if (!real_renameat)
        return (int)syscall(SYS_renameat, old_dirfd, old_path, new_dirfd, new_path);
    if (new_path && new_path[0] == '/')
        log_event("renamed", new_path, old_path);
    return real_renameat(old_dirfd, old_path, new_dirfd, new_path);
}
