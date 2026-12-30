// Linux and other Unix systems: the X11 protocol over its socket. Wayland desktops accept it too, through XWayland.
#include "../keysyms.h"
#include <errno.h>
#include <fcntl.h>
#include <netdb.h>
#include <poll.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>

static int s_fd = -1;
static uint16_t s_seq;
static uint32_t s_id_base, s_id_mask, s_id_next;
static uint32_t s_root, s_win, s_gc, s_cursors[3];
static bool s_swap; // the server wants pixels in the other byte order
static uint8_t* s_in; static size_t s_in_len, s_in_cap;
static uint8_t* s_later; static size_t s_later_len; // events that came while waiting for an answer
static uint8_t s_least_key; static int s_per_key, s_keys; static uint32_t* s_map;
static uint32_t s_num, s_level3, s_group2, s_alt, s_super;
static uint32_t s_accent; // dead key waiting for its letter: 1 + index
static char* s_clip; static int32_t s_clip_len;
static uint32_t s_time; // of the last event of the person: the server orders clipboard owners by it
static bool s_incoming; static char* s_paste; static size_t s_paste_len;

enum { A_PROTOCOLS, A_DELETE, A_NET_NAME, A_UTF8, A_CLIPBOARD, A_TARGETS, A_INCR, A_PASTE, A_TEXT_PLAIN, A_COUNT };
static const char* s_atom_names[A_COUNT] = { "WM_PROTOCOLS", "WM_DELETE_WINDOW", "_NET_WM_NAME", "UTF8_STRING", "CLIPBOARD", "TARGETS", "INCR", "BSHARP_PASTE", "text/plain;charset=utf-8" };
static uint32_t s_atoms[A_COUNT];

static uint32_t get32(const uint8_t* p) { uint32_t v; memcpy(&v, p, 4); return v; }
static uint16_t get16(const uint8_t* p) { uint16_t v; memcpy(&v, p, 2); return v; }

static void lost(void) { if (s_fd >= 0) { close(s_fd); s_fd = -1; push((event){ .kind = EV_CLOSE }); } }
static void send_all(const void* data, size_t n) {
    const uint8_t* p = data;
    while (n && s_fd >= 0) {
        ssize_t k = send(s_fd, p, n, MSG_NOSIGNAL);
        if (k > 0) { p += k; n -= (size_t)k; }
        else if (errno == EAGAIN) { struct pollfd f = { s_fd, POLLOUT, 0 }; poll(&f, 1, 1000); }
        else if (errno != EINTR) { lost(); return; }
    }
}
static bool receive_all(void* data, size_t n) {
    uint8_t* p = data;
    while (n) {
        ssize_t k = recv(s_fd, p, n, 0);
        if (k > 0) { p += k; n -= (size_t)k; }
        else if (k < 0 && errno == EINTR) continue;
        else return false;
    }
    return true;
}
// A request: opcode, one byte of data, then 32-bit words. The length goes in by itself.
static uint16_t request(uint8_t op, uint8_t detail, const uint32_t* words, int n, const void* tail, size_t tail_len) {
    static const uint8_t zero[4]; size_t pad = (4 - tail_len % 4) % 4;
    uint32_t b[32]; uint16_t len = (uint16_t)(1 + (size_t)n + (tail_len + pad) / 4);
    ((uint8_t*)b)[0] = op; ((uint8_t*)b)[1] = detail; memcpy((uint8_t*)b + 2, &len, 2);
    if (n) memcpy(b + 1, words, (size_t)n * 4);
    send_all(b, 4 + (size_t)n * 4);
    if (tail_len) { send_all(tail, tail_len); send_all(zero, pad); }
    return ++s_seq;
}
#define REQ(op, detail, ...) request(op, detail, (uint32_t[]){ __VA_ARGS__ }, (int)(sizeof((uint32_t[]){ __VA_ARGS__ }) / 4), 0, 0)
static uint32_t two(uint32_t lo, uint32_t hi) { return (lo & 0xffff) | hi << 16; }

