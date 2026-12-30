// One window of the system: opens it, shows pictures made by gfx.c and queues what the person does.
// Speaks to each system directly: the X11 protocol, Win32 or Cocoa. No libraries to install.
#include "bsrt.h"
#include <stdio.h>
#include <time.h>

// The numbers of the events and keys are those of lib/System/UI/Window.bs and Input.bs.
enum { EV_NONE, EV_KEY, EV_PASTE, EV_DOWN, EV_UP, EV_MOVE, EV_WHEEL, EV_RESIZED, EV_THEME, EV_CLOSE, EV_COMPOSE, EV_ASK };
enum { K_CHAR, K_ENTER, K_TAB, K_BACKSPACE, K_DELETE, K_INSERT, K_ESCAPE, K_UP, K_DOWN, K_LEFT, K_RIGHT, K_HOME, K_END, K_PAGE_UP, K_PAGE_DOWN, K_F1 };
enum { M_SHIFT = 1, M_ALT = 2, M_CTRL = 4, M_SUPER = 8 };
enum { CURSOR_ARROW, CURSOR_TEXT, CURSOR_HAND };

typedef struct { int32_t kind, code, c, mods, x, y; char* text; int32_t len; } event;
typedef struct { int32_t x, y, w, h; } area;
static event* s_queue; static int s_first, s_last, s_room; // s_queue[s_first .. s_last)

static void push(event e) {
    if (s_last > s_first) {
        event* l = &s_queue[s_last - 1];
        // Only where the pointer is now and the size now matter.
        if (e.kind == l->kind && (e.kind == EV_MOVE || e.kind == EV_RESIZED)) { *l = e; return; }
    }
    if (s_last == s_room) {
        if (s_first > 0) { memmove(s_queue, s_queue + s_first, (size_t)(s_last - s_first) * sizeof *s_queue); s_last -= s_first; s_first = 0; }
        else { s_room = s_room ? s_room * 2 : 64; s_queue = realloc(s_queue, (size_t)s_room * sizeof *s_queue); }
    }
    s_queue[s_last++] = e;
}
static inline void push_text(int32_t kind, const char* p, int32_t len) { char* t = malloc((size_t)len + 1); memcpy(t, p, (size_t)len); push((event){ .kind = kind, .text = t, .len = len }); }

#if defined(_WIN32)
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
static inline int64_t now_ms(void) { return (int64_t)GetTickCount64(); }
#else
static inline int64_t now_ms(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return (int64_t)t.tv_sec * 1000 + t.tv_nsec / 1000000; }
#endif

static uint32_t* s_shown; static int32_t s_shown_w, s_shown_h; // what the window has now
static int32_t s_w, s_h; // its size in pixels
static double s_scale = 1;
void bs_win_copy(bs_str t);
#include "win/parts.h"

#if defined(__wasm__)
static bool sys_open(const char* title, int32_t w, int32_t h) { (void)title; (void)w; (void)h; return false; }
static void sys_wait(int32_t ms) { (void)ms; }
static void sys_show(int32_t x, int32_t y, int32_t w, int32_t h) { (void)x; (void)y; (void)w; (void)h; }
static void sys_title(const char* t) { (void)t; }
static void sys_copy(const char* t, int32_t n) { (void)t; (void)n; }
static void sys_browse(const char* t) { (void)t; }
static void sys_cursor(int32_t k) { (void)k; }
static void sys_caret(const area* a) { (void)a; }
static bool sys_is_read(void) { return false; }
static void sys_news(int what, const part* now, const part* was, int32_t from, int32_t gone, int32_t come) { (void)what; (void)now; (void)was; (void)from; (void)gone; (void)come; }
static bool sys_dark(void) { return false; }
static void sys_close(void) { }
#elif defined(_WIN32)
#include "win/win32.h"
#elif defined(__APPLE__)
#include "win/cocoa.h"
#else
#include "win/x11.h"
#endif

static char* c_text(bs_str s) { char* p = malloc((size_t)s.len + 1); memcpy(p, s.p, (size_t)s.len); p[s.len] = 0; return p; }

