// Programs that the scripts of a page call. The page's side is runtime/web/module.js.
#include "bsrt.h"

// How the compiler passes a `float[]`.
typedef struct { float* p; int64_t len; } floats;
typedef double (*call_fn)(bs_fn*, bs_str name, double* numbers, int32_t count);

#ifdef __wasm__
__attribute__((import_module("bsharp"), import_name("module_wait"))) extern _Noreturn void js_wait(void);
__attribute__((import_module("bsharp"), import_name("module_numbers"))) extern void js_numbers(const float*, int32_t);

static bs_fn* s_handler;

// As in web.c: the page leaves `main` without running it to the end, and calls run above its stack.
void bsmodule_wait(bs_fn* handler) { s_handler = handler; bs_in_page = true; bs_flush(); js_wait(); }
void bsmodule_numbers(floats a) { js_numbers(a.p, (int32_t)a.len); }

typedef struct { bs_str name; double* numbers; int32_t count; double result; } call;
static void run_call(void* p) { call* c = p; c->result = ((call_fn)s_handler->code)(s_handler, c->name, c->numbers, c->count); }

__attribute__((export_name("bsmodule_alloc"))) void* alloc_call(int32_t size) { return malloc(size ? (size_t)size : 1); }
// `p` holds the numbers and then the name.
__attribute__((export_name("bsmodule_call"))) double call_module(double* p, int32_t count, int32_t name) {
    call c = { { (char*)(p + count), name, 0 }, p, count, 0 };
    bs_run_fibers(run_call, &c);
    free(p);
    bs_flush();
    return c.result;
}
#else
void bsmodule_wait(bs_fn* handler) { (void)handler; bs_fail("this program runs in a browser: build it with --web"); }
void bsmodule_numbers(floats a) { (void)a; }
#endif
