// Browser access. The page's side is runtime/web/app.js.
#include "bsrt.h"
#include <stdio.h>

typedef int32_t (*event_fn)(bs_fn*, int32_t kind, int32_t target, bs_str text, double number, int32_t mods);

#ifdef __wasm__
#define IMPORT(name) __attribute__((import_module("bsharp"), import_name(#name))) extern
IMPORT(loop) _Noreturn void js_loop(void);
IMPORT(create) void js_create(int32_t, const char*, int32_t);
IMPORT(insert) void js_insert(int32_t, int32_t, int32_t);
IMPORT(remove) void js_remove(int32_t);
IMPORT(set) void js_set(int32_t, const char*, int32_t, const char*, int32_t);
IMPORT(unset) void js_unset(int32_t, const char*, int32_t);
IMPORT(text) void js_text(int32_t, const char*, int32_t);
IMPORT(value) void js_value(int32_t, const char*, int32_t);
IMPORT(draw) void js_draw(int32_t, const char*, int32_t);
IMPORT(focus) void js_focus(int32_t, int32_t);
IMPORT(ask) void js_ask(int32_t, int32_t, const char*, int32_t, const char*, int32_t);
IMPORT(size) int32_t js_size(int32_t);

static bs_fn* s_handler;

// The page unwinds the stack of `main` without running it to the end, so everything the program owns stays alive
// and events run above it. bs_web_loop never returns.
void bs_web_loop(bs_fn* handler) { s_handler = handler; bs_in_page = true; bs_flush(); js_loop(); }

__attribute__((export_name("bs_web_alloc"))) char* alloc_text(int32_t len) { return malloc(len ? (size_t)len : 1); }
typedef struct { int32_t kind, target, mods, result; double number; bs_str text; } event_call;
static void run_event(void* p) {
    event_call* c = p;
    enum { TICK = 7, WAIT = 8 }; // as in WebApp.bs
    // Tasks go on between events, a little at a time, so the page keeps answering.
    if (c->kind == TICK) bs_run_pending(8000000);
    c->result = ((event_fn)s_handler->code)(s_handler, c->kind, c->target, c->text, c->number, c->mods);
    if (c->kind == WAIT && c->result > 0 && bs_run_pending(0)) c->result = 0;
}
__attribute__((export_name("bs_web_event"))) int32_t event(int32_t kind, int32_t target, char* text, int32_t len, double number, int32_t mods) {
    if (!s_handler) return 0;
    event_call c = { kind, target, mods, 0, number, { text ? text : (char*)"", len, 0 } };
    bs_run_fibers(run_event, &c); // a handler may start tasks and wait for them
    free(text);
    bs_flush();
    return c.result;
}

void bs_web_create(int32_t id, bs_str t) { js_create(id, t.p, t.len); }
void bs_web_insert(int32_t p, int32_t id, int32_t b) { js_insert(p, id, b); }
void bs_web_remove(int32_t id) { js_remove(id); }
void bs_web_set(int32_t id, bs_str n, bs_str v) { js_set(id, n.p, n.len, v.p, v.len); }
void bs_web_unset(int32_t id, bs_str n) { js_unset(id, n.p, n.len); }
void bs_web_text(int32_t id, bs_str t) { js_text(id, t.p, t.len); }
void bs_web_value(int32_t id, bs_str t) { js_value(id, t.p, t.len); }
void bs_web_draw(int32_t id, bs_str c) { js_draw(id, c.p, c.len); }
void bs_web_focus(int32_t id, bool inside) { js_focus(id, inside); }
void bs_web_ask(int32_t w, int32_t n, bs_str a, bs_str b) { js_ask(w, n, a.p, a.len, b.p, b.len); }
int32_t bs_web_size(bool height) { return js_size(height); }

#else

void bs_web_loop(bs_fn* handler) { (void)handler; bs_fail("this app runs in a browser: build it with --web"); }
void bs_web_create(int32_t id, bs_str t) { (void)id; (void)t; }
void bs_web_insert(int32_t p, int32_t id, int32_t b) { (void)p; (void)id; (void)b; }
void bs_web_remove(int32_t id) { (void)id; }
void bs_web_set(int32_t id, bs_str n, bs_str v) { (void)id; (void)n; (void)v; }
void bs_web_unset(int32_t id, bs_str n) { (void)id; (void)n; }
void bs_web_text(int32_t id, bs_str t) { (void)id; (void)t; }
void bs_web_value(int32_t id, bs_str t) { (void)id; (void)t; }
void bs_web_draw(int32_t id, bs_str c) { (void)id; (void)c; }
void bs_web_focus(int32_t id, bool inside) { (void)id; (void)inside; }
void bs_web_ask(int32_t w, int32_t n, bs_str a, bs_str b) { (void)w; (void)n; (void)a; (void)b; }
int32_t bs_web_size(bool height) { return height ? 768 : 1024; }

#endif
