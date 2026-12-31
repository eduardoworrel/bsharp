// System services: files, clock, randomness, environment, processes and sockets, for POSIX and WASI.
// Windows is in bsio_win.c, and sockets are in bsio_net.c.
#ifndef _WIN32
#define _GNU_SOURCE
#define _DARWIN_C_SOURCE
#include "bsio_inner.h"
#include <dirent.h>
#include <fcntl.h>
#include <limits.h>
#include <poll.h>
#include <stdio.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#ifdef __wasm__
#include <sys/random.h>
#else
#include <pwd.h>
#include <pthread.h>
#include <signal.h>
#include <spawn.h>
#include <sys/random.h>
#include <sys/wait.h>
#endif
#ifdef __linux__
#include <sys/syscall.h>
#endif
#ifdef __APPLE__
#include <copyfile.h>
#include <crt_externs.h>
#include <mach-o/dyld.h>
#define environ (*_NSGetEnviron())
#else
extern char** environ;
#endif

int64_t bsio_failure(int e) {
    int k = IO_OTHER;
    switch (e) {
        case ENOENT: k = IO_NOT_FOUND; break;
        case EACCES: case EPERM: case EROFS: k = IO_DENIED; break;
        case EEXIST: k = IO_EXISTS; break;
        case ENOTDIR: k = IO_NOT_DIR; break;
        case EISDIR: k = IO_IS_DIR; break;
        case EINVAL: case ENAMETOOLONG: case ELOOP: case EDOM: case EILSEQ: case EMSGSIZE: k = IO_INVALID; break;
        case ETIMEDOUT: k = IO_TIMEOUT; break;
        case ECONNREFUSED: k = IO_REFUSED; break;
        case ECONNRESET: case ECONNABORTED: k = IO_RESET; break;
        case EADDRINUSE: k = IO_IN_USE; break;
        case EHOSTUNREACH: case ENETUNREACH: case ENETDOWN: case EADDRNOTAVAIL: k = IO_UNREACHABLE; break;
        case ENOSYS: case ENOTSUP: case EAFNOSUPPORT: case EXDEV: k = IO_UNSUPPORTED; break;
        case EPIPE: k = IO_BROKEN_PIPE; break;
        case ENOSPC: case EDQUOT: case EFBIG: k = IO_FULL; break;
        case ENOTCONN: case EBADF: k = IO_CLOSED; break;
        case EBUSY: case ETXTBSY: k = IO_BUSY; break;
        case ECANCELED: k = IO_CANCELLED; break;
#ifdef ESHUTDOWN
        case ESHUTDOWN: k = IO_CLOSED; break;
#endif
#if ENOTEMPTY != EEXIST
        case ENOTEMPTY: k = IO_NOT_EMPTY; break;
#endif
#if defined EOPNOTSUPP && EOPNOTSUPP != ENOTSUP
        case EOPNOTSUPP: k = IO_UNSUPPORTED; break;
#endif
    }
    return IO_FAIL(k, e);
}
static int64_t last(void) { return bsio_failure(errno); }

bs_str bsio_error_text(int32_t code) {
    if (!code) return (bs_str){ (char*)"", 0, 0 };
    const char* s = strerror(code);
    return bs_string_new(s, (int64_t)strlen(s));
}

int64_t bsio_wait(int64_t fd, int32_t events, int64_t deadline) {
    int r = bs_wait_fd((int)fd, events == WAIT_READ ? POLLIN : POLLOUT, deadline);
    return r == 0 ? 0 : r < 0 ? last() : r == 1 ? IO_FAIL(IO_TIMEOUT, ETIMEDOUT) : IO_FAIL(IO_CANCELLED, ECANCELED);
}

#ifdef __wasm__
// WASI has no current directory; the host tells it through PWD.
__attribute__((constructor)) static void enter_directory(void) { const char* d = getenv("PWD"); if (d && *d) (void)chdir(d); }
#endif

// ---- clock ----

int64_t bsio_wall(int32_t* nanos) {
    struct timespec t;
    clock_gettime(CLOCK_REALTIME, &t);
    *nanos = (int32_t)t.tv_nsec;
    return t.tv_sec;
}
int32_t bsio_utc_offset(int64_t at) {
#ifdef __wasm__
    (void)at; return 0;
#else
    time_t t = (time_t)at;
    struct tm l;
    tzset();
    return localtime_r(&t, &l) ? (int32_t)l.tm_gmtoff : 0;
#endif
}

