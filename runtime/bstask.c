// Structured concurrency: tasks on OS threads, cancellation, waiting, and a deterministic scheduler.
//
// Normal mode: a task waits in a queue until one of a few threads, about as many as processors, runs it to its end. A task that has
// to wait halfway keeps its thread, which stops counting, so another one takes the next task. See "the queue" below.
// Deterministic mode (tests): the same threads pass a baton, so one task runs at a time. Every blocking or
// synchronising call is a scheduling point, the next task comes from a seed or an explored prefix, and time is virtual.
// WebAssembly: one thread, and a fiber for each task. The same scheduler picks who runs, in turns, on real time outside
// tests. Fibers switch by unwinding the stack to `run_fibers` and rewinding another one: the Asyncify pass of wasm-opt.
// Programs that never create a task are built without fibers (no BS_FIBERS) and pay nothing.
#ifdef __linux__
#define _GNU_SOURCE
#endif
#include "bsrt.h"
#include "bswin.h"
#include <errno.h>
#include <stdio.h>
#ifndef __wasm__
#define THREADS 1
#endif

#ifdef _WIN32
#include <process.h>
#include <stdatomic.h>
typedef SRWLOCK mutex;
typedef CONDITION_VARIABLE cond;
#define MUTEX_INIT SRWLOCK_INIT
#define COND_INIT CONDITION_VARIABLE_INIT
#define mutex_new(m) InitializeSRWLock(m)
#define mutex_free(m) ((void)0)
#define cond_new(c) InitializeConditionVariable(c)
#define LOCK(x) AcquireSRWLockExclusive(&(x))
#define UNLOCK(x) ReleaseSRWLockExclusive(&(x))
#define TRY_LOCK(x) TryAcquireSRWLockExclusive(&(x))
#define cond_signal(c) WakeConditionVariable(c)
#define cond_wait(c, m) SleepConditionVariableSRW(c, m, INFINITE, 0)
static void cond_wait_for(cond* c, mutex* m, int64_t ns) {
    int64_t ms = (ns + 999999) / 1000000;
    SleepConditionVariableSRW(c, m, ms > 3600000 ? 3600000 : (DWORD)ms, 0);
}
static int64_t real_now(void) {
    static int64_t rate;
    LARGE_INTEGER t;
    if (!rate) { QueryPerformanceFrequency(&t); rate = t.QuadPart; }
    QueryPerformanceCounter(&t);
    return t.QuadPart / rate * 1000000000 + t.QuadPart % rate * 1000000000 / rate;
}
#else
#include <poll.h>
#include <time.h>
#include <unistd.h>
static int64_t real_now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return (int64_t)t.tv_sec * 1000000000 + t.tv_nsec; }
#ifdef THREADS
#include <pthread.h>
#include <sched.h>
#include <stdatomic.h>
typedef pthread_mutex_t mutex;
typedef pthread_cond_t cond;
#define MUTEX_INIT PTHREAD_MUTEX_INITIALIZER
#define COND_INIT PTHREAD_COND_INITIALIZER
#define mutex_new(m) pthread_mutex_init(m, 0)
#define mutex_free(m) pthread_mutex_destroy(m)
#define cond_new(c) pthread_cond_init(c, 0)
#define LOCK(x) pthread_mutex_lock(&(x))
#define UNLOCK(x) pthread_mutex_unlock(&(x))
#define TRY_LOCK(x) (pthread_mutex_trylock(&(x)) == 0)
#define cond_signal(c) pthread_cond_signal(c)
#define cond_wait(c, m) pthread_cond_wait(c, m)
static void cond_wait_for(cond* c, mutex* m, int64_t ns) {
    struct timespec t;
    clock_gettime(CLOCK_REALTIME, &t);
    int64_t n = t.tv_nsec + ns % 1000000000;
    t.tv_sec += ns / 1000000000 + n / 1000000000; t.tv_nsec = n % 1000000000;
    pthread_cond_timedwait(c, m, &t);
}
#else
#define LOCK(x) ((void)0)
#define UNLOCK(x) ((void)0)
static void real_sleep(int64_t ns) { struct timespec t = { ns / 1000000000, ns % 1000000000 }; while (nanosleep(&t, &t) && errno == EINTR) { } }
#endif
#endif
#if defined THREADS || defined BS_FIBERS
#define SCHEDULER 1
#endif

#define FOREVER INT64_MAX

typedef struct bs_node bs_node;
typedef struct thr thr;

// Cancellation tree: tasks and scopes. Links are protected by `tree`.
struct bs_node {
    bs_node *parent, *child, *next, *prev;
    thr* _Atomic owner;       // who may be waiting inside this node
    _Atomic int cancelled;
    _Atomic int winner;       // race: 1 + index of the first to finish
    int live, limit;          // statement forks still running, and the maximum allowed
    thr* waiter;              // waiting for `live` to go down
    bs_node* linked;          // next node cancelled by the same source
    bs_node** source;         // what points to this node in that list
};

enum { RUNNABLE, BLOCKED, OUTSIDE };
struct thr {
#ifdef THREADS
    mutex m;
    cond c;
#endif
#ifdef BS_FIBERS
    struct { char *at, *end; } saved;  // Asyncify's record of the suspended stack
    char *memory, *sp;
    bool started;
#endif
    _Atomic int token;        // `unpark` was called: 1. Outside the deterministic mode, 2 says that the thread sleeps
#ifdef THREADS
    _Atomic int gate;         // the same, for a worker that waits for its next task
    unsigned misses;          // times in a row that waiting without sleeping was not enough
#endif
    _Atomic int polling;      // waiting on the system: `unpark` must interrupt it
#ifdef _WIN32
    SOCKET wake_socket;       // sends to itself; interrupts `select`
    HANDLE wake_event;        // interrupts waiting for a kernel object
#else
    int pipe[2];
    bool woken;               // there is something in `pipe`
#endif
    bs_node* node;            // innermost node of the running task
    int state;                // deterministic mode
    int64_t wake, out_real, out_clock;
    thr *next, *prev;
    int id;
    char* base;               // where its stack begins, about
    struct bs_task* _Atomic job;
    thr* idle;
};