// Length of the message at the start of the input, or 0 while it is incomplete.
static size_t message(const uint8_t* p, size_t n) {
    if (n < 32) return 0;
    size_t len = 32 + ((p[0] == 1 || (p[0] & 127) == 35) ? (size_t)get32(p + 4) * 4 : 0);
    return n >= len ? len : 0;
}
static bool fill(int32_t ms) {
    if (s_fd < 0) return false;
    struct pollfd f = { s_fd, POLLIN, 0 };
    int r = poll(&f, 1, ms);
    if (r < 0 && errno != EINTR) lost();
    if (r <= 0) return false;
    if (s_in_cap - s_in_len < 65536) { s_in_cap = s_in_cap * 2 + 131072; s_in = realloc(s_in, s_in_cap); }
    ssize_t k = recv(s_fd, s_in + s_in_len, s_in_cap - s_in_len, 0);
    if (k > 0) { s_in_len += (size_t)k; return true; }
    if (k == 0 || (errno != EINTR && errno != EAGAIN)) lost();
    return false;
}
// The answer to a request; events that arrive before it are kept. Null when the server refuses or is gone.
static uint8_t* answer(uint16_t seq) {
    size_t at = 0; uint8_t* found = 0; bool done = false;
    while (!done) {
        if (!s_in) fill(5000);
        if (!s_in) return 0;
        size_t n;
        while (!done && (n = message(s_in + at, s_in_len - at))) {
            uint8_t* p = s_in + at;
            if (p[0] <= 1 && get16(p + 2) == seq) { if (p[0] == 1) { found = malloc(n); memcpy(found, p, n); } done = true; }
            else if (p[0] > 1) { s_later = realloc(s_later, s_later_len + n); memcpy(s_later + s_later_len, p, n); s_later_len += n; }
            at += n;
        }
        if (at) { memmove(s_in, s_in + at, s_in_len - at); s_in_len -= at; at = 0; }
        if (!done) { if (s_fd < 0) return 0; fill(5000); }
    }
    return found;
}

#include "dbus.h"
// Where the window is on the screen.
static area window_place(void) {
    uint8_t* r = answer(REQ(40, 0, s_win, s_root, 0)); area a = { 0, 0, s_w, s_h };
    if (r) { a.x = (int16_t)get16(r + 12); a.y = (int16_t)get16(r + 14); free(r); }
    return a;
}
#include "ibus.h"

static uint32_t new_id(void) { return s_id_base | (s_id_next++ & s_id_mask); }
static uint32_t atom(const char* name) {
    uint8_t* r = answer(request(16, 0, (uint32_t[]){ (uint32_t)strlen(name) }, 1, name, strlen(name)));
    uint32_t a = r ? get32(r + 8) : 0;
    free(r);
    return a;
}
// Whole value of a property, in bytes; `type` gets its type.
static char* property(uint32_t window, uint32_t name, bool erase, uint32_t* type, size_t* len) {
    char* out = 0; *len = 0; *type = 0;
    for (uint32_t at = 0;;) {
        uint8_t* r = answer(REQ(20, erase, window, name, 0, at, 65536));
        if (!r) return out;
        size_t n = (size_t)get32(r + 16) * r[1] / 8; uint32_t left = get32(r + 12);
        *type = get32(r + 8);
        out = realloc(out, *len + n + 1); memcpy(out + *len, r + 32, n); *len += n; out[*len] = 0;
        free(r);
        if (!left) return out;
        at += (uint32_t)(n / 4);
    }
}

// The secret that lets programs of this person use the screen: ~/.Xauthority.
static int cookie(const char* number, uint8_t* out) {
    const char *file = getenv("XAUTHORITY"), *home = getenv("HOME"); char p[1024];
    if (!file) { snprintf(p, sizeof p, "%s/.Xauthority", home ? home : ""); file = p; }
    FILE* f = fopen(file, "rb");
    if (!f) return 0;
    char host[256] = ""; gethostname(host, sizeof host - 1);
    int best = 0, found = 0;
    for (;;) {
        uint8_t h[2]; char part[4][256]; int len[4]; bool ok = fread(h, 1, 2, f) == 2; int family = h[0] << 8 | h[1];
        for (int i = 0; i < 4 && ok; i++) {
            ok = fread(h, 1, 2, f) == 2; len[i] = h[0] << 8 | h[1];
            ok = ok && len[i] < 256 && fread(part[i], 1, (size_t)len[i], f) == (size_t)len[i];
            if (ok) part[i][len[i]] = 0;
        }
        if (!ok) break;
        if (strcmp(part[2], "MIT-MAGIC-COOKIE-1") || len[3] != 16 || (len[1] && strcmp(part[1], number))) continue;
        int score = family == 256 && !strcmp(part[0], host) ? 3 : family == 65535 ? 2 : 1;
        if (score > best) { best = score; memcpy(out, part[3], 16); found = 16; }
    }
    fclose(f);
    return found;
}