// ---- randomness ----

void bsio_random(bsio_bytes b) {
    for (int64_t at = 0; at < b.len;) {
        size_t n = b.len - at > 256 ? 256 : (size_t)(b.len - at);
        if (getentropy(b.p + at, n) != 0) { if (errno == EINTR) continue; bs_fail("the system has no source of randomness"); }
        at += (int64_t)n;
    }
}

// ---- environment ----

bool bsio_env_get(bs_str name, bs_str* value) {
    size_t n = (size_t)name.len;
    if (!n || memchr(name.p, '=', n) || memchr(name.p, 0, n)) return false;
    for (char** e = environ; e && *e; e++)
        if (!strncmp(*e, name.p, n) && (*e)[n] == '=') { set_str(value, *e + n + 1, (int64_t)strlen(*e + n + 1)); return true; }
    return false;
}
bool bsio_env_at(int32_t i, bs_str* name) {
    int32_t k = 0;
    for (char** e = environ; e && *e; e++) {
        char* q = strchr(*e, '=');
        if (!q || q == *e) continue;
        if (k++ == i) { set_str(name, *e, q - *e); return true; }
    }
    return false;
}
int64_t bsio_current_directory(bs_str* out) {
    char* p = getcwd(0, 0);
    if (!p) return last();
    set_str(out, p, (int64_t)strlen(p));
    free(p);
    return 0;
}
int32_t bsio_processor_count(void) {
#ifdef __wasm__
    return 1;
#else
#ifdef __linux__
    cpu_set_t set;
    if (sched_getaffinity(0, sizeof set, &set) == 0) return CPU_COUNT(&set);
#endif
    long n = sysconf(_SC_NPROCESSORS_ONLN);
    return n > 0 ? (int32_t)n : 1;
#endif
}
int64_t bsio_executable(bs_str* out) {
#if defined __linux__
    char b[PATH_MAX];
    ssize_t n = readlink("/proc/self/exe", b, sizeof b);
    if (n < 0) return last();
    set_str(out, b, n);
    return 0;
#elif defined __APPLE__
    char b[PATH_MAX], whole[PATH_MAX];
    uint32_t n = sizeof b;
    if (_NSGetExecutablePath(b, &n) || !realpath(b, whole)) return last();
    set_str(out, whole, (int64_t)strlen(whole));
    return 0;
#else
    return IO_FAIL(IO_UNSUPPORTED, ENOSYS);
#endif
}
int64_t bsio_process_id(void) {
#ifdef __wasm__
    return 1;
#else
    return getpid();
#endif
}
// 0 Linux, 1 macOS, 2 Windows, 3 WebAssembly.
int32_t bsio_platform(void) {
#if defined __wasm__
    return 3;
#elif defined __APPLE__
    return 1;
#else
    return 0;
#endif
}
int64_t bsio_host_name(bs_str* out) {
#ifdef __wasm__
    return IO_FAIL(IO_UNSUPPORTED, ENOSYS);
#else
    char b[256];
    if (gethostname(b, sizeof b) != 0) return last();
    b[sizeof b - 1] = 0;
    set_str(out, b, (int64_t)strlen(b));
    return 0;
#endif
}
// The account's entry in the user database: name and home directory.
int64_t bsio_user(bs_str* name, bs_str* home) {
#ifdef __wasm__
    return IO_FAIL(IO_UNSUPPORTED, ENOSYS);
#else
    char b[4096];
    struct passwd p, *found = 0;
    int e = getpwuid_r(getuid(), &p, b, sizeof b, &found);
    if (!found) return bsio_failure(e ? e : ENOENT);
    set_str(name, p.pw_name, (int64_t)strlen(p.pw_name));
    set_str(home, p.pw_dir, (int64_t)strlen(p.pw_dir));
    return 0;
#endif
}

// ---- files ----

static int32_t kind_of(mode_t m) { return S_ISREG(m) ? 0 : S_ISDIR(m) ? 1 : S_ISLNK(m) ? 2 : 3; }
static void fill(bsio_stat_t* out, const struct stat* s) {
#ifdef __APPLE__
    struct timespec t = s->st_mtimespec;
#else
    struct timespec t = s->st_mtim;
#endif
    *out = (bsio_stat_t){ s->st_size, t.tv_sec, (int32_t)t.tv_nsec, kind_of(s->st_mode), (int32_t)(s->st_mode & 07777) };
}