typedef struct bs_task {
    bs_node node;
    bs_fn* body;
    _Atomic int done;
    thr* joiner;
    bs_node* scope;           // statement fork: the scope that counts it
    struct bs_task *ahead, *behind; // in the queue
    bool queued;
} bs_task;

#ifdef THREADS
static mutex tree = MUTEX_INIT, sched = MUTEX_INIT, pool = MUTEX_INIT;
static thr s_main = { MUTEX_INIT, COND_INIT };
static _Thread_local thr* t_me;
#else
static thr s_main;
static thr* t_me;
#endif
static bs_node s_root;

static thr* self(void) {
    if (!t_me) { char here; t_me = &s_main; s_main.base = &here; s_main.node = &s_root; s_root.owner = &s_main; }
    return t_me;
}

// ---- deterministic scheduler ----

static bool s_det;
static _Atomic int64_t s_clock; // read without `sched` too. Virtual time
#ifdef SCHEDULER
static thr* s_all;            // tasks known to the scheduler, in creation order
static thr* s_current;
static int s_ids, s_outside, s_preemptions, s_bound = -1;
static uint64_t s_seed;
static bs_trace* s_trace;

static int random_choice(int n) {
    s_seed += 0x9e3779b97f4a7c15ull;
    return (int)(bs_mix(s_seed) % (uint64_t)n);
}
/// One of `n` options. `fixed`: only option 0 is allowed, but the decision still takes its place in the trace.
static int choose(int n, bool fixed) {
    if (n < 2) return 0;
    if (!s_trace) return fixed ? 0 : random_choice(n);
    int d = s_trace->len, c = 0;
    if (d < s_trace->prefix) c = s_trace->pick[d] < n ? s_trace->pick[d] : n - 1;
    else if (s_trace->random) c = random_choice(n);
    if (fixed) c = 0;
    if (d < BS_TRACE_MAX) {
        if (c > 255) c = 255;
        s_trace->pick[d] = (uint8_t)c;
        s_trace->options[d] = (uint8_t)(fixed ? 1 : n > 255 ? 255 : n);
        s_trace->len++;
    }
    return c;
}

#ifdef THREADS
#define TURNS s_det           // tasks run one at a time
static void hand_over(thr* me) { while (s_current != me) cond_wait(&me->c, &sched); }
#else
#define TURNS true
static void hand_over(thr* me);
#endif
static void wake_due(int64_t now) {
    for (thr* t = s_all; t; t = t->next) if (t->state == BLOCKED && t->wake <= now) t->state = RUNNABLE;
}

#ifdef BS_FIBERS
// Outside tests: in a circle, so everyone gets a turn, and a real sleep when all are waiting.
static void next_in_turn(thr* me) {
    for (;;) {
        wake_due(real_now());
        thr* from = me ? me->next : s_all;
        for (thr* t = from; t; t = t->next) if (t->state == RUNNABLE) { s_current = t; return; }
        for (thr* t = s_all; t != from; t = t->next) if (t->state == RUNNABLE) { s_current = t; return; }
        int64_t first = FOREVER;
        for (thr* t = s_all; t; t = t->next) if (t->wake < first) first = t->wake;
        if (first == FOREVER) bs_fail("deadlock: every task is waiting");
        int64_t left = first - real_now();
        if (left > 0) real_sleep(left);
    }
}
#endif

// Chooses who runs next. `me` can go on if it is runnable: option 0 of an exploration, so other choices are preemptions.
static void pick_next(thr* me) {
#ifdef BS_FIBERS
    if (!s_det) { next_in_turn(me); return; }
#endif
    for (;;) {
        int n = 0;
        bool mine = me && me->state == RUNNABLE;
        for (thr* t = s_all; t; t = t->next) n += t->state == RUNNABLE;
        if (n > 0) {
            int c = choose(n, mine && s_bound >= 0 && s_preemptions >= s_bound);
            thr* to = 0;
            if (mine && c == 0) to = me;
            else {
                if (mine) { c--; s_preemptions++; }
                for (thr* t = s_all; t; t = t->next) if (t->state == RUNNABLE && !(mine && t == me) && c-- == 0) { to = t; break; }
            }
            s_current = to;
#ifdef THREADS
            if (to != me) cond_signal(&to->c);
#endif
            return;
        }
        if (s_outside > 0) { s_current = 0; return; }
        int64_t first = FOREVER;
        for (thr* t = s_all; t; t = t->next) if (t->state == BLOCKED && t->wake < first) first = t->wake;
        if (first == FOREVER) bs_fail("deadlock: every task is waiting");
        if (first > s_clock) s_clock = first;
        wake_due(s_clock);
    }
}
static void switch_away(thr* me) {
    pick_next(me);
    hand_over(me);
}
static void det_add(thr* t) {
    t->id = s_ids++; t->state = RUNNABLE; t->token = false; t->next = 0;
    thr** p = &s_all; thr* prev = 0;
    while (*p) { prev = *p; p = &(*p)->next; }
    *p = t; t->prev = prev;
}
static void det_remove(thr* t) {
    if (t->prev) t->prev->next = t->next; else s_all = t->next;
    if (t->next) t->next->prev = t->prev;
}
/// Starts a run whose order is fixed by the seed and the trace.
void bs_deterministic(uint64_t seed, int bound, bs_trace* trace) {
    thr* me = self();
    s_det = true; s_seed = bs_mix(seed); s_bound = bound; s_trace = trace; s_clock = 0; s_ids = 0; s_preemptions = 0;
    s_all = 0; // called again for each case of a property test, when no other task is left
    det_add(me);
    s_current = me;
}
#else
void bs_deterministic(uint64_t seed, int bound, bs_trace* trace) { (void)seed; (void)bound; (void)trace; s_det = true; s_clock = 0; }
#endif

/// Scheduling point.
void bs_yield(void) {
#ifdef SCHEDULER
#ifdef BS_FIBERS
    // Outside tests a switch costs more than what most callers do, and it is only there so that a loop cannot starve the rest.
    static uint32_t s_calls;
    if (!s_det && ++s_calls % 64) return;
#else
    if (!s_det) return;
#endif
    thr* me = self();
    LOCK(sched);
    switch_away(me);
    UNLOCK(sched);
#endif
}

/// Gives the turn away.
void bs_task_yield(void) {
#ifdef BS_FIBERS
    switch_away(self());
#else
    bs_yield();
#endif
}