static int connect_display(char* number, size_t size) {
    const char* d = getenv("DISPLAY"); char host[256];
    const char* colon = d ? strrchr(d, ':') : 0;
    if (!colon || (size_t)(colon - d) >= sizeof host) return -1;
    memcpy(host, d, (size_t)(colon - d)); host[colon - d] = 0;
    snprintf(number, size, "%d", atoi(colon + 1));
    if (!host[0] || !strcmp(host, "unix")) {
        struct sockaddr_un a = { .sun_family = AF_UNIX };
        int n = snprintf(a.sun_path + 1, sizeof a.sun_path - 1, "/tmp/.X11-unix/X%s", number);
        for (int abstract = 0; abstract < 2; abstract++) {
            int fd = socket(AF_UNIX, SOCK_STREAM, 0);
            if (abstract) a.sun_path[0] = 0;
            socklen_t len = (socklen_t)(offsetof(struct sockaddr_un, sun_path) + 1 + (size_t)n);
            struct sockaddr_un plain = { .sun_family = AF_UNIX }; snprintf(plain.sun_path, sizeof plain.sun_path, "/tmp/.X11-unix/X%s", number);
            if (fd >= 0 && connect(fd, (struct sockaddr*)(abstract ? &a : &plain), abstract ? len : sizeof plain) == 0) return fd;
            if (fd >= 0) close(fd);
        }
        return -1;
    }
    struct addrinfo hint = { .ai_socktype = SOCK_STREAM }, *list; char port[16];
    snprintf(port, sizeof port, "%d", 6000 + atoi(number));
    if (host[0] == '[' && host[strlen(host) - 1] == ']') { host[strlen(host) - 1] = 0; memmove(host, host + 1, strlen(host)); }
    if (getaddrinfo(host, port, &hint, &list)) return -1;
    int fd = -1;
    for (struct addrinfo* a = list; a && fd < 0; a = a->ai_next) { fd = socket(a->ai_family, a->ai_socktype, a->ai_protocol); if (fd >= 0 && connect(fd, a->ai_addr, a->ai_addrlen)) { close(fd); fd = -1; } }
    freeaddrinfo(list);
    return fd;
}

static void load_keys(int least, int most) {
    s_least_key = (uint8_t)least; s_keys = most - least + 1;
    uint8_t* r = answer(REQ(101, 0, two((uint32_t)(least | s_keys << 8), 0)));
    if (!r) return;
    s_per_key = r[1]; free(s_map); s_map = malloc((size_t)(s_keys * s_per_key) * 4); memcpy(s_map, r + 32, (size_t)(s_keys * s_per_key) * 4);
    free(r);
    r = request(119, 0, 0, 0, 0, 0) ? answer(s_seq) : 0;
    if (!r) return;
    s_num = s_level3 = s_group2 = s_alt = s_super = 0;
    for (int m = 3; m < 8; m++)
        for (int i = 0; i < r[1]; i++) {
            int code = r[32 + m * r[1] + i];
            if (code < least || code > most) continue;
            for (int k = 0; k < s_per_key; k++)
                switch (s_map[(code - least) * s_per_key + k]) {
                    case 0xff7f: s_num |= 1u << m; break;
                    case 0xfe03: s_level3 |= 1u << m; break;
                    case 0xff7e: s_group2 |= 1u << m; break;
                    case 0xffe9: case 0xffea: s_alt |= 1u << m; break;
                    case 0xffeb: case 0xffec: s_super |= 1u << m; break;
                }
        }
    s_alt &= ~s_level3;
    free(r);
}

