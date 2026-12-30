// Measurement support for `bsharp benchmark` and `bsharp profile`. The driver links it only for them, and compiles
// every other C file with malloc, calloc, realloc, free, strdup and _Exit renamed to the functions below.
#undef malloc
#undef calloc
#undef realloc
#undef free
#undef strdup
#undef _Exit
#ifndef _GNU_SOURCE
#define _GNU_SOURCE // dl_iterate_phdr, dladdr and register names
#endif
#include <inttypes.h>
#include <signal.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#if defined _WIN32
#include <windows.h>
#include <tlhelp32.h>
#elif defined __APPLE__
#include <dlfcn.h>
#include <mach-o/dyld.h>
#include <mach-o/getsect.h>
#include <mach/mach.h>
#include <mach/mach_vm.h>
#include <sys/time.h>
#include <sys/ucontext.h>
#include <unistd.h>
#elif defined __linux__
#include <dlfcn.h>
#include <link.h>
#include <sys/syscall.h>
#include <sys/time.h>
#include <sys/uio.h>
#include <ucontext.h>
#include <unistd.h>
#endif

enum { DEPTH = 64, SITE_DEPTH = 24, SITES = 1 << 16, WORDS = 1 << 22 };

// ---- clock ----

int64_t bs_perf_now(void) {
#ifdef _WIN32
    static LARGE_INTEGER f;
    LARGE_INTEGER t;
    if (!f.QuadPart) QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&t);
    return (int64_t)((double)t.QuadPart * 1e9 / (double)f.QuadPart);
#else
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (int64_t)t.tv_sec * 1000000000 + t.tv_nsec;
#endif
}

// ---- the program's image ----

static uintptr_t s_text, s_text_end, s_bias;

#ifdef __linux__
static int first_image(struct dl_phdr_info* i, size_t n, void* p) {
    (void)n; (void)p;
    s_bias = i->dlpi_addr;
    for (int k = 0; k < i->dlpi_phnum; k++)
        if (i->dlpi_phdr[k].p_type == PT_LOAD && (i->dlpi_phdr[k].p_flags & PF_X)) { s_text = s_bias + i->dlpi_phdr[k].p_vaddr; s_text_end = s_text + i->dlpi_phdr[k].p_memsz; }
    return 1;
}
#endif
static void find_image(void) {
#if defined __linux__
    dl_iterate_phdr(first_image, 0);
#elif defined __APPLE__
    unsigned long size = 0;
    s_text = (uintptr_t)getsegmentdata((const struct mach_header_64*)_dyld_get_image_header(0), "__TEXT", &size);
    s_text_end = s_text + size;
    s_bias = (uintptr_t)_dyld_get_image_vmaddr_slide(0);
#elif defined _WIN32
    s_bias = s_text = (uintptr_t)GetModuleHandleW(0);
    s_text_end = s_text + ((IMAGE_NT_HEADERS*)(s_text + ((IMAGE_DOS_HEADER*)s_text)->e_lfanew))->OptionalHeader.SizeOfImage;
#endif
}
static bool ours(uintptr_t pc) { return pc >= s_text && pc < s_text_end; }

// ---- samples ----

static bool s_sampling, s_tracking, s_written;
static const char* s_path;
// Records of a length followed by that many addresses, innermost first.
static uintptr_t* s_words;
static _Atomic int64_t s_used, s_lost;

/// Reads memory that may not be mapped: a frame pointer inside system code can hold anything.
static bool peek(uintptr_t at, void* to, size_t n) {
#if defined __linux__
    struct iovec a = { to, n }, b = { (void*)at, n };
    return syscall(SYS_process_vm_readv, getpid(), &a, 1L, &b, 1L, 0L) == (long)n;
#elif defined __APPLE__
    mach_vm_size_t got = 0;
    return mach_vm_read_overwrite(mach_task_self(), at, n, (mach_vm_address_t)to, &got) == KERN_SUCCESS && got == n;
#elif defined _WIN32
    SIZE_T got = 0;
    return ReadProcessMemory(GetCurrentProcess(), (void*)at, to, n, &got) && got == n;
#else
    (void)at; (void)to; (void)n;
    return false;
#endif
}