// modes: 0 read, 1 create or replace, 2 create new, 3 append, 4 read and write
int64_t bsio_open(bs_str path, int32_t mode) {
    static const int flags[] = { O_RDONLY, O_WRONLY | O_CREAT | O_TRUNC, O_RDWR | O_CREAT | O_EXCL, O_WRONLY | O_CREAT | O_APPEND, O_RDWR | O_CREAT };
    CSTR(p, path);
    int fd;
    do fd = open(p, flags[mode] | O_CLOEXEC, 0666); while (fd < 0 && errno == EINTR);
    int64_t r = fd < 0 ? last() : fd;
    CFREE(p);
    struct stat s;
    // Opening a directory for reading succeeds on POSIX, but no read from it does.
    if (r >= 0 && fstat(fd, &s) == 0 && S_ISDIR(s.st_mode)) { close(fd); return IO_FAIL(IO_IS_DIR, EISDIR); }
    return r;
}
int64_t bsio_standard(int32_t which) { return which; }
int64_t bsio_close(int64_t fd) { return close((int)fd) != 0 && errno != EINTR ? last() : 0; }

int64_t bsio_read(int64_t fd, bsio_bytes* b, int64_t off, int64_t n) {
    SLICE(*b, off, n);
    ssize_t r;
    bs_block_enter();
    do r = read((int)fd, b->p + off, (size_t)n); while (r < 0 && errno == EINTR);
    bs_block_exit();
    return r < 0 ? last() : r;
}
int64_t bsio_write(int64_t fd, bsio_bytes b, int64_t off, int64_t n) {
    SLICE(b, off, n);
    int64_t done = 0;
    bs_block_enter();
    while (done < n) {
        ssize_t r = write((int)fd, b.p + off + done, (size_t)(n - done));
        if (r < 0) { if (errno == EINTR) continue; int64_t e = last(); bs_block_exit(); return e; }
        done += r;
    }
    bs_block_exit();
    return done;
}
int64_t bsio_seek(int64_t fd, int64_t offset, int32_t origin) {
    off_t r = lseek((int)fd, offset, origin == 0 ? SEEK_SET : origin == 1 ? SEEK_CUR : SEEK_END);
    return r < 0 ? last() : r;
}
int64_t bsio_truncate(int64_t fd, int64_t length) { return ftruncate((int)fd, length) ? last() : 0; }
int64_t bsio_sync(int64_t fd) {
#ifdef __APPLE__
    if (fcntl((int)fd, F_FULLFSYNC) == 0) return 0;
#endif
    return fsync((int)fd) ? last() : 0;
}
int64_t bsio_fstat(int64_t fd, bsio_stat_t* out) {
    struct stat s;
    if (fstat((int)fd, &s) != 0) return last();
    fill(out, &s);
    return 0;
}
// 1 when the lock was taken, 0 when someone else holds it.
int64_t bsio_lock(int64_t fd, bool exclusive, bool wait) {
#ifdef __wasm__
    return IO_FAIL(IO_UNSUPPORTED, ENOSYS);
#else
    for (int64_t pause = 1000000;; pause = pause < 50000000 ? pause * 2 : pause) {
        if (flock((int)fd, (exclusive ? LOCK_EX : LOCK_SH) | LOCK_NB) == 0) return 1;
        if (errno == EINTR) continue;
        if (errno != EWOULDBLOCK) return last();
        if (!wait) return 0;
        if (!bs_sleep(pause)) return IO_FAIL(IO_CANCELLED, ECANCELED);
    }
#endif
}
int64_t bsio_unlock(int64_t fd) {
#ifdef __wasm__
    return IO_FAIL(IO_UNSUPPORTED, ENOSYS);
#else
    return flock((int)fd, LOCK_UN) ? last() : 0;
#endif
}

