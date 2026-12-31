// B# runtime implementation: memory, text, objects and process start/stop.
#ifdef __SSE2__
#include <emmintrin.h>
#endif
#include "bsrt.h"
#include "bswin.h"
#include <errno.h>
#ifdef __GLIBC__
#include <malloc.h>
#endif
#include <inttypes.h>
#include <limits.h>
#include <stdio.h>
#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#include <shellapi.h>
#else
#ifndef __wasm__
#include <signal.h>
#include <sys/mman.h>
#include <sys/resource.h>
#endif
#include <unistd.h>
#endif
#if defined __wasm__ || defined __SANITIZE_ADDRESS__
#define NO_FAULTS
#elif defined __has_feature
#if __has_feature(address_sanitizer) || __has_feature(thread_sanitizer) || __has_feature(memory_sanitizer)
#define NO_FAULTS
#endif
#endif

static int s_argc;
static char** s_argv;

// ---- failure ----

static void flush_out(void);
void (*bs_failure_hook)(const char* message, int len, bool runtime);

// Runs when the program ends by any path the runtime controls, before the last message.
static void (*s_at_exit[8])(void);
static int s_at_exit_count;
void bs_at_exit(void (*f)(void)) {
    for (int i = 0; i < s_at_exit_count; i++) if (s_at_exit[i] == f) return;
    if (s_at_exit_count < 8) s_at_exit[s_at_exit_count++] = f;
}
static void run_at_exit(void) { while (s_at_exit_count > 0) s_at_exit[--s_at_exit_count](); }

_Noreturn static void die(const char* kind, const char* p, int len, bool runtime) {
    flush_out();
    if (bs_failure_hook) bs_failure_hook(p, len, runtime);
    run_at_exit();
    fprintf(stderr, "%s: %.*s\n", kind, len, p);
    fflush(stderr);
    if (getenv("BSHARP_ABORT")) abort();
    _Exit(101);
}
_Noreturn void bs_panic(bs_str m) { die("panic", m.p ? m.p : "", m.len, false); }
_Noreturn void bs_fail(const char* m) { die("panic", m, (int)strlen(m), true); }
_Noreturn void bs_overflow(void) { bs_fail("arithmetic overflow"); }
_Noreturn void bs_div_zero(void) { bs_fail("division by zero"); }
_Noreturn void bs_no_match(void) { bs_fail("no pattern matched the value"); }
_Noreturn void bs_unhandled(bs_str e) { die("unhandled error", e.p ? e.p : "", e.len, false); }
_Noreturn void bs_index_fail(int64_t i, int64_t n) {
    char b[96];
    snprintf(b, sizeof b, "index %" PRId64 " is out of range for length %" PRId64, i, n);
    bs_fail(b);
}