static void keep(const uintptr_t* s, int n) {
    int64_t at = atomic_fetch_add(&s_used, n + 1);
    if (at + n + 1 > WORDS) { atomic_fetch_sub(&s_used, n + 1); atomic_fetch_add(&s_lost, 1); return; }
    memcpy(s_words + at + 1, s, (size_t)n * sizeof *s);
    atomic_thread_fence(memory_order_release);
    s_words[at] = (uintptr_t)n;
}

#ifndef _WIN32
static void record(uintptr_t pc, uintptr_t fp, uintptr_t sp, uintptr_t link) {
    uintptr_t s[DEPTH];
    int n = 0;
    s[n++] = pc;
    if (!ours(pc)) {
        // System code keeps no frame pointer: the first address of ours on the stack is who called it.
        uintptr_t close_by[128];
        if (ours(link)) s[n++] = link;
        else if (peek(sp, close_by, sizeof close_by)) for (int i = 0; i < 128; i++) if (ours(close_by[i])) { s[n++] = close_by[i]; break; }
    }
    uintptr_t f[2];
    while (n < DEPTH && fp && fp % sizeof(void*) == 0 && peek(fp, f, sizeof f)) {
        if (!ours(f[1])) break;
        if (f[1] != s[n - 1]) s[n++] = f[1];
        if (f[0] <= fp) break;
        fp = f[0];
    }
    keep(s, n);
}
#endif