#ifdef THREADS
static void rest(void);
static void go_on(void);
#endif
/// Around a blocking system call, so other tasks may run meanwhile.
void bs_block_enter(void) {
#ifdef THREADS
    if (!s_det) { rest(); return; }
    thr* me = self();
    LOCK(sched);
    me->state = OUTSIDE; s_outside++;
    me->out_real = real_now(); me->out_clock = s_clock;
    pick_next(me);
    UNLOCK(sched);
#endif
}
void bs_block_exit(void) {
#ifdef THREADS
    if (!s_det) { go_on(); return; }
    thr* me = self();
    int e = errno;
#ifdef _WIN32
    DWORD last = GetLastError();
#endif
    LOCK(sched);
    me->state = RUNNABLE; s_outside--;
    // Real waiting moves the virtual clock too, or time limits on sockets and processes would never pass.
    int64_t now = me->out_clock + (real_now() - me->out_real);
    if (now > s_clock) s_clock = now;
    wake_due(s_clock);
    if (!s_current) pick_next(0);
    hand_over(me);
    UNLOCK(sched);
#ifdef _WIN32
    SetLastError(last);
#endif
    errno = e;
#endif
}

// ---- parking ----

#ifdef THREADS
static _Atomic int s_queued;  // tasks that nobody runs yet
static inline void relax(void) {
#if defined __x86_64__ || defined __i386__
    __builtin_ia32_pause();
#elif defined __aarch64__
    __asm__ volatile("yield");
#endif
}
// Putting a thread to sleep and waking it takes some microseconds, and the answer of another processor often comes sooner. So a thread
// looks for that long before it sleeps. At most half of the processors do this, and a thread for which it does not pay off tries less.
enum { SPIN_NS = 5000 };
static void look_ahead(thr* me, _Atomic int* s) {
    static _Atomic int spinning;
    if (*s || s_queued || (me->misses > 8 && me->misses++ % 16)) return;
    if (spinning++ < bs_width() / 2) {
        int64_t end = real_now() + SPIN_NS;
        do for (int i = 0; i < 16 && !*s; i++) relax(); while (!*s && real_now() < end);
        me->misses = *s ? 0 : me->misses + 1;
    }
    spinning--;
}
static void park_on(thr* me, _Atomic int* s, int64_t ns, bool ahead) {
    if (ahead) look_ahead(me, s);
    int called = 1, none = 0;
    if (atomic_compare_exchange_strong(s, &called, 0)) return;
    bool counts = s == &me->token;
    if (counts) rest();
    LOCK(me->m);
    if (atomic_compare_exchange_strong(s, &none, 2)) {
        if (ns == FOREVER) while (*s == 2) cond_wait(&me->c, &me->m);
        else {
            if (ns > 1000000000ll * 86400 * 365) ns = 1000000000ll * 86400 * 365;
            for (int64_t end = real_now() + ns, left = ns; *s == 2 && left > 0; left = end - real_now()) cond_wait_for(&me->c, &me->m, left);
        }
    }
    *s = 0;
    UNLOCK(me->m);
    if (counts) go_on();
}
static void unpark_on(thr* t, _Atomic int* s) {
    if (atomic_exchange(s, 1) != 2) return;
    LOCK(t->m); // it decided to sleep; now it does
    UNLOCK(t->m);
    cond_signal(&t->c);
}
/// For a mutex that whoever woke this thread is about to release.
static void lock_soon(mutex* m) {
    for (int i = 0; i < 50; i++) { if (TRY_LOCK(*m)) return; relax(); }
    LOCK(*m);
}
#endif

/// Waits for an `unpark` or the time limit. May wake up for no reason: callers check their condition in a loop.
static void park_until(thr* me, int64_t ns, bool ahead) {
    (void)ahead;
#ifdef SCHEDULER
    if (TURNS) {
        LOCK(sched);
        if (!me->token) {
            int64_t now = s_det ? s_clock : real_now();
            me->state = BLOCKED;
            me->wake = ns == FOREVER || ns > FOREVER - now ? FOREVER : now + ns;
            switch_away(me);
        }
        me->token = false;
        UNLOCK(sched);
        return;
    }
#endif
#ifdef THREADS
    park_on(me, &me->token, ns, ahead);
#elif !defined SCHEDULER
    if (ns == FOREVER) bs_fail("deadlock: every task is waiting");
    if (s_det) s_clock += ns; else real_sleep(ns);
#endif
}
static void park(thr* me, int64_t ns) { park_until(me, ns, true); }
#ifdef THREADS
#ifdef _WIN32
static void wake_poll(thr* t) {
    int p = t->polling;
    if (p == 1) send(t->wake_socket, "", 1, 0);
    else if (p == 2) SetEvent(t->wake_event);
}
#else
static void wake_poll(thr* t) { if (t->polling && write(t->pipe[1], "", 1) < 0) { } }
#endif
#else
static void wake_poll(thr* t) { (void)t; }
#endif
static void unpark(thr* t) {
    if (!t) return;
#ifdef SCHEDULER
    if (TURNS) {
        LOCK(sched);
        t->token = true;
        if (t->state == BLOCKED) t->state = RUNNABLE;
        UNLOCK(sched);
        wake_poll(t);
        return;
    }
#endif
#ifdef THREADS
    unpark_on(t, &t->token);
    wake_poll(t);
#endif
}