static uint32_t find_pair(const uint32_t (*t)[2], size_t n, uint32_t key) {
    size_t lo = 0, hi = n;
    while (lo < hi) { size_t mid = (lo + hi) / 2; if (t[mid][0] < key) lo = mid + 1; else hi = mid; }
    return lo < n && t[lo][0] == key ? t[lo][1] : 0;
}
static uint32_t unicode_of(uint32_t sym) {
    if ((sym >= 0x20 && sym < 0x7f) || (sym >= 0xa0 && sym < 0x100)) return sym;
    if (sym >> 24 == 1) return sym & 0xffffff;
    if (sym >= 0xffaa && sym <= 0xffb9) return sym - 0xff80; // keypad: * + , - . / 0 to 9
    if (sym == 0xffbd) return '=';
    if (sym == 0xff80) return ' ';
    return find_pair(bs_keysyms, sizeof bs_keysyms / sizeof *bs_keysyms, sym);
}
static uint32_t lower(uint32_t c) { return (c >= 'A' && c <= 'Z') || (c >= 0xc0 && c <= 0xde && c != 0xd7) || (c >= 0x410 && c <= 0x42f) ? c + 32 : c; }
static uint32_t upper(uint32_t c) { return (c >= 'a' && c <= 'z') || (c >= 0xe0 && c <= 0xfe && c != 0xf7) || (c >= 0x430 && c <= 0x44f) ? c - 32 : c; }

static uint32_t sym_at(int code, int i) { return i < s_per_key ? s_map[(code - s_least_key) * s_per_key + i] : 0; }

static int32_t mods_of(uint32_t state) { return (state & 1 ? M_SHIFT : 0) | (state & 4 ? M_CTRL : 0) | (state & s_alt ? M_ALT : 0) | (state & s_super ? M_SUPER : 0); }

static void want_paste(bool primary) {
    if (!primary && s_clip) { push_text(EV_PASTE, s_clip, s_clip_len); return; }
    REQ(24, 0, s_win, primary ? 1 : s_atoms[A_CLIPBOARD], s_atoms[A_UTF8], s_atoms[A_PASTE], s_time);
}

#include "atspi.h"

static void type_char(uint32_t c) {
    if (s_accent) {
        static const uint16_t alone[] = { '`', 0xb4, '^', '~', 0xaf, 0x2d8, 0x2d9, 0xa8, 0x2da, 0x2dd, 0x2c7, 0xb8, 0x2db };
        uint32_t mark = s_accent - 1, joined = find_pair(bs_accents, sizeof bs_accents / sizeof *bs_accents, mark << 16 | c);
        s_accent = 0;
        // On Portuguese keyboards the acute accent followed by c is how people write the cedilla.
        const char* lang = getenv("LC_ALL"); if (!lang || !*lang) lang = getenv("LC_CTYPE"); if (!lang || !*lang) lang = getenv("LANG");
        if (mark == 1 && lang && !strncmp(lang, "pt", 2) && (c == 'c' || c == 'C')) joined = c == 'c' ? 0xe7 : 0xc7;
        if (joined) c = joined;
        else { push((event){ .kind = EV_KEY, .c = mark < 13 ? alone[mark] : '\'' }); if (c == ' ') return; }
    }
    push((event){ .kind = EV_KEY, .c = (int32_t)c });
}

static bool is_accent(uint32_t sym) { return sym >= 0xfe50 && sym <= 0xfe5c; }
static uint32_t cased(uint32_t sym, bool shift) { uint32_t c = unicode_of(sym), d = shift ? lower(c) : upper(c); return c < 256 && d < 256 ? d : sym; }

