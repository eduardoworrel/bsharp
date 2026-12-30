// Terminal access: raw mode, size, input with a time limit, and restoring the terminal however the program ends.
#include "bsrt.h"
#include <errno.h>
#include <stdio.h>
#include <time.h>

enum { READ_TIMEOUT, READ_DATA, READ_RESIZED, READ_CLOSED };

#if defined(_WIN32)
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#include <unistd.h>
#endif
#if !defined(_WIN32) && !defined(__wasm__)
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <sys/ioctl.h>
#include <termios.h>
#endif

static bool s_raw;
static char s_restore[256]; // bytes that undo the modes in use
static int s_restore_len;

int64_t bs_tty_now(void) {
#if defined(_WIN32)
    return (int64_t)GetTickCount64();
#else
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (int64_t)t.tv_sec * 1000 + t.tv_nsec / 1000000;
#endif
}

void bs_tty_write(bs_str s) {
    bs_flush();
#if defined(_WIN32)
    DWORD n;
    for (int32_t i = 0; i < s.len; i += (int32_t)n) if (!WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), s.p + i, (DWORD)(s.len - i), &n, 0) || n == 0) return;
#else
    for (int32_t i = 0; i < s.len;) {
        ssize_t n = write(1, s.p + i, (size_t)(s.len - i));
        if (n > 0) i += (int32_t)n;
        else if (n < 0 && errno == EINTR) continue;
#if !defined(__wasm__)
        else if (n < 0 && errno == EAGAIN) { struct pollfd p = { 1, POLLOUT, 0 }; poll(&p, 1, 1000); }
#endif
        else return;
    }
#endif
}

#if defined(_WIN32)

static DWORD s_in_mode, s_out_mode;
static UINT s_in_cp, s_out_cp;
static int32_t s_w, s_h;

bool bs_tty_is_terminal(void) { DWORD m; return GetConsoleMode(GetStdHandle(STD_INPUT_HANDLE), &m) && GetConsoleMode(GetStdHandle(STD_OUTPUT_HANDLE), &m); }
void bs_tty_size(int32_t* w, int32_t* h) {
    CONSOLE_SCREEN_BUFFER_INFO i;
    if (GetConsoleScreenBufferInfo(GetStdHandle(STD_OUTPUT_HANDLE), &i)) { *w = i.srWindow.Right - i.srWindow.Left + 1; *h = i.srWindow.Bottom - i.srWindow.Top + 1; }
    else { *w = 80; *h = 24; }
}
static void restore(void) {
    if (!s_raw) return;
    s_raw = false;
    DWORD n;
    WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), s_restore, (DWORD)s_restore_len, &n, 0);
    SetConsoleMode(GetStdHandle(STD_INPUT_HANDLE), s_in_mode);
    SetConsoleMode(GetStdHandle(STD_OUTPUT_HANDLE), s_out_mode);
    SetConsoleCP(s_in_cp); SetConsoleOutputCP(s_out_cp);
}
static BOOL WINAPI closing(DWORD kind) { (void)kind; restore(); return FALSE; }
static bool enter(void) {
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE), out = GetStdHandle(STD_OUTPUT_HANDLE);
    if (!GetConsoleMode(in, &s_in_mode) || !GetConsoleMode(out, &s_out_mode)) return false;
    s_in_cp = GetConsoleCP(); s_out_cp = GetConsoleOutputCP();
    SetConsoleCP(CP_UTF8); SetConsoleOutputCP(CP_UTF8);
    SetConsoleMode(in, 0x0200 /* ENABLE_VIRTUAL_TERMINAL_INPUT */ | ENABLE_WINDOW_INPUT);
    SetConsoleMode(out, ENABLE_PROCESSED_OUTPUT | ENABLE_WRAP_AT_EOL_OUTPUT | 0x0004 /* ENABLE_VIRTUAL_TERMINAL_PROCESSING */ | 0x0008 /* DISABLE_NEWLINE_AUTO_RETURN */);
    SetConsoleCtrlHandler(closing, TRUE);
    bs_tty_size(&s_w, &s_h);
    return true;
}
int32_t bs_tty_read(bs_str* into, int32_t timeout) {
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    int64_t end = timeout < 0 ? INT64_MAX : bs_tty_now() + timeout;
    char b[1024]; int n = 0;
    static WCHAR high;
    for (;;) {
        int32_t w, h;
        bs_tty_size(&w, &h);
        if (w != s_w || h != s_h) { s_w = w; s_h = h; return READ_RESIZED; }
        int64_t left = end - bs_tty_now();
        if (left < 0) left = 0;
        if (WaitForSingleObject(in, (DWORD)(left > 100 ? 100 : left)) == WAIT_OBJECT_0) {
            INPUT_RECORD r[64]; DWORD got;
            if (!ReadConsoleInputW(in, r, 64, &got)) return READ_CLOSED;
            for (DWORD i = 0; i < got; i++) {
                if (r[i].EventType != KEY_EVENT || !r[i].Event.KeyEvent.bKeyDown) continue;
                WCHAR c = r[i].Event.KeyEvent.uChar.UnicodeChar, pair[2]; int k = 0;
                if (!c) continue;
                if (c >= 0xd800 && c < 0xdc00) { high = c; continue; }
                if (c >= 0xdc00 && c < 0xe000) pair[k++] = high;
                pair[k++] = c;
                n += WideCharToMultiByte(CP_UTF8, 0, pair, k, b + n, (int)sizeof b - n, 0, 0);
            }
            if (n) { bs_str_drop(into); *into = bs_string_new(b, n); return READ_DATA; }
        }
        else if (left == 0) return READ_TIMEOUT;
    }
}