int64_t bsio_stat(bs_str path, bool follow, bsio_stat_t* out) {
    CSTR(p, path);
    struct stat s;
    int64_t r = (follow ? stat(p, &s) : lstat(p, &s)) ? last() : 0;
    CFREE(p);
    if (r == 0) fill(out, &s);
    return r;
}
#define PATH_CALL(name, args, call) int64_t name args { CSTR(p, path); int64_t r = (call) ? last() : 0; CFREE(p); return r; }
PATH_CALL(bsio_mkdir, (bs_str path), mkdir(p, 0777))
PATH_CALL(bsio_rmdir, (bs_str path), rmdir(p))
PATH_CALL(bsio_unlink, (bs_str path), unlink(p))
#ifdef __wasm__
int64_t bsio_chmod(bs_str path, int32_t mode) { (void)path; (void)mode; return IO_FAIL(IO_UNSUPPORTED, ENOSYS); }
#else
PATH_CALL(bsio_chmod, (bs_str path, int32_t mode), chmod(p, (mode_t)mode))
#endif
int64_t bsio_set_modified(bs_str path, int64_t seconds, int32_t nanos) {
    CSTR(p, path);
    struct timespec t[2] = { { .tv_nsec = UTIME_OMIT }, { .tv_sec = (time_t)seconds, .tv_nsec = nanos } };
    int64_t r = utimensat(AT_FDCWD, p, t, 0) ? last() : 0;
    CFREE(p);
    return r;
}
static int64_t two(bs_str from, bs_str to, int (*f)(const char*, const char*)) {
    CSTR(a, from);
    char b_b[512];
    char* b = cstr(to, b_b, sizeof b_b);
    int64_t r = !b ? IO_FAIL(IO_INVALID, EINVAL) : f(a, b) ? last() : 0;
    CFREE(a);
    if (b) CFREE(b);
    return r;
}
int64_t bsio_rename(bs_str from, bs_str to) { return two(from, to, rename); }
int64_t bsio_symlink(bs_str target, bs_str path) { return two(target, path, symlink); }
static int copy_file(const char* from, const char* to) {
    int in = open(from, O_RDONLY | O_CLOEXEC);
    if (in < 0) return -1;
    struct stat s, t;
    int out = -1, e = 0;
    if (fstat(in, &s)) e = errno;
    else if (S_ISDIR(s.st_mode)) e = EISDIR;
    else if (stat(to, &t) == 0 && t.st_dev == s.st_dev && t.st_ino == s.st_ino) e = EINVAL; // truncating it would lose the data
    else if ((out = open(to, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, s.st_mode & 0777)) < 0) e = errno;
    char* b = e ? 0 : malloc(1 << 17);
    while (b) {
        ssize_t n = read(in, b, 1 << 17);
        if (n < 0 && errno == EINTR) continue;
        if (n < 0) e = errno;
        if (n <= 0) break;
        for (ssize_t at = 0; at < n && !e;) {
            ssize_t w = write(out, b + at, (size_t)(n - at));
            if (w >= 0) at += w; else if (errno != EINTR) e = errno;
        }
        if (e) break;
    }
    free(b);
    close(in);
    if (out >= 0 && close(out) && !e && errno != EINTR) e = errno;
    errno = e;
    return e ? -1 : 0;
}
int64_t bsio_copy(bs_str from, bs_str to) {
    bs_block_enter();
    int64_t r = two(from, to, copy_file);
    bs_block_exit();
    return r;
}
int64_t bsio_readlink(bs_str path, bs_str* out) {
    CSTR(p, path);
    char b[PATH_MAX];
    ssize_t n = readlink(p, b, sizeof b);
    int64_t r = n < 0 ? last() : 0;
    CFREE(p);
    if (r == 0) set_str(out, b, n);
    return r;
}
int64_t bsio_real_path(bs_str path, bs_str* out) {
#ifdef __wasm__
    (void)path; (void)out;
    return IO_FAIL(IO_UNSUPPORTED, ENOSYS);
#else
    CSTR(p, path);
    char* q = realpath(p, 0);
    int64_t r = q ? 0 : last();
    CFREE(p);
    if (q) { set_str(out, q, (int64_t)strlen(q)); free(q); }
    return r;
#endif
}
int64_t bsio_dir_open(bs_str path) {
    CSTR(p, path);
    DIR* d = opendir(p);
    int64_t r = d ? (int64_t)(intptr_t)d : last();
    CFREE(p);
    return r;
}
// 1 with the next entry, 0 at the end.
int64_t bsio_dir_next(int64_t dir, bs_str* name, int32_t* kind) {
    DIR* d = (DIR*)(intptr_t)dir;
    for (;;) {
        errno = 0;
        struct dirent* e = readdir(d);
        if (!e) return errno ? last() : 0;
        if (!strcmp(e->d_name, ".") || !strcmp(e->d_name, "..")) continue;
        set_str(name, e->d_name, (int64_t)strlen(e->d_name));
        struct stat s;
        switch (e->d_type) {
            case DT_REG: *kind = 0; break;
            case DT_DIR: *kind = 1; break;
            case DT_LNK: *kind = 2; break;
            case DT_UNKNOWN: *kind = fstatat(dirfd(d), e->d_name, &s, AT_SYMLINK_NOFOLLOW) ? 3 : kind_of(s.st_mode); break;
            default: *kind = 3;
        }
        return 1;
    }
}
void bsio_dir_close(int64_t dir) { closedir((DIR*)(intptr_t)dir); }