static void on_key(int code, uint32_t state, bool down) {
    if (code < s_least_key || code >= s_least_key + s_keys || !s_map) return;
    int group = (state >> 13 & 3) || (state & s_group2) ? 2 : 0;
    if (group && !sym_at(code, group)) group = 0;
    bool shift = state & 1, third = (state & s_level3) && s_per_key > 4;
    uint32_t base = sym_at(code, group), sym = base;
    if (third) { sym = sym_at(code, 4 + group + shift); if (!sym) sym = sym_at(code, 4 + group); if (!sym) sym = sym_at(code, group + shift); }
    else {
        uint32_t high = sym_at(code, group + 1);
        bool keypad = high >= 0xff80 && high <= 0xffbd;
        if (keypad ? shift != ((state & s_num) != 0) : shift) sym = high ? high : base;
    }
    // The input method sees every key first. Accents go together here, unless it is composing something.
    bool own = !s_preedit_len && (is_accent(sym) || s_accent);
    if (!own && ime_key(code, state, state & 2 ? cased(sym, shift) : sym, down)) return;
    if (down) on_symbol(code, state, sym, shift);
}
// What a key does once no input method wants it.
static void on_symbol(int code, uint32_t state, uint32_t sym, bool shift) {
    int32_t mods = mods_of(state), key = -1;
    switch (sym) {
        case 0xff0d: case 0xff8d: key = K_ENTER; break;
        case 0xff09: case 0xfe20: key = K_TAB; break;
        case 0xff08: key = K_BACKSPACE; break;
        case 0xffff: case 0xff9f: key = K_DELETE; break;
        case 0xff63: case 0xff9e: key = K_INSERT; break;
        case 0xff1b: key = K_ESCAPE; break;
        case 0xff52: case 0xff97: key = K_UP; break;
        case 0xff54: case 0xff99: key = K_DOWN; break;
        case 0xff51: case 0xff96: key = K_LEFT; break;
        case 0xff53: case 0xff98: key = K_RIGHT; break;
        case 0xff50: case 0xff95: key = K_HOME; break;
        case 0xff57: case 0xff9c: key = K_END; break;
        case 0xff55: case 0xff9a: key = K_PAGE_UP; break;
        case 0xff56: case 0xff9b: key = K_PAGE_DOWN; break;
        default: if (sym >= 0xffbe && sym <= 0xffc9) key = K_F1 + (int32_t)(sym - 0xffbe); break;
    }
    if (key == K_INSERT && mods == M_SHIFT) { want_paste(false); return; }
    if (key >= 0) { s_accent = 0; push((event){ .kind = EV_KEY, .code = key, .mods = mods }); return; }
    if (mods & (M_CTRL | M_ALT | M_SUPER)) {
        uint32_t c = unicode_of(sym);
        // Shortcuts use Latin letters: with another alphabet, take them from the first group.
        if (c > 127) {
            uint32_t latin = unicode_of(sym_at(code, 0));
            // No Latin group either: go by where the key is on a common keyboard.
            static const char rows[] = "qwertyuiop\0\0\0\0asdfghjkl\0\0\0\0\0zxcvbnm";
            if (latin > 127 && code >= 24 && code - 24 < (int)sizeof rows) latin = (uint8_t)rows[code - 24];
            if (latin && latin < 128) c = latin;
        }
        if (!c) return;
        if (lower(c) != upper(c)) c = lower(c); else mods &= ~M_SHIFT;
        if (mods == M_CTRL && c == 'v') { want_paste(false); return; }
        push((event){ .kind = EV_KEY, .c = (int32_t)c, .mods = mods });
        return;
    }
    if (is_accent(sym)) {
        if (s_accent == sym - 0xfe50 + 1) { type_char(' '); return; }
        s_accent = sym - 0xfe50 + 1;
        return;
    }
    uint32_t c = unicode_of(sym);
    if (!c) return;
    if (state & 2) c = shift ? lower(c) : upper(c); // Caps Lock
    type_char(c);
}

static void put_image(int32_t x, int32_t y, int32_t w, int32_t h) {
    int32_t most = (65535 - 6) / w; // rows that fit in one request
    uint32_t* rows = 0; int32_t cap = 0;
    for (int32_t at = 0; at < h;) {
        int32_t n = h - at < most ? h - at : most; size_t count = (size_t)w * (size_t)n;
        if (n > cap) { rows = realloc(rows, count * 4); cap = n; }
        for (int32_t j = 0; j < n; j++) memcpy(rows + (size_t)j * (size_t)w, s_shown + (size_t)(y + at + j) * (size_t)s_shown_w + x, (size_t)w * 4);
        if (s_swap) for (size_t i = 0; i < count; i++) rows[i] = __builtin_bswap32(rows[i]);
        request(72, 2, (uint32_t[]){ s_win, s_gc, two((uint32_t)w, (uint32_t)n), two((uint32_t)x, (uint32_t)(y + at)), 24 << 8 }, 5, rows, count * 4);
        at += n;
    }
    free(rows);
}
static void sys_show(int32_t x, int32_t y, int32_t w, int32_t h) { if (w > 0 && h > 0) put_image(x, y, w, h); }

static void set_property(uint32_t window, uint32_t name, uint32_t type, int bits, const void* data, size_t len) {
    // Long texts go in pieces: a request has a limit.
    for (size_t at = 0; at == 0 || at < len;) {
        size_t n = len - at < 200000 ? len - at : 200000;
        request(18, at ? 2 : 0, (uint32_t[]){ window, name, type, (uint32_t)bits, (uint32_t)(n / ((size_t)bits / 8)) }, 5, (const char*)data + at, n);
        at += n;
        if (!n) break;
    }
}