// The compiler finds what may be missing, except where the program says `!` or foreign code is involved. What is left ends
// here with a message, and so does a recursion without end.
static void fault(uintptr_t at, uintptr_t stack_top, uintptr_t stack_size) {
    if (at < 1 << 16) bs_fail("a value that is missing was used");
    if (at < stack_top && stack_top - at <= stack_size + (1 << 16)) bs_fail("the program called itself too many times: the stack is full");
}
#ifdef NO_FAULTS
void bs_guard_thread(int64_t stack_size) { (void)stack_size; (void)fault; }
#elif defined _WIN32
static _Thread_local uintptr_t t_top, t_size;
// Asked from the system, because the C library would write zeros over a variable of this size when each thread starts.
enum { FAULT_STACK = 64 << 10 };
static _Thread_local char* t_stack;
static void stack_is_full(void) { fault(t_top - 1, t_top, t_size); }
static LONG CALLBACK on_fault(EXCEPTION_POINTERS* e) {
    EXCEPTION_RECORD* r = e->ExceptionRecord;
    if (r->ExceptionCode == EXCEPTION_STACK_OVERFLOW && t_stack) {
        // Too little is left here to print a message, so the thread goes on in a function with a stack of its own, aligned as after a call.
        e->ContextRecord->Rsp = (DWORD64)(t_stack + FAULT_STACK - 40);
        e->ContextRecord->Rip = (DWORD64)stack_is_full;
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    if (r->ExceptionCode == EXCEPTION_ACCESS_VIOLATION) fault((uintptr_t)r->ExceptionInformation[1], t_top, t_size);
    return EXCEPTION_CONTINUE_SEARCH;
}
void bs_guard_thread(int64_t stack_size) {
    static bool installed;
    char here;
    t_top = (uintptr_t)&here;
    t_size = (uintptr_t)stack_size;
    if (!t_stack) t_stack = VirtualAlloc(0, FAULT_STACK, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (!installed) { installed = true; AddVectoredExceptionHandler(1, on_fault); }
}
#else
static _Thread_local uintptr_t t_top, t_size;
// Asked from the system, because the C library would write zeros over a variable of this size when each thread starts.
enum { FAULT_STACK = 64 << 10 };
static void on_fault(int sig, siginfo_t* info, void* context) {
    (void)context;
    signal(sig, SIG_DFL);
    if (info->si_code > 0) fault((uintptr_t)info->si_addr, t_top, t_size);
    raise(sig);
}
void bs_guard_thread(int64_t stack_size) {
    static bool installed;
    char here;
    if (!stack_size) {
        struct rlimit l;
        stack_size = getrlimit(RLIMIT_STACK, &l) == 0 && l.rlim_cur != RLIM_INFINITY ? (int64_t)l.rlim_cur : (int64_t)1 << 30;
    }
    t_top = (uintptr_t)&here;
    t_size = (uintptr_t)stack_size;
    void* own = mmap(0, FAULT_STACK, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON, -1, 0);
    stack_t s = { .ss_sp = own, .ss_size = FAULT_STACK };
    if (own != MAP_FAILED) sigaltstack(&s, 0);
    if (installed) return;
    installed = true;
    struct sigaction a = { .sa_sigaction = on_fault, .sa_flags = SA_SIGINFO | SA_ONSTACK };
    sigaction(SIGSEGV, &a, 0);
    sigaction(SIGBUS, &a, 0);
}
#endif
void bs_slice_fail(int64_t start, int64_t count, int64_t len) {
    char b[120];
    snprintf(b, sizeof b, "the range of %" PRId64 " items from %" PRId64 " is outside a length of %" PRId64, count, start, len);
    bs_fail(b);
}

// ---- memory ----

#ifdef BS_COUNT
static _Atomic int64_t s_live;
#define COUNT(n) (s_live += (n))
#else
#define COUNT(n) ((void)0)
#endif

// Small blocks in optimised native programs come from here: spans of 64 KB, each cut into blocks of one size, inside one
// reserved range of addresses. Freed blocks go to a list of the thread that frees them. A full list is set aside, and when there
// is another one already, that one goes to a common list, without anyone walking through its blocks. New blocks come from the span in
// pieces: small at first, since a program may have a thread for each connection, and twice as large each time. Other builds use malloc, so that the sanitizers, the profiler and the leak count see everything.
#if defined __has_feature
#if __has_feature(address_sanitizer) || __has_feature(thread_sanitizer)
#define SANITIZED 1
#endif
#endif
#if defined NDEBUG && !defined malloc && !defined __wasm__ && !defined SANITIZED && UINTPTR_MAX > UINT32_MAX
#define SMALL_BLOCKS 1
#ifdef _WIN32
#include <windows.h>
#else
#include <sys/mman.h>
#endif
enum { SMALL_MAX = 512, CLASSES = SMALL_MAX / 8 + 1, SPAN = 64 << 10, SPANS = 1 << 20 };
typedef struct block { struct block *next, *batch; } block;
typedef struct { block* free; char *at, *end; uint32_t count; uint32_t piece; block* spare; } cache; // spare: a full batch, or nothing
static _Thread_local cache t_cache[CLASSES];
#define NOWHERE ((char*)(1ull << 62)) // no pointer is in a range that starts here, null included
static char* s_range = NOWHERE;     // SPANS spans
static bool s_reserved;
static uint32_t s_spans;
static uint8_t s_span_class[SPANS];
static block* s_shared[CLASSES];    // batches of free blocks
static struct { char *at, *end; } s_open[CLASSES]; // what is left of the newest span
static bool s_memory_lock;

static void lock_memory(void) { while (__atomic_test_and_set(&s_memory_lock, __ATOMIC_ACQUIRE)) { } }
static void unlock_memory(void) { __atomic_clear(&s_memory_lock, __ATOMIC_RELEASE); }
// Sizes are multiples of 8, which is enough: a type aligned to 16 has a size that is a multiple of 16, and so do its blocks.
static inline uint32_t class_of(size_t size) { return size <= 16 ? 2 : (uint32_t)(size + 7) / 8; }
static inline uint32_t batch_size(uint32_t c) { return 4096 / c; } // 32 KB

static bool is_small(const void* p) { return (uintptr_t)p - (uintptr_t)s_range < (uintptr_t)SPANS * SPAN; }

static __attribute__((noinline)) void* refill(uint32_t c) {
    cache* h = &t_cache[c];
    if (h->spare) { block* own = h->spare; h->spare = 0; h->free = own->next; h->count = batch_size(c) - 1; return own; }
    lock_memory();
    block* b = s_shared[c];
    if (b) s_shared[c] = b->batch;
    else if (!s_reserved) {
        s_reserved = true;
#ifdef _WIN32
        char* r = VirtualAlloc(0, (size_t)SPANS * SPAN, MEM_RESERVE, PAGE_READWRITE);
        if (r) s_range = r;
#else
        int flags = MAP_PRIVATE | MAP_ANON;
#ifdef MAP_NORESERVE
        flags |= MAP_NORESERVE;
#endif
        char* r = mmap(0, (size_t)SPANS * SPAN, PROT_READ | PROT_WRITE, flags, -1, 0);
        if (r != MAP_FAILED) s_range = r;
#endif
    }
    size_t size = c * 8;
    char *p = 0, *end = 0;
    if (!b) {
        if (s_open[c].at == s_open[c].end && s_range != NOWHERE && s_spans < SPANS) {
            char* q = s_range + (size_t)s_spans * SPAN;
#ifdef _WIN32
            if (!VirtualAlloc(q, SPAN, MEM_COMMIT, PAGE_READWRITE)) { unlock_memory(); return 0; }
#endif
            s_span_class[s_spans++] = (uint8_t)c;
            s_open[c].at = q; s_open[c].end = q + SPAN - SPAN % size;
        }
        p = s_open[c].at;
        size_t left = (size_t)(s_open[c].end - p), want = (h->piece ? h->piece : 8) * size;
        end = p + (want < left ? want : left);
        s_open[c].at = end;
        h->piece = want < SPAN ? (h->piece ? h->piece : 8) * 2 : h->piece;
    }
    unlock_memory();
    if (b) { h->free = b->next; h->count = batch_size(c) - 1; return b; }
    if (p == end) return malloc(size); // outside the range, so `free` takes it
    h->at = p + size; h->end = end;
    return p;
}
static inline void* small_alloc(uint32_t c) {
    cache* h = &t_cache[c];
    block* b = h->free;
    if (b) { h->free = b->next; h->count--; return b; }
    if (h->at != h->end && !h->spare) { char* p = h->at; h->at = p + c * 8; return p; }
    return refill(c);
}
static __attribute__((noinline)) void set_aside(uint32_t c) {
    cache* h = &t_cache[c];
    block* full = h->spare;
    h->spare = h->free; h->free = 0; h->count = 0;
    if (!full) return;
    lock_memory();
    full->batch = s_shared[c]; s_shared[c] = full;
    unlock_memory();
}
static inline void small_put(void* p, uint32_t c) {
    cache* h = &t_cache[c];
    ((block*)p)->next = h->free; h->free = p;
    if (++h->count == batch_size(c)) set_aside(c);
}
static inline void small_free(void* p) { small_put(p, s_span_class[((uintptr_t)p - (uintptr_t)s_range) / SPAN]); }
#endif

void* bs_alloc_raw(int64_t size) {
    if (size < 0) bs_fail("negative allocation size");
#ifdef SMALL_BLOCKS
    void* p = size <= SMALL_MAX ? small_alloc(class_of(size)) : malloc((size_t)size);
#else
    void* p = malloc(size ? (size_t)size : 1);
#endif
    if (!p) bs_fail("out of memory");
    COUNT(1);
    return p;
}
void* bs_alloc(int64_t size) {
#ifdef SMALL_BLOCKS
    if (size >= 0 && size <= SMALL_MAX) {
        uint32_t c = class_of(size);
        void* q = small_alloc(c);
        if (!q) bs_fail("out of memory");
        return memset(q, 0, c * 8);
    }
#endif
    if (size < 0) bs_fail("negative allocation size");
    void* p = calloc(1, size ? (size_t)size : 1);
    if (!p) bs_fail("out of memory");
    COUNT(1);
    return p;
}
void* bs_realloc(void* p, int64_t size) {
    if (!p) return bs_alloc_raw(size);
#ifdef SMALL_BLOCKS
    if (is_small(p)) {
        int64_t room = s_span_class[((uintptr_t)p - (uintptr_t)s_range) / SPAN] * 8;
        if (size <= room && size * 4 >= room) return p;
        void* r = bs_alloc_raw(size);
        memcpy(r, p, (size_t)(size < room ? size : room));
        small_free(p);
        return r;
    }
#endif
    void* q = realloc(p, size > 0 ? (size_t)size : 1);
    if (!q) bs_fail("out of memory");
    return q;
}
void bs_free_sized(void* p, size_t size) {
#ifdef SMALL_BLOCKS
    if (size <= SMALL_MAX && is_small(p)) { small_put(p, class_of(size)); return; }
#else
    (void)size;
#endif
    COUNT(-1);
    free(p);
}
void bs_free(void* p) {
#ifdef SMALL_BLOCKS
    if (is_small(p)) { small_free(p); return; }
#endif
    if (p) { COUNT(-1); free(p); }
}
void* bs_array(int64_t count, size_t size) {
    int64_t total;
    if (count < 0) bs_fail("negative array length");
    if (__builtin_mul_overflow(count, (int64_t)size, &total)) bs_fail("out of memory");
    return bs_alloc(total);
}

// ---- objects ----

static const bs_itable* find_itable(const bs_type* t, const bs_type* iface) {
    for (; t; t = t->base)
        for (int32_t i = 0; i < t->iface_count; i++)
            if (t->ifaces[i].iface == iface) return &t->ifaces[i];
    return 0;
}
bool bs_is(bs_obj* o, const bs_type* t) {
    if (!o) return false;
    for (const bs_type* b = o->type; b; b = b->base) if (b == t) return true;
    return find_itable(o->type, t) != 0;
}
#if !defined(_WIN32) && !defined(__wasm__)
_Thread_local bs_known_itab bs_itabs[64];
#endif
void** bs_find_itab(const bs_type* type, const bs_type* iface) {
    const bs_itable* t = find_itable(type, iface);
    if (!t) bs_fail("interface not implemented");
#if !defined(_WIN32) && !defined(__wasm__)
    bs_itabs[((uintptr_t)type >> 4 ^ (uintptr_t)iface >> 5) & 63] = (bs_known_itab){ type, iface, t->methods };
#endif
    return t->methods;
}
bs_obj* bs_cast(bs_obj* o, const bs_type* t) {
    if (o && !bs_is(o, t)) {
        char b[256];
        snprintf(b, sizeof b, "cannot cast `%s` to `%s`", o->type->name, t->name);
        bs_fail(b);
    }
    return o;
}
bs_str bs_obj_show(bs_obj* o) {
    if (!o) return (bs_str){ (char*)"", 0, 0 };
    for (const bs_type* t = o->type; t; t = t->base) if (t->vt[0]) return ((bs_str(*)(bs_obj*))t->vt[0])(o);
    return bs_type_name(o);
}
bs_str bs_type_name(bs_obj* o) { return (bs_str){ (char*)o->type->name, (int32_t)strlen(o->type->name), 0 }; }

// ---- text ----

static int32_t chars(bs_str s);

static bs_str owned(char* p, int64_t len) {
    if (len > INT32_MAX) bs_fail("string too long");
    return (bs_str){ p, (int32_t)len, (int32_t)(len ? len : 1) };
}
// Most texts are short: up to 32 bytes, two copies that may overlap are faster than a call.
static inline void copy_bytes(char* to, const char* p, size_t n) {
    if (n > 32) memcpy(to, p, n);
    else if (n >= 16) { char a[16], b[16]; memcpy(a, p, 16); memcpy(b, p + n - 16, 16); memcpy(to, a, 16); memcpy(to + n - 16, b, 16); }
    else if (n >= 8) { uint64_t a, b; memcpy(&a, p, 8); memcpy(&b, p + n - 8, 8); memcpy(to, &a, 8); memcpy(to + n - 8, &b, 8); }
    else if (n >= 4) { uint32_t a, b; memcpy(&a, p, 4); memcpy(&b, p + n - 4, 4); memcpy(to, &a, 4); memcpy(to + n - 4, &b, 4); }
    else if (n) { char a = p[0], b = p[n / 2], c = p[n - 1]; to[0] = a; to[n / 2] = b; to[n - 1] = c; }
}
bs_str bs_string_new(const char* p, int64_t len) {
    if (len == 0) return (bs_str){ (char*)"", 0, 0 };
    char* q = bs_alloc_raw(len);
    copy_bytes(q, p, (size_t)len);
    return owned(q, len);
}
bs_str bs_string_clone(bs_str s) { return s.p ? bs_string_new(s.p, s.len) : s; }
static inline uint64_t read8(const char* p) { uint64_t w; memcpy(&w, p, 8); return w; }
static inline uint64_t read4(const char* p) { uint32_t w; memcpy(&w, p, 4); return w; }
static inline uint64_t fold(uint64_t a, uint64_t b) { __uint128_t r = (__uint128_t)a * b; return (uint64_t)r ^ (uint64_t)(r >> 64); }
uint64_t bs_bytes_hash(const void* bytes, int64_t n) {
    const uint64_t k1 = 0x9fb21c651e98df25ull, k2 = 0xa0761d6478bd642full;
    uint64_t a = 0, b = 0, h = k2 ^ (uint64_t)n;
    const char* p = bytes;
    for (; n > 16; n -= 16, p += 16) h = fold(read8(p) ^ k1, read8(p + 8) ^ h);
    // The last 1 to 16 bytes are read in two halves, which may overlap, so that few lengths take different paths.
    if (n >= 8) { a = read8(p); b = read8(p + n - 8); }
    else if (n >= 4) { a = read4(p); b = read4(p + n - 4); }
    else if (n > 0) a = (uint64_t)(uint8_t)p[0] << 16 | (uint64_t)(uint8_t)p[n / 2] << 8 | (uint8_t)p[n - 1];
    return fold(fold(a ^ k1, b ^ h), k2);
}
uint64_t bs_string_hash(bs_str s) { return bs_bytes_hash(s.p, s.len); }
// The high bit of the bytes under 32, and of each `"` and `\\`; maybe also of some after the first of them.
static inline uint64_t escapes(uint64_t w) {
    const uint64_t ones = 0x0101010101010101ull;
    uint64_t quote = w ^ ones * '"', slash = w ^ ones * '\\';
    return ((w - ones * 32) & ~w | (quote - ones) & ~quote | (slash - ones) & ~slash) & ones << 7;
}
#ifdef __SSE2__
/// One bit for each of the 16 bytes that needs an escape.
static inline uint32_t escapes16(__m128i w) {
    __m128i control = _mm_cmpeq_epi8(_mm_max_epu8(w, _mm_set1_epi8(31)), _mm_set1_epi8(31));
    __m128i mark = _mm_or_si128(_mm_cmpeq_epi8(w, _mm_set1_epi8('"')), _mm_cmpeq_epi8(w, _mm_set1_epi8('\\')));
    return (uint32_t)_mm_movemask_epi8(_mm_or_si128(control, mark));
}
#endif
static inline bool is_plain(const char* p, int32_t n) {
    if (n >= 8) {
        for (int32_t i = 0; i + 8 < n; i += 8) if (escapes(read8(p + i))) return false;
        return !escapes(read8(p + n - 8));
    }
    if (n >= 4) return !escapes(read4(p) | read4(p + n - 4) << 32);
    for (int32_t i = 0; i < n; i++) if ((uint8_t)p[i] < 32 || p[i] == '"' || p[i] == '\\') return false;
    return true;
}
int32_t bs_plain_end(bs_str s, int32_t start) {
    int32_t i = start;
#ifdef __SSE2__
    for (; i + 16 <= s.len; i += 16) {
        uint32_t found = escapes16(_mm_loadu_si128((const __m128i*)(s.p + i)));
        if (found) return i + __builtin_ctz(found);
    }
#endif
    for (; i + 8 <= s.len; i += 8) {
        uint64_t found = escapes(read8(s.p + i));
        // A borrow can only mark bytes after the first one found, which in memory order is the lowest.
        if (found) return i + (__builtin_ctzll(found) >> 3);
    }
    while (i < s.len && (uint8_t)s.p[i] >= 32 && s.p[i] != '"' && s.p[i] != '\\') i++;
    return i;
}
/// The end of a quoted text that is exactly `wanted`, written without escapes, starting at its first quote. -1 when it is something else.
int32_t bs_quoted_end(bs_str s, int32_t start, bs_str wanted) {
    int64_t end = (int64_t)start + 1 + wanted.len;
    if (end >= s.len || s.p[start] != '"' || s.p[end] != '"' || !bs_same_bytes(s.p + start + 1, wanted.p, (size_t)wanted.len)) return -1;
    return is_plain(wanted.p, wanted.len) ? (int32_t)end + 1 : -1;
}
int32_t bs_string_compare(bs_str a, bs_str b) {
    int32_t n = a.len < b.len ? a.len : b.len;
    int c = n ? memcmp(a.p, b.p, (size_t)n) : 0;
    return c < 0 ? -1 : c > 0 ? 1 : (a.len > b.len) - (a.len < b.len);
}
bs_str bs_concat(int32_t n, const bs_str* s) {
    int64_t len = 0;
    for (int32_t i = 0; i < n; i++) len += s[i].len;
    if (len == 0) return (bs_str){ (char*)"", 0, 0 };
    if (len > INT32_MAX) bs_fail("string too long");
    char* p = bs_alloc_raw(len), *q = p;
    for (int32_t i = 0; i < n; i++) if (s[i].len) { memcpy(q, s[i].p, (size_t)s[i].len); q += s[i].len; }
    return owned(p, len);
}
bs_str bs_string_concat(bs_str a, bs_str b) { return bs_concat(2, (bs_str[]){ a, b }); }
bs_str bs_string_slice(bs_str s, int32_t start, int32_t len) {
    if (start < 0 || len < 0 || (int64_t)start + len > s.len) bs_index_fail((int64_t)start + len, s.len);
    return (bs_str){ s.p + start, len, 0 };
}
int32_t bs_string_index_of(bs_str s, bs_str v, int32_t start) {
    if (start < 0 || start > s.len) bs_index_fail(start, s.len);
    if (v.len == 0) return start;
    const char* p = s.p + start, *end = s.p + s.len - v.len + 1;
    while (p < end && (p = memchr(p, v.p[0], (size_t)(end - p)))) {
        if (v.len == 1 || memcmp(p, v.p, (size_t)v.len) == 0) return (int32_t)(p - s.p);
        p++;
    }
    return -1;
}
/// Which of the 64 bytes from `start` on are the first byte of `value`: the lowest bit is the first of them.
uint64_t bs_string_marks(bs_str s, int32_t start, bs_str value) {
    const uint64_t ones = 0x0101010101010101ull, low = ~(ones << 7);
    const char* p = s.p + start;
    int32_t left = s.len - start;
    uint64_t marks = 0;
#ifdef __SSE2__
    if (left >= 64) {
        __m128i wanted = _mm_set1_epi8(value.p[0]);
        for (int32_t i = 0; i < 64; i += 16) marks |= (uint64_t)(uint32_t)_mm_movemask_epi8(_mm_cmpeq_epi8(_mm_loadu_si128((const __m128i*)(p + i)), wanted)) << i;
        return marks;
    }
#endif
    int32_t i = 0, n = left < 64 ? left : 64;
    for (; i + 8 <= n; i += 8) {
        uint64_t w = read8(p + i) ^ ones * (uint8_t)value.p[0];
        uint64_t zero = ~((w & low) + low | w | low); // the high bit of each byte that is zero, and nothing else
        marks |= ((zero >> 7) * 0x0102040810204080ull >> 56) << i;
    }
    for (; i < n; i++) marks |= (uint64_t)(p[i] == value.p[0]) << i;
    return marks;
}
int32_t bs_string_last_index_of(bs_str s, bs_str v) {
    for (int32_t i = s.len - v.len; i >= 0; i--) if (v.len == 0 || memcmp(s.p + i, v.p, (size_t)v.len) == 0) return i;
    return -1;
}
int32_t bs_string_char_count(bs_str s) { return chars(s); }
// Position of the first byte that is not part of valid UTF-8, or -1.
int32_t bs_utf8_error(const uint8_t* p, int32_t len) {
    for (int32_t i = 0; i < len;) {
        uint32_t c;
        if (p[i] < 0x80) { i++; continue; }
        int32_t next = bs_string_decode((bs_str){ (char*)p, len, 0 }, i, &c);
        bool literal = next - i == 3 && p[i] == 0xef && p[i + 1] == 0xbf && p[i + 2] == 0xbd;
        if (c == 0xfffd && !literal) return i;
        if ((next - i == 3 && (c < 0x800 || (c >= 0xd800 && c < 0xe000))) || (next - i == 4 && (c < 0x10000 || c > 0x10ffff))) return i;
        i = next;
    }
    return -1;
}
int32_t bs_string_decode(bs_str s, int32_t at, uint32_t* out) {
    const uint8_t* p = (const uint8_t*)s.p + at;
    int32_t left = s.len - at;
    uint32_t c = p[0];
    int n = c < 0x80 ? 1 : c >= 0xf0 && c < 0xf5 ? 4 : c >= 0xe0 ? 3 : c >= 0xc2 && c < 0xe0 ? 2 : 0;
    if (n == 1) { *out = c; return at + 1; }
    if (n == 0 || c >= 0xf5 || n > left) { *out = 0xfffd; return at + 1; }
    c &= 0x7fu >> n;
    for (int i = 1; i < n; i++) {
        if ((p[i] & 0xc0) != 0x80) { *out = 0xfffd; return at + 1; }
        c = c << 6 | (p[i] & 0x3f);
    }
    *out = c;
    return at + n;
}
static int encode(uint32_t c, char* b) {
    if (c < 0x80) { b[0] = (char)c; return 1; }
    if (c < 0x800) { b[0] = (char)(0xc0 | c >> 6); b[1] = (char)(0x80 | (c & 0x3f)); return 2; }
    if (c < 0x10000) { b[0] = (char)(0xe0 | c >> 12); b[1] = (char)(0x80 | (c >> 6 & 0x3f)); b[2] = (char)(0x80 | (c & 0x3f)); return 3; }
    b[0] = (char)(0xf0 | c >> 18); b[1] = (char)(0x80 | (c >> 12 & 0x3f)); b[2] = (char)(0x80 | (c >> 6 & 0x3f)); b[3] = (char)(0x80 | (c & 0x3f));
    return 4;
}
bs_str bs_char_to_string(uint32_t c) { char b[4]; return bs_string_new(b, encode(c, b)); }

#include "unicode.inc"
int32_t bs_char_category(uint32_t c) {
    int32_t lo = 0, hi = (int32_t)(sizeof s_category / sizeof *s_category) - 1;
    while (lo < hi) { int32_t mid = (lo + hi + 1) / 2; if (s_category[mid] >> 8 <= c) lo = mid; else hi = mid - 1; }
    return (int32_t)(s_category[lo] & 0xff);
}
static uint32_t map_case(uint32_t c, const bs_case_run* runs, int32_t n) {
    int32_t lo = 0, hi = n - 1;
    while (lo <= hi) {
        int32_t mid = (lo + hi) / 2;
        const bs_case_run* r = &runs[mid];
        if (c < r->first) hi = mid - 1;
        else if (c > r->last) lo = mid + 1;
        else return (c - r->first) % (uint32_t)r->step == 0 ? (uint32_t)((int32_t)c + r->delta) : c;
    }
    return c;
}
uint32_t bs_char_upper(uint32_t c) { return c < 0x80 ? (c >= 'a' && c <= 'z' ? c - 32 : c) : map_case(c, s_upper, sizeof s_upper / sizeof *s_upper); }
uint32_t bs_char_lower(uint32_t c) { return c < 0x80 ? (c >= 'A' && c <= 'Z' ? c + 32 : c) : map_case(c, s_lower, sizeof s_lower / sizeof *s_lower); }

static int32_t chars(bs_str s) { int32_t n = 0; for (int32_t i = 0; i < s.len; i++) n += (s.p[i] & 0xc0) != 0x80; return n; }
bs_str bs_string_pad(bs_str s, int32_t width) {
    int32_t n = chars(s), w = width < 0 ? -width : width;
    if (n >= w) return bs_string_new(s.p, s.len);
    int32_t pad = w - n;
    char* p = bs_alloc_raw((int64_t)s.len + pad);
    memset(p + (width < 0 ? s.len : 0), ' ', (size_t)pad);
    if (s.len) memcpy(p + (width < 0 ? 0 : pad), s.p, (size_t)s.len);
    return owned(p, (int64_t)s.len + pad);
}
// The eight decimal digits of a number, zeros in front included, the first one in the lowest byte.
static inline uint64_t eight_digits(uint32_t v) {
    uint64_t x = v / 10000 | (uint64_t)(v % 10000) << 32;     // two numbers of four digits
    uint64_t q = x * 10486 >> 20 & 0x0000007f0000007full;      // four of two
    x = q | (x - q * 100) << 16;
    q = x * 103 >> 10 & 0x000f000f000f000full;                 // eight of one
    return q | (x - q * 10) << 8;
}
/// Writes the digits and says how many there are. `out` has room for eight, and for all of them.
static int32_t write_digits(char* out, uint64_t v) {
    const uint64_t zeros = 0x3030303030303030ull;
    int32_t n = 0;
    if (v >= 100000000) {
        n = write_digits(out, v / 100000000);
        uint64_t text = eight_digits((uint32_t)(v % 100000000)) | zeros;
        memcpy(out + n, &text, 8);
        return n + 8;
    }
    // Without a branch on the number of digits, which nobody can foresee.
    uint64_t text = eight_digits((uint32_t)v);
    int32_t skip = __builtin_ctzll(text | 1ull << 56) & ~7;
    text = (text | zeros) >> skip;
    memcpy(out, &text, 8);
    return 8 - (skip >> 3);
}
static bs_str digits(uint64_t v, bool neg) {
    char b[24] = "-";
    return bs_string_new(b, write_digits(b + neg, v) + neg);
}
bs_str bs_int_to_string(int64_t v) { return digits(v < 0 ? 0 - (uint64_t)v : (uint64_t)v, v < 0); }
bs_str bs_uint_to_string(uint64_t v) { return digits(v, false); }

// Fewest significant digits that read back as the same number, as `d.ddde+xx`.
static int fewest(char* b, size_t size, double v, bool single) {
    int hi = single ? 9 : 17;
    for (int prec = 1;; prec++) {
        int n = snprintf(b, size, "%.*e", prec - 1, v);
        if (prec == hi || (single ? strtof(b, 0) == (float)v : strtod(b, 0) == v)) return n;
    }
}
static bs_str real(double v, bool single) {
    if (v != v) return bs_string_new("NaN", 3);
    if (isinf(v)) return v < 0 ? bs_string_new("-Infinity", 9) : bs_string_new("Infinity", 8);
    char b[40], out[64]; int n = 0;
    fewest(b, sizeof b, v, single);
    char* e = strchr(b, 'e');
    int exp = atoi(e + 1);
    *e = 0;
    if (exp < -4 || exp >= (single ? 9 : 17)) n = snprintf(out, sizeof out, "%sE%c%02d", b, exp < 0 ? '-' : '+', abs(exp));
    else {
        const char* d = b;
        if (*d == '-') out[n++] = *d++;
        if (exp < 0) { out[n++] = '0'; out[n++] = '.'; for (int i = -1; i > exp; i--) out[n++] = '0'; }
        for (int left = exp; *d || left >= 0; left--) {
            if (*d == '.') d++;
            if (left == -1 && *d && exp >= 0) out[n++] = '.';
            out[n++] = *d ? *d++ : '0';
        }
    }
    return bs_string_new(out, n);
}

// Shortest decimal that reads back as the same number: Raffaello Giulietti's Schubfach. Reading is Clinger's fast path, then
// Daniel Lemire's, and strtod for the rest.
typedef struct { uint64_t hi, lo; } pow10;
static const pow10 s_pow10[] = {
#include "pow10.h"
};
enum { POW10_MIN = -292, POW10_MAX = 324 };
static uint64_t mul(uint64_t a, uint64_t b, uint64_t* low) { unsigned __int128 p = (unsigned __int128)a * b; *low = (uint64_t)p; return (uint64_t)(p >> 64); }
static uint64_t round_to_odd(pow10 g, uint64_t c) {
    uint64_t x0, y0, x1 = mul(g.lo, c, &x0), y1 = mul(g.hi, c, &y0);
    y0 += x1; y1 += y0 < x1;
    return y1 | (y0 > 1);
}
/// v = digits * 10^exponent, for v finite and above zero.
static uint64_t shortest(double v, int* exponent) {
    uint64_t bits, sig, c, digits;
    memcpy(&bits, &v, 8);
    sig = bits & ((1ull << 52) - 1);
    int e = (int)(bits >> 52 & 0x7ff), q = e ? e - 1075 : -1074, k = 0;
    c = e ? sig | 1ull << 52 : sig;
    if (q <= 0 && q > -53 && (c & ((1ull << -q) - 1)) == 0) digits = c >> -q;
    else {
        bool even = !(c & 1), closer = sig == 0 && e > 1;
        k = closer ? (q * 1262611 - 524031) >> 22 : (q * 1262611) >> 22;
        int h = q + ((-k * 1741647) >> 19) + 1;
        pow10 g = s_pow10[-k - POW10_MIN];
        uint64_t low = round_to_odd(g, (4 * c - 2 + closer) << h) + !even, at = round_to_odd(g, (4 * c) << h), high = round_to_odd(g, (4 * c + 2) << h) - !even;
        uint64_t s = at / 4, t = s / 10;
        bool under = low <= 40 * t, over = 40 * t + 40 <= high;
        if (s >= 10 && under != over) { digits = t + over; k++; }
        else {
            under = low <= 4 * s; over = 4 * s + 4 <= high;
            digits = s + (under != over ? over : at > 4 * s + 2 || (at == 4 * s + 2 && (s & 1)));
        }
    }
    while (digits % 10 == 0) { digits /= 10; k++; }
    *exponent = k;
    return digits;
}
/// Writes a finite value other than zero, up to 64 bytes, and returns the length.
static int32_t write_double(char* out, double v) {
    char p[20 + 17];
    // Most numbers have few decimals. One of up to 15 digits in all that reads back as the same number is the shortest.
    double size = v < 0 ? -v : v;
    if (size < 1e12 && size >= 0.001) {
        int64_t thousandths = (int64_t)(size * 1000 + 0.5);
        if ((double)thousandths / 1000 == size) {
            uint32_t rest = (uint32_t)(thousandths % 1000);
            *out = '-';
            out += v < 0;
            int32_t n = write_digits(out, (uint64_t)thousandths / 1000);
            uint64_t text = eight_digits(rest * 100000);
            uint64_t point = '.' | (text | 0x3030303030303030ull) << 8;
            memcpy(out + n, &point, 8);
            return n + (v < 0) + (rest ? 2 + ((63 - __builtin_clzll(text)) >> 3) : 0);
        }
    }
    int k, o = 0;
    uint64_t d = shortest(v < 0 ? -v : v, &k);
    int n = write_digits(p, d);
    int point = n + k; // digits before the point
    if (v < 0) out[o++] = '-';
    if (point > 17 || point < -3) { // as .NET decides
        out[o++] = *p;
        if (n > 1) { out[o++] = '.'; memcpy(out + o, p + 1, (size_t)n - 1); o += n - 1; }
        return o + snprintf(out + o, 64 - (size_t)o, "E%+03d", point - 1);
    }
    if (point <= 0) { out[o++] = '0'; out[o++] = '.'; for (int i = point; i < 0; i++) out[o++] = '0'; memcpy(out + o, p, 20); o += n; }
    else if (point >= n) { memcpy(out + o, p, 20); o += n; for (int i = n; i < point; i++) out[o++] = '0'; }
    else { memcpy(out + o, p, 20); memcpy(out + o + point + 1, p + point, 17); out[o + point] = '.'; o += n + 1; }
    return o;
}
bs_str bs_double_to_string(double v) {
    if (v != v || v - v != 0 || v == 0) return real(v, false);
    char out[64];
    return bs_string_new(out, write_double(out, v));
}

static bool read_decimal(uint64_t w, int q, double* v) {
    static const double exact[] = { 1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22 };
    if (w == 0) { *v = 0; return true; }
    if (w <= 1ull << 53 && q >= -22 && q <= 22) { *v = q < 0 ? (double)w / exact[-q] : (double)w * exact[q]; return true; }
    if (q < POW10_MIN || q > 308) return false;
    pow10 g = s_pow10[q - POW10_MIN];
    if (q < 0 || q > 55) { if (g.lo-- == 0) g.hi--; } // rounded down here
    int zeros = __builtin_clzll(w);
    w <<= zeros;
    uint64_t low, high = mul(w, g.hi, &low), ignored;
    if ((high & 0x1ff) == 0x1ff) { uint64_t more = mul(w, g.lo, &ignored); low += more; high += low < more; }
    if (low == UINT64_MAX && (q < -27 || q > 55)) return false;
    int upper = (int)(high >> 63), e = (int)(((152170 + 65536) * (int64_t)q) >> 16) + 63 + upper - zeros + 1023;
    uint64_t m = high >> (upper + 9);
    if (e <= 0 || e >= 0x7fe) return false;
    if (low <= 1 && q >= -4 && q <= 23 && (m & 3) == 1 && m << (upper + 9) == high) m &= ~1ull;
    m = (m + (m & 1)) >> 1;
    if (m >= 2ull << 52) { m = 1ull << 52; e++; }
    m = (m & ~(1ull << 52)) | (uint64_t)e << 52;
    memcpy(v, &m, 8);
    return true;
}
/// The usual form, `-12.5e3`, with up to 19 digits. False leaves the text to strtod.
static bool read_simple(bs_str s, double* v) {
    const char *p = s.p, *end = p + s.len;
    bool neg = p < end && *p == '-';
    if (neg) p++;
    uint64_t w = 0;
    int digits = 0, q = 0, any = 0;
    for (; p < end && (unsigned)(*p - '0') < 10; p++) { w = w * 10 + (uint64_t)(*p - '0'); digits += w != 0; any = 1; }
    if (p < end && *p == '.') for (p++; p < end && (unsigned)(*p - '0') < 10; p++) { w = w * 10 + (uint64_t)(*p - '0'); digits += w != 0; q--; any = 1; }
    if (!any || digits > 19) return false;
    if (p < end && (*p | 32) == 'e') {
        p++;
        bool minus = p < end && *p == '-';
        if (p < end && (*p == '-' || *p == '+')) p++;
        int e = 0;
        if (p == end || end - p > 4) return false;
        for (; p < end; p++) { if ((unsigned)(*p - '0') >= 10) return false; e = e * 10 + *p - '0'; }
        q += minus ? -e : e;
    }
    if (p != end || !read_decimal(w, q, v)) return false;
    if (neg) *v = -*v;
    return true;
}

/// Reads the number of a JSON text that starts there, and says where it ends. -1 when it is not one, or is one that takes longer.
int32_t bs_read_double(bs_str s, int32_t start, double* v) {
    const char *p = s.p + start, *end = s.p + s.len;
    bool neg = p < end && *p == '-';
    p += neg;
    const char* first = p;
    uint64_t w = 0;
    int q = 0;
    for (; p < end && (unsigned)(*p - '0') < 10; p++) w = w * 10 + (uint64_t)(*p - '0');
    int64_t digits = p - first;
    if (digits == 0 || digits > 1 && *first == '0') return -1;
    if (p < end && *p == '.') {
        const char* point = ++p;
        for (; p < end && (unsigned)(*p - '0') < 10; p++) w = w * 10 + (uint64_t)(*p - '0');
        if (p == point) return -1;
        digits += p - point;
        q = (int)(point - p);
    }
    if (digits > 19 || p < end && (*p | 32) == 'e' || !read_decimal(w, q, v)) return -1;
    if (neg) *v = -*v;
    return (int32_t)(p - s.p);
}

bs_str bs_float_to_string(float v) { return real(v, true); }

// Digits of a finite number, exactly rounded, half to even. A negative `digits` gives the fewest that read back as the
// same number; otherwise they are decimals, or significant digits if `significant`.
bs_str bs_double_digits(double v, int32_t digits, bool significant, bool single) {
    char b[1500];
    int n = digits < 0 ? fewest(b, sizeof b, v, single) : snprintf(b, sizeof b, significant ? "%.*e" : "%.*f", significant ? digits - 1 : digits, v);
    return bs_string_new(b, n);
}
bool bs_parse_uint(bs_str s, uint64_t* v) {
    int32_t i = s.len && s.p[0] == '+';
    if (i >= s.len) return false;
    uint64_t r = 0;
    for (; i < s.len; i++) {
        unsigned d = (unsigned)(uint8_t)s.p[i] - '0';
        if (d > 9 || __builtin_mul_overflow(r, 10, &r) || __builtin_add_overflow(r, d, &r)) return false;
    }
    *v = r;
    return true;
}
bool bs_parse_int(bs_str s, int64_t* v) {
    bool neg = s.len && s.p[0] == '-';
    uint64_t u;
    if (neg) { s.p++; s.len--; if (s.len && s.p[0] == '+') return false; }
    if (!bs_parse_uint(s, &u) || u > (uint64_t)INT64_MAX + neg) return false;
    *v = (int64_t)(neg ? 0 - u : u);
    return true;
}
bool bs_parse_double(bs_str s, double* v) {
    if (read_simple(s, v)) return true;
    char b[512];
    if (s.len == 0 || s.len >= (int32_t)sizeof b || !strchr("+-.0123456789NI", s.p[0])) return false;
    memcpy(b, s.p, (size_t)s.len);
    b[s.len] = 0;
    if (strpbrk(b, "xXpP")) return false;
    char* end;
    *v = strtod(b, &end);
    return end == b + s.len;
}

// ---- buffers ----

void bs_buf_add(bs_sbuf* b, const char* p, int64_t len) {
    if (len == 0) return;
    if (b->len + len > b->cap) {
        int64_t cap = b->cap * 2 > b->len + len ? b->cap * 2 : b->len + len + 16;
        b->p = bs_realloc(b->p, cap);
        b->cap = cap;
    }
    memcpy(b->p + b->len, p, (size_t)len);
    b->len += len;
}
void bs_buf_take(bs_sbuf* b, bs_str s) { bs_buf_add(b, s.p, s.len); bs_str_drop(&s); }
bs_str bs_buf_done(bs_sbuf* b) { if (b->len == 0) { bs_free(b->p); return (bs_str){ (char*)"", 0, 0 }; } return owned(b->p, b->len); }

// Mirrors the fields of System.Text.StringBuilder.
typedef struct { bs_obj h; uint8_t* data; int32_t length, capacity; } sb_obj;
static uint8_t* sb_room(sb_obj* s, int64_t extra) {
    int64_t need = (int64_t)s->length + extra;
    if (need > INT32_MAX) bs_fail("string too long");
    if (need > s->capacity) {
        int64_t cap = (int64_t)s->capacity * 2 > need ? (int64_t)s->capacity * 2 : need + 16;
        if (cap > INT32_MAX) cap = INT32_MAX;
        s->data = bs_realloc(s->data, cap);
        s->capacity = (int32_t)cap;
    }
    return s->data + s->length;
}
void bs_sb_append(bs_obj* o, bs_str t) {
    sb_obj* s = (sb_obj*)o;
    if (!t.len) return;
    copy_bytes((char*)sb_room(s, t.len), t.p, (size_t)t.len);
    s->length += t.len;
}
void bs_sb_append_int(bs_obj* o, int64_t v) {
    sb_obj* s = (sb_obj*)o;
    uint64_t n = v < 0 ? 0 - (uint64_t)v : (uint64_t)v;
    char* p = (char*)sb_room(s, 20);
    *p = '-';
    s->length += write_digits(p + (v < 0), n) + (v < 0);
}
void bs_sb_append_double(bs_obj* o, double v) {
    sb_obj* s = (sb_obj*)o;
    if (v != v || v - v != 0 || v == 0) { bs_str t = real(v, false); bs_sb_append(o, t); bs_str_drop(&t); return; }
    s->length += write_double((char*)sb_room(s, 64), v);
}
/// Goes on with a quoted text from its first escape, at `i`, and closes it. What comes before `i` is already in the builder.
static __attribute__((noinline)) void escaped(sb_obj* s, bs_str t, int32_t i, bool colon) {
    static const char hex[] = "0123456789abcdef";
    while (i < t.len) {
        uint8_t c = (uint8_t)t.p[i++];
        int32_t end = bs_plain_end(t, i), n = end - i, k = 2;
        char* p = (char*)sb_room(s, (int64_t)n + 6);
        p[0] = '\\';
        switch (c) {
            case '"': case '\\': p[1] = (char)c; break;
            case '\n': p[1] = 'n'; break;
            case '\r': p[1] = 'r'; break;
            case '\t': p[1] = 't'; break;
            default: memcpy(p + 1, "u00", 3); p[4] = hex[c >> 4]; p[5] = hex[c & 15]; k = 6;
        }
        copy_bytes(p + k, t.p + i, (size_t)n);
        s->length += k + n;
        i = end;
    }
    char* p = (char*)sb_room(s, 2);
    p[0] = '"';
    p[1] = ':';
    s->length += 1 + colon;
}
/// Appends the text between quotes, with the escapes of JSON.
static inline void quoted(sb_obj* s, bs_str t, bool comma, bool colon) {
    char* p = (char*)sb_room(s, (int64_t)t.len + 4);
    int32_t n = t.len, i = 0;
    *p = ',';
    p += comma;
    *p++ = '"';
    if (n >= 8) {
#ifdef __SSE2__
        for (; i + 16 < n; i += 16) {
            __m128i w = _mm_loadu_si128((const __m128i*)(t.p + i));
            if (escapes16(w)) goto escape;
            _mm_storeu_si128((__m128i*)(p + i), w);
        }
#endif
        for (; i + 8 < n; i += 8) {
            uint64_t w = read8(t.p + i);
            if (escapes(w)) goto escape;
            memcpy(p + i, &w, 8);
        }
        uint64_t w = read8(t.p + n - 8); // the last ones, some of them again
        if (escapes(w)) goto escape;
        memcpy(p + n - 8, &w, 8);
    }
    else if (n >= 4) {
        uint64_t w = read4(t.p) | read4(t.p + n - 4) << 32;
        if (escapes(w)) goto escape;
        memcpy(p, &w, 4);
        memcpy(p + n - 4, (char*)&w + 4, 4);
    }
    else for (int32_t j = 0; j < n; j++) {
        uint8_t c = (uint8_t)t.p[j];
        if (c < 32 || c == '"' || c == '\\') goto escape;
        p[j] = (char)c;
    }
    p[n] = '"';
    if (colon) p[n + 1] = ':';
    s->length += n + 2 + comma + colon;
    return;
escape:;
    int32_t first = bs_plain_end(t, i);
    copy_bytes(p + i, t.p + i, (size_t)(first - i));
    s->length += comma + 1 + first;
    escaped(s, t, first, colon);
}
void bs_sb_append_quoted(bs_obj* o, bs_str t) { quoted((sb_obj*)o, t, false, false); }
/// The key of an object with its colon, and the comma before it.
void bs_sb_append_key(bs_obj* o, bs_str t, bool comma) { quoted((sb_obj*)o, t, comma, true); }
void bs_sb_append_char(bs_obj* o, uint32_t c) { sb_obj* s = (sb_obj*)o; if (c < 0x80) { *sb_room(s, 1) = (uint8_t)c; s->length++; return; } s->length += encode(c, (char*)sb_room(s, 4)); }
void bs_sb_splice(bs_obj* o, int32_t at, int32_t remove, bs_str t) {
    sb_obj* s = (sb_obj*)o;
    if (at < 0 || remove < 0 || (int64_t)at + remove > s->length) bs_index_fail((int64_t)at + remove, s->length);
    // The text may come from this same builder, whose memory is about to move.
    bs_str copy = t.len && t.p >= (char*)s->data && t.p < (char*)s->data + s->capacity ? bs_string_clone(t) : (bs_str){0};
    if (copy.p) t = copy;
    if (t.len > remove) sb_room(s, t.len - remove);
    if (s->data) memmove(s->data + at + t.len, s->data + at + remove, (size_t)(s->length - at - remove));
    if (t.len) memcpy(s->data + at, t.p, (size_t)t.len);
    s->length += t.len - remove;
    bs_str_drop(&copy);
}
void bs_sb_append_byte(bs_obj* o, uint8_t b) { sb_obj* s = (sb_obj*)o; *sb_room(s, 1) = b; s->length++; }
bs_str bs_sb_to_string(uint8_t* d, int32_t len) { return bs_string_new((char*)d, len); }
/// The text, leaving the builder empty: a long one is not copied.
bs_str bs_sb_take(bs_obj* o) {
    sb_obj* s = (sb_obj*)o;
    if (s->length < 4096) { bs_str r = bs_string_new((char*)s->data, s->length); s->length = 0; return r; }
    bs_str r = owned(s->capacity - s->length > s->length / 8 ? bs_realloc(s->data, s->length) : (char*)s->data, s->length);
    s->data = 0;
    s->length = s->capacity = 0;
    return r;
}

// ---- process ----

static char s_out[1 << 14];
static size_t s_out_len;
static _Atomic int s_out_lock;
static void lock_out(void) { while (__atomic_exchange_n((int*)&s_out_lock, 1, __ATOMIC_ACQUIRE)) { } }
static void unlock_out(void) { __atomic_store_n((int*)&s_out_lock, 0, __ATOMIC_RELEASE); }
static void write_all(int fd, const char* p, size_t n) {
    while (n) {
        ssize_t w = write(fd, p, n);
        if (w < 0) { if (errno == EINTR) continue; return; }
        p += w; n -= (size_t)w;
    }
}
static void flush_out(void) { size_t n = s_out_len; s_out_len = 0; write_all(1, s_out, n); }
void bs_write(int32_t fd, bs_str s) {
    if (fd != 1) { flush_out(); write_all(fd, s.p, (size_t)s.len); return; }
    static int tty = -1;
    lock_out();
    if (tty < 0) tty = isatty(1) || getenv("BSHARP_FLUSH");
    if (s_out_len + (size_t)s.len > sizeof s_out) flush_out();
    if ((size_t)s.len > sizeof s_out) write_all(1, s.p, (size_t)s.len);
    else if (s.len) { memcpy(s_out + s_out_len, s.p, (size_t)s.len); s_out_len += (size_t)s.len; }
    if (tty && s.len && s.p[s.len - 1] == '\n') flush_out();
    unlock_out();
}
#ifdef _WIN32
// The console gives UTF-16, whatever its code page; its line ends in CR LF and an empty read is Ctrl+Z.
static int next_char(void) {
    static char text[1024];
    static int at, len;
    static int console = -1;
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    DWORD mode;
    if (console < 0) console = GetConsoleMode(in, &mode);
    if (!console) return getchar();
    if (at == len) {
        wchar_t w[256];
        DWORD n = 0;
        if (!ReadConsoleW(in, w, 255, &n, 0) || !n || w[0] == 26) return EOF;
        // A character of two units may be cut at the end of the room.
        if (w[n - 1] >= 0xd800 && w[n - 1] < 0xdc00) { DWORD more = 0; ReadConsoleW(in, w + n, 1, &more, 0); n += more; }
        at = 0;
        len = WideCharToMultiByte(CP_UTF8, 0, w, (int)n, text, sizeof text, 0, 0);
    }
    return (uint8_t)text[at++];
}
#else
#define next_char getchar
#endif
bool bs_read_line(bs_str* line) {
    flush_out();
    bs_sbuf b = {0};
    int c;
    while ((c = next_char()) != EOF && c != '\n') { char x = (char)c; bs_buf_add(&b, &x, 1); }
    if (c == EOF && b.len == 0) return false;
    if (b.len && b.p[b.len - 1] == '\r') b.len--;
    bs_str_drop(line);
    *line = bs_buf_done(&b);
    return true;
}
#ifdef _WIN32
static UINT s_code_page;
static void restore_console(void) { SetConsoleOutputCP(s_code_page); }
static int s_args_made;
static void free_args(void) { for (int i = 0; i < s_args_made; i++) free(s_argv[i]); free(s_argv); s_argc = 0; }
void bs_start(int argc, char** argv) {
    bs_guard_thread(8 << 20);
    // Text is UTF-8 on every stream, and the bytes go through unchanged.
    for (int i = 0; i < 3; i++) _setmode(i, _O_BINARY);
    s_code_page = GetConsoleOutputCP();
    if (s_code_page && s_code_page != CP_UTF8 && SetConsoleOutputCP(CP_UTF8)) bs_at_exit(restore_console);
    // `argv` has lost what the code page cannot write.
    s_argc = argc; s_argv = argv;
    int given = argc;
    wchar_t** wide = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!wide) return;
    static char* none[] = { 0 };
    s_argc = argc < given ? argc : given; // a test program keeps its own arguments from the tests
    if (!argc) { s_argv = none; LocalFree(wide); return; }
    s_argv = malloc((size_t)argc * sizeof *s_argv);
    if (!s_argv) bs_fail("out of memory");
    s_args_made = argc;
    bs_at_exit(free_args);
    for (int i = 0; i < argc; i++) s_argv[i] = bs_from_wide(wide[i], -1, 0);
    LocalFree(wide);
}
#else
void bs_start(int argc, char** argv) {
#if defined __GLIBC__ && defined NDEBUG
    // A program that builds and drops large values again and again keeps their pages, up to what glibc arrives at by itself after a while.
    mallopt(M_MMAP_THRESHOLD, 32 << 20);
    mallopt(M_TRIM_THRESHOLD, 64 << 20);
#endif
    bs_guard_thread(0);
    s_argc = argc; s_argv = argv;
}
#endif
int64_t bs_arg_count(void) { return s_argc > 1 ? s_argc - 1 : 0; }
bs_str* bs_args(void) {
    int64_t n = bs_arg_count();
    bs_str* a = bs_array(n, sizeof(bs_str));
    for (int64_t i = 0; i < n; i++) a[i] = bs_string_new(s_argv[i + 1], (int64_t)strlen(s_argv[i + 1]));
    return a;
}
/// Blocks allocated and not freed (0 in release builds, which do not count).
int64_t bs_live(void) {
#ifdef BS_COUNT
    return s_live;
#else
    return 0;
#endif
}
void bs_flush(void) { lock_out(); flush_out(); unlock_out(); }
int bs_finish(int code) {
    flush_out();
    run_at_exit();
#ifdef BS_COUNT
    if (s_live != 0) { fprintf(stderr, "memory leak: %" PRId64 " blocks were not freed\n", (int64_t)s_live); if (code == 0) code = 102; }
#endif
    return code;
}

// ---- shapes ----

const bs_shape_member* bs_shape_at(void* s, int32_t i) { return &((const bs_shape*)s)->members[bs_index(i, ((const bs_shape*)s)->count)]; }

bs_str bs_shape_find_attribute(const bs_shape* s, int32_t member, bs_str name, bs_str argument) {
    int32_t n = member < 0 ? s->attr_count : bs_shape_at((void*)s, member)->attr_count;
    const bs_shape_attr* a = member < 0 ? s->attrs : s->members[member].attrs;
    for (int32_t i = 0; i < n; i++)
        if (bs_string_equal(a[i].name, name) && bs_string_equal(a[i].argument, argument)) return a[i].value;
    return (bs_str){0};
}

int32_t bs_shape_find(const bs_shape* s, bs_str name) {
    for (int32_t i = 0; i < s->count; i++) if (bs_string_equal(s->members[i].name, name)) return i;
    return -1;
}