// What a thread waits on besides `fd`, so that `unpark` can interrupt it: a socket or an event on Windows, a pipe elsewhere.
// `look` waits up to `ms` for `fd`, and for the interruption too when `ms` is not 0: 1 ready, 0 not ready, -1 error.
#ifdef _WIN32
static BOOL CALLBACK start_sockets(INIT_ONCE* o, void* p, void** c) { (void)o; (void)p; (void)c; WSADATA d; return WSAStartup(MAKEWORD(2, 2), &d) == 0; }
void bs_net_start(void) {
    static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
    if (!InitOnceExecuteOnce(&once, start_sockets, 0, 0)) bs_fail("cannot start Windows Sockets");
}
static bool can_wake(thr* me, int events) {
    if (!events) return me->wake_event || (me->wake_event = CreateEventW(0, FALSE, FALSE, 0));
    if (me->wake_socket) return true;
    bs_net_start();
    SOCKET s = WSASocketW(AF_INET, SOCK_DGRAM, 0, 0, 0, WSA_FLAG_OVERLAPPED | WSA_FLAG_NO_HANDLE_INHERIT);
    struct sockaddr_in a = { .sin_family = AF_INET, .sin_addr.s_addr = htonl(INADDR_LOOPBACK) };
    int n = sizeof a;
    u_long on = 1;
    if (s == INVALID_SOCKET) return false;
    if (bind(s, (struct sockaddr*)&a, n) || getsockname(s, (struct sockaddr*)&a, &n) || connect(s, (struct sockaddr*)&a, n) || ioctlsocket(s, FIONBIO, &on)) { closesocket(s); return false; }
    me->wake_socket = s;
    return true;
}
static int look(thr* me, int fd, int events, int ms) {
    if (!events) {
        HANDLE h[2] = { (HANDLE)(intptr_t)fd, me->wake_event };
        DWORD r = WaitForMultipleObjects(ms ? 2 : 1, h, FALSE, ms < 0 ? INFINITE : (DWORD)ms);
        return r == WAIT_FAILED ? -1 : r == WAIT_OBJECT_0;
    }
    SOCKET s = (SOCKET)(uint32_t)fd;
    fd_set r, w, x;
    FD_ZERO(&r); FD_ZERO(&w); FD_ZERO(&x);
    // A connection that fails is reported as an exception, never as writable.
    if (events & POLLIN) FD_SET(s, &r); else { FD_SET(s, &w); FD_SET(s, &x); }
    if (ms) FD_SET(me->wake_socket, &r);
    struct timeval t = { ms / 1000, ms % 1000 * 1000 };
    if (select(0, &r, &w, &x, ms < 0 ? 0 : &t) == SOCKET_ERROR) return -1;
    return FD_ISSET(s, &r) || FD_ISSET(s, &w) || FD_ISSET(s, &x);
}
static void drain(thr* me, int events) {
    char b[16];
    if (!events) ResetEvent(me->wake_event);
    else while (recv(me->wake_socket, b, sizeof b, 0) > 0) { }
}
#else
static int look(thr* me, int fd, int events, int ms) {
    struct pollfd p[2] = { { fd, (short)events, 0 }, { 0, 0, 0 } };
    nfds_t n = 1;
#ifdef THREADS
    if (ms) p[n++] = (struct pollfd){ me->pipe[0], POLLIN, 0 };
#endif
    int got = poll(p, n, ms);
    me->woken = p[1].revents != 0;
    return got < 0 ? (errno == EINTR ? 0 : -1) : p[0].revents != 0;
}
#ifdef THREADS
static bool can_wake(thr* me, int events) { (void)events; return me->pipe[1] || !pipe(me->pipe); }
static void drain(thr* me, int events) {
    (void)events;
    char b[16];
    if (me->woken && read(me->pipe[0], b, sizeof b) < 0) { }
    me->woken = false;
}
#endif
#endif

/// Waits for a file descriptor (POLLIN, POLLOUT): 0 ready, 1 out of time, 2 cancelled, -1 error in errno.
/// On Windows `fd` is a socket, or any kernel object when `events` is 0, and the error is in GetLastError.
int32_t bs_wait_fd(int32_t fd, int32_t events, int64_t deadline) {
    thr* me = self();
#ifdef THREADS
    if (!can_wake(me, events)) return -1;
#endif
    for (;;) {
        me->polling = events ? 1 : 2;
        int r = me->node->cancelled ? 2 : 0;
        if (r == 0) {
            int64_t left = deadline == FOREVER ? -1 : deadline - bs_now();
            int ms = left < 0 ? (deadline == FOREVER ? -1 : 0) : left > 1000000000ll * 3600 ? 3600000 : (int)((left + 999999) / 1000000);
#ifdef THREADS
            // The caller has already tried, so it waits at once. The deterministic scheduler looks first, because leaving it costs the fixed order.
            int got = s_det || ms == 0 ? look(me, fd, events, 0) : 0;
            // In turns there, so that the sleep of another task can end meanwhile.
            if (s_det && (ms < 0 || ms > 5)) ms = 5;
            if (got == 0 && ms != 0) { bs_block_enter(); got = look(me, fd, events, ms); bs_block_exit(); }
#elif defined BS_FIBERS
            int got = look(me, fd, events, 0);
            if (got == 0 && ms != 0) park(me, 1000000); // let others run meanwhile
#else
            int got = look(me, fd, events, ms);
#endif
            if (got < 0) r = -1;
            else if (got > 0) r = 3;
            else if (deadline != FOREVER && bs_now() >= deadline) r = 1;
        }
        me->polling = 0;
#ifdef THREADS
        if (r != -1) drain(me, events);
#endif
        if (r) return r == 3 ? 0 : r;
    }
}

/// Whether tasks take turns, as in tests.
bool bs_in_turns(void) { return s_det; }
int64_t bs_now(void) {
    if (s_det) return s_clock;
    return real_now();
}

// ---- cancellation tree ----

static void link_node(bs_node* n, bs_node* parent) {
    n->parent = parent;
    n->next = parent->child;
    if (n->next) n->next->prev = n;
    parent->child = n;
    if (parent->cancelled) n->cancelled = 1;
}
static void unlink_node(bs_node* n) {
    if (n->prev) n->prev->next = n->next; else n->parent->child = n->next;
    if (n->next) n->next->prev = n->prev;
}
static void cancel(bs_node* n) {
    n->cancelled = 1;
    if (n->owner) unpark(n->owner); // nobody, while the iterator that opened it is stopped at an item
    for (bs_node* c = n->child; c; c = c->next) if (!c->cancelled) cancel(c);
}
bool bs_cancelled(void) { bs_yield(); return self()->node->cancelled; }

