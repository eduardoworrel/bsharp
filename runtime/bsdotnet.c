// Starts .NET with hostfxr and forwards the fixed part of the bridge to runtime/dotnet/Bridge.cs.
#ifdef __linux__
#define _GNU_SOURCE
#endif
#include "bsdotnet.h"
#include <stdio.h>
#include <sys/stat.h>

#ifdef _WIN32
#include <windows.h>
typedef wchar_t host_char;
#define HOST(s) L##s
#define FXR "hostfxr.dll"
#define DOTNET "dotnet.exe"
#define LIST_SEPARATOR ';'
static SRWLOCK s_lock = SRWLOCK_INIT;
#define LOCK() AcquireSRWLockExclusive(&s_lock)
#define UNLOCK() ReleaseSRWLockExclusive(&s_lock)
#else
#include <dirent.h>
#include <dlfcn.h>
#include <pthread.h>
#include <unistd.h>
typedef char host_char;
#define HOST(s) s
#ifdef __APPLE__
#include <mach-o/dyld.h>
#define FXR "libhostfxr.dylib"
#else
#define FXR "libhostfxr.so"
#endif
#define DOTNET "dotnet"
#define LIST_SEPARATOR ':'
static pthread_mutex_t s_lock = PTHREAD_MUTEX_INITIALIZER;
#define LOCK() pthread_mutex_lock(&s_lock)
#define UNLOCK() pthread_mutex_unlock(&s_lock)
#endif

enum { PATH_SIZE = 4096 };

// ---- interface with Bridge.cs: both sides keep the same order ----

typedef struct {
    void* (*alloc)(int64_t);
    void (*free)(void*);
    bs_obj* (*new_object)(const bs_type*, int64_t);
    void (*drop_object)(bs_obj*);
    void (*drop_closure)(bs_fn*);
    bs_str (*type_name)(const bs_type*);
    void (*describe)(const bs_type*, void* sink);
    const bs_type* root;
    void** table;
    int64_t count;
} native_api;

static struct {
    void (*stop)(void);
    void (*version)(bs_str*);
    void (*free)(int64_t);
    int64_t (*share)(int64_t);
    int64_t (*text)(int64_t, bs_str*);
    void (*error_text)(int64_t, int32_t, bs_str*);
    int32_t (*equal)(int64_t, int64_t);
    int32_t (*same)(int64_t, int64_t);
    int32_t (*is)(int64_t, const bs_type*);
    int64_t (*to)(int64_t, const bs_type*, void*);
    int64_t (*box)(const bs_type*, void*, int64_t*);
    int64_t (*next)(int64_t, void*, bool*);
    int64_t (*dispose)(int64_t);
    int64_t (*callback)(bs_fn*);
    void (*know)(const bs_type*);
    void (*type_id)(void*, int32_t);
    void (*type_arg)(void*, const bs_type*);
} api;

static const bs_type* s_root;
static int s_hosts;
static bool s_started;

// A bound type holds the reference right after the object header.
typedef struct { bs_obj h; int64_t reference; } net_object;

static void* native_alloc(int64_t size) { return bs_alloc(size); }
static bs_obj* native_new(const bs_type* t, int64_t reference) { net_object* o = (net_object*)bs_new(t); o->reference = reference; return &o->h; }
static void native_drop(bs_obj* o) { bs_obj_drop(&o); }
static void native_drop_closure(bs_fn* f) { bs_fn_drop(&f); }
static bs_str native_name(const bs_type* t) { return (bs_str){ (char*)t->name, (int32_t)strlen(t->name), 0 }; }
// Asks DotnetObject.DescribeDotnetType, the first virtual method after the three of Object.
static void native_describe(const bs_type* t, void* sink) {
    const bs_type* b = t;
    while (b && b != s_root) b = b->base;
    if (!b) return;
    bs_obj* o = bs_new(t);
    ((void (*)(bs_obj*, void*))t->vt[3])(o, sink);
    bs_obj_drop(&o);
}