#elif defined(__wasm__)

// WASI has no terminal control: input arrives as the host sends it.
bool bs_tty_is_terminal(void) { return false; }
void bs_tty_size(int32_t* w, int32_t* h) { *w = 80; *h = 24; }
static void restore(void) { s_raw = false; }
static bool enter(void) { return false; }
int32_t bs_tty_read(bs_str* into, int32_t timeout) {
    (void)timeout;
    char b[4096];
    ssize_t n = read(0, b, sizeof b);
    if (n <= 0) return READ_CLOSED;
    bs_str_drop(into);
    *into = bs_string_new(b, n);
    return READ_DATA;
}

#else

static struct termios s_before;
static volatile sig_atomic_t s_resized;
static int s_wake[2] = { -1, -1 };
static struct sigaction s_old[5];
static const int s_fatal[5] = { SIGTERM, SIGHUP, SIGINT, SIGQUIT, SIGSEGV };

bool bs_tty_is_terminal(void) { return isatty(0) && isatty(1); }
void bs_tty_size(int32_t* w, int32_t* h) {
    struct winsize s;
    if ((ioctl(1, TIOCGWINSZ, &s) == 0 || ioctl(0, TIOCGWINSZ, &s) == 0) && s.ws_col && s.ws_row) { *w = s.ws_col; *h = s.ws_row; }
    else { *w = 80; *h = 24; }
}
static void wake(void) { int e = errno; ssize_t n = write(s_wake[1], "x", 1); (void)n; errno = e; }
static void on_resize(int sig) { (void)sig; s_resized = 1; wake(); }
// Only async-signal-safe calls: this also runs from signal handlers.
static void restore(void) {
    if (!s_raw) return;
    s_raw = false;
    ssize_t n = write(1, s_restore, (size_t)s_restore_len); (void)n;
    tcsetattr(0, TCSAFLUSH, &s_before);
}
static void on_fatal(int sig) {
    restore();
    for (int i = 0; i < 5; i++) if (s_fatal[i] == sig) sigaction(sig, &s_old[i], 0);
    if (sig != SIGSEGV) raise(sig); // the instruction that failed fails again, for whoever was there before
}
static bool enter(void) {
    if (tcgetattr(0, &s_before) != 0) return false;
    struct termios t = s_before;
    t.c_iflag &= ~(tcflag_t)(BRKINT | ICRNL | INPCK | ISTRIP | IXON);
    t.c_oflag &= ~(tcflag_t)OPOST;
    t.c_cflag |= CS8;
    t.c_lflag &= ~(tcflag_t)(ECHO | ICANON | IEXTEN | ISIG);
    t.c_cc[VMIN] = 0; t.c_cc[VTIME] = 0;
    if (tcsetattr(0, TCSAFLUSH, &t) != 0) return false;
    if (s_wake[0] < 0 && pipe(s_wake) == 0)
        for (int i = 0; i < 2; i++) { fcntl(s_wake[i], F_SETFL, O_NONBLOCK); fcntl(s_wake[i], F_SETFD, FD_CLOEXEC); }
    struct sigaction a = { .sa_handler = on_resize };
    sigaction(SIGWINCH, &a, 0);
    sigaction(SIGCONT, &a, 0);
    struct sigaction f = { .sa_handler = on_fatal, .sa_flags = SA_ONSTACK };
    for (int i = 0; i < 5; i++) sigaction(s_fatal[i], &f, &s_old[i]);
    return true;
}
int32_t bs_tty_read(bs_str* into, int32_t timeout) {
    int64_t end = timeout < 0 ? INT64_MAX : bs_tty_now() + timeout;
    for (;;) {
        if (s_resized) { s_resized = 0; char junk[64]; while (read(s_wake[0], junk, sizeof junk) > 0) { } return READ_RESIZED; }
        struct pollfd p[2] = { { 0, POLLIN, 0 }, { s_wake[0], POLLIN, 0 } };
        int64_t left = timeout < 0 ? -1 : end - bs_tty_now();
        if (timeout >= 0 && left < 0) left = 0;
        int r = poll(p, s_wake[0] >= 0 ? 2 : 1, (int)left);
        if (r < 0) { if (errno == EINTR) continue; return READ_CLOSED; }
        if (r == 0) return READ_TIMEOUT;
        if (p[0].revents) {
            char b[4096];
            ssize_t n = read(0, b, sizeof b);
            if (n < 0 && (errno == EINTR || errno == EAGAIN)) continue;
            if (n <= 0) return READ_CLOSED;
            bs_str_drop(into);
            *into = bs_string_new(b, n);
            return READ_DATA;
        }
    }
}