int64_t bs_scope_enter(void) {
    thr* me = self();
    bs_node* n = bs_alloc(sizeof *n);
    n->owner = me;
    LOCK(tree);
    link_node(n, me->node);
    UNLOCK(tree);
    me->node = n;
    return (int64_t)(intptr_t)n;
}
void bs_scope_limit(int32_t n) { if (n < 1) bs_fail("a scope needs room for at least one task"); self()->node->limit = n; }
void bs_scope_cancel(int64_t h) {
    LOCK(tree);
    cancel((bs_node*)(intptr_t)h);
    UNLOCK(tree);
}
#ifdef THREADS
static bool run_here(bs_task* t, bs_node* scope);
#else
static bool run_here(bs_task* t, bs_node* scope) { (void)t; (void)scope; return false; }
#endif
static void wait_live(bs_node* n, int max) {
    thr* me = self();
    if (max == 0) while (run_here(0, n)) { }
    for (;;) {
        LOCK(tree);
        bool ok = n->live <= max;
        n->waiter = ok ? 0 : me;
        UNLOCK(tree);
        if (ok) return;
        park(me, FOREVER);
    }
}
/// An iterator stops at an item: whoever walks it is not inside its scope. The tasks go on.
void bs_scope_leave(int64_t h) {
    bs_node* n = (bs_node*)(intptr_t)h;
    LOCK(tree);
    unlink_node(n);
    n->next = n->prev = 0;
    n->owner = 0;
    UNLOCK(tree);
    self()->node = n->parent;
}
/// The iterator goes on, maybe in another task.
void bs_scope_return(int64_t h) {
    bs_node* n = (bs_node*)(intptr_t)h;
    thr* me = self();
    LOCK(tree);
    bool before = n->cancelled;
    n->owner = me;
    link_node(n, me->node);
    if (n->cancelled && !before) for (bs_node* c = n->child; c; c = c->next) if (!c->cancelled) cancel(c);
    UNLOCK(tree);
    me->node = n;
}
/// Waits for the statement forks and closes the scope.
void bs_scope_exit(int64_t h) {
    bs_node* n = (bs_node*)(intptr_t)h;
    wait_live(n, 0);
    LOCK(tree);
    unlink_node(n);
    if (n->source) { *n->source = n->linked; if (n->linked) n->linked->source = n->source; }
    UNLOCK(tree);
    self()->node = n->parent;
    bs_free(n);
}
/// True for the first caller: the winner of a race.
bool bs_scope_claim(int64_t h, int32_t index) {
    int none = 0;
    return __atomic_compare_exchange_n((int*)&((bs_node*)(intptr_t)h)->winner, &none, index + 1, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE);
}
int32_t bs_scope_winner(int64_t h) { return ((bs_node*)(intptr_t)h)->winner - 1; }

typedef struct { _Atomic int cancelled; bs_node* nodes; } source;
int64_t bs_source_new(void) { return (int64_t)(intptr_t)bs_alloc(sizeof(source)); }
void bs_source_free(int64_t h) { bs_free((void*)(intptr_t)h); }
bool bs_source_cancelled(int64_t h) { bs_yield(); return ((source*)(intptr_t)h)->cancelled; }
/// The current scope is cancelled together with the source.
void bs_source_link(int64_t h) {
    source* s = (source*)(intptr_t)h;
    bs_node* n = self()->node;
    LOCK(tree);
    n->linked = s->nodes; if (n->linked) n->linked->source = &n->linked;
    s->nodes = n; n->source = &s->nodes;
    if (s->cancelled) cancel(n);
    UNLOCK(tree);
}
void bs_source_cancel(int64_t h) {
    source* s = (source*)(intptr_t)h;
    LOCK(tree);
    s->cancelled = 1;
    for (bs_node* n = s->nodes; n; n = n->linked) cancel(n);
    UNLOCK(tree);
}

// ---- tasks ----

static void run_task(bs_task* t, thr* me) {
    me->node = &t->node;
    ((void(*)(bs_fn*))t->body->code)(t->body);
    bs_fn_drop(&t->body);
    LOCK(tree);
    unlink_node(&t->node);
    thr* wake;
    if (t->scope) {
        bs_node* scope = t->scope;
        bs_free(t); // first, because the program may end as soon as the scope does, and then counts what was not freed
        scope->live--;
        wake = scope->waiter;
    } else {
        wake = t->joiner;
        t->done = 1; // from here on, once `tree` is unlocked, the joiner may free `t`
    }
    UNLOCK(tree);
    unpark(wake);
}

#ifdef THREADS
static void start_thread(void* (*body)(void*), void* arg);
static thr* new_thr(void) {
    thr* w = calloc(1, sizeof *w);
    if (!w) bs_fail("out of memory");
    mutex_new(&w->m);
    cond_new(&w->c);
    return w;
}

// ---- the queue ----
//
// At most `s_width + s_extra` threads run tasks at a time, the main one included. A thread that waits (`rest`) does not count, and if
// there is something in the queue it calls another in its place. A thread without work looks for some for a moment before it sleeps:
// while one is looking (`s_seeking`), new tasks call nobody, and when it finds one it calls the next. All of this is decided with
// `pool` locked, except that `rest` first stops counting and then reads `s_queued`, and `launch` does the opposite.
//
// Threads can be busy for long with a computation or with foreign code that waits. When nobody has taken a task for 2 ms, a watcher
// allows more threads (`s_extra`), so that every task starts sooner or later whatever the others do.

static bs_task *s_first, *s_last;
static thr* s_idle;           // threads that sleep
static _Atomic int s_running = 1;
static int s_seeking, s_extra;
static unsigned s_taken;
static enum { NO_WATCHER, WATCHING, WATCHER_SLEEPS } s_watcher;
static cond s_watch = COND_INIT;

static void* worker(void* p);
static void* watcher(void* p);

static void enqueue(bs_task* t) {
    t->ahead = s_last;
    if (s_last) s_last->behind = t; else s_first = t;
    s_last = t;
    t->queued = true;
    s_queued++;
}
static void dequeue(bs_task* t) {
    if (t->ahead) t->ahead->behind = t->behind; else s_first = t->behind;
    if (t->behind) t->behind->ahead = t->ahead; else s_last = t->ahead;
    t->queued = false;
    s_queued--;
    s_taken++;
}

