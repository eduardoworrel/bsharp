// B# runtime: values without a garbage collector. Included by every generated program.
#pragma once
#include <float.h>
#include <math.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

// ---- representations ----

// UTF-8 text. p == 0 is null; cap == 0 means the bytes belong to someone else (literal or borrow).
typedef struct { char* p; int32_t len, cap; } bs_str;

typedef struct bs_type bs_type;
typedef struct bs_obj { const bs_type* type; } bs_obj;
typedef struct { const bs_type* iface; void** methods; } bs_itable;
struct bs_type {
    const char* name;
    size_t size;
    void (*drop)(bs_obj*);
    const bs_type* base;
    int32_t iface_count;
    const bs_itable* ifaces;
    void* vt[];
};

// Closure header; the captures follow. drop == 0 means static or on the stack.
typedef struct bs_fn { void* code; void (*drop)(struct bs_fn*); } bs_fn;

// A test with parameters is a property: `run` draws them (test.c).
typedef struct { const char* name; void (*run)(void); bool property; int32_t trials, timeout_ms; const char* skip; const char* const* replays; } bs_test;

// Static description of a type, read through System.Shape. Kinds follow System.ShapeKind.
typedef struct bs_shape bs_shape;
typedef struct { bs_str name, argument, value; } bs_shape_attr;
typedef struct { bs_str name; const bs_shape* shape; bool required; int64_t value; int32_t attr_count; const bs_shape_attr* attrs; bs_str doc; } bs_shape_member;
struct bs_shape {
    int32_t kind, bits;
    bs_str name;
    int32_t count;
    const bs_shape_member* members;
    const bs_shape *element, *key;
    int32_t attr_count;
    const bs_shape_attr* attrs;
    bs_str doc;
};
bs_str bs_shape_find_attribute(const bs_shape* s, int32_t member, bs_str name, bs_str argument); // null when absent; member < 0 is the type
int32_t bs_shape_find(const bs_shape* s, bs_str name);
static inline int32_t bs_shape_kind(void* s) { return ((const bs_shape*)s)->kind; }
static inline int32_t bs_shape_bits(void* s) { return ((const bs_shape*)s)->bits; }
static inline int32_t bs_shape_count(void* s) { return ((const bs_shape*)s)->count; }
static inline bs_str bs_shape_name(void* s) { return ((const bs_shape*)s)->name; }
static inline bs_str bs_shape_doc(void* s) { return ((const bs_shape*)s)->doc; }
static inline void* bs_shape_element(void* s) { return (void*)((const bs_shape*)s)->element; }
static inline void* bs_shape_key(void* s) { return (void*)((const bs_shape*)s)->key; }

// ---- failure ----

_Noreturn void bs_panic(bs_str message);
_Noreturn void bs_fail(const char* message);
// Faults of this thread end with a message. The size of its stack; 0 for the main one.
void bs_guard_thread(int64_t stack_size);
_Noreturn void bs_overflow(void);
_Noreturn void bs_div_zero(void);
_Noreturn void bs_index_fail(int64_t index, int64_t len);
_Noreturn void bs_no_match(void);
_Noreturn void bs_unhandled(bs_str error);

// ---- memory ----

void* bs_alloc_raw(int64_t size);
void* bs_alloc(int64_t size); // zeroed
void* bs_realloc(void* p, int64_t size);
void bs_free(void* p);
void bs_free_sized(void* p, size_t size); // not null; the size it was asked with
void* bs_array(int64_t count, size_t size);

static inline bs_obj* bs_new(const bs_type* t) { bs_obj* o = bs_alloc((int64_t)t->size); o->type = t; return o; }