static void give_selection(const uint8_t* e) {
    uint32_t to = get32(e + 12), selection = get32(e + 16), target = get32(e + 20), prop = get32(e + 24);
    if (!prop) prop = target;
    if (!s_clip) prop = 0;
    else if (target == s_atoms[A_TARGETS]) set_property(to, prop, 4, 32, (uint32_t[]){ s_atoms[A_TARGETS], s_atoms[A_UTF8], s_atoms[A_TEXT_PLAIN], 31 }, 16);
    else if (target == s_atoms[A_UTF8] || target == s_atoms[A_TEXT_PLAIN] || target == 31) set_property(to, prop, target, 8, s_clip, (size_t)s_clip_len);
    else prop = 0;
    uint32_t reply[8] = { 31, get32(e + 4), to, selection, target, prop };
    request(25, 0, (uint32_t[]){ to, 0 }, 2, reply, 32);
}

static void finish_paste(void) {
    if (s_paste_len) push_text(EV_PASTE, s_paste, (int32_t)s_paste_len);
    free(s_paste); s_paste = 0; s_paste_len = 0; s_incoming = false;
}
static void take_paste(void) {
    uint32_t type; size_t n; char* t = property(s_win, s_atoms[A_PASTE], true, &type, &n);
    if (type == s_atoms[A_INCR]) { s_incoming = true; free(t); return; } // comes in parts
    if (s_incoming && !n) { free(t); finish_paste(); return; }
    if (n && s_paste_len + n < INT32_MAX / 2) { s_paste = realloc(s_paste, s_paste_len + n); memcpy(s_paste + s_paste_len, t, n); s_paste_len += n; }
    free(t);
    if (!s_incoming) finish_paste();
}

static void on_event(const uint8_t* e) {
    switch (e[0] & 127) {
        case 2: case 3: s_time = get32(e + 4); on_key(e[1], get16(e + 28), (e[0] & 127) == 2); break;
        case 9: case 10:
            // Grabs, and moves among the window's own parts, are not the person going to another window.
            if (e[8] == 1 || e[8] == 2 || e[1] == 2 || e[1] == 5) break;
            s_focused = (e[0] & 127) == 9;
            if (!s_focused) ime_finish(true);
            ime_focus(); ime_place(); at_window_focus();
            break;
        case 4: case 5: {
            int b = e[1]; bool down = (e[0] & 127) == 4; int32_t mods = mods_of(get16(e + 28));
            s_time = get32(e + 4);
            if (b >= 4 && b <= 7) { if (down) push((event){ .kind = EV_WHEEL, .code = (int16_t)get16(e + 24) | (int32_t)get16(e + 26) << 16, .mods = mods, .x = b == 6 ? -1 : b == 7, .y = b == 4 ? -1 : b == 5 }); break; }
            if (down) ime_finish(true);
            if (b <= 3) push((event){ .kind = down ? EV_DOWN : EV_UP, .code = b, .mods = mods, .x = (int16_t)get16(e + 24), .y = (int16_t)get16(e + 26) });
            if (b == 2 && down) want_paste(true);
            break;
        }
        case 6: push((event){ .kind = EV_MOVE, .mods = mods_of(get16(e + 28)), .x = (int16_t)get16(e + 24), .y = (int16_t)get16(e + 26) }); break;
        case 8: push((event){ .kind = EV_MOVE, .x = -1, .y = -1 }); break; // the pointer left
        case 12: {
            int32_t x = get16(e + 8), y = get16(e + 10), w = get16(e + 12), h = get16(e + 14);
            if (x + w > s_shown_w) w = s_shown_w - x;
            if (y + h > s_shown_h) h = s_shown_h - y;
            if (s_shown) sys_show(x, y, w, h);
            break;
        }
        case 22: {
            int32_t w = get16(e + 20), h = get16(e + 22);
            if (get32(e + 8) == s_win && (w != s_w || h != s_h)) { s_w = w; s_h = h; push((event){ .kind = EV_RESIZED }); }
            ime_place(); // it may have moved
            break;
        }
        case 28: if (s_incoming && get32(e + 8) == s_atoms[A_PASTE] && e[16] == 0) take_paste(); break;
        case 29: free(s_clip); s_clip = 0; break; // another program copied something
        case 30: give_selection(e); break;
        case 31: if (get32(e + 20)) take_paste(); break;
        case 33: if (get32(e + 8) == s_atoms[A_PROTOCOLS] && get32(e + 12) == s_atoms[A_DELETE]) push((event){ .kind = EV_CLOSE }); break;
        case 34: if (e[4] != 2) load_keys(s_least_key, s_least_key + s_keys - 1); break;
        default: break;
    }
}