typedef struct { thr* thread; bool fresh, watcher; } call;
/// Whom to call for what is in the queue. With `pool` locked; `make` comes after unlocking it.
static call choose_call(void) {
    call c = { 0, false, false };
    if (!s_queued || s_seeking) return c;
    if (s_running < bs_width() + s_extra) {
        s_seeking++; // on behalf of the one called
        c.thread = s_idle;
        if (s_idle) s_idle = s_idle->idle; else c.fresh = true;
    } else if (s_watcher == NO_WATCHER) { s_watcher = WATCHING; c.watcher = true; }
    else if (s_watcher == WATCHER_SLEEPS) { s_watcher = WATCHING; cond_signal(&s_watch); }
    return c;
}
static void make(call c) {
    if (c.thread) unpark_on(c.thread, &c.thread->gate);
    else if (c.fresh) start_thread(worker, new_thr());
    else if (c.watcher) start_thread(watcher, 0);
}
static void call_another(void) {
    LOCK(pool);
    call c = choose_call();
    UNLOCK(pool);
    make(c);
}
static void rest(void) {
    int e = errno;
    s_running--;
    if (s_queued) call_another();
    errno = e;
}
static void go_on(void) { s_running++; }

static void* watcher(void* p) {
    (void)p;
    unsigned seen = 0;
    int quiet = 0;
    LOCK(pool);
    for (;;) {
        if (!s_queued) {
            if (s_extra) s_extra--;
            else if (++quiet > 50) { s_watcher = WATCHER_SLEEPS; while (s_watcher == WATCHER_SLEEPS) cond_wait(&s_watch, &pool); }
        } else if (s_taken == seen && !s_seeking) {
            quiet = 0;
            for (int n = 1 + s_extra / 2; n > 0 && s_queued; n--) {
                int over = s_running - bs_width();
                s_extra = (over > s_extra ? over : s_extra) + 1;
                call c = choose_call();
                if (!c.thread && !c.fresh) break;
                UNLOCK(pool);
                make(c);
                LOCK(pool);
            }
        } else quiet = 0;
        seen = s_taken;
        cond_wait_for(&s_watch, &pool, 2000000);
    }
    return 0;
}

static void* worker(void* p) {
    thr* me = p;
    char here;
    t_me = me;
    me->base = &here;
    bs_guard_thread(8 << 20);
    bool seeking = true, looked = true; // whoever called this thread counted it in `s_seeking`
    LOCK(pool);
    for (;;) {
        bs_task* t = s_first;
        // Threads that waited go on whether or not others took their place, so there can be too many.
        if (t && (seeking || s_running <= bs_width() + s_extra)) {
            dequeue(t);
            if (seeking) { seeking = false; s_seeking--; s_running++; }
            call c = choose_call();
            UNLOCK(pool);
            make(c);
            t->node.owner = me;
            run_task(t, me);
            looked = false;
            LOCK(pool);
            continue;
        }
        if (!seeking) s_running--;
        if (!looked && !t && !s_seeking) {
            if (!seeking) { seeking = true; s_seeking++; }
            UNLOCK(pool);
            look_ahead(me, &s_queued);
            looked = true;
            LOCK(pool);
            continue;
        }
        if (seeking) { seeking = false; s_seeking--; }
        call c = choose_call(); // it may have stopped being too many
        me->idle = s_idle; s_idle = me;
        UNLOCK(pool);
        make(c);
        park_on(me, &me->gate, FOREVER, false);
        seeking = true;
        LOCK(pool);
    }
    return 0;
}

/// Runs a task that nobody has started in the thread that waits for it: `t`, or the newest one of `scope`.
static bool run_here(bs_task* t, bs_node* scope) {
    char here;
    if (s_det || !s_queued) return false;
    thr* me = self();
    // Not when many of these are inside one another, because a thread of its own has a whole stack.
    int64_t used = me->base - &here;
    if (used > 256 << 10 || used < -(256 << 10)) return false;
    LOCK(pool);
    if (scope) t = s_last && s_last->scope == scope ? s_last : 0;
    bool mine = t && t->queued;
    if (mine) dequeue(t);
    UNLOCK(pool);
    if (!mine) return false;
    bs_node* before = me->node;
    t->node.owner = me;
    run_task(t, me);
    me->node = before;
    return true;
}

// ---- a thread for each task, for the deterministic mode ----

static thr* s_spare;
static void* turn_worker(void* p) {
    thr* me = p;
    t_me = me;
    bs_guard_thread(8 << 20);
    for (;;) {
        LOCK(sched); hand_over(me); UNLOCK(sched);
        run_task(me->job, me);
        LOCK(sched);
        det_remove(me);
        me->state = BLOCKED; me->token = 0;
        pick_next(0);
        UNLOCK(sched);
        LOCK(pool);
        me->job = 0;
        me->idle = s_spare; s_spare = me;
        UNLOCK(pool);
        while (!me->job) park_on(me, &me->gate, FOREVER, true);
    }
    return 0;
}
static void launch_in_turns(bs_task* t) {
    LOCK(pool);
    thr* w = s_spare;
    if (w) s_spare = w->idle;
    UNLOCK(pool);
    bool fresh = !w;
    if (fresh) w = new_thr();
    w->token = 0;
    t->node.owner = w;
    LOCK(sched); det_add(w); UNLOCK(sched);
    w->job = t;
    if (fresh) start_thread(turn_worker, w); else unpark_on(w, &w->gate);
    bs_yield();
}

static void launch(bs_task* t) {
    if (s_det) { launch_in_turns(t); return; }
    LOCK(pool);
    enqueue(t);
    call c = choose_call();
    UNLOCK(pool);
    make(c);
}

