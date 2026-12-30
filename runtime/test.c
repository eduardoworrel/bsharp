// Test runner: plain tests, property tests and schedule exploration.
//
// A panic ends the process, so every run happens in a child: `fork`, this program started again on
// Windows, or a second instance of the module on WebAssembly (run-wasm.mjs). Parent and child share one `state`.
//
// A run takes its decisions from two tapes: the data tape (what a property test draws) and the schedule tape (which
// task runs next). Replaying the tapes repeats the run, and shrinking works on the tapes, so it needs no knowledge of
// the types drawn: shorter tapes and smaller numbers give simpler values, and 0 on the schedule keeps the same task running.
#include "bsrt.h"
#include "bswin.h"
#include <inttypes.h>
#include <stdio.h>
#ifdef _WIN32
#include <process.h>
#include <shellapi.h>
#else
#include <time.h>
#include <unistd.h>
#endif
#if !defined __wasm__ && !defined _WIN32
#include <signal.h>
#include <sys/mman.h>
#include <sys/time.h>
#include <sys/wait.h>
#endif

enum { EXIT_PANIC = 101, EXIT_LEAK = 102, EXIT_REJECTED = 103, EXIT_TIMEOUT = 104 };
#define TAPE_MAX 65536
#define SPAN_MAX 65536
#define REACH_MAX 64
#define NAME_MAX_ 80

typedef struct { int32_t start, end, kind, parent; } span;
typedef struct { char name[NAME_MAX_]; int64_t hits; } reach;
typedef struct {
    // set by the parent
    bool threads, quiet, show, replay;
    int bound;
    uint64_t seed;
    int64_t first, last;     // trials to run
    int64_t deadline;        // stop starting trials then (0: no limit)
    int timeout_ms;
    int32_t given;           // replay: how many values are imposed
    // set by the child
    int64_t trial, passed;
    _Atomic int64_t started; // Windows: when the running trial began
    uint64_t what;           // kind of failure, so shrinking does not drift to another one
    int32_t len, spans, reaches;
    bool full;
    uint64_t val[TAPE_MAX], max[TAPE_MAX];
    span span[SPAN_MAX];
    reach reach[REACH_MAX];
    bs_trace sched;
} state;

static state* st;
static bool s_drawing;       // inside a trial
static uint64_t s_rng;
static int32_t s_span = -1;  // innermost open span
static int s_depth, s_sums;
static int64_t s_drawn;

#ifdef _WIN32
static int64_t clock_ns(void) { LARGE_INTEGER t, f; QueryPerformanceCounter(&t); QueryPerformanceFrequency(&f); return (int64_t)((double)t.QuadPart * 1e9 / (double)f.QuadPart); }
#else
static int64_t clock_ns(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return (int64_t)t.tv_sec * 1000000000 + t.tv_nsec; }
#endif
static uint64_t random_bits(void) { s_rng += 0x9e3779b97f4a7c15ull; return bs_mix(s_rng); }

/// The time one trial may take starts now; 0 stops the watch.
static void timer(int ms) {
#ifdef _WIN32
    st->started = ms ? clock_ns() : 0; // the parent looks at it
#elif !defined __wasm__
    struct itimerval t = { { 0, 0 }, { ms / 1000, ms % 1000 * 1000 } };
    setitimer(ITIMER_REAL, &t, 0);
#else
    (void)ms;
#endif
}

// ---- called by the program ----

/// A failure is about to end the process.
static void on_failure(const char* message, int len, bool runtime) {
    if (!st) return;
    // Failures of the runtime are told apart by their text without the numbers; those of `Assert` are all alike.
    uint64_t h = 1;
    if (runtime) for (int i = 0; i < len; i++) if (message[i] < '0' || message[i] > '9') h = bs_mix(h ^ (uint8_t)message[i]);
    st->what = h;
}

/// Next number of the data tape, from 0 to `max`. `weight`: 0 favours small numbers and extremes; otherwise the
/// chance, in 1/1024, that a yes/no draw (max 1) is yes.
static uint64_t next(uint64_t max, int weight) {
    if (!s_drawing) bs_fail("a Tape can only be used inside a property test");
    if (st->len == TAPE_MAX) { st->full = true; bs_test_reject(); }
    int i = st->len++;
    uint64_t v;
    if (st->replay) v = i < st->given ? st->val[i] : 0;
    else if (max == 0) v = 0;
    else if (weight) v = (random_bits() & 1023) < (uint64_t)weight;
    else {
        uint64_t r = random_bits(), how = r & 15;
        r = random_bits();
        if (how == 0) v = max - (r & 1);
        else if (max < 64 || how < 8) v = max == UINT64_MAX ? r : r % (max + 1);
        else v = r >> (64 - 1 - (random_bits() % (uint64_t)(64 - __builtin_clzll(max)))); // any size equally likely
    }
    if (v > max) v = max;
    st->val[i] = v;
    st->max[i] = max;
    return v;
}
uint64_t bs_test_next(uint64_t max) { return next(max, 0); }