#if defined __linux__ || defined __APPLE__
static void on_tick(int sig, siginfo_t* info, void* context) {
    (void)sig; (void)info;
    ucontext_t* u = context;
#if defined __linux__ && defined __x86_64__
    record((uintptr_t)u->uc_mcontext.gregs[REG_RIP], (uintptr_t)u->uc_mcontext.gregs[REG_RBP], (uintptr_t)u->uc_mcontext.gregs[REG_RSP], 0);
#elif defined __linux__ && defined __aarch64__
    record(u->uc_mcontext.pc, u->uc_mcontext.regs[29], u->uc_mcontext.sp, u->uc_mcontext.regs[30]);
#elif defined __APPLE__ && defined __aarch64__
    record(__darwin_arm_thread_state64_get_pc(u->uc_mcontext->__ss), __darwin_arm_thread_state64_get_fp(u->uc_mcontext->__ss), __darwin_arm_thread_state64_get_sp(u->uc_mcontext->__ss), __darwin_arm_thread_state64_get_lr(u->uc_mcontext->__ss));
#elif defined __APPLE__
    record(u->uc_mcontext->__ss.__rip, u->uc_mcontext->__ss.__rbp, u->uc_mcontext->__ss.__rsp, 0);
#endif
}
static void start_sampling(int64_t micros) {
    struct sigaction a = { 0 };
    a.sa_sigaction = on_tick;
    a.sa_flags = SA_SIGINFO | SA_RESTART;
    sigaction(SIGPROF, &a, 0);
    struct itimerval t = { { 0, (suseconds_t)micros }, { 0, (suseconds_t)micros } };
    setitimer(ITIMER_PROF, &t, 0);
}
static void stop_sampling(void) {
    struct itimerval t = { 0 };
    setitimer(ITIMER_PROF, &t, 0);
    signal(SIGPROF, SIG_IGN);
}
#elif defined _WIN32
// On Windows the frame pointer does not point at the saved one. The system's tables say how to leave each function instead.
static bool leave(CONTEXT* x) {
#if defined __aarch64__
    DWORD64* pc = &x->Pc;
#else
    DWORD64* pc = &x->Rip;
#endif
    DWORD64 base = 0, frame = 0;
    void* handler = 0;
    RUNTIME_FUNCTION* f = RtlLookupFunctionEntry(*pc, &base, 0);
    if (f) { RtlVirtualUnwind(UNW_FLAG_NHANDLER, base, *pc, f, x, &handler, &frame, 0); return *pc != 0; }
    // A function without an entry calls nothing and leaves the stack alone.
#if defined __aarch64__
    if (*pc == x->Lr) return false;
    *pc = x->Lr;
#else
    if (!peek(x->Rsp, pc, sizeof *pc)) return false;
    x->Rsp += 8;
#endif
    return *pc != 0;
}
static void record_thread(CONTEXT* x) {
    uintptr_t s[DEPTH];
    int n = 0;
    // System code at the top counts as one frame; what called `main` is of no interest.
    for (int steps = 0; n < DEPTH && steps < 4 * DEPTH; steps++) {
#if defined __aarch64__
        uintptr_t pc = x->Pc;
#else
        uintptr_t pc = x->Rip;
#endif
        if (ours(pc) || n == 0) s[n++] = pc; else if (n > 1 || ours(s[0])) break;
        if (!leave(x)) break;
    }
    if (n) keep(s, n);
}
/// Grows when a thread runs. Some systems do not count cycles.
static ULONG64 effort(HANDLE h) {
    ULONG64 c = 0;
    if (QueryThreadCycleTime(h, &c) && c) return c;
    ULARGE_INTEGER kernel = { 0 }, user = { 0 };
    FILETIME a, b, k, u;
    if (GetThreadTimes(h, &a, &b, &k, &u)) { kernel.LowPart = k.dwLowDateTime; kernel.HighPart = k.dwHighDateTime; user.LowPart = u.dwLowDateTime; user.HighPart = u.dwHighDateTime; }
    return kernel.QuadPart + user.QuadPart;
}
static volatile bool s_stop;
static HANDLE s_sampler;
static int64_t s_period;
static DWORD WINAPI sample_threads(void* p) {
    (void)p;
    DWORD me = GetCurrentThreadId(), process = GetCurrentProcessId();
    struct { DWORD id; HANDLE h; ULONG64 cycles; } t[64];
    int n = 0;
    for (int64_t tick = 0; !s_stop; tick++) {
        if (tick % 64 == 0) {
            // Threads come and go: look again from time to time.
            for (int i = 0; i < n; i++) CloseHandle(t[i].h);
            n = 0;
            HANDLE all = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
            THREADENTRY32 e = { sizeof e };
            for (BOOL ok = Thread32First(all, &e); ok && n < 64; ok = Thread32Next(all, &e))
                if (e.th32OwnerProcessID == process && e.th32ThreadID != me) {
                    HANDLE h = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION, FALSE, e.th32ThreadID);
                    if (h) { t[n].id = e.th32ThreadID; t[n].h = h; t[n].cycles = effort(h); n++; }
                }
            CloseHandle(all);
        }
        Sleep((DWORD)(s_period / 1000 ? s_period / 1000 : 1));
        for (int i = 0; i < n; i++) {
            // Only threads that ran since the last look.
            ULONG64 c = effort(t[i].h);
            if (c == t[i].cycles) continue;
            t[i].cycles = c;
            if (SuspendThread(t[i].h) == (DWORD)-1) continue;
            CONTEXT x;
            x.ContextFlags = CONTEXT_FULL;
            if (GetThreadContext(t[i].h, &x)) record_thread(&x);
            ResumeThread(t[i].h);
        }
    }
    return 0;
}
static void start_sampling(int64_t micros) { s_period = micros; s_sampler = CreateThread(0, 0, sample_threads, 0, 0, 0); }
static void stop_sampling(void) { s_stop = true; WaitForSingleObject(s_sampler, 1000); }
#else
static void start_sampling(int64_t micros) { (void)micros; }
static void stop_sampling(void) { }
#endif

// ---- allocations ----