/// Width and height without borders, in units of 1/96 inch. False when there is no screen to open it on.
bool bs_win_open(bs_str title, int32_t w, int32_t h) { bs_flush(); char* t = c_text(title); bool ok = sys_open(t, w, h); free(t); return ok; }
void bs_win_size(int32_t* w, int32_t* h) { *w = s_w; *h = s_h; }
double bs_win_scale(void) { return s_scale; }
bool bs_win_dark(void) { return sys_dark(); }
void bs_win_title(bs_str t) { char* p = c_text(t); sys_title(p); free(p); }
void bs_win_copy(bs_str t) { sys_copy(t.p ? t.p : "", t.len); }
void bs_win_browse(bs_str t) { char* p = c_text(t); if (*p && *p != '-') sys_browse(p); free(p); }
void bs_win_cursor(int32_t kind) { static int32_t was; if (kind != was) { was = kind; sys_cursor(kind); } }
/// Where the person types, for the system to show the candidates of an input method beside it. Without `on`, nothing takes text.
void bs_win_caret(bool on, int32_t x, int32_t y, int32_t w, int32_t h) {
    static area was; static bool was_on; area a = { x, y, w, h };
    if (on == was_on && (!on || !memcmp(&a, &was, sizeof a))) return;
    was = a; was_on = on; sys_caret(on ? &a : 0);
}
bool bs_win_is_read(void) { return sys_is_read(); }
void bs_win_close(void) {
    bs_win_caret(false, 0, 0, 0, 0);
    sys_close();
    parts_free(&s_parts);
    for (int i = s_first; i < s_last; i++) free(s_queue[i].text);
    free(s_queue); s_queue = 0; s_first = s_last = s_room = 0;
    free(s_shown); s_shown = 0; s_shown_w = s_shown_h = 0;
}

/// Shows a picture. Only the part that changed goes to the screen.
void bs_win_show(int64_t picture) {
    int32_t w, h; const uint32_t* px = bs_gfx_pixels(picture);
    bs_gfx_size(picture, &w, &h);
    int32_t l = 0, t = 0, r = w, b = h; size_t row = (size_t)w * 4;
    if (w == s_shown_w && h == s_shown_h) {
        while (t < h && !memcmp(px + (size_t)t * (size_t)w, s_shown + (size_t)t * (size_t)w, row)) t++;
        if (t == h) return;
        while (!memcmp(px + (size_t)(b - 1) * (size_t)w, s_shown + (size_t)(b - 1) * (size_t)w, row)) b--;
        l = w; r = 0;
        for (int32_t y = t; y < b; y++) {
            const uint32_t *p = px + (size_t)y * (size_t)w, *q = s_shown + (size_t)y * (size_t)w;
            int32_t i = 0, k = w;
            while (i < l && p[i] == q[i]) i++;
            while (k > r && p[k - 1] == q[k - 1]) k--;
            if (i < l) l = i;
            if (k > r) r = k;
        }
    }
    else { s_shown = realloc(s_shown, row * (size_t)h); s_shown_w = w; s_shown_h = h; }
    for (int32_t y = t; y < b; y++) memcpy(s_shown + (size_t)y * (size_t)w + l, px + (size_t)y * (size_t)w + l, (size_t)(r - l) * 4);
    sys_show(l, t, r - l, b - t);
}

/// The next thing that happened, or 0 after `timeout` milliseconds (-1 waits forever).
int32_t bs_win_read(int32_t timeout, int32_t* code, int32_t* c, int32_t* mods, int32_t* x, int32_t* y, bs_str* text) {
    int64_t end = timeout < 0 ? INT64_MAX : now_ms() + timeout;
    if (s_first == s_last) sys_wait(0);
    while (s_first == s_last) {
        int64_t left = timeout < 0 ? -1 : end - now_ms();
        if (timeout >= 0 && left <= 0) return EV_NONE;
        sys_wait((int32_t)left);
    }
    event e = s_queue[s_first++];
    if (s_first == s_last) s_first = s_last = 0;
    *code = e.code; *c = e.c; *mods = e.mods; *x = e.x; *y = e.y;
    if (e.text) { bs_str_drop(text); *text = bs_string_new(e.text, e.len); free(e.text); }
    return e.kind;
}