void bsio_close_socket(int64_t s) { close((int)s); }

// ---- pipes and sockets: never block outside bsio_wait ----

#ifdef __wasm__
#define NO return IO_FAIL(IO_UNSUPPORTED, ENOSYS)
int64_t bsio_spawn(bs_str file, bsio_strs args, bs_str cwd, bsio_strs env, bool inherit, int32_t in, int32_t out, int32_t err, bsio_child* child) { NO; }
int64_t bsio_wait_child(int64_t pid, int64_t deadline, int32_t* signal) { NO; }
int64_t bsio_kill(int64_t pid, bool force) { NO; }
void bsio_release_child(int64_t pid, bool force) { }
int64_t bsio_pipe_read(int64_t fd, bsio_bytes* b, int64_t off, int64_t n, int64_t deadline) { NO; }
int64_t bsio_pipe_write(int64_t fd, bsio_bytes b, int64_t off, int64_t n, int64_t deadline) { NO; }
int64_t bsio_capture(bsio_child* c, bsio_bytes input, int64_t deadline, bsio_bytes* out, bsio_bytes* err) { NO; }
int64_t bsio_resolve(bs_str host, bsio_bytes* out) { NO; }
int64_t bsio_connect(bsio_addr* a, int32_t port, int64_t deadline) { NO; }
int64_t bsio_listen(bsio_addr* a, int32_t port, int32_t backlog) { NO; }
int64_t bsio_accept(int64_t fd, int64_t deadline) { NO; }
int64_t bsio_socket_name(int64_t fd, bool peer, bsio_addr* a, int32_t* port) { NO; }
int64_t bsio_recv(int64_t fd, bsio_bytes* b, int64_t off, int64_t n, int64_t deadline) { NO; }
int64_t bsio_recv_now(int64_t fd, bsio_bytes* b, int64_t off, int64_t n) { NO; }
int64_t bsio_send_now(int64_t fd, bsio_bytes b, int64_t off, int64_t n) { NO; }
int64_t bsio_selector_new(void) { NO; }
void bsio_selector_free(int64_t h) { }
void bsio_selector_wake(int64_t h) { }
int64_t bsio_selector_watch(int64_t h, int64_t fd, int64_t key, int32_t events) { NO; }
int64_t bsio_selector_once(int64_t h, int64_t fd, int64_t key) { NO; }
int64_t bsio_selector_wait(int64_t h, void* found, int64_t deadline) { NO; }
int64_t bsio_send(int64_t fd, bsio_bytes b, int64_t off, int64_t n, int64_t deadline) { NO; }
int64_t bsio_shutdown_write(int64_t fd) { NO; }
int64_t bsio_set_option(int64_t fd, int32_t option, int32_t value) { NO; }
int64_t bsio_udp(bsio_addr* a, int32_t port) { NO; }
int64_t bsio_send_to(int64_t fd, bsio_bytes b, bsio_addr* a, int32_t port, int64_t deadline) { NO; }
int64_t bsio_recv_from(int64_t fd, bsio_bytes* b, bsio_addr* a, int32_t* port, int64_t deadline) { NO; }
#else

#define WOULD_BLOCK(e) ((e) == EAGAIN || (e) == EWOULDBLOCK)