// Inlined in optimised programs whatever the size of the caller.
#ifdef __OPTIMIZE__
#define BS_INLINE inline __attribute__((always_inline))
#else
#define BS_INLINE inline
#endif
static BS_INLINE void bs_str_drop(bs_str* s) { if (s->cap) bs_free(s->p); *s = (bs_str){0}; }
static BS_INLINE bs_str bs_str_take(bs_str* s) { bs_str v = *s; *s = (bs_str){0}; return v; }
static BS_INLINE bs_obj* bs_obj_take(bs_obj** o) { bs_obj* v = *o; *o = 0; return v; }
static inline bs_fn* bs_fn_take(bs_fn** f) { bs_fn* v = *f; *f = 0; return v; }
static BS_INLINE void bs_obj_drop(bs_obj** p) {
    bs_obj* o = *p;
    if (!o) return;
    *p = 0;
    if (o->type->drop) o->type->drop(o);
    bs_free(o);
}
static BS_INLINE void bs_fn_drop(bs_fn** p) {
    bs_fn* f = *p;
    *p = 0;
    if (f && f->drop) { f->drop(f); bs_free(f); }
}
static inline void bs_fn_plain(bs_fn* f) { (void)f; }

const bs_shape_member* bs_shape_at(void* s, int32_t i);
// Most members have no attributes.
static inline bs_str bs_shape_attribute(const bs_shape* s, int32_t member, bs_str name, bs_str argument) {
    return member >= 0 && !bs_shape_at((void*)s, member)->attr_count ? (bs_str){0} : bs_shape_find_attribute(s, member, name, argument);
}
static inline bs_str bs_shape_member_name(void* s, int32_t i) { return bs_shape_at(s, i)->name; }
static inline bs_str bs_shape_member_doc(void* s, int32_t i) { return bs_shape_at(s, i)->doc; }
static inline void* bs_shape_member_shape(void* s, int32_t i) { return (void*)bs_shape_at(s, i)->shape; }
static inline bool bs_shape_member_required(void* s, int32_t i) { return bs_shape_at(s, i)->required; }
static inline int64_t bs_shape_member_value(void* s, int32_t i) { return bs_shape_at(s, i)->value; }

// ---- arrays ----

_Noreturn void bs_slice_fail(int64_t start, int64_t count, int64_t len);
// The items from `s` on, as an array that belongs to another.
#define bs_array_slice(a, s, n) ({ __typeof__(a) r_ = (a); int64_t s_ = (s), n_ = (n); if (__builtin_expect(s_ < 0 || n_ < 0 || s_ > r_.len - n_, 0)) bs_slice_fail(s_, n_, r_.len); r_.p += s_; r_.len = n_; r_; })

// ---- arithmetic ----

static inline int64_t bs_index(int64_t i, int64_t len) {
    if (__builtin_expect((uint64_t)i >= (uint64_t)len, 0)) bs_index_fail(i, len);
    return i;
}
#define BS_CHECKED(op, T, a, b) ({ T r_; if (__builtin_expect(__builtin_##op##_overflow((T)(a), (T)(b), &r_), 0)) bs_overflow(); r_; })
#define BS_DIV(T, a, b) ({ T a_ = (a), b_ = (b); if (b_ == 0) bs_div_zero(); if (b_ == -1 && a_ != 0 && a_ == (T)(0 - (uint64_t)a_)) bs_overflow(); (T)(a_ / b_); })
#define BS_REM(T, a, b) ({ T a_ = (a), b_ = (b); if (b_ == 0) bs_div_zero(); b_ == -1 ? (T)0 : (T)(a_ % b_); })
#define BS_UDIV(T, a, b) ({ T a_ = (a), b_ = (b); if (b_ == 0) bs_div_zero(); (T)(a_ / b_); })
#define BS_UREM(T, a, b) ({ T a_ = (a), b_ = (b); if (b_ == 0) bs_div_zero(); (T)(a_ % b_); })
#define BS_NARROW(T, S, v) ({ S s_ = (v); T t_ = (T)s_; if (__builtin_expect((S)t_ != s_ || (t_ < 0) != (s_ < 0), 0)) bs_overflow(); t_; })
// lo is inclusive, hi exclusive. Unchecked conversions saturate; NaN gives zero.
#define BS_FROM_REAL(T, v, lo, hi, checked) ({ double d_ = trunc((double)(v)); T t_; \
    if (d_ >= (double)(lo) && d_ < (double)(hi)) t_ = (T)d_; \
    else if (checked) bs_overflow(); \
    else if (d_ != d_) t_ = 0; \
    else t_ = d_ < 0 ? ((T)-1 < 0 ? (T)(1ull << (sizeof(T) * 8 - 1)) : (T)0) : ((T)-1 < 0 ? (T)~(1ull << (sizeof(T) * 8 - 1)) : (T)-1); t_; })