static void handle_all(void) {
    while (s_later_len) {
        uint8_t e[32]; size_t n = message(s_later, s_later_len); // handling one can queue more
        memcpy(e, s_later, 32); memmove(s_later, s_later + n, s_later_len - n); s_later_len -= n;
        on_event(e);
    }
    size_t n;
    while ((n = message(s_in, s_in_len))) {
        uint8_t e[32]; memcpy(e, s_in, 32); memmove(s_in, s_in + n, s_in_len - n); s_in_len -= n;
        if (e[0] > 1) on_event(e);
        while (s_later_len) { size_t m = message(s_later, s_later_len); memcpy(e, s_later, 32); memmove(s_later, s_later + m, s_later_len - m); s_later_len -= m; on_event(e); }
    }
}
static void sys_wait(int32_t ms) {
    handle_all();
    if (s_first != s_last || s_fd < 0) { if (s_fd < 0 && s_first == s_last) push((event){ .kind = EV_CLOSE }); return; }
    if (s_ime.fd >= 0 || s_session.fd >= 0) {
        struct pollfd f[4] = { { s_fd, POLLIN, 0 }, { s_ime.fd, POLLIN, 0 }, { s_session.fd, POLLIN, 0 }, { s_reader.fd, POLLIN, 0 } }; // a negative one is skipped
        if (poll(f, 4, ms) <= 0) return;
        if (f[1].revents) ime_arrived();
        if (f[2].revents) at_arrived(&s_session, at_session_message);
        if (f[3].revents) at_arrived(&s_reader, at_message);
        ms = 0;
    }
    if (fill(ms)) handle_all();
}

static void sys_title(const char* t) {
    set_property(s_win, s_atoms[A_NET_NAME], s_atoms[A_UTF8], 8, t, strlen(t));
    set_property(s_win, 39 /* WM_NAME */, s_atoms[A_UTF8], 8, t, strlen(t));
}
static void sys_copy(const char* t, int32_t n) {
    free(s_clip); s_clip = malloc((size_t)n + 1); memcpy(s_clip, t, (size_t)n); s_clip_len = n;
    REQ(22, 0, s_win, s_atoms[A_CLIPBOARD], s_time);
}
static void sys_cursor(int32_t kind) { REQ(2, 0, s_win, 1 << 14, s_cursors[kind]); }
static void sys_browse(const char* address) {
    pid_t p = fork();
    if (p == 0) {
        if (fork() == 0) { setsid(); int null = open("/dev/null", O_RDWR); dup2(null, 0); dup2(null, 1); dup2(null, 2); execlp("xdg-open", "xdg-open", address, (char*)0); }
        _exit(0);
    }
    if (p > 0) waitpid(p, 0, 0);
}
static bool sys_dark(void) {
    static int known = -1;
    if (known >= 0) return known;
    const char* theme = getenv("GTK_THEME"); char line[128] = "";
    if (theme) return known = strstr(theme, "dark") != 0;
    FILE* f = popen("gsettings get org.gnome.desktop.interface color-scheme 2>/dev/null", "r");
    if (f) { if (!fgets(line, sizeof line, f)) line[0] = 0; pclose(f); }
    return known = strstr(line, "dark") != 0;
}