int64_t bsio_pipe_read(int64_t fd, bsio_bytes* b, int64_t off, int64_t n, int64_t deadline) {
    SLICE(*b, off, n);
    for (;;) {
        ssize_t r = read((int)fd, b->p + off, (size_t)n);
        if (r >= 0) return r;
        if (errno == EINTR) continue;
        if (!WOULD_BLOCK(errno)) return last();
        int64_t w = bsio_wait(fd, WAIT_READ, deadline);
        if (w) return w;
    }
}
// Writing to a pipe nobody reads raises SIGPIPE; it must become an error instead of ending the program.
static ssize_t quiet_write(int fd, const void* p, size_t n) {
#ifdef F_SETNOSIGPIPE
    return write(fd, p, n);
#else
    sigset_t pipe, old, pending;
    sigemptyset(&pipe);
    sigaddset(&pipe, SIGPIPE);
    sigpending(&pending);
    bool had = sigismember(&pending, SIGPIPE);
    pthread_sigmask(SIG_BLOCK, &pipe, &old);
    ssize_t r = write(fd, p, n);
    int e = errno;
    if (r < 0 && e == EPIPE && !had) { struct timespec zero = {0}; while (sigtimedwait(&pipe, 0, &zero) < 0 && errno == EINTR) { } }
    pthread_sigmask(SIG_SETMASK, &old, 0);
    errno = e;
    return r;
#endif
}
int64_t bsio_pipe_write(int64_t fd, bsio_bytes b, int64_t off, int64_t n, int64_t deadline) {
    SLICE(b, off, n);
    int64_t done = 0;
    while (done < n) {
        ssize_t r = quiet_write((int)fd, b.p + off + done, (size_t)(n - done));
        if (r >= 0) { done += r; continue; }
        if (errno == EINTR) continue;
        if (!WOULD_BLOCK(errno)) return last();
        int64_t w = bsio_wait(fd, WAIT_WRITE, deadline);
        if (w) return w;
    }
    return done;
}

// ---- processes ----

static char** vector(bsio_strs a, bs_str first, int extra, int* count) {
    char** v = calloc((size_t)a.len + (size_t)extra + 2, sizeof(char*));
    if (!v) bs_fail("out of memory");
    int n = 0;
    if (first.p) v[n++] = strndup(first.p, (size_t)first.len);
    for (int64_t i = 0; i < a.len; i++) v[n++] = strndup(a.p[i].len ? a.p[i].p : "", (size_t)a.p[i].len);
    *count = n;
    return v;
}
static bool has_nul(bs_str s) { return s.len && memchr(s.p, 0, (size_t)s.len); }