// Precedes every block, so that freeing knows its size and origin.
typedef struct { uint32_t magic, site; int64_t size; } head;
_Static_assert(sizeof(head) == 16, "blocks must stay aligned to 16 bytes");
#define MAGIC 0xb5a110c8u

typedef struct { int32_t depth; uintptr_t pc[SITE_DEPTH]; int64_t count, bytes, live, live_bytes; } site;
static site* s_sites;
static _Atomic int s_lock;
static _Atomic int64_t s_count, s_bytes;
static _Atomic int s_counting;

__attribute__((noinline)) static uint32_t find_site(void) {
    uintptr_t pc[SITE_DEPTH];
    int n = 0;
#ifdef _WIN32
    void* all[SITE_DEPTH];
    int found = RtlCaptureStackBackTrace(1, SITE_DEPTH, all, 0);
    while (n < found && ours((uintptr_t)all[n])) { pc[n] = (uintptr_t)all[n]; n++; }
#else
    // The program's functions all keep frame pointers; the walk ends at the first caller outside it.
    for (uintptr_t* fp = __builtin_frame_address(0); fp && n < SITE_DEPTH && ours(fp[1]); fp = (uintptr_t*)fp[0]) pc[n++] = fp[1];
#endif
    uint64_t h = 1469598103934665603ull;
    for (int i = 0; i < n; i++) h = (h ^ pc[i]) * 1099511628211ull;
    // Slot 0 gathers what does not fit.
    for (uint32_t i = 0; i < 64; i++) {
        uint32_t k = (uint32_t)((h >> 20) + i) % (SITES - 1) + 1;
        if (!s_sites[k].count) { s_sites[k].depth = n; memcpy(s_sites[k].pc, pc, sizeof *pc * (size_t)n); return k; }
        if (s_sites[k].depth == n && memcmp(s_sites[k].pc, pc, sizeof *pc * (size_t)n) == 0) return k;
    }
    return 0;
}
static void lock(void) { while (atomic_exchange_explicit(&s_lock, 1, memory_order_acquire)) { } }
static void unlock(void) { atomic_store_explicit(&s_lock, 0, memory_order_release); }

static void* note(head* h, int64_t size) {
    if (!h) return 0;
    h->magic = MAGIC; h->site = 0; h->size = size;
    if (atomic_load_explicit(&s_counting, memory_order_relaxed)) { atomic_fetch_add(&s_count, 1); atomic_fetch_add(&s_bytes, size); }
    if (s_tracking) {
        lock();
        h->site = find_site();
        site* s = &s_sites[h->site];
        s->count++; s->bytes += size; s->live++; s->live_bytes += size;
        unlock();
    }
    return h + 1;
}
static void forget(head* h) {
    if (!s_tracking) return;
    lock();
    s_sites[h->site].live--; s_sites[h->site].live_bytes -= h->size;
    unlock();
}

void* bs_perf_malloc(size_t n) { return n > SIZE_MAX - sizeof(head) ? 0 : note(malloc(n + sizeof(head)), (int64_t)n); }
void* bs_perf_calloc(size_t c, size_t n) {
    size_t t;
    if (__builtin_mul_overflow(c, n, &t) || t > SIZE_MAX - sizeof(head)) return 0;
    return note(calloc(1, t + sizeof(head)), (int64_t)t);
}
void bs_perf_free(void* p) {
    if (!p) return;
    head* h = (head*)p - 1;
    // Blocks from system functions such as getline have no header.
    if (h->magic != MAGIC) { free(p); return; }
    forget(h);
    h->magic = 0;
    free(h);
}
void* bs_perf_realloc(void* p, size_t n) {
    if (!p) return bs_perf_malloc(n);
    head* h = (head*)p - 1;
    if (h->magic != MAGIC) return realloc(p, n);
    if (n > SIZE_MAX - sizeof(head)) return 0;
    head old = *h, *q = realloc(h, n + sizeof(head));
    if (!q) return 0;
    forget(&old);
    return note(q, (int64_t)n);
}
char* bs_perf_strdup(const char* s) { size_t n = strlen(s) + 1; char* p = bs_perf_malloc(n); return p ? memcpy(p, s, n) : 0; }