static bool sys_open(const char* title, int32_t w, int32_t h) {
    char number[16]; uint8_t secret[16], head[8], hello[12] = { 0 };
    s_fd = connect_display(number, sizeof number);
    if (s_fd < 0) return false;
    fcntl(s_fd, F_SETFD, FD_CLOEXEC);
    int n = cookie(number, secret); uint16_t one = 1;
    hello[0] = *(uint8_t*)&one ? 'l' : 'B'; hello[2 + (hello[0] == 'B')] = 11;
    uint16_t name_len = n ? 18 : 0, data_len = (uint16_t)n;
    memcpy(hello + 6, &name_len, 2); memcpy(hello + 8, &data_len, 2);
    send_all(hello, 12);
    if (n) { send_all("MIT-MAGIC-COOKIE-1\0\0", 20); send_all(secret, 16); }
    if (s_fd < 0 || !receive_all(head, 8)) goto fail;
    size_t len = (size_t)get16(head + 6) * 4;
    uint8_t* r = malloc(len + 1);
    if (!receive_all(r, len) || head[0] != 1) { free(r); goto fail; }
    s_seq = 0; s_id_next = 1; s_id_base = get32(r + 4); s_id_mask = get32(r + 8);
    s_swap = (r[22] == 0) != (hello[0] == 'l');
    int least = r[26], most = r[27];
    uint8_t* scr = r + 32 + (get16(r + 16) + 3) / 4 * 4 + r[21] * 8;
    s_root = get32(scr);
    int32_t screen_w = get16(scr + 20), screen_h = get16(scr + 22);
    uint32_t visual = 0;
    uint8_t* d = scr + 40;
    for (int i = 0; i < scr[39]; i++) {
        int count = get16(d + 2);
        for (int k = 0; k < count; k++) { uint8_t* v = d + 8 + 24 * k; if (!visual && d[0] == 24 && v[4] == 4 && get32(v + 8) == 0xff0000 && get32(v + 16) == 0xff) visual = get32(v); }
        d += 8 + 24 * count;
    }
    uint32_t map = get32(scr + 4); bool own = visual != get32(scr + 32);
    free(r);
    if (!visual) goto fail;
    if (own) { map = new_id(); REQ(78, 0, map, s_root, visual); }
    for (int i = 0; i < A_COUNT; i++) s_atoms[i] = atom(s_atom_names[i]);

    uint32_t type; size_t size;
    char* resources = property(s_root, 23 /* RESOURCE_MANAGER */, false, &type, &size);
    char* dpi = resources ? strstr(resources, "Xft.dpi:") : 0;
    s_scale = dpi ? atof(dpi + 8) / 96 : 1;
    if (!(s_scale >= 0.5 && s_scale <= 8)) s_scale = 1;
    free(resources);
    s_w = (int32_t)(w * s_scale); s_h = (int32_t)(h * s_scale);
    if (s_w > screen_w) s_w = screen_w;
    if (s_h > screen_h) s_h = screen_h;

    s_win = new_id(); s_gc = new_id();
    // No background: the server would paint it before every picture. Contents stay put while the size changes.
    uint32_t events = 0x1 | 0x2 | 0x4 | 0x8 | 0x20 | 0x40 | 0x8000 | 0x20000 | 0x200000 | 0x400000;
    REQ(1, 24, s_win, s_root, 0, two((uint32_t)s_w, (uint32_t)s_h), two(0, 1), visual, 0x1 | 0x8 | 0x10 | 0x800 | 0x2000, 0, 0, 1, events, map);
    REQ(55, 0, s_gc, s_win, 0);
    uint32_t font = new_id();
    request(45, 0, (uint32_t[]){ font, 6 }, 2, "cursor", 6);
    for (int i = 1; i < 3; i++) { uint32_t g = i == CURSOR_TEXT ? 152 : 60; s_cursors[i] = new_id(); REQ(94, 0, s_cursors[i], font, font, two(g, g + 1), 0, two(0, 0xffff), two(0xffff, 0xffff)); }
    set_property(s_win, s_atoms[A_PROTOCOLS], 4, 32, &s_atoms[A_DELETE], 4);
    set_property(s_win, 67 /* WM_CLASS */, 31, 8, "bsharp\0BSharp", 14);
    sys_title(title);
    load_keys(least, most);
    REQ(8, 0, s_win);
    at_open();
    return s_fd >= 0;
fail:
    if (s_fd >= 0) close(s_fd);
    s_fd = -1;
    return false;
}
static void sys_close(void) {
    ime_close(); at_close();
    if (s_fd >= 0) close(s_fd);
    s_fd = -1; s_in_len = s_later_len = 0; s_accent = 0; s_incoming = false;
    free(s_in); free(s_later); free(s_map); free(s_clip); free(s_paste);
    s_in = s_later = 0; s_map = 0; s_clip = s_paste = 0; s_in_cap = s_paste_len = 0;
}