// Streams: 0 inherit, 1 pipe, 2 discard, 3 (errors only) together with the output.
int64_t bsio_spawn(bs_str file, bsio_strs args, bs_str cwd, bsio_strs env, bool inherit, int32_t in, int32_t out, int32_t err, bsio_child* child) {
    *child = (bsio_child){ 0, -1, -1, -1 };
    if (has_nul(file) || has_nul(cwd) || !file.len) return IO_FAIL(IO_INVALID, EINVAL);
    for (int64_t i = 0; i < args.len; i++) if (has_nul(args.p[i])) return IO_FAIL(IO_INVALID, EINVAL);
    for (int64_t i = 0; i < env.len; i++) if (has_nul(env.p[i])) return IO_FAIL(IO_INVALID, EINVAL);

    int pipes[3][2] = { { -1, -1 }, { -1, -1 }, { -1, -1 } }, modes[3] = { in, out, err }, e = 0;
    posix_spawn_file_actions_t acts;
    posix_spawnattr_t attr;
    posix_spawn_file_actions_init(&acts);
    posix_spawnattr_init(&attr);
    for (int i = 0; i < 3 && !e; i++) {
        if (modes[i] == 1) {
#ifdef __linux__
            if (pipe2(pipes[i], O_CLOEXEC)) { e = errno; break; }
#else
            if (pipe(pipes[i])) { e = errno; break; }
            fcntl(pipes[i][0], F_SETFD, FD_CLOEXEC); fcntl(pipes[i][1], F_SETFD, FD_CLOEXEC);
#endif
            int theirs = pipes[i][i ? 1 : 0], ours = pipes[i][i ? 0 : 1];
            // dup2 onto itself would leave close-on-exec set.
            if (theirs == i) { int moved = fcntl(theirs, F_DUPFD_CLOEXEC, 3); close(theirs); theirs = pipes[i][i ? 1 : 0] = moved; }
            if (ours <= 2) { int moved = fcntl(ours, F_DUPFD_CLOEXEC, 3); close(ours); ours = pipes[i][i ? 0 : 1] = moved; }
            if (theirs < 0 || ours < 0) { e = EMFILE; break; }
            fcntl(ours, F_SETFL, fcntl(ours, F_GETFL) | O_NONBLOCK);
#ifdef F_SETNOSIGPIPE
            if (i == 0) fcntl(ours, F_SETNOSIGPIPE, 1);
#endif
        }
    }
    for (int i = 0; i < 3 && !e; i++) {
        if (modes[i] == 1) e = posix_spawn_file_actions_adddup2(&acts, pipes[i][i ? 1 : 0], i);
        else if (modes[i] == 2) e = posix_spawn_file_actions_addopen(&acts, i, "/dev/null", i ? O_WRONLY : O_RDONLY, 0);
        else if (modes[i] == 3) e = posix_spawn_file_actions_adddup2(&acts, 1, 2);
#ifdef __APPLE__
        else e = posix_spawn_file_actions_addinherit_np(&acts, i);
#endif
    }
    char* dir = cwd.len ? strndup(cwd.p, (size_t)cwd.len) : 0;
    if (dir && !e) {
#if defined __APPLE__ && defined __MAC_OS_X_VERSION_MIN_REQUIRED && __MAC_OS_X_VERSION_MIN_REQUIRED >= 260000
        e = posix_spawn_file_actions_addchdir(&acts, dir);
#else
        e = posix_spawn_file_actions_addchdir_np(&acts, dir);
#endif
        struct stat s;
        if (!e && stat(dir, &s)) e = errno;
        else if (!e && !S_ISDIR(s.st_mode)) e = ENOTDIR;
    }
    sigset_t none, all;
    sigemptyset(&none);
    sigfillset(&all);
    posix_spawnattr_setsigmask(&attr, &none);
    posix_spawnattr_setsigdefault(&attr, &all);
    short flags = POSIX_SPAWN_SETSIGMASK | POSIX_SPAWN_SETSIGDEF;
#ifdef POSIX_SPAWN_CLOEXEC_DEFAULT
    flags |= POSIX_SPAWN_CLOEXEC_DEFAULT;
#endif
    posix_spawnattr_setflags(&attr, flags);

    int argc, envc, base = 0;
    char** argv = vector(args, file, 0, &argc);
    if (inherit) while (environ && environ[base]) base++;
    char** envp = vector(env, (bs_str){0}, base, &envc);
    int given = envc;
    for (int i = 0; i < base; i++) {
        size_t n = strcspn(environ[i], "=");
        bool replaced = false;
        for (int j = 0; j < given && !replaced; j++) replaced = !strncmp(envp[j], environ[i], n) && (envp[j][n] == '=' || !envp[j][n]);
        if (!replaced) envp[envc++] = strdup(environ[i]);
    }
    // An entry without `=` removes the variable.
    int kept = 0;
    for (int i = 0; i < given; i++) {
        // Of two for the same variable, the last one counts.
        size_t n = strcspn(envp[i], "=");
        for (int j = i + 1; j < given; j++) if (!strncmp(envp[j], envp[i], n) && strcspn(envp[j], "=") == n) { envp[i][0] = 0; break; }
    }
    for (int i = 0; i < envc; i++) if (strchr(envp[i], '=')) envp[kept++] = envp[i]; else free(envp[i]);
    envp[kept] = 0;

    pid_t pid = 0;
    if (!e) e = posix_spawnp(&pid, argv[0], &acts, &attr, argv, envp);
    for (int i = 0; i < argc; i++) free(argv[i]);
    for (int i = 0; i < kept; i++) free(envp[i]);
    free(argv); free(envp); free(dir);
    posix_spawn_file_actions_destroy(&acts);
    posix_spawnattr_destroy(&attr);
    for (int i = 0; i < 3; i++) {
        int theirs = pipes[i][i ? 1 : 0], ours = pipes[i][i ? 0 : 1];
        if (theirs >= 0) close(theirs);
        if (ours >= 0 && e) close(ours);
    }
    if (e) return bsio_failure(e);
    *child = (bsio_child){ pid, pipes[0][1], pipes[1][0], pipes[2][0] };
    return 0;
}