#endif

// `on` is written now; `off` is written when the program leaves, fails or is killed.
bool bs_tty_enter(bs_str on, bs_str off) {
    if (s_raw || off.len > (int32_t)sizeof s_restore || !enter()) return false;
    memcpy(s_restore, off.p, (size_t)off.len);
    s_restore_len = off.len;
    s_raw = true;
    bs_at_exit(restore);
    bs_tty_write(on);
    return true;
}
void bs_tty_leave(void) {
    bool was = s_raw;
    restore();
#if !defined(_WIN32) && !defined(__wasm__)
    if (was) { for (int i = 0; i < 5; i++) sigaction(s_fatal[i], &s_old[i], 0); signal(SIGWINCH, SIG_DFL); signal(SIGCONT, SIG_DFL); }
#else
    (void)was;
#endif
}
// 0: no colour, 1: 16 colours, 2: 256, 3: 24-bit.
int32_t bs_tty_colors(void) {
    const char* no = getenv("NO_COLOR"), *ct = getenv("COLORTERM"), *t = getenv("TERM");
    if (no && *no) return 0;
    if (ct && (strstr(ct, "truecolor") || strstr(ct, "24bit"))) return 3;
#if defined(_WIN32)
    return 3;
#endif
    if (!t || !strcmp(t, "dumb")) return 0;
    if (strstr(t, "direct") || strstr(t, "kitty") || strstr(t, "ghostty") || strstr(t, "alacritty") || strstr(t, "wezterm")) return 3;
    return strstr(t, "256") ? 2 : 1;
}
