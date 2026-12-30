// B# runtime implementation: memory, text, objects and process start/stop.
#include "bsrt.h"
#include "bswin.h"
#include <errno.h>
#include <inttypes.h>
#include <limits.h>
#include <stdio.h>
#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#include <shellapi.h>
#else
#ifndef __wasm__
#include <sys/wait.h>
#include <signal.h>
#endif
#include <unistd.h>
#endif

static int s_argc;
static char** s_argv;

// ---- failure ----

static void flush_out(void);

// Runs when the program ends by any path the runtime controls, before the last message.
static void (*s_at_exit[8])(void);
static int s_at_exit_count;
void bs_at_exit(void (*f)(void)) {
    for (int i = 0; i < s_at_exit_count; i++) if (s_at_exit[i] == f) return;
    if (s_at_exit_count < 8) s_at_exit[s_at_exit_count++] = f;
}
static void run_at_exit(void) { while (s_at_exit_count > 0) s_at_exit[--s_at_exit_count](); }

static const char* s_test;    // WebAssembly: the running test
static int64_t s_test_seed;
_Noreturn static void die(const char* kind, const char* p, int len) {
    flush_out();
    run_at_exit();
    fprintf(stderr, "%s: %.*s\n", kind, len, p);
    if (s_test) { printf("FAIL %s", s_test); if (s_test_seed) printf(" (--seed %" PRId64 ")", s_test_seed); printf("\n"); fflush(stdout); }
    fflush(stderr);
    if (getenv("BSHARP_ABORT")) abort();
    _Exit(101);
}
_Noreturn void bs_panic(bs_str m) { die("panic", m.p ? m.p : "", m.len); }
_Noreturn void bs_fail(const char* m) { die("panic", m, (int)strlen(m)); }
_Noreturn void bs_overflow(void) { bs_fail("arithmetic overflow"); }
_Noreturn void bs_div_zero(void) { bs_fail("division by zero"); }
_Noreturn void bs_no_match(void) { bs_fail("no pattern matched the value"); }
_Noreturn void bs_unhandled(bs_str e) { die("unhandled error", e.p ? e.p : "", e.len); }
_Noreturn void bs_index_fail(int64_t i, int64_t n) {
    char b[96];
    snprintf(b, sizeof b, "index %" PRId64 " is out of range for length %" PRId64, i, n);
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
// reserved range of addresses. Freed blocks go to a list of the thread that frees them, and the lists that grow too much are
// shared through a common one. Other builds use malloc, so that the sanitizers, the profiler and the leak count see everything.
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
enum { SMALL_MAX = 512, CLASSES = SMALL_MAX / 16 + 1, SPAN = 64 << 10, SPANS = 1 << 20 };
typedef struct block { struct block *next, *batch; } block;
typedef struct { block* free; char *at, *end; uint32_t count; } cache;
static _Thread_local cache t_cache[CLASSES];
#define NOWHERE ((char*)(1ull << 62)) // no pointer is in a range that starts here, null included
static char* s_range = NOWHERE;     // SPANS spans
static bool s_reserved;
static uint32_t s_spans;
static uint8_t s_span_class[SPANS];
static block* s_shared[CLASSES];    // batches of free blocks
static bool s_memory_lock;

static void lock_memory(void) { while (__atomic_test_and_set(&s_memory_lock, __ATOMIC_ACQUIRE)) { } }
static void unlock_memory(void) { __atomic_clear(&s_memory_lock, __ATOMIC_RELEASE); }
static inline uint32_t batch_size(uint32_t c) { return 2048 / c; } // 32 KB

static bool is_small(const void* p) { return (uintptr_t)p - (uintptr_t)s_range < (uintptr_t)SPANS * SPAN; }

static __attribute__((noinline)) void* refill(uint32_t c) {
    cache* h = &t_cache[c];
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
    uint32_t n = b ? 0 : s_range == NOWHERE || s_spans == SPANS ? SPANS : s_spans++;
    unlock_memory();
    if (b) { h->free = b->next; h->count = batch_size(c) - 1; return b; }
    if (n == SPANS) return malloc(c * 16); // outside the range, so `free` takes it
    char* p = s_range + (size_t)n * SPAN;
#ifdef _WIN32
    if (!VirtualAlloc(p, SPAN, MEM_COMMIT, PAGE_READWRITE)) return 0;
#endif
    s_span_class[n] = (uint8_t)c;
    h->at = p + c * 16; h->end = p + SPAN - SPAN % (c * 16);
    return p;
}
static inline void* small_alloc(uint32_t c) {
    cache* h = &t_cache[c];
    block* b = h->free;
    if (b) { h->free = b->next; h->count--; return b; }
    if (h->at != h->end) { char* p = h->at; h->at = p + c * 16; return p; }
    return refill(c);
}
static __attribute__((noinline)) void share_batch(uint32_t c) {
    cache* h = &t_cache[c];
    block *first = h->free, *last = first;
    for (uint32_t i = 1; i < batch_size(c); i++) last = last->next;
    h->free = last->next; h->count -= batch_size(c);
    last->next = 0;
    lock_memory();
    first->batch = s_shared[c]; s_shared[c] = first;
    unlock_memory();
}
static inline void small_put(void* p, uint32_t c) {
    cache* h = &t_cache[c];
    ((block*)p)->next = h->free; h->free = p;
    if (++h->count >= 2 * batch_size(c)) share_batch(c);
}
static inline void small_free(void* p) { small_put(p, s_span_class[((uintptr_t)p - (uintptr_t)s_range) / SPAN]); }
#endif

void* bs_alloc_raw(int64_t size) {
    if (size < 0) bs_fail("negative allocation size");
#ifdef SMALL_BLOCKS
    void* p = size <= SMALL_MAX ? small_alloc(size ? (uint32_t)(size + 15) / 16 : 1) : malloc((size_t)size);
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
        uint32_t c = size ? (uint32_t)(size + 15) / 16 : 1;
        void* q = small_alloc(c);
        if (!q) bs_fail("out of memory");
        return memset(q, 0, c * 16);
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
        int64_t room = s_span_class[((uintptr_t)p - (uintptr_t)s_range) / SPAN] * 16;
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
    if (size <= SMALL_MAX && is_small(p)) { small_put(p, (uint32_t)(size + 15) / 16); return; }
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
void** bs_itab(bs_obj* o, const bs_type* iface) {
    const bs_itable* t = find_itable(o->type, iface);
    if (!t) bs_fail("interface not implemented");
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
bs_str bs_string_new(const char* p, int64_t len) {
    if (len == 0) return (bs_str){ (char*)"", 0, 0 };
    char* q = bs_alloc_raw(len);
    memcpy(q, p, (size_t)len);
    return owned(q, len);
}
bs_str bs_string_clone(bs_str s) { return s.p ? bs_string_new(s.p, s.len) : s; }
uint64_t bs_string_hash(bs_str s) {
    uint64_t h = 0xcbf29ce484222325ull ^ (uint64_t)s.len, w;
    int32_t i = 0;
    for (; i + 8 <= s.len; i += 8) { memcpy(&w, s.p + i, 8); h = (h ^ w) * 0x9fb21c651e98df25ull; h ^= h >> 32; }
    for (; i < s.len; i++) h = (h ^ (uint8_t)s.p[i]) * 0x100000001b3ull;
    return bs_mix(h);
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
        if (memcmp(p, v.p, (size_t)v.len) == 0) return (int32_t)(p - s.p);
        p++;
    }
    return -1;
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
static bs_str digits(uint64_t v, bool neg) {
    char b[24]; int i = 24;
    do b[--i] = (char)('0' + v % 10); while (v /= 10);
    if (neg) b[--i] = '-';
    return bs_string_new(b + i, 24 - i);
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
bs_str bs_double_to_string(double v) {
    if (v != v || v - v != 0 || v == 0) return real(v, false);
    char b[32], out[64];
    int k, n = 0, o = 0;
    uint64_t d = shortest(v < 0 ? -v : v, &k);
    for (; d; d /= 10) b[31 - n++] = (char)('0' + d % 10);
    const char* p = b + 32 - n;
    int point = n + k; // digits before the point
    if (v < 0) out[o++] = '-';
    if (point > 17 || point < -3) { // as .NET decides
        out[o++] = *p;
        if (n > 1) { out[o++] = '.'; memcpy(out + o, p + 1, (size_t)n - 1); o += n - 1; }
        return bs_string_new(out, o + snprintf(out + o, sizeof out - (size_t)o, "E%+03d", point - 1));
    }
    if (point <= 0) { out[o++] = '0'; out[o++] = '.'; for (int i = point; i < 0; i++) out[o++] = '0'; memcpy(out + o, p, (size_t)n); o += n; }
    else if (point >= n) { memcpy(out + o, p, (size_t)n); o += n; for (int i = n; i < point; i++) out[o++] = '0'; }
    else { memcpy(out + o, p, (size_t)point); o += point; out[o++] = '.'; memcpy(out + o, p + point, (size_t)(n - point)); o += n - point; }
    return bs_string_new(out, o);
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

bs_str bs_float_to_string(float v) { return real(v, true); }

static int format_spec(bs_str f, int def) { int n = 0; if (f.len < 2) return def; for (int32_t i = 1; i < f.len; i++) { if (f.p[i] < '0' || f.p[i] > '9') bs_fail("invalid format"); n = n * 10 + f.p[i] - '0'; } return n > 60 ? 60 : n; }
static bs_str grouped(const char* s) {
    char out[512]; int n = 0;
    const char* p = s;
    if (*p == '-') out[n++] = *p++;
    int whole = (int)strcspn(p, ".");
    for (int i = 0; p[i] && n < 500; i++) { if (i && i < whole && (whole - i) % 3 == 0) out[n++] = ','; out[n++] = p[i]; }
    return bs_string_new(out, n);
}
bs_str bs_format_double(double v, bs_str f) {
    char b[400], k = f.len ? f.p[0] : 'G';
    switch (k) {
        case 'F': case 'f': snprintf(b, sizeof b, "%.*f", format_spec(f, 2), v); break;
        case 'N': case 'n': snprintf(b, sizeof b, "%.*f", format_spec(f, 2), v); return grouped(b);
        case 'E': case 'e': snprintf(b, sizeof b, k == 'E' ? "%.*E" : "%.*e", format_spec(f, 6), v); break;
        case 'P': case 'p': snprintf(b, sizeof b, "%.*f%%", format_spec(f, 2), v * 100); break;
        case 'G': case 'g': if (f.len < 2) return bs_double_to_string(v); snprintf(b, sizeof b, "%.*G", format_spec(f, 15), v); break;
        default: bs_fail("invalid format for a floating-point number");
    }
    return bs_string_new(b, (int64_t)strlen(b));
}
bs_str bs_format_int(int64_t v, bs_str f) {
    char b[400], k = f.len ? f.p[0] : 'D';
    switch (k) {
        case 'D': case 'd': { bool neg = v < 0; snprintf(b, sizeof b, "%s%0*" PRIu64, neg ? "-" : "", format_spec(f, 1), neg ? 0 - (uint64_t)v : (uint64_t)v); break; }
        case 'X': snprintf(b, sizeof b, "%0*" PRIX64, format_spec(f, 1), (uint64_t)v); break;
        case 'x': snprintf(b, sizeof b, "%0*" PRIx64, format_spec(f, 1), (uint64_t)v); break;
        case 'B': case 'b': { int w = format_spec(f, 1), n = 64; while (n > w && n > 1 && !((uint64_t)v >> (n - 1) & 1)) n--; for (int i = 0; i < n; i++) b[i] = (char)('0' + ((uint64_t)v >> (n - 1 - i) & 1)); b[n] = 0; break; }
        case 'N': case 'n': { int d = format_spec(f, 0); char t[32]; snprintf(t, sizeof t, "%" PRId64, v); if (d == 0) return grouped(t); snprintf(b, sizeof b, "%s.%0*d", t, d, 0); return grouped(b); }
        default: return bs_format_double((double)v, f);
    }
    return bs_string_new(b, (int64_t)strlen(b));
}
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
    memcpy(sb_room(s, t.len), t.p, (size_t)t.len);
    s->length += t.len;
}
void bs_sb_append_char(bs_obj* o, uint32_t c) { sb_obj* s = (sb_obj*)o; s->length += encode(c, (char*)sb_room(s, 4)); }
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
void bs_start(int argc, char** argv) {
    // Text is UTF-8 on every stream, and the bytes go through unchanged.
    for (int i = 0; i < 3; i++) _setmode(i, _O_BINARY);
    s_code_page = GetConsoleOutputCP();
    if (s_code_page && s_code_page != CP_UTF8 && SetConsoleOutputCP(CP_UTF8)) bs_at_exit(restore_console);
    // `argv` has lost what the code page cannot write.
    s_argc = argc; s_argv = argv;
    wchar_t** wide = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!wide) return;
    static char* none[] = { 0 };
    s_argc = argc;
    s_argv = argc ? malloc((size_t)argc * sizeof *s_argv) : none;
    if (!s_argv) bs_fail("out of memory");
    for (int i = 0; i < argc; i++) s_argv[i] = bs_from_wide(wide[i], -1, 0);
    LocalFree(wide);
}
#else
void bs_start(int argc, char** argv) { s_argc = argc; s_argv = argv; }
#endif
int64_t bs_arg_count(void) { return s_argc > 1 ? s_argc - 1 : 0; }
bs_str* bs_args(void) {
    int64_t n = bs_arg_count();
    bs_str* a = bs_array(n, sizeof(bs_str));
    for (int64_t i = 0; i < n; i++) a[i] = bs_string_new(s_argv[i + 1], (int64_t)strlen(s_argv[i + 1]));
    return a;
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

// Options: [name] [--seed N] [--seeds N] [--explore [BOUND]] [--threads]
static int64_t option(const char* name, int64_t none, int64_t bare) {
    for (int i = 1; i < s_argc; i++)
        if (strcmp(s_argv[i], name) == 0) return i + 1 < s_argc && s_argv[i + 1][0] >= '0' && s_argv[i + 1][0] <= '9' ? atoll(s_argv[i + 1]) : bare;
    return none;
}

#ifndef __wasm__
#ifdef BS_COUNT
#define LEAK_CHECK(before) do { if (s_live != (before)) { fprintf(stderr, "memory leak: %" PRId64 " blocks were not freed\n", (int64_t)(s_live - (before))); _exit(102); } } while (0)
#define LIVE() s_live
#else
#define LEAK_CHECK(before) ((void)(before))
#define LIVE() 0
#endif
#ifdef _WIN32
// There is no fork: each run starts this program again, and this variable tells it what to run.
#define ONE L"BSHARP_RUN_TEST"
static HANDLE s_trace;
static const bs_test* s_tests;
static bs_trace* new_trace(void) {
    SECURITY_ATTRIBUTES inherit = { sizeof inherit, 0, TRUE };
    s_trace = CreateFileMappingW(INVALID_HANDLE_VALUE, &inherit, PAGE_READWRITE, 0, sizeof(bs_trace), 0);
    bs_trace* t = s_trace ? MapViewOfFile(s_trace, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(bs_trace)) : 0;
    if (!t) bs_fail("out of memory");
    return t;
}
static void free_trace(bs_trace* t) { UnmapViewOfFile(t); CloseHandle(s_trace); s_trace = 0; }
static int run_one(const bs_test* t, bool threads, uint64_t seed, int bound, bs_trace* trace, bool quiet) {
    flush_out();
    fflush(stdout); fflush(stderr);
    wchar_t what[128], self[32768];
    swprintf(what, 128, L"%d %d %llu %d %llu %d", (int)(t - s_tests), threads, (unsigned long long)seed, bound, (unsigned long long)(uintptr_t)(trace ? s_trace : 0), quiet);
    DWORD n = GetModuleFileNameW(0, self, 32768);
    STARTUPINFOW start = { sizeof start };
    PROCESS_INFORMATION p;
    SetEnvironmentVariableW(ONE, what);
    BOOL ok = n && n < 32768 && CreateProcessW(self, GetCommandLineW(), 0, 0, TRUE, 0, 0, 0, &start, &p);
    SetEnvironmentVariableW(ONE, 0);
    if (!ok) { fprintf(stderr, "cannot start the test process (error %lu)\n", GetLastError()); return 128; }
    DWORD code = 128;
    WaitForSingleObject(p.hProcess, INFINITE);
    GetExitCodeProcess(p.hProcess, &code);
    CloseHandle(p.hThread); CloseHandle(p.hProcess);
    if (code >= 0xc0000000u && !quiet) printf("  killed by exception 0x%08lx\n", code);
    return (int)code;
}
// The other side of `run_one`; returns when this process was not started by it.
static void run_requested(const bs_test* tests) {
    wchar_t what[128];
    s_tests = tests;
    DWORD n = GetEnvironmentVariableW(ONE, what, 128);
    if (!n || n >= 128) return;
    SetEnvironmentVariableW(ONE, 0);
    _wputenv(ONE L"=");
    int index, threads, bound, quiet;
    unsigned long long seed, map;
    if (swscanf(what, L"%d %d %llu %d %llu %d", &index, &threads, &seed, &bound, &map, &quiet) != 6) return;
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    if (quiet) { freopen("NUL", "w", stdout); freopen("NUL", "w", stderr); }
    bs_trace* trace = map ? MapViewOfFile((HANDLE)(uintptr_t)map, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(bs_trace)) : 0;
    if (map && !trace) _exit(128);
    int64_t before = LIVE();
    if (!threads) bs_deterministic(seed, bound, trace);
    tests[index].run();
    flush_out();
    LEAK_CHECK(before);
    _exit(0);
}
#else
#include <sys/mman.h>
static bs_trace* new_trace(void) {
    bs_trace* t = mmap(0, sizeof *t, PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    if (t == MAP_FAILED) bs_fail("out of memory");
    return t;
}
static void free_trace(bs_trace* t) { munmap(t, sizeof *t); }
static void run_requested(const bs_test* tests) { (void)tests; }

// One process per run: a panic or a leak fails only that test.
static int run_one(const bs_test* t, bool threads, uint64_t seed, int bound, bs_trace* trace, bool quiet) {
    flush_out();
    fflush(stdout); fflush(stderr);
    pid_t pid = fork();
    if (pid == 0) {
        if (getenv("BSHARP_FLUSH")) dup2(1, 2); // an editor shows each test's panic before its result
        if (quiet) { freopen("/dev/null", "w", stdout); freopen("/dev/null", "w", stderr); }
        int64_t before = LIVE();
        if (!threads) bs_deterministic(seed, bound, trace);
        t->run();
        flush_out();
        LEAK_CHECK(before);
        _exit(0);
    }
    int status = 0;
    waitpid(pid, &status, 0);
    if (WIFSIGNALED(status) && !quiet) printf("  killed by signal %d\n", WTERMSIG(status));
    return WIFEXITED(status) ? WEXITSTATUS(status) : 128;
}
#endif

#else
static bs_trace* new_trace(void) { static bs_trace s_visit; return &s_visit; }
static void free_trace(bs_trace* t) { (void)t; }
static void run_requested(const bs_test* tests) { (void)tests; }
static int run_one(const bs_test* t, bool threads, uint64_t seed, int bound, bs_trace* trace, bool quiet) {
    (void)threads; (void)quiet;
    flush_out();
    bs_deterministic(seed, bound, trace);
    t->run();
    flush_out();
    return 0;
}
#endif

// Visits every schedule with at most `bound` preemptions, depth first.
static bool explore(const bs_test* t, int bound, int64_t* schedules) {
    bs_trace* trace = new_trace();
    trace->prefix = 0;
    bool ok = true;
    for (*schedules = 0; ok;) {
        trace->len = 0;
        ++*schedules;
        if (run_one(t, false, 0, bound, trace, true) != 0) {
            trace->prefix = trace->len; trace->len = 0;
            run_one(t, false, 0, bound, trace, false); // again, with its output
            ok = false;
            break;
        }
        int d = trace->len - 1;
        while (d >= 0 && trace->pick[d] + 1 >= trace->options[d]) d--;
        if (d < 0) break;
        trace->pick[d]++;
        trace->prefix = d + 1;
    }
    free_trace(trace);
    return ok;
}

// BSHARP_TESTS_SKIP has the numbers of the tests that need not run, in order.
static bool skipped(int i) {
    const char* p = getenv("BSHARP_TESTS_SKIP");
    while (p && *p) {
        char* end;
        long n = strtol(p, &end, 10);
        if (n == i) return true;
        if (end == p || n > i) return false;
        p = *end ? end + 1 : end;
    }
    return false;
}

int bs_run_tests(const bs_test* tests, int count) {
    run_requested(tests);
    int failed = 0, ran = 0, same = 0;
    const char* log = getenv("BSHARP_TESTS_LOG");
    FILE* passed = log ? fopen(log, "w") : 0;
    const char* only = s_argc > 1 && s_argv[1][0] != '-' ? s_argv[1] : 0;
    int64_t seed = option("--seed", 0, 0), seeds = option("--seeds", 1, 100), bound = option("--explore", -1, 2);
    bool threads = option("--threads", 0, 1) != 0;
    // The debugger runs one test, by its full name, in the process it already controls.
    const char* here = getenv("BSHARP_DEBUG_TEST");
    if (here) {
        for (int i = 0; i < count; i++) {
            if (strcmp(tests[i].name, here)) continue;
#ifndef __wasm__
            if (!threads) bs_deterministic((uint64_t)seed, -1, 0);
#endif
            tests[i].run();
            printf("ok   %s\n", here);
            return 0;
        }
        printf("no test is called \"%s\"\n", here);
        return 1;
    }
    for (int i = 0; i < count; i++) {
        if (only && !strstr(tests[i].name, only)) continue;
        if (skipped(i)) { same++; continue; }
        ran++;
        bool ok = true;
        char note[64] = "";
#ifndef __wasm__
        if (bound >= 0) {
            int64_t n;
            ok = explore(&tests[i], (int)bound, &n);
            snprintf(note, sizeof note, " (%" PRId64 " schedule%s)", n, n == 1 ? "" : "s");
        } else
            for (int64_t s = seed; ok && s < seed + seeds; s++) {
                ok = run_one(&tests[i], threads, (uint64_t)s, -1, 0, false) == 0;
                if (!ok && !threads && s != 0) snprintf(note, sizeof note, " (--seed %" PRId64 ")", s);
            }
#else
        // One process for all: a panic ends the run, and says in which test.
        s_test = tests[i].name;
        if (bound >= 0) {
            int64_t n;
            explore(&tests[i], (int)bound, &n);
            snprintf(note, sizeof note, " (%" PRId64 " schedule%s)", n, n == 1 ? "" : "s");
        } else
            for (int64_t s = seed; s < seed + seeds; s++) {
                s_test_seed = s;
                run_one(&tests[i], threads, (uint64_t)s, -1, 0, false);
            }
        s_test = 0;
#endif
        printf("%s %s%s\n", ok ? "ok  " : "FAIL", tests[i].name, note);
        failed += !ok;
        if (ok && passed) { fprintf(passed, "%d\n", i); fflush(passed); }
    }
    if (passed) fclose(passed);
    printf("%d passed, %d failed", ran - failed, failed);
    if (same) printf(", %d not affected", same);
    printf("\n");
    fflush(stdout);
    return failed ? 1 : 0;
}

// ---- shapes ----

const bs_shape_member* bs_shape_at(void* s, int32_t i) { return &((const bs_shape*)s)->members[bs_index(i, ((const bs_shape*)s)->count)]; }

bs_str bs_shape_attribute(const bs_shape* s, int32_t member, bs_str name, bs_str argument) {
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