// Exit code of the child; a child ended by a signal gives 128 + signal and its number.
int64_t bsio_wait_child(int64_t pid, int64_t deadline, int32_t* sig) {
    int fd = -1;
#if defined __linux__ && defined SYS_pidfd_open
    fd = (int)syscall(SYS_pidfd_open, (pid_t)pid, 0);
#endif
    int64_t result, pause = 500000;
    for (;;) {
        int st;
        pid_t r = waitpid((pid_t)pid, &st, WNOHANG);
        if (r < 0 && errno == EINTR) continue;
        if (r < 0) { result = last(); break; }
        if (r > 0) {
            *sig = WIFSIGNALED(st) ? WTERMSIG(st) : 0;
            result = *sig ? 128 + *sig : WEXITSTATUS(st);
            break;
        }
        if (fd >= 0) { if ((result = bsio_wait(fd, WAIT_READ, deadline))) break; continue; }
        int64_t left = deadline == INT64_MAX ? pause : deadline - bs_now();
        if (left <= 0) { result = IO_FAIL(IO_TIMEOUT, ETIMEDOUT); break; }
        if (!bs_sleep(left < pause ? left : pause)) { result = IO_FAIL(IO_CANCELLED, ECANCELED); break; }
        if (pause < 20000000) pause *= 2;
    }
    if (fd >= 0) close(fd);
    return result;
}
// A child nobody waits for: killed and collected, or left to live (init collects it after this program ends).
void bsio_release_child(int64_t pid, bool force) {
    if (force) kill((pid_t)pid, SIGKILL);
    while (waitpid((pid_t)pid, 0, force ? 0 : WNOHANG) < 0 && errno == EINTR) { }
}
int64_t bsio_kill(int64_t pid, bool force) { return kill((pid_t)pid, force ? SIGKILL : SIGTERM) ? last() : 0; }

// Feeds the input and collects both outputs at the same time, so that no side waits for the other.
int64_t bsio_capture(bsio_child* c, bsio_bytes input, int64_t deadline, bsio_bytes* out, bsio_bytes* err) {
    bs_sbuf b[2] = {0};
    int64_t at = 0, result = 0;
    char chunk[1 << 14];
    if (c->in >= 0 && input.len == 0) { close((int)c->in); c->in = -1; }
    while (c->in >= 0 || c->out >= 0 || c->err >= 0) {
        bool moved = false;
        if (c->in >= 0) {
            ssize_t w = quiet_write((int)c->in, input.p + at, (size_t)(input.len - at));
            if (w > 0) { at += w; moved = true; }
            // The child may stop reading early; that is its choice and not an error.
            if (at == input.len || (w < 0 && !WOULD_BLOCK(errno) && errno != EINTR)) { close((int)c->in); c->in = -1; moved = true; }
        }
        int64_t* fds[2] = { &c->out, &c->err };
        for (int i = 0; i < 2; i++) {
            if (*fds[i] < 0) continue;
            ssize_t r = read((int)*fds[i], chunk, sizeof chunk);
            if (r > 0) { bs_buf_add(&b[i], chunk, r); moved = true; }
            else if (r == 0 || (!WOULD_BLOCK(errno) && errno != EINTR)) { close((int)*fds[i]); *fds[i] = -1; moved = true; }
        }
        if (moved) continue;
        // One stream: wait on it. Several: poll them together in short steps so that cancellation is seen.
        struct pollfd p[3];
        nfds_t n = 0;
        if (c->in >= 0) p[n++] = (struct pollfd){ (int)c->in, POLLOUT, 0 };
        for (int i = 0; i < 2; i++) if (*fds[i] >= 0) p[n++] = (struct pollfd){ (int)*fds[i], POLLIN, 0 };
        if (n == 1) { if ((result = bsio_wait(p[0].fd, p[0].events == POLLIN ? WAIT_READ : WAIT_WRITE, deadline))) break; continue; }
        bs_block_enter();
        poll(p, n, 50);
        bs_block_exit();
        if (bs_cancelled()) { result = IO_FAIL(IO_CANCELLED, ECANCELED); break; }
        if (deadline != INT64_MAX && bs_now() >= deadline) { result = IO_FAIL(IO_TIMEOUT, ETIMEDOUT); break; }
    }
    bs_free(out->p);
    bs_free(err->p);
    // A null pointer would be a null array.
    *out = (bsio_bytes){ b[0].p ? (uint8_t*)b[0].p : bs_array(0, 1), b[0].len };
    *err = (bsio_bytes){ b[1].p ? (uint8_t*)b[1].p : bs_array(0, 1), b[1].len };
    return result;
}
#endif
#endif