static inline uint32_t bs_to_char(int64_t v) { if (v < 0 || v > 0x10ffff || (v >= 0xd800 && v < 0xe000)) bs_overflow(); return (uint32_t)v; }

static inline int32_t bs_popcount32(uint32_t v) { return __builtin_popcount(v); }
static inline int32_t bs_popcount64(uint64_t v) { return __builtin_popcountll(v); }
static inline int32_t bs_clz32(uint32_t v) { return v ? __builtin_clz(v) : 32; }
static inline int32_t bs_clz64(uint64_t v) { return v ? __builtin_clzll(v) : 64; }
static inline int32_t bs_ctz32(uint32_t v) { return v ? __builtin_ctz(v) : 32; }
static inline int32_t bs_ctz64(uint64_t v) { return v ? __builtin_ctzll(v) : 64; }
static inline uint64_t bs_mix(uint64_t x) {
    x += 0x9e3779b97f4a7c15ull;
    x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9ull;
    x = (x ^ (x >> 27)) * 0x94d049bb133111ebull;
    return x ^ (x >> 31);
}

// ---- objects ----

bool bs_is(bs_obj* o, const bs_type* t);
// Slots 1 and 2 of every type: `Equals(object)` and `GetHashCode()`.
static inline bool bs_dynamic_equal(bs_obj* a, bs_obj* b) { return a == b || (a && b && ((bool (*)(bs_obj*, bs_obj*))a->type->vt[1])(a, b)); }
// The methods a type has for an interface. The first table of the type is the usual one; the search for others is kept, by thread.
typedef struct { const bs_type *type, *iface; void** methods; } bs_known_itab;
void** bs_find_itab(const bs_type* t, const bs_type* iface);
#if !defined(_WIN32) && !defined(__wasm__)
extern _Thread_local bs_known_itab bs_itabs[64];
#endif
static BS_INLINE void** bs_itab(bs_obj* o, const bs_type* iface) {
    const bs_type* t = o->type;
    if (t->iface_count && t->ifaces[0].iface == iface) return t->ifaces[0].methods;
#if !defined(_WIN32) && !defined(__wasm__)
    const bs_known_itab* k = &bs_itabs[((uintptr_t)t >> 4 ^ (uintptr_t)iface >> 5) & 63];
    if (__builtin_expect(k->type == t && k->iface == iface, 1)) return k->methods;
#endif
    return bs_find_itab(t, iface);
}
bs_obj* bs_cast(bs_obj* o, const bs_type* t);
static inline bs_obj* bs_as(bs_obj* o, const bs_type* t) { return bs_is(o, t) ? o : 0; }
bs_str bs_obj_show(bs_obj* o);
bs_str bs_type_name(bs_obj* o);
static inline bool bs_same_object(bs_obj* a, bs_obj* b) { return a == b; }
static inline int32_t bs_object_hash(bs_obj* o) { return (int32_t)bs_mix((uint64_t)(uintptr_t)o); }
static inline uint64_t bs_dynamic_hash(bs_obj* o) { return o ? bs_mix((uint32_t)((int32_t (*)(bs_obj*))o->type->vt[2])(o)) : 7; }

// ---- text ----