// ---- finding .NET ----

static bool is_file(const char* p) { struct stat s; return stat(p, &s) == 0 && (s.st_mode & S_IFMT) == S_IFREG; }
static void join(char* out, const char* a, const char* b) { size_t n = strlen(a); snprintf(out, PATH_SIZE, "%s%s%s", a, n && (a[n - 1] == '/' || a[n - 1] == '\\') ? "" : "/", b); }

static int64_t version_key(const char* s) {
    int a = 0, b = 0, c = 0;
    if (sscanf(s, "%d.%d.%d", &a, &b, &c) != 3) return -1;
    // A preview sorts before the release of the same number.
    return ((int64_t)a << 40 | (int64_t)b << 24 | (int64_t)c << 4) + (strchr(s, '-') ? 0 : 1);
}

/// Path of the newest hostfxr under a .NET root.
static bool find_fxr(const char* root, char* out) {
    char dir[PATH_SIZE], best[256] = "";
    int64_t top = -1;
    join(dir, root, "host/fxr");
#ifdef _WIN32
    char pattern[PATH_SIZE];
    join(pattern, dir, "*");
    WIN32_FIND_DATAA d;
    HANDLE h = FindFirstFileA(pattern, &d);
    if (h == INVALID_HANDLE_VALUE) return false;
    do { int64_t k = version_key(d.cFileName); if (k > top) { top = k; snprintf(best, sizeof best, "%s", d.cFileName); } } while (FindNextFileA(h, &d));
    FindClose(h);
#else
    DIR* d = opendir(dir);
    if (!d) return false;
    for (struct dirent* e; (e = readdir(d));) { int64_t k = version_key(e->d_name); if (k > top) { top = k; snprintf(best, sizeof best, "%s", e->d_name); } }
    closedir(d);
#endif
    if (top < 0) return false;
    char versioned[PATH_SIZE];
    join(versioned, dir, best);
    join(out, versioned, FXR);
    return is_file(out);
}

static bool find_dotnet(char* fxr) {
    // An explicit choice is final: falling back would hide a wrong path.
    const char* root = getenv("DOTNET_ROOT");
    if (root && *root) return find_fxr(root, fxr);
    char p[PATH_SIZE];
#ifdef _WIN32
    if ((root = getenv("ProgramFiles"))) { join(p, root, "dotnet"); if (find_fxr(p, fxr)) return true; }
#else
    FILE* f = fopen("/etc/dotnet/install_location", "r");
    if (f) {
        bool ok = fgets(p, sizeof p, f) != 0;
        fclose(f);
        if (ok) { p[strcspn(p, "\r\n")] = 0; if (find_fxr(p, fxr)) return true; }
    }
    static const char* const places[] = { "/usr/lib/dotnet", "/usr/share/dotnet", "/usr/local/share/dotnet", "/usr/lib64/dotnet" };
    for (size_t i = 0; i < sizeof places / sizeof *places; i++) if (find_fxr(places[i], fxr)) return true;
    if ((root = getenv("HOME"))) { join(p, root, ".dotnet"); if (find_fxr(p, fxr)) return true; }
    // The `dotnet` in PATH, through its links.
    for (const char* s = getenv("PATH"); s && *s;) {
        const char* e = strchr(s, LIST_SEPARATOR);
        size_t n = e ? (size_t)(e - s) : strlen(s);
        char dir[PATH_SIZE], real[PATH_SIZE];
        if (n && n < sizeof dir) {
            memcpy(dir, s, n); dir[n] = 0;
            join(p, dir, DOTNET);
            if (is_file(p) && realpath(p, real)) { *strrchr(real, '/') = 0; if (find_fxr(real, fxr)) return true; }
        }
        s = e ? e + 1 : 0;
    }
#endif
    return false;
}