#ifdef _WIN32
typedef struct { void* (*body)(void*); void* arg; } start;
static unsigned __stdcall started(void* p) { start s = *(start*)p; free(p); s.body(s.arg); return 0; }
static void start_thread(void* (*body)(void*), void* arg) {
    start* s = malloc(sizeof *s);
    if (!s) bs_fail("out of memory");
    *s = (start){ body, arg };
    uintptr_t id = _beginthreadex(0, 8 << 20, started, s, STACK_SIZE_PARAM_IS_A_RESERVATION, 0);
    if (!id) bs_fail("cannot create a thread");
    CloseHandle((HANDLE)id);
}
#else
static void start_thread(void* (*body)(void*), void* arg) {
    pthread_attr_t a;
    pthread_attr_init(&a);
    pthread_attr_setstacksize(&a, 8 << 20);
    pthread_attr_setdetachstate(&a, PTHREAD_CREATE_DETACHED);
    pthread_t id;
    if (pthread_create(&id, &a, body, arg)) bs_fail("cannot create a thread");
    pthread_attr_destroy(&a);
}
#endif
#elif defined BS_FIBERS
#define ASYNCIFY(name) __attribute__((import_module("asyncify"), import_name(#name))) extern void asyncify_##name
ASYNCIFY(start_unwind)(void*);
ASYNCIFY(stop_unwind)(void);
ASYNCIFY(start_rewind)(void*);
ASYNCIFY(stop_rewind)(void);
__asm__(".globaltype __stack_pointer, i32\n");
static inline __attribute__((always_inline)) char* get_sp(void) { char* p; __asm__ volatile("global.get __stack_pointer\n local.set %0" : "=r"(p)); return p; }
static inline __attribute__((always_inline)) void set_sp(char* p) { __asm__ volatile("local.get %0\n global.set __stack_pointer" :: "r"(p)); }

// A fiber's memory: the record of its suspended frames, a mark, and its stack, which grows down towards the mark.
enum { SAVED = 64 << 10, STACK = 256 << 10 };
#define MARK 0x5afe57acu
static char* fiber_memory(thr* t) {
    char* p = malloc(SAVED + STACK);
    if (!p) bs_fail("out of memory");
    *(uint32_t*)(p + SAVED) = MARK;
    t->memory = p; t->saved.end = p + SAVED;
    return p + SAVED + STACK;
}

static thr* s_idle;
static bool s_switching;      // the stack is being unwound or rewound

// Runs twice: once to leave, and once more when the fiber comes back, called again by the rewinding of its stack.
static __attribute__((noinline)) void fiber_switch(thr* me) {
    if (s_switching) { s_switching = false; asyncify_stop_rewind(); return; }
    s_switching = true;
    me->saved.at = me->memory;
    asyncify_start_unwind(&me->saved);
}
static void hand_over(thr* me) { if (s_current != me) fiber_switch(me); }

static void (*s_main_body)(void*);
static __attribute__((noinline)) void fiber_body(thr* t, void* arg) {
    if (t->job) run_task(t->job, t); else s_main_body(arg);
}
static __attribute__((noinline)) void fiber_left(thr* t, char* sp) {
    if (*(uint32_t*)(t->memory + SAVED) != MARK) bs_fail("stack overflow in a task");
    t->sp = sp;
}
static __attribute__((noinline)) void fiber_ended(thr* t) {
    fiber_left(t, t->memory + SAVED + STACK);
    det_remove(t);
    t->state = BLOCKED; t->token = false; t->job = 0;
    t->idle = s_idle; s_idle = t;
    pick_next(0);
}

/// Runs `body` as the main task, with the others by its side, until it ends.
__attribute__((noinline)) void bs_run_fibers(void (*body)(void*), void* arg) {
    thr* me = self();
    if (!me->memory) { fiber_memory(me); det_add(me); }
    s_main_body = body;
    me->started = false;
    me->sp = get_sp();
    s_current = me;
    for (;;) {
        thr* t = s_current;
        t_me = t;
        set_sp(t->sp);
        if (t->started) asyncify_start_rewind(&t->saved);
        t->started = true;
        fiber_body(t, arg);
        if (s_switching) {
            char* sp = get_sp();
            asyncify_stop_unwind();
            s_switching = false;
            fiber_left(t, sp);
            if (s_current->started) s_switching = true;
        } else if (t == me) return;
        else { fiber_ended(t); if (s_current->started) s_switching = true; }
    }
}

bool bs_in_page;

/// Lets the other tasks run for about `ns`, without waiting for any. Returns whether one of them could go on right now.
/// A page calls it between events, so that tasks outlive the event that started them.
bool bs_run_pending(int64_t ns) {
    thr* me = self();
    int64_t end = real_now() + ns;
    for (;;) {
        int64_t now = real_now();
        wake_due(now);
        bool more = false;
        for (thr* t = s_all; t; t = t->next) more |= t != me && t->state == RUNNABLE;
        if (!more || now >= end) return more;
        switch_away(me);
    }
}

static void launch(bs_task* t) {
    thr* w = s_idle;
    if (w) s_idle = w->idle;
    else if (!(w = calloc(1, sizeof *w))) bs_fail("out of memory");
    else w->sp = fiber_memory(w);
    w->started = false; w->token = false; w->job = t;
    t->node.owner = w;
    det_add(w);
    if (s_det) bs_yield(); else if (!bs_in_page) bs_task_yield(); // a page shows what the event did first
}
#else
static void launch(bs_task* t) { (void)t; bs_fail("this program was built without tasks"); }
#endif

#if defined __wasm__ && !defined BS_FIBERS
bool bs_in_page;
void bs_run_fibers(void (*body)(void*), void* arg) { body(arg); }
bool bs_run_pending(int64_t ns) { (void)ns; return false; }
#endif
#ifdef __wasm__
#undef main
int main(int argc, char** argv);
extern int bs_main(int, char**);
typedef struct { int argc; char** argv; int result; } main_call;
static void call_main(void* p) { main_call* c = p; c->result = bs_main(c->argc, c->argv); }
int main(int argc, char** argv) { main_call c = { argc, argv, 0 }; bs_run_fibers(call_main, &c); return c.result; }
#endif

static bs_task* new_task(bs_fn* body, bs_node* parent, bs_node* scope) {
    bs_task* t = bs_alloc(sizeof *t);
    t->body = body;
    t->scope = scope;
    LOCK(tree);
    link_node(&t->node, parent);
    if (scope) scope->live++;
    UNLOCK(tree);
    return t;
}
int64_t bs_task_start(bs_fn* body) {
    bs_task* t = new_task(body, self()->node, 0);
    launch(t);
    return (int64_t)(intptr_t)t;
}
/// Statement fork: the scope waits for it.
void bs_scope_spawn(int64_t scope, bs_fn* body) {
    bs_node* s = (bs_node*)(intptr_t)scope;
    if (s->limit) wait_live(s, s->limit - 1);
    launch(new_task(body, s, s));
}
bool bs_task_done(int64_t h) { bs_yield(); return ((bs_task*)(intptr_t)h)->done; }
void bs_task_cancel(int64_t h) {
    bs_task* t = (bs_task*)(intptr_t)h;
    LOCK(tree);
    if (!t->done) cancel(&t->node);
    UNLOCK(tree);
}
/// Waits for the end, up to `ns`. False when the time ran out.
bool bs_task_join(int64_t h, int64_t ns) {
    bs_task* t = (bs_task*)(intptr_t)h;
    thr* me = self();
    int64_t end = ns == FOREVER ? FOREVER : bs_now() + ns;
    bs_yield();
    if (ns == FOREVER) run_here(t, 0);
    for (;;) {
        LOCK(tree);
        bool done = t->done;
        t->joiner = done ? 0 : me;
        UNLOCK(tree);
        if (done) return true;
        int64_t left = end == FOREVER ? FOREVER : end - bs_now();
        if (left <= 0) return false;
        park(me, left);
    }
}
void bs_task_free(int64_t h) { bs_free((void*)(intptr_t)h); }