bs_str bs_string_new(const char* p, int64_t len);
bs_str bs_string_clone(bs_str s);
static inline bs_str bs_str_clone_or_empty(bs_str s) { return s.p ? bs_string_clone(s) : (bs_str){ (char*)"", 0, 0 }; }
// Most texts that are compared are short: up to 16 bytes, two reads that may overlap are faster than a call.
static inline bool bs_same_bytes(const char* a, const char* b, size_t n) {
    if (n > 16) return memcmp(a, b, n) == 0;
    if (n >= 8) { uint64_t p, q, r, s; memcpy(&p, a, 8); memcpy(&q, b, 8); memcpy(&r, a + n - 8, 8); memcpy(&s, b + n - 8, 8); return ((p ^ q) | (r ^ s)) == 0; }
    if (n >= 4) { uint32_t p, q, r, s; memcpy(&p, a, 4); memcpy(&q, b, 4); memcpy(&r, a + n - 4, 4); memcpy(&s, b + n - 4, 4); return ((p ^ q) | (r ^ s)) == 0; }
    return n == 0 || (a[0] == b[0] && a[n / 2] == b[n / 2] && a[n - 1] == b[n - 1]);
}
static inline bool bs_string_equal(bs_str a, bs_str b) { return a.len == b.len && !a.p == !b.p && (a.p == b.p || bs_same_bytes(a.p, b.p, (size_t)a.len)); }
uint64_t bs_string_hash(bs_str s);
uint64_t bs_bytes_hash(const void* bytes, int64_t n);
int32_t bs_plain_end(bs_str s, int32_t start);
int32_t bs_quoted_end(bs_str s, int32_t start, bs_str wanted);
int32_t bs_read_double(bs_str s, int32_t start, double* v);
int32_t bs_string_compare(bs_str a, bs_str b);
bs_str bs_string_concat(bs_str a, bs_str b);
bs_str bs_concat(int32_t n, const bs_str* parts);
bs_str bs_string_slice(bs_str s, int32_t start, int32_t len);
int32_t bs_string_index_of(bs_str s, bs_str value, int32_t start);
uint64_t bs_string_marks(bs_str s, int32_t start, bs_str value);
int32_t bs_string_last_index_of(bs_str s, bs_str value);
int32_t bs_string_char_count(bs_str s);
int32_t bs_utf8_error(const uint8_t* p, int32_t len);
int32_t bs_string_decode(bs_str s, int32_t at, uint32_t* value);
bs_str bs_string_pad(bs_str s, int32_t width);
bs_str bs_char_to_string(uint32_t c);
int32_t bs_char_category(uint32_t c);
uint32_t bs_char_upper(uint32_t c);
uint32_t bs_char_lower(uint32_t c);
bs_str bs_int_to_string(int64_t v);
bs_str bs_uint_to_string(uint64_t v);
bs_str bs_float_to_string(float v);
bs_str bs_double_to_string(double v);
bs_str bs_double_digits(double v, int32_t digits, bool significant, bool single);
bool bs_parse_int(bs_str s, int64_t* v);
bool bs_parse_uint(bs_str s, uint64_t* v);
bool bs_parse_double(bs_str s, double* v);

typedef struct { char* p; int64_t len, cap; } bs_sbuf;
void bs_buf_add(bs_sbuf* b, const char* p, int64_t len);
static inline void bs_buf_lit(bs_sbuf* b, const char* s) { bs_buf_add(b, s, (int64_t)strlen(s)); }
void bs_buf_take(bs_sbuf* b, bs_str s); // appends and frees s
bs_str bs_buf_done(bs_sbuf* b);

void bs_sb_append(bs_obj* sb, bs_str s);
void bs_sb_append_char(bs_obj* sb, uint32_t c);
void bs_sb_append_int(bs_obj* sb, int64_t v);
void bs_sb_splice(bs_obj* sb, int32_t at, int32_t remove, bs_str s);
void bs_sb_append_double(bs_obj* sb, double v);
bs_str bs_sb_take(bs_obj* sb);
void bs_sb_append_quoted(bs_obj* sb, bs_str s);
void bs_sb_append_key(bs_obj* sb, bs_str s, bool comma);
void bs_sb_append_byte(bs_obj* sb, uint8_t b);
bs_str bs_sb_to_string(uint8_t* data, int32_t len);

// ---- process ----