static bool program_directory(char* out) {
#ifdef _WIN32
    DWORD n = GetModuleFileNameA(0, out, PATH_SIZE);
    if (n == 0 || n >= PATH_SIZE) return false;
    char* slash = strrchr(out, '\\');
#elif defined(__APPLE__)
    char raw[PATH_SIZE]; uint32_t n = sizeof raw;
    if (_NSGetExecutablePath(raw, &n) != 0 || !realpath(raw, out)) return false;
    char* slash = strrchr(out, '/');
#else
    ssize_t n = readlink("/proc/self/exe", out, PATH_SIZE - 1);
    if (n <= 0) return false;
    out[n] = 0;
    char* slash = strrchr(out, '/');
#endif
    if (!slash) return false;
    *slash = 0;
    return true;
}

// ---- starting ----

typedef void* host_context;
typedef int32_t (*init_fn)(const host_char*, const void*, host_context*);
typedef int32_t (*delegate_fn)(host_context, int32_t, void**);
typedef int32_t (*close_fn)(host_context);
typedef void (*error_writer)(const host_char*);
typedef error_writer (*set_error_fn)(error_writer);
#ifdef _WIN32
typedef int32_t (__stdcall *load_fn)(const host_char*, const host_char*, const host_char*, const host_char*, void*, void**);
#else
typedef int32_t (*load_fn)(const host_char*, const host_char*, const host_char*, const host_char*, void*, void**);
#endif
enum { LOAD_ASSEMBLY_AND_GET_FUNCTION = 5 };

static char s_host_error[1024];
static void on_host_error(const host_char* m) {
    size_t n = strlen(s_host_error);
#ifdef _WIN32
    snprintf(s_host_error + n, sizeof s_host_error - n, "%s%ls", n ? "\n" : "", m);
#else
    snprintf(s_host_error + n, sizeof s_host_error - n, "%s%s", n ? "\n" : "", m);
#endif
}

static void widen(host_char* out, const char* s) {
#ifdef _WIN32
    MultiByteToWideChar(CP_ACP, 0, s, -1, out, PATH_SIZE);
#else
    snprintf(out, PATH_SIZE, "%s", s);
#endif
}

static bool start(char* error, size_t size) {
    char fxr[PATH_SIZE], dir[PATH_SIZE], base[PATH_SIZE], path[PATH_SIZE];
    if (!find_dotnet(fxr)) {
        snprintf(error, size, "no .NET runtime was found; install .NET 10 or later, or set DOTNET_ROOT to its directory");
        return false;
    }
    if (!program_directory(dir)) { snprintf(error, size, "the program could not find its own directory"); return false; }
    join(base, dir, bsdn_directory);
    init_fn init; delegate_fn get_delegate; close_fn close; set_error_fn set_error;
#ifdef _WIN32
    HMODULE lib = LoadLibraryA(fxr);
#define SYMBOL(n) (void*)GetProcAddress(lib, n)
#else
    void* lib = dlopen(fxr, RTLD_LAZY | RTLD_LOCAL);
#define SYMBOL(n) dlsym(lib, n)
#endif
    if (!lib) { snprintf(error, size, "`%s` could not be loaded", fxr); return false; }
    init = SYMBOL("hostfxr_initialize_for_runtime_config");
    get_delegate = SYMBOL("hostfxr_get_runtime_delegate");
    close = SYMBOL("hostfxr_close");
    set_error = SYMBOL("hostfxr_set_error_writer");
    if (!init || !get_delegate || !close || !set_error) { snprintf(error, size, "`%s` is too old", fxr); return false; }

    host_char config[PATH_SIZE], assembly[PATH_SIZE];
    join(path, base, "bsharp.bridge.runtimeconfig.json");
    if (!is_file(path)) { snprintf(error, size, "`%s` is missing; keep the `%s` directory next to the program", path, bsdn_directory); return false; }
    widen(config, path);
    join(path, base, "bsharp.bridge.dll");
    widen(assembly, path);

    host_context context = 0;
    load_fn load = 0;
    int32_t (*entry)(const native_api*, void*) = 0;
    s_host_error[0] = 0;
    error_writer previous = set_error(on_host_error);
    int32_t code = init(config, 0, &context);
    if (code >= 0 && context) code = get_delegate(context, LOAD_ASSEMBLY_AND_GET_FUNCTION, (void**)&load);
    if (context) close(context);
    if (code >= 0 && load) code = load(assembly, HOST("BSharp.Entry, bsharp.bridge"), HOST("Start"), (const host_char*)-1, 0, (void**)&entry);
    set_error(previous);
    if (code < 0 || !entry) {
        snprintf(error, size, "the .NET runtime did not start (0x%08x)%s%s", (unsigned)code, s_host_error[0] ? ": " : "", s_host_error);
        return false;
    }
    static native_api native;
    native = (native_api){ native_alloc, bs_free, native_new, native_drop, native_drop_closure, native_name, native_describe, s_root, bsdn_table, bsdn_count };
    if (entry(&native, &api) != (int32_t)(sizeof api / sizeof(void*))) { snprintf(error, size, "the bridge in `%s` belongs to another version of B#", base); return false; }
    return true;
}