/// A span groups the draws of one value, so shrinking can remove or replace it as a whole.
void bs_test_span_begin(int32_t kind) {
    if (!s_drawing) bs_fail("a Tape can only be used inside a property test");
    s_depth++;
    if (kind < 0) s_sums++;
    if (st->spans == SPAN_MAX) return;
    st->span[st->spans] = (span){ st->len, -1, kind, s_span };
    s_span = st->spans++;
}
void bs_test_span_end(int32_t kind) {
    s_depth--;
    if (kind < 0) s_sums--;
    if (s_span < 0 || st->span[s_span].kind != kind) return; // the list of spans was full
    st->span[s_span].end = st->len;
    s_span = st->span[s_span].parent;
}

/// Whether a list or text goes on. Values nested deeper are shorter.
bool bs_test_draw_more(int32_t mean) {
    int deep = s_depth > 1 ? s_depth - 1 : 0;
    int m = deep > 7 ? 0 : (mean * (1 + (int)(s_drawn % 4))) / 2 >> deep / 2;
    return next(1, m == 0 ? 1 : 1024 * m / (m + 1));
}
bool bs_test_draw_bool(void) { return next(1, 512); }
/// Case of a sum type: the first `flat` options do not contain the type itself.
int32_t bs_test_draw_case(int32_t flat, int32_t all) { return (int32_t)next((uint64_t)((flat > 0 && s_sums > 5 ? flat : all) - 1), 0); }

/// The number closest to zero is the simplest; then come 1, -1, 2, -2...
int64_t bs_test_draw_int(int64_t lo, int64_t hi) {
    if (lo > hi) bs_fail("empty range: the first limit is above the second");
    uint64_t n = (uint64_t)hi - (uint64_t)lo;
    uint64_t c = next(n, 0);
    if (lo >= 0) return (int64_t)((uint64_t)lo + c);
    if (hi <= 0) return (int64_t)((uint64_t)hi - c);
    uint64_t below = 0 - (uint64_t)lo, above = (uint64_t)hi, both = below < above ? below : above;
    if (c <= 2 * both) return (int64_t)(c & 1 ? c / 2 + 1 : 0 - c / 2);
    c -= both;
    return (int64_t)(below > above ? 0 - c : c);
}
uint64_t bs_test_draw_uint(uint64_t lo, uint64_t hi) {
    if (lo > hi) bs_fail("empty range: the first limit is above the second");
    return lo + next(hi - lo, 0);
}
double bs_test_draw_double(void) {
    static const double special[] = { 0.5, 0.1, -0.0, DBL_EPSILON, DBL_MIN, 4.9406564584124654e-324, DBL_MAX, -DBL_MAX, 9007199254740993.0, INFINITY, -INFINITY, NAN };
    switch (next(3, 0)) {
        case 0: return (double)bs_test_draw_int(-1000, 1000);
        case 1: return (double)bs_test_draw_int(-1000000, 1000000) / 100.0;
        case 2: return special[next(sizeof special / sizeof *special - 1, 0)];
        default: {
            uint64_t b = next(UINT64_MAX, 0);
            double d;
            memcpy(&d, &b, sizeof d);
            return isfinite(d) ? d : (double)(int64_t)b;
        }
    }
}
/// 'a' is the simplest; then letters, digits, the rest of ASCII and all of Unicode.
uint32_t bs_test_draw_char(void) {
    uint32_t c = next(15, 0) < 13 ? (uint32_t)next(94, 0) : 95 + (uint32_t)next(0x10ffff - 0x800 - 95, 0);
    if (c < 26) return 'a' + c;
    if (c < 36) return '0' + c - 26;
    if (c < 62) return 'A' + c - 36;
    if (c < 95) { c -= 62; return c < 16 ? ' ' + c : c < 23 ? ':' + c - 16 : c < 29 ? '[' + c - 23 : '{' + c - 29; }
    c = c < 95 + 32 ? c - 95 : c;                 // controls
    return c < 0xd800 ? c : c + 0x800;
}
bs_str bs_test_draw_string(void) {
    bs_sbuf b = { 0 };
    bs_test_span_begin(1);
    for (;;) {
        bs_test_span_begin(2);
        bool more = bs_test_draw_more(6);
        if (more) bs_buf_take(&b, bs_char_to_string(bs_test_draw_char()));
        bs_test_span_end(2);
        if (!more) break;
    }
    bs_test_span_end(1);
    return bs_buf_done(&b);
}

/// The current case does not count: it breaks an assumption of the test.
void bs_test_reject(void) {
    if (!s_drawing) bs_fail("an assumption only makes sense inside a property test");
    fflush(stdout);
    _exit(EXIT_REJECTED);
}
bool bs_test_showing(void) { return st && st->show; }
bool bs_test_outermost(void) { return st && st->show && s_depth == 0; }
void bs_test_show(bs_str name, bs_str value) { bs_flush(); printf("  %.*s = %.*s\n", name.len, name.p, value.len, value.p); fflush(stdout); }
void bs_test_reach(bs_str name, bool hit) {
    if (!st) return;
    int n = name.len < NAME_MAX_ - 1 ? name.len : NAME_MAX_ - 1;
    for (int i = 0; i < REACH_MAX; i++) {
        reach* r = &st->reach[i];
        if (i == st->reaches) { memcpy(r->name, name.p, (size_t)n); r->name[n] = 0; r->hits = 0; st->reaches++; }
        if ((int)strlen(r->name) == n && memcmp(r->name, name.p, (size_t)n) == 0) { r->hits += hit; return; }
    }
    bs_fail("too many Property.Sometimes in one test");
}