/// Returns false if the task was cancelled before the time passed.
bool bs_sleep(int64_t ns) {
    thr* me = self();
    int64_t end = bs_now() + (ns < 0 ? 0 : ns);
    bs_yield();
    for (;;) {
        if (me->node->cancelled) return false;
        int64_t left = end - bs_now();
        if (left <= 0) return true;
        park_until(me, left, false);
    }
}

int32_t bs_width(void) {
#ifdef SCHEDULER
    if (s_det) return 3;
#endif
#ifdef THREADS
    static _Atomic int s_width; // asking the system takes longer than starting a task
    if (s_width) return s_width;
#ifdef _WIN32
    long n = (long)GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
#else
    long n = sysconf(_SC_NPROCESSORS_ONLN);
#ifdef __linux__
    cpu_set_t mine; // what `taskset` or a container left to this program
    if (!sched_getaffinity(0, sizeof mine, &mine)) n = CPU_COUNT(&mine);
#endif
#endif
    return s_width = n < 1 ? 1 : n > 256 ? 256 : (int32_t)n;
#else
    return 1;
#endif
}

// ---- monitors ----

typedef struct waiter { thr* who; struct waiter* next; bool in; } waiter;
typedef struct {
#ifdef THREADS
    mutex m;
#endif
    waiter *first, *last;
} monitor;

int64_t bs_mon_new(void) {
    monitor* m = bs_alloc(sizeof *m);
#ifdef THREADS
    mutex_new(&m->m);
#endif
    return (int64_t)(intptr_t)m;
}
void bs_mon_free(int64_t h) {
    monitor* m = (monitor*)(intptr_t)h;
#ifdef THREADS
    mutex_free(&m->m);
#endif
    bs_free(m);
}
// Only the library holds a monitor, for a few instructions and never across a scheduling point.
void bs_mon_enter(int64_t h) { bs_yield(); LOCK(((monitor*)(intptr_t)h)->m); }
void bs_mon_exit(int64_t h) { UNLOCK(((monitor*)(intptr_t)h)->m); }
/// Waits with the monitor released: 0 woken, 1 out of time, 2 cancelled.
int32_t bs_mon_wait(int64_t h, int64_t deadline, bool cancellable) {
    monitor* m = (monitor*)(intptr_t)h;
    thr* me = self();
    waiter w = { me, 0, true };
    if (m->last) m->last->next = &w; else m->first = &w;
    m->last = &w;
    int r = 0;
    while (w.in) {
        if (cancellable && me->node->cancelled) { r = 2; break; }
        int64_t left = deadline == FOREVER ? FOREVER : deadline - bs_now();
        if (left <= 0) { r = 1; break; }
        UNLOCK(m->m);
        park(me, left);
#ifdef THREADS
        lock_soon(&m->m);
#endif
    }
    if (w.in) {
        waiter *p = 0, *q = m->first;
        while (q != &w) { p = q; q = q->next; }
        if (p) p->next = w.next; else m->first = w.next;
        if (m->last == &w) m->last = p;
    }
    return r;
}
void bs_mon_notify(int64_t h, bool all) {
    monitor* m = (monitor*)(intptr_t)h;
    while (m->first) {
        waiter* w = m->first;
        thr* who = w->who;
        m->first = w->next;
        if (!m->first) m->last = 0;
        w->in = false;
        unpark(who);
        if (!all) break;
    }
}

// ---- locks ----

typedef struct { _Atomic int state; thr* owner; int64_t mon; } lock; // state: 0 free, 1 taken, 2 taken with waiters
int64_t bs_lock_new(void) { lock* l = bs_alloc(sizeof *l); l->mon = bs_mon_new(); return (int64_t)(intptr_t)l; }
void bs_lock_free(int64_t h) { lock* l = (lock*)(intptr_t)h; bs_mon_free(l->mon); bs_free(l); }
bool bs_lock_try(int64_t h) {
    lock* l = (lock*)(intptr_t)h;
    int none = 0;
    bs_yield();
    if (!__atomic_compare_exchange_n((int*)&l->state, &none, 1, false, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) return false;
    __atomic_store_n(&l->owner, self(), __ATOMIC_RELAXED);
    return true;
}
void bs_lock_enter(int64_t h) {
    lock* l = (lock*)(intptr_t)h;
    if (bs_lock_try(h)) return;
    if (__atomic_load_n(&l->owner, __ATOMIC_RELAXED) == self()) bs_fail("the task already holds this mutex");
    monitor* m = (monitor*)(intptr_t)l->mon;
    (void)m;
    LOCK(m->m);
    while (__atomic_exchange_n((int*)&l->state, 2, __ATOMIC_ACQUIRE) != 0) bs_mon_wait(l->mon, FOREVER, false);
    UNLOCK(m->m);
    __atomic_store_n(&l->owner, self(), __ATOMIC_RELAXED);
}
void bs_lock_exit(int64_t h) {
    lock* l = (lock*)(intptr_t)h;
    monitor* m = (monitor*)(intptr_t)l->mon;
    (void)m;
    __atomic_store_n(&l->owner, 0, __ATOMIC_RELAXED);
    if (__atomic_exchange_n((int*)&l->state, 0, __ATOMIC_RELEASE) == 2) {
        LOCK(m->m);
        bs_mon_notify(l->mon, false);
        UNLOCK(m->m);
    }
}
