// SPDX-License-Identifier: GPL-3.0-or-later
//
// A slow disk, for a program that does not know it is being lied to. Built and used by
// tools/latency.py; see .claude/skills/slow-disk.
//
//     gcc -shared -fPIC -O2 -o slowdisk.so slowdisk.c -ldl -lpthread
//     SLOWDISK=/some/tree LD_PRELOAD=./slowdisk.so program...
//
// Every path under $SLOWDISK costs 80 ms the first time it is looked at and the first time it is
// opened, one at a time as a disk with one head would have it. After that it costs nothing, as
// it would from the page cache.
//
// With $SLOWLOG set, each read that had to wait is written there: time, thread, kind of call and
// path. Anything logged against the main thread is the interface waiting for the disk.

#define _GNU_SOURCE
#include <dirent.h>
#include <dlfcn.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#include <stdlib.h>

#include <pthread.h>
#include <stdint.h>
static pthread_mutex_t disk = PTHREAD_MUTEX_INITIALIZER;
static uint64_t seen[1 << 18];
static void record(const char *kind, const char *path) {
    static FILE *log;
    const char *to = getenv("SLOWLOG");
    if (!log && to) log = fopen(to, "w");
    if (!log) return;
    char thread[32] = "";
    struct timespec t;
    pthread_getname_np(pthread_self(), thread, sizeof thread);
    clock_gettime(CLOCK_MONOTONIC, &t);
    fprintf(log, "%ld.%03ld\t%s%s\t%s\t%s\n", t.tv_sec, t.tv_nsec / 1000000,
            getpid() == gettid() ? "MAIN " : "", thread, kind[0] == 'd' ? "open" : "stat", path);
    fflush(log);
}
static void slow(const char *kind, const char *path) {
    const char *root = getenv("SLOWDISK");
    if (!root || !path || strncmp(path, root, strlen(root)) != 0 || path[strlen(root)] != '/') return;
    uint64_t h = 1469598103934665603ULL ^ (uint64_t)kind[0];
    for (const char *c = path; *c; c++) h = (h ^ (unsigned char)*c) * 1099511628211ULL;
    // Already read, so in the page cache: answered without the disk, as the kernel would.
    for (size_t q = h & ((1 << 18) - 1); __atomic_load_n(&seen[q], __ATOMIC_ACQUIRE); q = (q + 1) & ((1 << 18) - 1))
        if (seen[q] == h) return;
    pthread_mutex_lock(&disk);
    size_t k = h & ((1 << 18) - 1);
    while (seen[k] && seen[k] != h) k = (k + 1) & ((1 << 18) - 1);
    if (!seen[k]) { struct timespec d = {0, 80 * 1000000}; nanosleep(&d, NULL); record(kind, path + strlen(root)); __atomic_store_n(&seen[k], h, __ATOMIC_RELEASE); }
    pthread_mutex_unlock(&disk);
}
// .NET binds its P/Invokes with dlsym on libc's own handle, which never sees a preloaded symbol.
// Interposing dlsym routes those lookups to the wrappers below; everything else passes through.
static void *(*real_dlsym)(void *, const char *);
static void *next_symbol(const char *name) {
    if (!real_dlsym) {
        real_dlsym = (void *(*)(void *, const char *))dlvsym(RTLD_NEXT, "dlsym", "GLIBC_2.34");
        if (!real_dlsym) real_dlsym = (void *(*)(void *, const char *))dlvsym(RTLD_NEXT, "dlsym", "GLIBC_2.2.5");
    }
    return real_dlsym(RTLD_NEXT, name);
}
#define REAL(name, ret, ...) \
    static ret (*real_##name)(__VA_ARGS__); \
    if (!real_##name) real_##name = (ret (*)(__VA_ARGS__))next_symbol(#name)

DIR *opendir(const char *path) {
    REAL(opendir, DIR *, const char *);
    slow("d", path); DIR *d = real_opendir(path);
    return d;
}
int __xstat64(int v, const char *path, struct stat64 *b) {
    REAL(__xstat64, int, int, const char *, struct stat64 *);
    slow("s", path); int r = real___xstat64(v, path, b);
    return r;
}
int __lxstat64(int v, const char *path, struct stat64 *b) {
    REAL(__lxstat64, int, int, const char *, struct stat64 *);
    slow("s", path); int r = real___lxstat64(v, path, b);
    return r;
}
int stat64(const char *path, struct stat64 *b) {
    REAL(stat64, int, const char *, struct stat64 *);
    slow("s", path); int r = real_stat64(path, b);
    return r;
}
int lstat64(const char *path, struct stat64 *b) {
    REAL(lstat64, int, const char *, struct stat64 *);
    slow("s", path); int r = real_lstat64(path, b);
    return r;
}
int statx(int dfd, const char *path, int flags, unsigned mask, struct statx *b) {
    REAL(statx, int, int, const char *, int, unsigned, struct statx *);
    slow("s", path); int r = real_statx(dfd, path, flags, mask, b);
    return r;
}
int access(const char *path, int mode) {
    REAL(access, int, const char *, int);
    slow("s", path); int r = real_access(path, mode);
    return r;
}
int open64(const char *path, int flags, ...) {
    REAL(open64, int, const char *, int, ...);
    mode_t m = 0; if (flags & O_CREAT) { va_list a; va_start(a, flags); m = va_arg(a, mode_t); va_end(a); }
    slow("d", path); int r = real_open64(path, flags, m);
    return r;
}
int openat(int dfd, const char *path, int flags, ...) {
    REAL(openat, int, int, const char *, int, ...);
    mode_t m = 0; if (flags & O_CREAT) { va_list a; va_start(a, flags); m = va_arg(a, mode_t); va_end(a); }
    slow("d", path); int r = real_openat(dfd, path, flags, m);
    return r;
}

void *dlsym(void *handle, const char *name) {
    if (!real_dlsym) next_symbol("statx");
    if (name && handle != RTLD_NEXT && handle != RTLD_DEFAULT) {
        if (strcmp(name, "statx") == 0) return (void *)statx;
        if (strcmp(name, "opendir") == 0) return (void *)opendir;
    }
    return real_dlsym(handle, name);
}