void bs_write(int32_t fd, bs_str s);
bool bs_read_line(bs_str* line);
void bs_start(int argc, char** argv);
bs_str* bs_args(void);
int64_t bs_arg_count(void);
int bs_finish(int code);
void bs_flush(void);
void bs_at_exit(void (*f)(void)); // also runs on failure; at most 8, each once
int64_t bs_live(void);
extern void (*bs_failure_hook)(const char* message, int len, bool runtime);

// ---- tests (test.c) ----

int bs_test_main(const bs_test* tests, int count, int argc, char** argv);
uint64_t bs_test_next(uint64_t max);
void bs_test_span_begin(int32_t kind); // negative: a sum type, whose nesting is limited
void bs_test_span_end(int32_t kind);
bool bs_test_draw_more(int32_t mean);
bool bs_test_draw_bool(void);
int32_t bs_test_draw_case(int32_t flat, int32_t all);
int64_t bs_test_draw_int(int64_t lo, int64_t hi);
uint64_t bs_test_draw_uint(uint64_t lo, uint64_t hi);
double bs_test_draw_double(void);
uint32_t bs_test_draw_char(void);
bs_str bs_test_draw_string(void);
void bs_test_reject(void);
bool bs_test_showing(void);
bool bs_test_outermost(void);
void bs_test_show(bs_str name, bs_str value);
void bs_test_reach(bs_str name, bool hit);

// ---- modules: runtime/NAME.c is linked when the program uses bs_NAME_... ----

int32_t bs_text_char_width(uint32_t c);
bs_str bs_normalize_text(bs_str s, int32_t form);
int32_t bs_text_cluster(bs_str s, int32_t at, int32_t* width);
int32_t bs_text_width(bs_str s);

int64_t bs_tty_now(void);
void bs_tty_write(bs_str s);
bool bs_tty_is_terminal(void);
void bs_tty_size(int32_t* w, int32_t* h);
bool bs_tty_enter(bs_str on, bs_str off);
void bs_tty_leave(void);
int32_t bs_tty_read(bs_str* into, int32_t timeout);
int32_t bs_tty_colors(void);

// Known while compiling, so that what only the other platforms need is left out of the program.
#ifdef __wasm__
static inline bool bs_web_available(void) { return true; }
#else
static inline bool bs_web_available(void) { return false; }
#endif
void bs_web_loop(bs_fn* handler);
void bs_web_create(int32_t id, bs_str tag);
void bs_web_insert(int32_t parent, int32_t id, int32_t before);
void bs_web_remove(int32_t id);
void bs_web_set(int32_t id, bs_str name, bs_str value);
void bs_web_unset(int32_t id, bs_str name);
void bs_web_text(int32_t id, bs_str text);
void bs_web_value(int32_t id, bs_str text);
void bs_web_draw(int32_t id, bs_str commands);
void bs_web_focus(int32_t id, bool inside);
void bs_web_ask(int32_t what, int32_t number, bs_str a, bs_str b);
int32_t bs_web_size(bool height);

int64_t bs_gfx_new(int32_t w, int32_t h);
int64_t bs_gfx_copy(int64_t picture);
void bs_gfx_free(int64_t picture);
void bs_gfx_size(int64_t picture, int32_t* w, int32_t* h);
int32_t bs_gfx_pixel(int64_t picture, int32_t x, int32_t y);
const uint32_t* bs_gfx_pixels(int64_t picture);
void bs_gfx_clip(int64_t picture, int32_t l, int32_t t, int32_t r, int32_t b);
void bs_gfx_rect(int64_t picture, int32_t x, int32_t y, int32_t w, int32_t h, int32_t color);
void bs_gfx_box(int64_t picture, double x, double y, double w, double h, double radius, double stroke, int32_t color);
void bs_gfx_line(int64_t picture, double x1, double y1, double x2, double y2, double thickness, int32_t color);
void bs_gfx_text(int64_t picture, double x, double y, bs_str text, double size, int32_t style, int32_t color);
double bs_gfx_text_width(bs_str text, double size, int32_t style);
bool bs_gfx_text_right(bs_str t);
double bs_gfx_text_caret(bs_str t, double size, int32_t style, int32_t at);
int32_t bs_gfx_text_at(bs_str t, double size, int32_t style, double x);
bool bs_gfx_text_span(bs_str t, double size, int32_t style, int32_t from, int32_t to, int32_t k, double* l, double* r);
bool bs_gfx_save(int64_t picture, bs_str path);