// ---- report ----

static void write_stack(FILE* f, const uintptr_t* pc, int n) {
    for (int i = 0; i < n; i++) {
        // A return address points after the call; one byte back is inside it.
        uintptr_t at = pc[i] - (i > 0 || s_tracking);
        if (ours(at)) { fprintf(f, " %" PRIxPTR, at - s_bias); continue; }
        const char* name = 0;
#if defined __linux__ || defined __APPLE__
        Dl_info d;
        if (dladdr((void*)at, &d)) name = d.dli_sname;
#endif
        fprintf(f, " @%s", name ? name : "system");
    }
    fputc('\n', f);
}
static void finish(void) {
    if (s_written || !(s_sampling || s_tracking)) return;
    s_written = true;
    if (s_sampling) stop_sampling();
    FILE* f = fopen(s_path, "w");
    if (!f) return;
    if (s_sampling) {
        fprintf(f, "lost %" PRId64 "\n", (int64_t)s_lost);
        for (int64_t i = 0; i < s_used && s_words[i]; i += (int64_t)s_words[i] + 1) { fprintf(f, "sample"); write_stack(f, s_words + i + 1, (int)s_words[i]); }
    } else {
        lock();
        for (int i = 0; i < SITES; i++)
            if (s_sites[i].count) {
                fprintf(f, "site %" PRId64 " %" PRId64 " %" PRId64 " %" PRId64, s_sites[i].count, s_sites[i].bytes, s_sites[i].live, s_sites[i].live_bytes);
                write_stack(f, s_sites[i].pc, s_sites[i].depth);
            }
        unlock();
    }
    fclose(f);
}
_Noreturn void bs_perf_exit(int code) { finish(); _Exit(code); }

__attribute__((constructor)) static void begin(void) {
    const char* mode = getenv("BSHARP_PROFILE");
    s_path = getenv("BSHARP_PROFILE_OUT");
    if (!mode || !s_path) return;
    find_image();
    atexit(finish);
    if (strcmp(mode, "alloc") == 0) { s_sites = calloc(SITES, sizeof *s_sites); s_tracking = s_sites != 0; return; }
    s_words = calloc(WORDS, sizeof *s_words);
    if (!s_words) return;
    s_sampling = true;
    int64_t hz = atoll(mode);
    start_sampling(1000000 / (hz > 0 ? hz : 1000));
}

// ---- benchmarks ----

static int64_t setting(const char* name, int64_t otherwise) { const char* v = getenv(name); return v ? atoll(v) : otherwise; }
int32_t bs_perf_samples(void) { return (int32_t)setting("BSHARP_BENCH_SAMPLES", 30); }
int64_t bs_perf_sample_time(void) { return setting("BSHARP_BENCH_SAMPLE_NS", 10000000); }
void bs_perf_count(bool on) { if (on) { s_count = 0; s_bytes = 0; } s_counting = on; }
static void result(const char* kind, int32_t index, int64_t a, int64_t b, int64_t c) {
    const char* path = getenv("BSHARP_BENCH_OUT");
    FILE* f = path ? fopen(path, "a") : 0;
    if (!f) return;
    fprintf(f, "%s %d %" PRId64 " %" PRId64 " %" PRId64 "\n", kind, index, a, b, c);
    fclose(f);
}
void bs_perf_sample(int32_t index, int64_t iterations, int64_t time) { result("sample", index, iterations, time, 0); }
void bs_perf_allocations(int32_t index, int64_t iterations) { result("alloc", index, iterations, s_count, s_bytes); }
bool bs_perf_chosen(int32_t index) { return setting("BSHARP_BENCH", -1) == index; }
__attribute__((noinline)) void bs_perf_keep(void* p) { __asm__ volatile("" : : "r"(p) : "memory"); }