// ---- child ----

static const bs_test* s_tests;

/// Runs trials `first` to `last` (a plain test has only one). Any failure ends the process.
static void run_child(const bs_test* t) {
    for (int64_t i = st->first; i < st->last; i++) {
        if (st->deadline && i > st->first && clock_ns() > st->deadline) break;
        st->trial = i;
        st->len = st->spans = 0;
        st->what = 0;
        s_drawn = i;
        s_span = -1;
        s_depth = s_sums = 0;
        s_rng = bs_mix(st->seed) ^ bs_mix((uint64_t)i * 2 + 1);
        s_drawing = t->property;
        st->sched.len = 0;
        st->sched.random = !st->replay && st->bound < 0;
        if (!st->threads) bs_deterministic(t->property ? s_rng ^ 0x5eed : st->seed, st->bound, &st->sched);
        timer(st->timeout_ms);
        int64_t before = bs_live();
        t->run();
        bs_flush();
        int64_t left = bs_live() - before;
        if (left != 0) { fprintf(stderr, "memory leak: %" PRId64 " blocks were not freed\n", left); fflush(stderr); _exit(EXIT_LEAK); }
        st->passed++;
    }
    timer(0);
}

#ifdef __wasm__
// The host starts a second instance of this module with `--child`, and copies the state in and out.
__attribute__((import_module("bsharp"), import_name("run_child"))) int32_t host_run_child(int32_t test, void* state, int32_t size, int32_t quiet);
__attribute__((import_module("bsharp"), import_name("enter_child"))) void host_enter_child(void* state, int32_t size);
static int spawn(const bs_test* t) { fflush(stdout); return host_run_child((int32_t)(t - s_tests), st, sizeof *st, st->quiet); }
static state* new_state(void) { return calloc(1, sizeof(state)); }
#elif defined _WIN32
// There is no fork: the program starts itself again with `--child`, the test and the handle of the shared state.
static HANDLE s_shared;
static state* open_state(void) {
    state* s = s_shared ? MapViewOfFile(s_shared, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(state)) : 0;
    if (!s) { fprintf(stderr, "cannot allocate the test state (error %lu)\n", GetLastError()); exit(2); }
    return s;
}
static state* new_state(void) {
    SECURITY_ATTRIBUTES inherit = { sizeof inherit, 0, TRUE };
    s_shared = CreateFileMappingW(INVALID_HANDLE_VALUE, &inherit, PAGE_READWRITE, 0, sizeof(state), 0);
    return open_state();
}
static int spawn(const bs_test* t) {
    static wchar_t self[32768], line[32768 + 64];
    bs_flush();
    fflush(stdout); fflush(stderr);
    DWORD n = GetModuleFileNameW(0, self, 32768), code = 128;
    swprintf(line, 32768 + 64, L"\"%ls\" --child %d %llu", self, (int)(t - s_tests), (unsigned long long)(uintptr_t)s_shared);
    STARTUPINFOW start = { sizeof start };
    PROCESS_INFORMATION p;
    st->started = 0;
    if (!n || n >= 32768 || !CreateProcessW(self, line, 0, 0, TRUE, 0, 0, 0, &start, &p)) { fprintf(stderr, "cannot start a process (error %lu)\n", GetLastError()); exit(2); }
    while (WaitForSingleObject(p.hProcess, 20) == WAIT_TIMEOUT) {
        int64_t began = st->started;
        if (began && clock_ns() - began > st->timeout_ms * (int64_t)1000000) TerminateProcess(p.hProcess, EXIT_TIMEOUT);
    }
    GetExitCodeProcess(p.hProcess, &code);
    CloseHandle(p.hThread); CloseHandle(p.hProcess);
    if (code == EXIT_TIMEOUT && !st->quiet) printf("  no result after %g s\n", st->timeout_ms / 1000.0);
    if (code >= 0xc0000000u && !st->quiet) printf("  killed by exception 0x%08lx\n", code);
    return (int)code;
}
static void enter_child(int argc, char** argv) {
    if (argc != 4 || strcmp(argv[1], "--child") != 0) return;
    s_shared = (HANDLE)(uintptr_t)strtoull(argv[3], 0, 10);
    st = open_state();
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    if (st->quiet) { freopen("NUL", "w", stdout); freopen("NUL", "w", stderr); }
    run_child(&s_tests[atoi(argv[2])]);
    fflush(stdout); fflush(stderr);
    _exit(0);
}
// UTF-8 arguments: the ones `main` receives lost what the code page cannot write.
static char** utf8_arguments(int* argc) {
    wchar_t** wide = CommandLineToArgvW(GetCommandLineW(), argc);
    char** a = calloc((size_t)*argc + 1, sizeof *a);
    if (!wide || !a) { fprintf(stderr, "out of memory\n"); exit(2); }
    for (int i = 0; i < *argc; i++) a[i] = bs_from_wide(wide[i], -1, 0);
    LocalFree(wide);
    return a;
}
#else
static int spawn(const bs_test* t) {
    bs_flush();
    fflush(stdout); fflush(stderr);
    pid_t pid = fork();
    if (pid < 0) { perror("cannot start a process"); exit(2); }
    if (pid == 0) {
        if (getenv("BSHARP_FLUSH")) dup2(1, 2); // an editor shows each test's panic before its result
        if (st->quiet) { freopen("/dev/null", "w", stdout); freopen("/dev/null", "w", stderr); }
        run_child(t);
        _exit(0);
    }
    int status = 0;
    while (waitpid(pid, &status, 0) < 0) { }
    if (!WIFSIGNALED(status)) return WEXITSTATUS(status);
    int sig = WTERMSIG(status);
    if (sig == SIGALRM) { if (!st->quiet) printf("  no result after %g s\n", st->timeout_ms / 1000.0); return EXIT_TIMEOUT; }
    if (!st->quiet) printf("  killed by signal %d (%s)\n", sig, strsignal(sig));
    return 128 + sig;
}
static state* new_state(void) {
    void* p = mmap(0, sizeof(state), PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    if (p == MAP_FAILED) { perror("cannot allocate the test state"); exit(2); }
    return p;
}
#endif

// ---- shrinking ----

typedef struct { int len, spans, picks; uint64_t *val, *max; span* span; uint8_t *pick, *options; } tape;

static const bs_test* s_test;
static tape s_best;
static int s_code;           // exit code and kind of the failure being shrunk
static uint64_t s_what;
static int64_t s_probes, s_probe_max, s_hung, s_shrink_end;

static void save(tape* t) {
    if (!t->val) *t = (tape){ 0, 0, 0, malloc(sizeof st->val), malloc(sizeof st->max), malloc(sizeof st->span), malloc(sizeof st->sched.pick), malloc(sizeof st->sched.options) };
    if (!t->val || !t->max || !t->span || !t->pick || !t->options) { fprintf(stderr, "out of memory\n"); exit(2); }
    t->len = st->len; t->spans = st->spans;
    memcpy(t->val, st->val, sizeof(uint64_t) * (size_t)t->len);
    memcpy(t->max, st->max, sizeof(uint64_t) * (size_t)t->len);
    memcpy(t->span, st->span, sizeof(span) * (size_t)t->spans);
    t->picks = st->sched.len;
    memcpy(t->pick, st->sched.pick, (size_t)t->picks);
    memcpy(t->options, st->sched.options, (size_t)t->picks);
    while (t->picks > 0 && t->pick[t->picks - 1] == 0) t->picks--;
}
static void load(const tape* t) {
    st->replay = true; st->bound = -1;
    st->given = t->len;
    memcpy(st->val, t->val, sizeof(uint64_t) * (size_t)t->len);
    st->sched.prefix = t->picks;
    memcpy(st->sched.pick, t->pick, (size_t)t->picks);
}
static int switches(const uint8_t* p, int n) { int r = 0; for (int i = 0; i < n; i++) r += p[i] != 0; return r; }

/// Simpler: fewer draws, then smaller numbers from the left, then fewer and earlier task switches.
static bool simpler_than_best(void) {
    if (st->len != s_best.len) return st->len < s_best.len;
    for (int i = 0; i < st->len; i++) if (st->val[i] != s_best.val[i]) return st->val[i] < s_best.val[i];
    int n = st->sched.len;
    while (n > 0 && st->sched.pick[n - 1] == 0) n--;
    int a = switches(st->sched.pick, n), b = switches(s_best.pick, s_best.picks);
    if (a != b) return a < b;
    if (n != s_best.picks) return n < s_best.picks;
    return memcmp(st->sched.pick, s_best.pick, (size_t)n) < 0;
}
static bool shrinking(void) { return s_probes < s_probe_max && s_hung < 25 && clock_ns() < s_shrink_end; }
/// Runs what `st` holds. If it fails in the same way and is simpler, it becomes the best.
static bool probe(void) {
    if (!shrinking()) return false;
    s_probes++;
    int code = spawn(s_test);
    s_hung += code == EXIT_TIMEOUT;
    if (code != s_code || st->what != s_what || !simpler_than_best()) return false;
    save(&s_best);
    return true;
}
static void cut(int from, int to) { // copies the best without [from, to)
    load(&s_best);
    memmove(st->val + from, st->val + to, sizeof(uint64_t) * (size_t)(s_best.len - to));
    st->given = s_best.len - (to - from);
}
static bool set(int i, uint64_t v) { load(&s_best); st->val[i] = v; return probe(); }

static bool drop_spans(void) {
    bool any = false;
    for (int i = 0; i < s_best.spans && shrinking(); i++) {
        span s = s_best.span[i];
        if (s.end <= s.start) continue;
        // Neighbours of the same kind first go in groups: 8, 4, 2, 1.
        for (int n = 8; n > 0; n /= 2) {
            int end = s.end, k = 1;
            for (int j = i + 1; j < s_best.spans && k < n; j++)
                if (s_best.span[j].parent == s.parent && s_best.span[j].kind == s.kind && s_best.span[j].start == end) { end = s_best.span[j].end; k++; }
            if (k < n) continue;
            cut(s.start, end);
            if (probe()) { any = true; i--; break; }
        }
    }
    return any;
}
/// A value replaced by one of the same type that it contains: the way to cut a tree down to a branch.
static bool hoist_spans(void) {
    bool any = false;
    for (int i = 0; i < s_best.spans && shrinking(); i++) {
        span s = s_best.span[i];
        for (int j = i + 1; j < s_best.spans && s_best.span[j].start < s.end; j++) {
            span c = s_best.span[j];
            if (c.kind != s.kind || c.end > s.end || c.end - c.start >= s.end - s.start || c.end <= c.start) continue;
            cut(s.start, s.end);
            int n = c.end - c.start;
            memmove(st->val + s.start + n, st->val + s.start, sizeof(uint64_t) * (size_t)(st->given - s.start));
            memcpy(st->val + s.start, s_best.val + c.start, sizeof(uint64_t) * (size_t)n);
            st->given += n;
            if (probe()) { any = true; i--; break; }
        }
    }
    return any;
}
static bool drop_blocks(void) {
    bool any = false;
    for (int n = 8; n > 0; n /= 2)
        for (int i = s_best.len - n; i >= 0 && shrinking(); i--) {
            if (i + n > s_best.len) continue;
            cut(i, i + n);
            any |= probe();
        }
    return any;
}
static bool lower_values(void) {
    bool any = false;
    for (int i = 0; i < s_best.len && shrinking(); i++) {
        if (s_best.val[i] == 0) continue;
        // The simplest values first: a failure may need an odd number, or a negative one, that halving steps over.
        bool found = false;
        for (uint64_t v = 0; v <= 4 && v < s_best.val[i] && !found; v++) found = set(i, v);
        if (found) { any = true; continue; }
        // Binary search for the smallest that still fails. Steps are even first, because the last bit is the sign of a signed number.
        for (uint64_t step = 4; step > 0; step /= 2) {
            uint64_t passes = s_best.val[i] / step + 1; // in steps below the current value
            while (i < s_best.len && passes > 1 && shrinking()) {
                uint64_t d = passes / 2, v = s_best.val[i];
                if (d * step > v) d = v / step;
                if (d == 0) break;
                if (set(i, v - d * step)) { any = true; passes -= d; } else passes = d;
            }
            if (i >= s_best.len) break;
        }
    }
    return any;
}
/// Changes to two numbers together: equal ones, neighbours out of order, and one lowered while the other grows.
static bool lower_pairs(void) {
    bool any = false;
    for (int i = 0; i < s_best.len && shrinking(); i++) {
        if (s_best.val[i] == 0 || s_best.max[i] == 1) continue;
        for (int j = i + 1; j < s_best.len && j < i + 24 && shrinking(); j++) {
            if (s_best.max[j] != s_best.max[i]) continue;
            uint64_t a = s_best.val[i], b = s_best.val[j];
            if (a == b) {
                for (uint64_t d = a; d > 0; d /= 2) {
                    load(&s_best); st->val[i] = a - d; st->val[j] = b - d;
                    if (probe()) { any = true; break; }
                }
            } else if (a > b) { load(&s_best); st->val[i] = b; st->val[j] = a; any |= probe(); }
            if (i >= s_best.len || j >= s_best.len) break;
            a = s_best.val[i]; b = s_best.val[j];
            for (uint64_t d = a; d > 0; d /= 2) {
                if (b > s_best.max[j] - d) continue;
                load(&s_best); st->val[i] = a - d; st->val[j] = b + d;
                if (probe()) { any = true; break; }
            }
            if (i >= s_best.len) break;
        }
    }
    return any;
}
static bool lower_schedule(void) {
    if (s_best.picks == 0) return false;
    load(&s_best); st->sched.prefix = 0;
    if (probe()) return true;
    bool any = false;
    for (int n = s_best.picks; n > 0; n /= 2)
        for (int i = 0; i < s_best.picks && shrinking(); i += n) {
            int m = n < s_best.picks - i ? n : s_best.picks - i;
            if (switches(s_best.pick + i, m) == 0) continue;
            load(&s_best);
            memset(st->sched.pick + i, 0, (size_t)m);
            any |= probe();
        }
    for (int i = 0; i < s_best.picks && shrinking(); i++) {
        while (i < s_best.picks && s_best.pick[i] > 1) { load(&s_best); st->sched.pick[i] = 1; if (!probe()) break; any = true; }
        // The same switch, as early as possible.
        if (i > 0 && i < s_best.picks && s_best.pick[i] && !s_best.pick[i - 1]) {
            load(&s_best); st->sched.pick[i - 1] = st->sched.pick[i]; st->sched.pick[i] = 0;
            if (probe()) { any = true; i -= i > 1 ? 2 : 1; }
        }
    }
    return any;
}

// ---- replay tokens ----

// "bs1_", then in base 64 with 7 bits per number: draws, their values, task switches as (distance, choice).
static const char s_digits[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

static void put_number(bs_sbuf* b, uint64_t v) { do { char c = (char)((v & 127) | (v > 127 ? 128 : 0)); bs_buf_add(b, &c, 1); v >>= 7; } while (v); }
static void print_token(const tape* t) {
    bs_sbuf b = { 0 };
    put_number(&b, (uint64_t)t->len);
    for (int i = 0; i < t->len; i++) put_number(&b, t->val[i]);
    for (int i = 0, last = -1; i < t->picks; i++) if (t->pick[i]) { put_number(&b, (uint64_t)(i - last)); put_number(&b, t->pick[i]); last = i; }
    printf("bs1_");
    uint32_t acc = 0;
    int bits = 0;
    for (int64_t i = 0; i < b.len; i++) {
        acc = acc << 8 | (uint8_t)b.p[i]; bits += 8;
        while (bits >= 6) { bits -= 6; putchar(s_digits[acc >> bits & 63]); }
    }
    if (bits) putchar(s_digits[acc << (6 - bits) & 63]);
    bs_str done = bs_buf_done(&b);
    bs_str_drop(&done);
}
typedef struct { const char* p; uint32_t acc; int bits; bool bad; } reader;
static int get_byte(reader* r) {
    while (r->bits < 8) {
        const char* d = *r->p ? strchr(s_digits, *r->p) : 0;
        if (!d) { if (*r->p) r->bad = true; return -1; }
        r->acc = r->acc << 6 | (uint32_t)(d - s_digits); r->bits += 6; r->p++;
    }
    r->bits -= 8;
    return (int)(r->acc >> r->bits & 255);
}
static bool get_number(reader* r, uint64_t* v) {
    *v = 0;
    for (int s = 0; s < 70; s += 7) {
        int c = get_byte(r);
        if (c < 0) { if (s) r->bad = true; return false; }
        *v |= (uint64_t)(c & 127) << (s < 64 ? s : 63);
        if (c < 128) return true;
    }
    r->bad = true;
    return false;
}
/// Loads a token into the state. False when it is damaged.
static bool load_token(const char* token) {
    if (strncmp(token, "bs1_", 4) != 0) return false;
    reader r = { token + 4, 0, 0, false };
    uint64_t n, v;
    if (!get_number(&r, &n) || n > TAPE_MAX) return false;
    for (uint64_t i = 0; i < n; i++) { if (!get_number(&r, &v)) return false; st->val[i] = v; }
    memset(st->sched.pick, 0, sizeof st->sched.pick);
    int64_t at = -1;
    while (get_number(&r, &n)) {
        if (!get_number(&r, &v) || n == 0 || n >= BS_TRACE_MAX || at + (int64_t)n >= BS_TRACE_MAX || v > 255) return false;
        at += (int64_t)n;
        st->sched.pick[at] = (uint8_t)v;
    }
    st->replay = true; st->bound = -1;
    st->given = 0;
    reader again = { token + 4, 0, 0, false };
    get_number(&again, &n);
    st->given = (int32_t)n;
    st->sched.prefix = (int)(at + 1);
    return !r.bad;
}

// ---- parent ----

typedef struct {
    const char *only, *replay, *command, *report, *indices;
    int64_t seed, seeds, trials, shrink, seconds, timeout, bound, unchanged;
    bool threads, list;
} options;
static options s_opt;

static void reset(void) {
    st->threads = s_opt.threads; st->quiet = st->show = st->replay = false;
    st->bound = -1;
    st->seed = (uint64_t)s_opt.seed;
    st->first = 0; st->last = 1;
    st->deadline = 0;
    st->given = 0;
    st->passed = 0;
    st->sched.prefix = 0;
    st->full = false;
}

/// Shrinks the failure in `st` and shows the result. Returns false when it cannot be repeated.
static bool explain(const bs_test* t, int code, int64_t took) {
    s_test = t; s_code = code; s_what = st->what; s_probes = s_hung = 0;
    s_probe_max = s_opt.shrink;
    s_shrink_end = clock_ns() + 120 * 1000000000ll; // the counts end it first, so a slow machine finds the same case
    save(&s_best);
    int64_t trial = st->trial;
    int timeout = st->timeout_ms;
    // A candidate that loops forever should not take the whole limit.
    int64_t limit = code == EXIT_TIMEOUT ? 200 : 1000 + took / 1000000 * 20;
    if (timeout == 0 || limit < timeout) st->timeout_ms = (int)limit;
    st->quiet = true;
    st->first = trial; st->last = trial + 1;
    st->deadline = 0;
    load(&s_best);
    bool repeats = spawn(t) == code && st->what == s_what;
    if (repeats) {
        save(&s_best);
        for (bool any = true; any && shrinking();) {
            any = drop_spans();
            any |= hoist_spans();
            any |= lower_values();
            any |= lower_pairs();
            if (!any) any = drop_blocks();
            any |= lower_schedule();
        }
    }
    load(&s_best);
    st->quiet = false; st->show = true;
    if (code == EXIT_TIMEOUT) st->timeout_ms = timeout && timeout < 1000 ? timeout : 1000;
    spawn(t);
    int n = switches(s_best.pick, s_best.picks);
    if (n) printf("  with %d task switch%s\n", n, n == 1 ? "" : "es");
    if (!repeats) printf("  this failure did not happen again: the test depends on something besides its input\n");
    else { printf("  replay: %s \"%s\" --replay ", s_opt.command, t->name); print_token(&s_best); printf("\n"); }
    printf("FAIL %s", t->name);
    if (t->property) printf(" (case %" PRId64 ")", trial + 1);
    printf("\n");
    st->timeout_ms = timeout;
    return repeats;
}

/// Visits every schedule with at most `bound` preemptions, depth first. Returns the exit code of the first failure.
static int explore(const bs_test* t, int64_t* schedules, int64_t* took) {
    st->quiet = true;
    st->bound = (int)s_opt.bound;
    st->sched.prefix = 0;
    for (;;) {
        ++*schedules;
        int64_t start = clock_ns();
        int code = spawn(t);
        *took = clock_ns() - start;
        if (code != 0) return code;
        bs_trace* s = &st->sched;
        int d = s->len - 1;
        while (d >= 0 && s->pick[d] + 1 >= s->options[d]) d--;
        if (d < 0) return 0;
        s->pick[d]++;
        s->prefix = d + 1;
    }
}

static bool check_reached(const bs_test* t) {
    bool ok = true;
    for (int i = 0; i < st->reaches; i++)
        if (st->reach[i].hits == 0) {
            printf("  \"%s\" never happened\n", st->reach[i].name);
            ok = false;
        }
    if (!ok) printf("FAIL %s\n", t->name);
    return ok;
}

static bool run_property(const bs_test* t, char* note, size_t size) {
    int64_t trials = s_opt.trials ? s_opt.trials : t->trials ? t->trials : 100;
    int64_t rejected = 0, start = clock_ns(), schedules = 0, end = 0;
    if (s_opt.seconds) { end = start + s_opt.seconds * 1000000000ll; if (!s_opt.trials) trials = INT64_MAX / 2; }
    if (s_opt.bound >= 0 && trials > 20) trials = 20;
    st->reaches = 0;
    for (const char* const* r = t->replays; r && *r; r++) {
        reset();
        if (!load_token(*r)) { printf("  damaged replay token: %s\nFAIL %s\n", *r, t->name); return false; }
        st->quiet = true;
        int64_t began = clock_ns();
        int code = spawn(t);
        if (code != 0 && code != EXIT_REJECTED) { explain(t, code, clock_ns() - began); return false; }
    }
    st->reaches = 0;
    int64_t passed = 0;
    for (int64_t next = 0; passed < trials;) {
        reset();
        st->quiet = true;
        st->first = next; st->last = next + (s_opt.bound >= 0 ? 1 : trials - passed);
        st->deadline = end;
        int64_t began = clock_ns(), took = 0;
        int code = s_opt.bound >= 0 ? explore(t, &schedules, &took) : spawn(t);
        if (s_opt.bound < 0) took = (clock_ns() - began) / (st->trial - next + 1);
        passed += s_opt.bound >= 0 ? code == 0 : st->passed;
        if (code == EXIT_REJECTED) rejected++;
        else if (code != 0) { explain(t, code, took); return false; }
        next = st->trial + 1;
        if (end && clock_ns() > end) break;
        if (rejected > 1000 && rejected > passed * 20) {
            printf("  only %" PRId64 " of %" PRId64 " cases met the assumptions%s\nFAIL %s\n", passed, passed + rejected, st->full ? "; some drew too many values" : "", t->name);
            return false;
        }
    }
    if (!check_reached(t)) return false;
    int n = snprintf(note, size, " (%" PRId64 " case%s", passed, passed == 1 ? "" : "s");
    if (rejected) n += snprintf(note + n, size - (size_t)n, ", %" PRId64 " discarded", rejected);
    if (schedules) n += snprintf(note + n, size - (size_t)n, ", %" PRId64 " schedules", schedules);
    snprintf(note + n, size - (size_t)n, ")");
    return true;
}

static bool run_plain(const bs_test* t, char* note, size_t size) {
    st->reaches = 0;
    if (s_opt.bound >= 0) {
        int64_t n = 0, took = 0;
        reset();
        int code = explore(t, &n, &took);
        if (code != 0) { explain(t, code, took); return false; }
        snprintf(note, size, " (%" PRId64 " schedule%s)", n, n == 1 ? "" : "s");
        return check_reached(t);
    }
    for (int64_t s = s_opt.seed; s < s_opt.seed + s_opt.seeds; s++) {
        reset();
        st->seed = (uint64_t)s;
        // The first run shows its output; so does everything under real threads, which cannot be repeated.
        st->quiet = s != s_opt.seed && !s_opt.threads;
        int64_t began = clock_ns();
        int code = spawn(t);
        if (code == 0) continue;
        if (st->quiet) explain(t, code, clock_ns() - began); else printf("FAIL %s\n", t->name);
        return false;
    }
    return s_opt.seeds < 2 || check_reached(t);
}

static bool run_replay(const bs_test* t) {
    reset();
    if (!load_token(s_opt.replay)) { printf("damaged replay token: %s\n", s_opt.replay); return false; }
    st->show = true;
    return spawn(t) == 0;
}

/// The debugger runs one test, by its full name, in the process it already controls.
static int run_here(const bs_test* tests, int count, const char* name) {
    for (int i = 0; i < count; i++) {
        const bs_test* t = &tests[i];
        if (strcmp(t->name, name) != 0) continue;
        reset();
        st->seed = (uint64_t)s_opt.seed;
        st->threads = s_opt.threads;
        st->timeout_ms = 0;
        st->last = s_opt.trials ? s_opt.trials : t->property ? t->trials ? t->trials : 100 : 1;
        if (s_opt.replay && !load_token(s_opt.replay)) { printf("damaged replay token: %s\n", s_opt.replay); return 1; }
        run_child(t);
        printf("ok   %s\n", name);
        return 0;
    }
    printf("no test is called \"%s\"\n", name);
    return 1;
}

static bool wanted(int i) {
    if (!s_opt.indices) return true;
    for (const char* p = s_opt.indices; *p;) {
        char* end;
        if (strtol(p, &end, 10) == i && end != p) return true;
        p = *end ? end + 1 : end;
    }
    return false;
}

static const char* usage =
    "options after --: [name] [--list] [--trials N] [--for SECONDS] [--seed N] [--seeds N] [--explore [N]] [--threads]\n"
    "                  [--replay TOKEN] [--shrink N] [--timeout SECONDS]\n";

int bs_test_main(const bs_test* tests, int count, int argc, char** argv) {
    s_tests = tests;
    bs_failure_hook = on_failure;
#ifdef __wasm__
    if (argc > 2 && strcmp(argv[1], "--child") == 0) {
        st = new_state();
        host_enter_child(st, sizeof *st);
        run_child(&tests[atoi(argv[2])]);
        return 0;
    }
#endif
#ifdef _WIN32
    argv = utf8_arguments(&argc);
    enter_child(argc, argv);
#endif
    options* o = &s_opt;
    *o = (options){ .seeds = 1, .bound = -1, .shrink = 4000, .timeout = 60, .command = "bsharp test ... -k" };
    for (int i = 1; i < argc; i++) {
        const char *a = argv[i], *v = i + 1 < argc ? argv[i + 1] : 0;
        bool number = v && v[0] >= '0' && v[0] <= '9';
        struct { const char* name; int64_t* to; int64_t bare; } ns[] = {
            { "--seed", &o->seed, -1 }, { "--seeds", &o->seeds, 100 }, { "--trials", &o->trials, -1 }, { "--explore", &o->bound, 2 }, { "--shrink", &o->shrink, -1 },
            { "--for", &o->seconds, -1 }, { "--timeout", &o->timeout, -1 }, { "--unchanged", &o->unchanged, -1 } };
        struct { const char* name; const char** to; } ts[] = { { "--replay", &o->replay }, { "--command", &o->command }, { "--report", &o->report }, { "--only", &o->indices } };
        bool known = false;
        for (size_t k = 0; k < sizeof ns / sizeof *ns && !known; k++)
            if (strcmp(a, ns[k].name) == 0 && (number || ns[k].bare >= 0)) { *ns[k].to = number ? atoll(v) : ns[k].bare; i += number; known = true; }
        for (size_t k = 0; k < sizeof ts / sizeof *ts && !known; k++)
            if (strcmp(a, ts[k].name) == 0 && v) { *ts[k].to = v; i++; known = true; }
        if (known) continue;
        if (strcmp(a, "--threads") == 0) o->threads = true;
        else if (strcmp(a, "--list") == 0) o->list = true;
        else if (a[0] != '-' && !o->only) o->only = a;
        else { fprintf(stderr, "unknown or incomplete option: %s\n%s", a, usage); return 2; }
    }
    const char* here = getenv("BSHARP_DEBUG_TEST");
    if (here) { st = new_state(); return run_here(tests, count, here); }
    // A full name wins over the tests that merely contain it.
    bool exact = false;
    for (int i = 0; i < count && o->only; i++) exact |= strcmp(tests[i].name, o->only) == 0;
    FILE* report = o->report ? fopen(o->report, "w") : 0;
    st = new_state();
    int failed = 0, ran = 0, skipped = 0;
    for (int i = 0; i < count; i++) {
        const bs_test* t = &tests[i];
        if (!wanted(i) || (o->only && (exact ? strcmp(t->name, o->only) != 0 : !strstr(t->name, o->only)))) continue;
        if (o->list) { printf("%s\n", t->name); ran++; continue; }
        if (t->skip && !o->replay) { printf("skip %s: %s\n", t->name, t->skip); skipped++; continue; }
        ran++;
        st->timeout_ms = t->timeout_ms ? t->timeout_ms : (int)(o->timeout * 1000);
        char note[96] = "";
        bool ok = o->replay ? run_replay(t) : t->property ? run_property(t, note, sizeof note) : run_plain(t, note, sizeof note);
        if (ok || o->replay) printf("%s %s%s\n", ok ? "ok  " : "FAIL", t->name, note);
        if (ok && report) fprintf(report, "%d\n", i);
        fflush(stdout);
        failed += !ok;
    }
    if (report) fclose(report);
    if (o->list) return 0;
    if (ran + skipped + o->unchanged == 0) { printf("no test matches\n"); return 2; }
    printf("%d passed, %d failed", ran - failed, failed);
    if (skipped) printf(", %d skipped", skipped);
    if (o->unchanged) printf(", %" PRId64 " unchanged", o->unchanged);
    printf("\n");
    fflush(stdout);
    return failed ? 1 : 0;
}