bool bs_win_open(bs_str title, int32_t w, int32_t h);
void bs_win_close(void);
void bs_win_size(int32_t* w, int32_t* h);
double bs_win_scale(void);
bool bs_win_dark(void);
void bs_win_title(bs_str title);
void bs_win_copy(bs_str text);
void bs_win_browse(bs_str address);
void bs_win_cursor(int32_t kind);
void bs_win_caret(bool on, int32_t x, int32_t y, int32_t w, int32_t h);
bool bs_win_is_read(void);
void bs_win_tell_start(void);
void bs_win_tell(uint64_t id, int32_t parent, int32_t role, int32_t state, bs_str name, bs_str text, int32_t caret, int32_t anchor);
void bs_win_tell_place(int32_t x, int32_t y, int32_t w, int32_t h);
void bs_win_tell_value(double value, double min, double max, double step);
void bs_win_tell_line(int32_t start, int32_t len, int32_t x, int32_t y, int32_t h, double size, int32_t look);
void bs_win_tell_end(void);
void bs_win_show(int64_t picture);
int32_t bs_win_read(int32_t timeout, int32_t* code, int32_t* c, int32_t* mods, int32_t* x, int32_t* y, bs_str* text);

// ---- tasks (bstask.c) ----

// Scheduling decisions of a deterministic run: `prefix` of them are imposed, the rest are recorded.
// With `random`, the decisions after the prefix come from the seed; without it, the current task goes on.
#define BS_TRACE_MAX 65536
typedef struct { int len, prefix; bool random; uint8_t pick[BS_TRACE_MAX], options[BS_TRACE_MAX]; } bs_trace;
void bs_deterministic(uint64_t seed, int bound, bs_trace* trace);
void bs_yield(void);
void bs_task_yield(void);
#ifdef __wasm__
#define main bs_main // the real one, in bstask.c, runs it as the first fiber
void bs_run_fibers(void (*body)(void*), void* arg);
bool bs_run_pending(int64_t ns);
extern bool bs_in_page;
#endif
void bs_block_enter(void);
void bs_block_exit(void);
int32_t bs_wait_fd(int32_t fd, int32_t events, int64_t deadline);
int64_t bs_now(void);
bool bs_sleep(int64_t ns);
int32_t bs_width(void);
bool bs_in_turns(void);
bool bs_cancelled(void);
int64_t bs_scope_enter(void);
void bs_scope_limit(int32_t n);
void bs_scope_cancel(int64_t scope);
void bs_scope_exit(int64_t scope);
void bs_scope_leave(int64_t scope);
void bs_scope_return(int64_t scope);
bool bs_scope_claim(int64_t scope, int32_t index);
int32_t bs_scope_winner(int64_t scope);
void bs_scope_spawn(int64_t scope, bs_fn* body);
int64_t bs_source_new(void);
void bs_source_free(int64_t source);
bool bs_source_cancelled(int64_t source);
void bs_source_link(int64_t source);
void bs_source_cancel(int64_t source);
int64_t bs_task_start(bs_fn* body);
bool bs_task_done(int64_t task);
void bs_task_cancel(int64_t task);
bool bs_task_join(int64_t task, int64_t ns);
void bs_task_free(int64_t task);
int64_t bs_mon_new(void);
void bs_mon_free(int64_t mon);
void bs_mon_enter(int64_t mon);
void bs_mon_exit(int64_t mon);
int32_t bs_mon_wait(int64_t mon, int64_t deadline, bool cancellable);
void bs_mon_notify(int64_t mon, bool all);
int64_t bs_lock_new(void);
void bs_lock_free(int64_t lock);
bool bs_lock_try(int64_t lock);
void bs_lock_enter(int64_t lock);
void bs_lock_exit(int64_t lock);