bool bsdn_start(const void* root, bs_str* message) {
    char error[2048];
    LOCK();
    if (!s_started) { s_root = root; s_started = start(error, sizeof error); }
    bool ok = s_started;
    if (ok) s_hosts++;
    UNLOCK();
    if (ok) return true;
    bs_str_drop(message);
    *message = bs_string_new(error, (int64_t)strlen(error));
    return false;
}
void bsdn_stop(void) {
    LOCK();
    bool last = --s_hosts == 0;
    UNLOCK();
    if (last) api.stop();
}

// ---- entry points ----

_Noreturn void bsdn_not_started(void) { bs_fail("a .NET value was created before the .NET runtime started; call it inside `provide (DotnetHost.Start()?)`"); }
static inline void started(void) { if (__builtin_expect(!s_started, 0)) bsdn_not_started(); }
void bsdn_flush(void) { bs_write(2, (bs_str){0}); }

bs_str bsdn_version(void) { bs_str s = {0}; api.version(&s); return s; }
void bsdn_free(int64_t r) { api.free(r); }
int64_t bsdn_share(int64_t r) { return r ? api.share(r) : 0; }
int64_t bsdn_text(int64_t r, bs_str* s) { bs_str_drop(s); return api.text(r, s); }
void bsdn_error_text(int64_t r, int32_t part, bs_str* s) { bs_str_drop(s); api.error_text(r, part, s); }
bool bsdn_equal(int64_t a, int64_t b) { started(); return api.equal(a, b) != 0; }
bool bsdn_same(int64_t a, int64_t b) { started(); return api.same(a, b) != 0; }
bool bsdn_is(int64_t r, const void* t) { started(); return api.is(r, t) != 0; }
int64_t bsdn_to(int64_t r, const void* t, void* out) { started(); return api.to(r, t, out); }
int64_t bsdn_box(const void* t, void* v, int64_t* out) { started(); return api.box(t, v, out); }
int64_t bsdn_next(int64_t r, void* out, bool* more) { return api.next(r, out, more); }
int64_t bsdn_dispose(int64_t r) { return r ? api.dispose(r) : 0; }
int64_t bsdn_callback(bs_fn* f) { started(); return api.callback(f); }
void bsdn_give(int64_t to, int64_t from, int64_t size) { memcpy((void*)(intptr_t)to, (void*)(intptr_t)from, (size_t)size); memset((void*)(intptr_t)from, 0, (size_t)size); }
void bsdn_know(const void* t) { started(); api.know(t); }
void bsdn_type_id(void* sink, int32_t id) { api.type_id(sink, id); }
void bsdn_type_arg(void* sink, const void* t) { api.type_arg(sink, t); }
