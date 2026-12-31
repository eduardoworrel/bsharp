// Drawing for windows: antialiased shapes and text on a picture in memory, with the program's own fonts.
#include "bsrt.h"
#include <stdio.h>
#ifdef __wasm__
#define LOCK
#define UNLOCK
#else
#ifdef _WIN32
#include "bswin.h"
static SRWLOCK s_lock = SRWLOCK_INIT; // fonts and glyphs are shared by all pictures
#define LOCK AcquireSRWLockExclusive(&s_lock)
#define UNLOCK ReleaseSRWLockExclusive(&s_lock)
#else
#include <pthread.h>
static pthread_mutex_t s_lock = PTHREAD_MUTEX_INITIALIZER; // fonts and glyphs are shared by all pictures
#define LOCK pthread_mutex_lock(&s_lock)
#define UNLOCK pthread_mutex_unlock(&s_lock)
#endif
#endif
#if !defined(_WIN32) && !defined(__wasm__)
#include <dirent.h>
#include <fcntl.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

typedef struct { int32_t w, h, l, t, r, b; uint32_t* px; } surface; // px: 0xffRRGGBB; l t r b: where drawing is allowed

// ---- fonts ----

#ifdef __wasm__
static const uint8_t bs_font_regular[1], bs_font_bold[1], bs_font_mono[1];
#define FONT_LEN(name) 0
#else
#if defined(__APPLE__)
#define SECTION ".const_data\n"
#define SYM(n) "_" n
#define BACK ".text\n"
#elif defined(_WIN32)
#define SECTION ".section .rdata,\"dr\"\n"
#define SYM(n) n
#define BACK ".text\n"
#else
#define SECTION ".section .rodata\n"
#define SYM(n) n
#define BACK ".text\n"
#endif
// The compiler finds the files through its -I option for the runtime directory, which the linker does not have: this file is built without -flto.
#define EMBED(name, file) __asm__(SECTION ".globl " SYM("bs_font_" #name) "\n.globl " SYM("bs_font_" #name "_end") "\n.balign 8\n" SYM("bs_font_" #name) ":\n.incbin \"" file "\"\n" SYM("bs_font_" #name "_end") ":\n.byte 0\n" BACK); \
    extern const uint8_t bs_font_##name[], bs_font_##name##_end[];
EMBED(regular, "fonts/regular.ttf")
EMBED(bold, "fonts/bold.ttf")
EMBED(mono, "fonts/mono.ttf")
#define FONT_LEN(name) (uint32_t)(bs_font_##name##_end - bs_font_##name)
#endif

typedef struct { const uint8_t* d; uint32_t n; } span;
typedef struct {
    span f;
    uint32_t glyf, loca, hmtx, cmap, kern, kern_pairs;
    int cmap_format, long_loca, upem, hmetrics, glyphs;
    double ascent, descent;
    span gsub, gpos, gdef;
    span cblc, cbdt, sbix, colr, cpal; // colours
    span chars, gsubrs, fdselect, fdarray; // CFF: INDEX data; empty when the outlines are TrueType
    span lsubrs[256];
} font;

// Files may be damaged: reads outside them give 0.
static uint32_t u8(span s, uint32_t o) { return o < s.n ? s.d[o] : 0; }
static uint32_t u16(span s, uint32_t o) { return o < s.n && s.n - o >= 2 ? (uint32_t)(s.d[o] << 8 | s.d[o + 1]) : 0; }
static int32_t i16(span s, uint32_t o) { return (int16_t)u16(s, o); }
static uint32_t u32(span s, uint32_t o) { return u16(s, o) << 16 | u16(s, o + 2); }
static span part(span s, uint32_t from, uint32_t len) { return from <= s.n && len <= s.n - from ? (span){ s.d + from, len } : (span){0}; }

// CFF INDEX: count, offset size, offsets, data.
static span index_at(span s, uint32_t o, uint32_t* after) {
    uint32_t count = u16(s, o), size = u8(s, o + 2), last = 0;
    if (!count || size < 1 || size > 4) { *after = o + 2; return (span){0}; }
    for (uint32_t i = 0; i < size; i++) last = last << 8 | u8(s, o + 3 + count * size + i);
    uint32_t len = 3 + (count + 1) * size + last - 1;
    *after = o + len;
    return part(s, o, len);
}
static uint32_t index_count(span x) { return u16(x, 0); }
static span index_get(span x, uint32_t i) {
    uint32_t count = u16(x, 0), size = u8(x, 2), a = 0, b = 0;
    if (i >= count) return (span){0};
    for (uint32_t k = 0; k < size; k++) { a = a << 8 | u8(x, 3 + i * size + k); b = b << 8 | u8(x, 3 + (i + 1) * size + k); }
    uint32_t base = 2 + (count + 1) * size;
    return b < a ? (span){0} : part(x, base + a, b - a);
}
// Operands of an operator in a CFF DICT.
static int dict_get(span d, uint32_t op, double* out, int most) {
    double st[48]; int n = 0;
    for (uint32_t i = 0; i < d.n;) {
        uint32_t b = u8(d, i++);
        if (b <= 21) {
            if (b == 12) b = 1200 + u8(d, i++);
            if (b == op) { int k = n < most ? n : most; memcpy(out, st, (size_t)k * sizeof *st); return k; }
            n = 0;
            continue;
        }
        double v = 0;
        if (b == 28) { v = i16(d, i); i += 2; }
        else if (b == 29) { v = (int32_t)u32(d, i); i += 4; }
        else if (b == 30) {
            char t[40]; int k = 0; bool end = false;
            while (!end && i < d.n) {
                uint32_t two = u8(d, i++);
                for (int half = 4; half >= 0 && !end; half -= 4) {
                    uint32_t c = two >> half & 15;
                    if (c == 15) end = true;
                    else if (k < 36) { if (c < 10) t[k++] = (char)('0' + c); else if (c == 10) t[k++] = '.'; else if (c == 11 || c == 12) { t[k++] = 'e'; if (c == 12) t[k++] = '-'; } else if (c == 14) t[k++] = '-'; }
                }
            }
            t[k] = 0; v = atof(t);
        }
        else if (b <= 246) v = (int)b - 139;
        else if (b <= 250) v = ((int)b - 247) * 256 + (int)u8(d, i++) + 108;
        else if (b <= 254) v = -((int)b - 251) * 256 - (int)u8(d, i++) - 108;
        if (n < 48) st[n++] = v;
    }
    return 0;
}
static span private_subrs(span cff, span dict) {
    double v[2], o[1]; uint32_t after;
    if (dict_get(dict, 18, v, 2) < 2) return (span){0};
    span priv = part(cff, (uint32_t)v[1], (uint32_t)v[0]);
    return dict_get(priv, 19, o, 1) ? index_at(cff, (uint32_t)(v[1] + o[0]), &after) : (span){0};
}

static bool load_font(font* f, const uint8_t* data, uint32_t len, uint32_t face) {
    *f = (font){ .f = { data, len } };
    span s = f->f;
    uint32_t base = 0, head = 0, hhea = 0, maxp = 0, cmap = 0;
    if (u32(s, 0) == 0x74746366) { if (face >= u32(s, 8)) return false; base = u32(s, 12 + 4 * face); } // ttcf
    span cff = {0};
    for (uint32_t i = 0, n = u16(s, base + 4); i < n; i++) {
        uint32_t e = base + 12 + 16 * i, at = u32(s, e + 8);
        switch (u32(s, e)) {
            case 0x68656164: head = at; break;
            case 0x68686561: hhea = at; break;
            case 0x6d617870: maxp = at; break;
            case 0x636d6170: cmap = at; break;
            case 0x676c7966: f->glyf = at; break;
            case 0x6c6f6361: f->loca = at; break;
            case 0x686d7478: f->hmtx = at; break;
            case 0x6b65726e: f->kern = at; break;
            case 0x47535542: f->gsub = part(s, at, u32(s, e + 12)); break;
            case 0x47504f53: f->gpos = part(s, at, u32(s, e + 12)); break;
            case 0x47444546: f->gdef = part(s, at, u32(s, e + 12)); break;
            case 0x43424c43: f->cblc = part(s, at, u32(s, e + 12)); break;
            case 0x43424454: f->cbdt = part(s, at, u32(s, e + 12)); break;
            case 0x73626978: f->sbix = part(s, at, u32(s, e + 12)); break;
            case 0x434f4c52: f->colr = part(s, at, u32(s, e + 12)); break;
            case 0x4350414c: f->cpal = part(s, at, u32(s, e + 12)); break;
            case 0x43464620: cff = part(s, at, u32(s, e + 12)); break;
        }
    }
    f->upem = (int)u16(s, head + 18);
    if (!head || !hhea || !cmap || !f->hmtx || f->upem < 16 || (!cff.n && (!f->glyf || !f->loca) && !f->cbdt.n && !f->sbix.n)) return false;
    f->long_loca = u16(s, head + 50) != 0;
    f->ascent = (double)i16(s, hhea + 4) / f->upem; f->descent = -(double)i16(s, hhea + 6) / f->upem;
    f->hmetrics = (int)u16(s, hhea + 34); f->glyphs = (int)u16(s, maxp + 4);
    for (uint32_t i = 0, n = u16(s, cmap + 2); i < n; i++) {
        uint32_t platform = u16(s, cmap + 4 + 8 * i), enc = u16(s, cmap + 6 + 8 * i), at = cmap + u32(s, cmap + 8 + 8 * i), format = u16(s, at);
        if (!(platform == 0 || (platform == 3 && (enc == 1 || enc == 10)))) continue;
        if (format == 12 || (format == 4 && f->cmap_format != 12)) { f->cmap = at; f->cmap_format = (int)format; }
    }
    if (!f->cmap) return false;
    if (f->kern) {
        if (u16(s, f->kern) == 0 && u16(s, f->kern + 2) > 0 && u16(s, f->kern + 8) >> 8 == 0) { f->kern_pairs = u16(s, f->kern + 10); f->kern += 18; }
        else f->kern = 0;
    }
    if (cff.n) {
        uint32_t at = u8(cff, 2); double v[1];
        index_at(cff, at, &at);
        span top = index_get(index_at(cff, at, &at), 0);
        index_at(cff, at, &at);
        f->gsubrs = index_at(cff, at, &at);
        if (!dict_get(top, 17, v, 1)) return false;
        f->chars = index_at(cff, (uint32_t)v[0], &at);
        f->lsubrs[0] = private_subrs(cff, top);
        if (dict_get(top, 1236, v, 1)) {
            f->fdarray = index_at(cff, (uint32_t)v[0], &at);
            for (uint32_t i = 0; i < 256 && i < index_count(f->fdarray); i++) f->lsubrs[i] = private_subrs(cff, index_get(f->fdarray, i));
            if (dict_get(top, 1237, v, 1) && v[0] < cff.n) f->fdselect = part(cff, (uint32_t)v[0], cff.n - (uint32_t)v[0]);
        }
        if (!f->chars.n) return false;
    }
    return true;
}

static uint32_t glyph_of(const font* f, uint32_t c) {
    span s = f->f; uint32_t m = f->cmap;
    if (f->cmap_format == 12) {
        uint32_t lo = 0, hi = u32(s, m + 12);
        while (lo < hi) {
            uint32_t mid = lo + (hi - lo) / 2, g = m + 16 + 12 * mid;
            if (c > u32(s, g + 4)) lo = mid + 1; else if (c < u32(s, g)) hi = mid; else return u32(s, g + 8) + c - u32(s, g);
        }
        return 0;
    }
    if (c > 0xffff) return 0;
    uint32_t n = u16(s, m + 6) / 2, lo = 0, hi = n;
    while (lo < hi) { uint32_t mid = (lo + hi) / 2; if (u16(s, m + 14 + 2 * mid) < c) lo = mid + 1; else hi = mid; }
    if (lo >= n) return 0;
    uint32_t start = u16(s, m + 16 + 2 * n + 2 * lo), delta = u16(s, m + 16 + 4 * n + 2 * lo), ro = m + 16 + 6 * n + 2 * lo, range = u16(s, ro);
    if (c < start) return 0;
    if (!range) return (c + delta) & 0xffff;
    uint32_t g = u16(s, ro + range + 2 * (c - start));
    return g ? (g + delta) & 0xffff : 0;
}
static int advance_units(const font* f, uint32_t g) {
    int i = (int)g < f->hmetrics ? (int)g : f->hmetrics - 1;
    return (int)u16(f->f, f->hmtx + 4 * (uint32_t)i);
}
static double advance_of(const font* f, uint32_t g) { return (double)advance_units(f, g) / f->upem; }
static int kern_units(const font* f, uint32_t a, uint32_t b) {
    if (!f->kern) return 0;
    uint32_t key = a << 16 | b, lo = 0, hi = f->kern_pairs;
    while (lo < hi) {
        uint32_t mid = (lo + hi) / 2, k = u32(f->f, f->kern + 6 * mid);
        if (k < key) lo = mid + 1; else if (k > key) hi = mid; else return i16(f->f, f->kern + 6 * mid + 4);
    }
    return 0;
}

static double kern_of(const font* f, uint32_t a, uint32_t b) { return (double)kern_units(f, a, b) / f->upem; }

// ---- outlines ----

typedef struct { float* p; int n, cap; double a, b, c, d, e, f; double x, y, sx, sy; bool open; } path; // segments x0 y0 x1 y1, after the transform

static void segment(path* o, double x, double y) {
    if (o->n + 4 > o->cap) { o->cap = o->cap ? o->cap * 2 : 1024; o->p = bs_realloc(o->p, (int64_t)o->cap * (int64_t)sizeof *o->p); }
    double x0 = o->x, y0 = o->y;
    float* q = o->p + o->n;
    q[0] = (float)(o->a * x0 + o->c * y0 + o->e); q[1] = (float)(o->b * x0 + o->d * y0 + o->f);
    q[2] = (float)(o->a * x + o->c * y + o->e); q[3] = (float)(o->b * x + o->d * y + o->f);
    o->n += 4; o->x = x; o->y = y;
}
static void close_path(path* o) { if (o->open) segment(o, o->sx, o->sy); o->open = false; }
static void move_to(path* o, double x, double y) { close_path(o); o->x = o->sx = x; o->y = o->sy = y; o->open = true; }
static int steps(const path* o, double bend) { int n = (int)ceil(sqrt(bend * (fabs(o->a) + fabs(o->d)) * 1.5)); return n < 1 ? 1 : n > 32 ? 32 : n; }
static void quad_to(path* o, double cx, double cy, double x, double y) {
    double x0 = o->x, y0 = o->y; int n = steps(o, fabs(x0 - 2 * cx + x) + fabs(y0 - 2 * cy + y));
    for (int i = 1; i <= n; i++) { double t = (double)i / n, u = 1 - t; segment(o, u * u * x0 + 2 * u * t * cx + t * t * x, u * u * y0 + 2 * u * t * cy + t * t * y); }
}
static void cubic_to(path* o, double ax, double ay, double bx, double by, double x, double y) {
    double x0 = o->x, y0 = o->y; int n = steps(o, 2 * (fabs(x0 - 2 * ax + bx) + fabs(ax - 2 * bx + x) + fabs(y0 - 2 * ay + by) + fabs(ay - 2 * by + y)));
    for (int i = 1; i <= n; i++) {
        double t = (double)i / n, u = 1 - t, p = u * u * u, q = 3 * u * u * t, r = 3 * u * t * t, s = t * t * t;
        segment(o, p * x0 + q * ax + r * bx + s * x, p * y0 + q * ay + r * by + s * y);
    }
}

static void outline(const font* f, uint32_t g, path* o, int depth);
static void simple_glyph(span s, uint32_t at, int contours, path* o) {
    int points = (int)u16(s, at + 8 + 2 * (uint32_t)contours) + 1; // after the header: ends of the contours
    uint32_t p = at + 10 + 2 * (uint32_t)contours;
    p += 2 + u16(s, p);
    if ((uint32_t)points > s.n) return;
    uint8_t* flags = bs_alloc_raw(points); int32_t* xy = bs_alloc((int64_t)points * 8);
    for (int i = 0; i < points;) {
        uint32_t fl = u8(s, p++); int times = 1;
        if (fl & 8) times += (int)u8(s, p++);
        while (times-- && i < points) flags[i++] = (uint8_t)fl;
    }
    for (int k = 0; k < 2; k++) {
        int32_t v = 0; int small = k ? 4 : 2, same = k ? 32 : 16;
        for (int i = 0; i < points; i++) {
            if (flags[i] & small) { int32_t d = (int32_t)u8(s, p++); v += flags[i] & same ? d : -d; }
            else if (!(flags[i] & same)) { v += i16(s, p); p += 2; }
            xy[2 * i + k] = v;
        }
    }
    for (int c = 0, from = 0; c < contours; c++) {
        int to = (int)u16(s, at + 10 + 2 * (uint32_t)c);
        if (to >= points || to < from) break;
        int n = to - from + 1;
#define X(i) (double)xy[2 * (from + (i) % n)]
#define Y(i) (double)xy[2 * (from + (i) % n) + 1]
#define ON(i) (flags[from + (i) % n] & 1)
        int first = 0;
        while (first < n && !ON(first)) first++;
        if (first < n) move_to(o, X(first), Y(first)); else { first = 0; move_to(o, (X(0) + X(n - 1)) / 2, (Y(0) + Y(n - 1)) / 2); first = -1; }
        int start = first < 0 ? 0 : first + 1, end = first < 0 ? n : first + 1 + n;
        for (int i = start; i < end; i++) {
            if (ON(i)) segment(o, X(i), Y(i));
            else if (ON(i + 1)) { quad_to(o, X(i), Y(i), X(i + 1), Y(i + 1)); i++; }
            else quad_to(o, X(i), Y(i), (X(i) + X(i + 1)) / 2, (Y(i) + Y(i + 1)) / 2);
        }
        close_path(o);
        from = to + 1;
#undef X
#undef Y
#undef ON
    }
    bs_free(flags); bs_free(xy);
}
static void truetype(const font* f, uint32_t g, path* o, int depth) {
    span s = f->f;
    uint32_t from = f->long_loca ? u32(s, f->loca + 4 * g) : 2 * u16(s, f->loca + 2 * g), to = f->long_loca ? u32(s, f->loca + 4 * g + 4) : 2 * u16(s, f->loca + 2 * g + 2);
    if (to <= from || (int)g >= f->glyphs) return;
    uint32_t p = f->glyf + from; int contours = i16(s, p);
    if (contours >= 0) { if (contours) simple_glyph(s, p, contours, o); return; }
    p += 10;
    for (uint32_t fl = 32; fl & 32;) {
        fl = u16(s, p); uint32_t child = u16(s, p + 2); p += 4;
        double dx = 0, dy = 0, a = 1, b = 0, c = 0, d = 1;
        if (fl & 1) { if (fl & 2) { dx = i16(s, p); dy = i16(s, p + 2); } p += 4; }
        else { if (fl & 2) { dx = (int8_t)u8(s, p); dy = (int8_t)u8(s, p + 1); } p += 2; }
        if (fl & 8) { a = d = i16(s, p) / 16384.0; p += 2; }
        else if (fl & 0x40) { a = i16(s, p) / 16384.0; d = i16(s, p + 2) / 16384.0; p += 4; }
        else if (fl & 0x80) { a = i16(s, p) / 16384.0; b = i16(s, p + 2) / 16384.0; c = i16(s, p + 4) / 16384.0; d = i16(s, p + 6) / 16384.0; p += 8; }
        path t = *o;
        o->a = t.a * a + t.c * b; o->b = t.b * a + t.d * b; o->c = t.a * c + t.c * d; o->d = t.b * c + t.d * d;
        o->e = t.a * dx + t.c * dy + t.e; o->f = t.b * dx + t.d * dy + t.f;
        outline(f, child, o, depth + 1);
        o->a = t.a; o->b = t.b; o->c = t.c; o->d = t.d; o->e = t.e; o->f = t.f;
        if (p >= s.n) break;
    }
}

typedef struct { const font* f; path* o; span local; double st[64]; int n, hints; double x, y; bool width, done; } charstring;
static void run_charstring(charstring* c, span s, int depth) {
    double* st = c->st;
#define LINE(dx, dy) (c->x += (dx), c->y += (dy), segment(c->o, c->x, c->y))
#define CURVE(ax, ay, bx, by, dx, dy) do { double x1 = c->x + (ax), y1 = c->y + (ay), x2 = x1 + (bx), y2 = y1 + (by); c->x = x2 + (dx); c->y = y2 + (dy); cubic_to(c->o, x1, y1, x2, y2, c->x, c->y); } while (0)
    for (uint32_t i = 0; i < s.n && !c->done;) {
        uint32_t op = u8(s, i++);
        if (op >= 32 || op == 28) {
            double v;
            if (op == 28) { v = i16(s, i); i += 2; }
            else if (op <= 246) v = (int)op - 139;
            else if (op <= 250) v = ((int)op - 247) * 256 + (int)u8(s, i++) + 108;
            else if (op <= 254) v = -((int)op - 251) * 256 - (int)u8(s, i++) - 108;
            else { v = (int32_t)u32(s, i) / 65536.0; i += 4; }
            if (c->n < 64) st[c->n++] = v;
            continue;
        }
        int n = c->n, k = 0;
        switch (op) {
            case 1: case 3: case 18: case 23: c->hints += n / 2; c->width = true; c->n = 0; break;
            case 19: case 20: c->hints += n / 2; c->width = true; i += (uint32_t)(c->hints + 7) / 8; c->n = 0; break;
            case 21: if (n >= 2) { c->x += st[n - 2]; c->y += st[n - 1]; } move_to(c->o, c->x, c->y); c->n = 0; break;
            case 22: if (n >= 1) c->x += st[n - 1]; move_to(c->o, c->x, c->y); c->n = 0; break;
            case 4: if (n >= 1) c->y += st[n - 1]; move_to(c->o, c->x, c->y); c->n = 0; break;
            case 5: for (; k + 2 <= n; k += 2) LINE(st[k], st[k + 1]); c->n = 0; break;
            case 6: case 7: for (bool h = op == 6; k < n; k++, h = !h) { if (h) LINE(st[k], 0); else LINE(0, st[k]); } c->n = 0; break;
            case 8: for (; k + 6 <= n; k += 6) CURVE(st[k], st[k + 1], st[k + 2], st[k + 3], st[k + 4], st[k + 5]); c->n = 0; break;
            case 24: for (; k + 8 <= n; k += 6) CURVE(st[k], st[k + 1], st[k + 2], st[k + 3], st[k + 4], st[k + 5]); if (k + 2 <= n) LINE(st[k], st[k + 1]); c->n = 0; break;
            case 25: for (; k + 8 <= n; k += 2) LINE(st[k], st[k + 1]); if (k + 6 <= n) CURVE(st[k], st[k + 1], st[k + 2], st[k + 3], st[k + 4], st[k + 5]); c->n = 0; break;
            case 26: { double dx = 0; if (n & 1) dx = st[k++]; for (; k + 4 <= n; k += 4, dx = 0) CURVE(dx, st[k], st[k + 1], st[k + 2], 0, st[k + 3]); c->n = 0; break; }
            case 27: { double dy = 0; if (n & 1) dy = st[k++]; for (; k + 4 <= n; k += 4, dy = 0) CURVE(st[k], dy, st[k + 1], st[k + 2], st[k + 3], 0); c->n = 0; break; }
            case 30: case 31:
                for (bool h = op == 31; k + 4 <= n; k += 4, h = !h) {
                    double last = n - k == 5 ? st[k + 4] : 0;
                    if (h) CURVE(st[k], 0, st[k + 1], st[k + 2], last, st[k + 3]); else CURVE(0, st[k], st[k + 1], st[k + 2], st[k + 3], last);
                }
                c->n = 0; break;
            case 10: case 29: {
                span subrs = op == 10 ? c->local : c->f->gsubrs; int count = (int)index_count(subrs);
                if (n && depth < 10) { c->n--; run_charstring(c, index_get(subrs, (uint32_t)((int)st[n - 1] + (count < 1240 ? 107 : count < 33900 ? 1131 : 32768))), depth + 1); }
                break;
            }
            case 11: return;
            case 14: c->done = true; break;
            case 12: {
                uint32_t op2 = u8(s, i++);
                if (op2 == 35 && n >= 12) { CURVE(st[0], st[1], st[2], st[3], st[4], st[5]); CURVE(st[6], st[7], st[8], st[9], st[10], st[11]); }
                else if (op2 == 34 && n >= 7) { CURVE(st[0], 0, st[1], st[2], st[3], 0); CURVE(st[4], 0, st[5], -st[2], st[6], 0); }
                else if (op2 == 36 && n >= 9) { CURVE(st[0], st[1], st[2], st[3], st[4], 0); CURVE(st[5], 0, st[6], st[7], st[8], -(st[1] + st[3] + st[7])); }
                else if (op2 == 37 && n >= 11) {
                    double dx = st[0] + st[2] + st[4] + st[6] + st[8], dy = st[1] + st[3] + st[5] + st[7] + st[9]; bool h = fabs(dx) > fabs(dy);
                    CURVE(st[0], st[1], st[2], st[3], st[4], st[5]); CURVE(st[6], st[7], st[8], st[9], h ? st[10] : -dx, h ? -dy : st[10]);
                }
                c->n = 0; break;
            }
            default: c->n = 0; break;
        }
    }
#undef LINE
#undef CURVE
}
static uint32_t font_dict_of(const font* f, uint32_t g) {
    span s = f->fdselect;
    if (!s.n) return 0;
    if (u8(s, 0) == 0) return u8(s, 1 + g);
    uint32_t lo = 0, hi = u16(s, 1); // format 3: ranges
    while (hi - lo > 1) { uint32_t mid = (lo + hi) / 2; if (u16(s, 3 + 3 * mid) <= g) lo = mid; else hi = mid; }
    return u8(s, 5 + 3 * lo);
}
static void outline(const font* f, uint32_t g, path* o, int depth) {
    if (depth > 6) return;
    if (f->chars.n) { charstring c = { .f = f, .o = o, .local = f->lsubrs[font_dict_of(f, g)] }; run_charstring(&c, index_get(f->chars, g), 0); close_path(o); }
    else truetype(f, g, o, depth);
}

// The box around a glyph, in font units. False when it is empty.
static bool bounds(const font* f, uint32_t g, float* box) {
    path o = { .a = 1, .d = 1 };
    outline(f, g, &o, 0);
    for (int i = 0; i < o.n; i += 2) {
        if (!i) { box[0] = box[2] = o.p[0]; box[1] = box[3] = o.p[1]; }
        box[0] = fminf(box[0], o.p[i]); box[2] = fmaxf(box[2], o.p[i]); box[1] = fminf(box[1], o.p[i + 1]); box[3] = fmaxf(box[3], o.p[i + 1]);
    }
    bs_free(o.p);
    return o.n > 0;
}

#include "gfx/bidi.h"
#include "gfx/shape.h"

// ---- outline to coverage: each segment adds the area it covers to its cells, and a running sum fills the inside ----

static void add_segment(float* a, int w, int h, float x0, float y0, float x1, float y1) {
    if (y0 == y1) return;
    float dir = 1;
    if (y0 > y1) { float t = x0; x0 = x1; x1 = t; t = y0; y0 = y1; y1 = t; dir = -1; }
    float dxdy = (x1 - x0) / (y1 - y0), x = x0;
    if (y0 < 0) { x -= y0 * dxdy; y0 = 0; }
    for (int y = (int)y0; y < h && y < (int)ceilf(y1); y++) {
        float* row = a + (size_t)y * (size_t)w;
        float dy = fminf((float)(y + 1), y1) - fmaxf((float)y, y0), next = x + dxdy * dy, d = dy * dir;
        float l = fmaxf(0, fminf(x, next)), r = fminf((float)(w - 2), fmaxf(x, next));
        if (r < l) r = l;
        int li = (int)l, ri = (int)ceilf(r);
        if (ri <= li + 1) { float m = 0.5f * (l + r) - (float)li; row[li] += d - d * m; row[li + 1] += d * m; }
        else {
            float s = 1 / (r - l), lf = l - (float)li, a0 = 0.5f * s * (1 - lf) * (1 - lf), rf = r - (float)ri + 1, am = 0.5f * s * rf * rf;
            row[li] += d * a0;
            if (ri == li + 2) row[li + 1] += d * (1 - a0 - am);
            else {
                float a1 = s * (1.5f - lf);
                row[li + 1] += d * (a1 - a0);
                for (int i = li + 2; i < ri - 1; i++) row[i] += d * s;
                row[ri - 1] += d * (1 - (a1 + (float)(ri - li - 3) * s) - am);
            }
            row[ri] += d * am;
        }
        x = next;
    }
}

typedef struct { uint64_t key; uint8_t* a; uint32_t* rgba; int16_t x, y, w, h; } glyph; // x, y: from the pen position; rgba: a glyph with its own colours

static font** s_fonts; static int s_font_count; // regular, bold, mono, then the system's, as needed
static glyph* s_glyphs; static uint32_t s_glyph_cap, s_glyph_count; static int64_t s_glyph_bytes;

static void raster(const font* f, uint32_t g, double size, double shift, bool slant, bool thicken, glyph* out) {
    double k = size / f->upem;
    path o = { .a = k, .d = -k, .c = slant ? 0.2 * k : 0, .e = shift };
    outline(f, g, &o, 0);
    if (!o.n) { bs_free(o.p); return; }
    float l = o.p[0], t = o.p[1], r = l, b = t;
    for (int i = 0; i < o.n; i += 2) { l = fminf(l, o.p[i]); r = fmaxf(r, o.p[i]); t = fminf(t, o.p[i + 1]); b = fmaxf(b, o.p[i + 1]); }
    if (l < -4000 || t < -4000 || r > 4000 || b > 4000) { bs_free(o.p); return; }
    int x = (int)floorf(l), y = (int)floorf(t), w = (int)ceilf(r) - x + 3, h = (int)ceilf(b) - y + 1;
    float* a = bs_alloc((int64_t)w * h * (int64_t)sizeof *a);
    for (int i = 0; i < o.n; i += 4) add_segment(a, w, h, o.p[i] - (float)x, o.p[i + 1] - (float)y, o.p[i + 2] - (float)x, o.p[i + 3] - (float)y);
    out->a = malloc((size_t)w * (size_t)h); out->x = (int16_t)x; out->y = (int16_t)y; out->w = (int16_t)w; out->h = (int16_t)h;
    for (int j = 0; j < h; j++) {
        float sum = 0, before = 0;
        for (int i = 0; i < w; i++) {
            sum += a[j * w + i];
            float v = fminf(1, fabsf(sum)), c = v;
            if (thicken) c = fminf(1, v + before * 0.6f); // a bolder look for fonts without a bold face
            before = v;
            out->a[j * w + i] = (uint8_t)(c * 255 + 0.5f);
        }
    }
    bs_free(a); bs_free(o.p);
}

#include "gfx/color.h"

static void forget_glyphs(void) {
    for (uint32_t i = 0; i < s_glyph_cap; i++) { free(s_glyphs[i].a); free(s_glyphs[i].rgba); }
    free(s_glyphs); s_glyphs = 0; s_glyph_cap = s_glyph_count = 0; s_glyph_bytes = 0;
}
static bool has_colors(const font* f) { return f->colr.n || f->cbdt.n || f->sbix.n; }
static uint64_t mix(uint64_t x) { x ^= x >> 31; x *= 0x9e3779b97f4a7c15u; return x ^ x >> 29; }
static const glyph* glyph_at(int fi, uint32_t g, double size, int sub, bool slant, bool thicken) {
    uint64_t key = (uint64_t)(fi & 0xfff) << 52 | (uint64_t)(g & 0xffff) << 36 | (uint64_t)(uint32_t)(size * 16) << 8 | (uint64_t)(sub << 3 | slant << 2 | thicken << 1 | 1);
    if (s_glyph_bytes > 16 << 20) forget_glyphs();
    if (s_glyph_count * 2 >= s_glyph_cap) {
        glyph* old = s_glyphs; uint32_t n = s_glyph_cap;
        s_glyph_cap = n ? n * 2 : 1024; s_glyphs = calloc(s_glyph_cap, sizeof *s_glyphs);
        for (uint32_t i = 0; i < n; i++) if (old[i].key) { uint32_t at = (uint32_t)mix(old[i].key) & (s_glyph_cap - 1); while (s_glyphs[at].key) at = (at + 1) & (s_glyph_cap - 1); s_glyphs[at] = old[i]; }
        free(old);
    }
    uint32_t at = (uint32_t)mix(key) & (s_glyph_cap - 1);
    while (s_glyphs[at].key && s_glyphs[at].key != key) at = (at + 1) & (s_glyph_cap - 1);
    glyph* e = &s_glyphs[at];
    if (!e->key) { e->key = key; s_glyph_count++; 
        const font* f = s_fonts[fi];
        if (!has_colors(f) || !(outline_glyph(f, g, size, sub / 4.0, 0xff808080, e) || bitmap_glyph(f, g, size, e))) if (f->glyf || f->chars.n) raster(f, g, size, sub / 4.0, slant, thicken, e);
        s_glyph_bytes += (int64_t)e->w * e->h * (e->rgba ? 4 : 1) + 64;
    }
    return e;
}

// ---- finding a font for each character ----

static int add_font(const uint8_t* d, uint32_t n, uint32_t face) {
    font* f = malloc(sizeof *f);
    if (!load_font(f, d, n, face)) { free(f); return -1; }
    s_fonts = realloc(s_fonts, (size_t)(s_font_count + 1) * sizeof *s_fonts);
    s_fonts[s_font_count] = f;
    return s_font_count++;
}
static void start_fonts(void) {
    if (s_font_count) return;
    add_font(bs_font_regular, FONT_LEN(regular), 0); add_font(bs_font_bold, FONT_LEN(bold), 0); add_font(bs_font_mono, FONT_LEN(mono), 0);
}

static char** s_files; static int s_file_count, s_files_seen; // fonts of the system, opened only when a character needs them
static void add_file(const char* p) { s_files = realloc(s_files, (size_t)(s_file_count + 1) * sizeof *s_files); s_files[s_file_count++] = strdup(p); }

#if defined(__wasm__)
static void list_files(void) { }
static span open_file(const char* p) { (void)p; return (span){0}; }
#elif defined(_WIN32)
static void list_files(void) {
    static const char* names[] = { "segoeui.ttf", "seguisym.ttf", "arial.ttf", "msyh.ttc", "YuGothM.ttc", "msgothic.ttc", "malgun.ttf", "Nirmala.ttc", "Nirmala.ttf", "leelawui.ttf", "ebrima.ttf", "simsun.ttc", "seguiemj.ttf" };
    const char* root = getenv("SystemRoot"); char p[512];
    for (size_t i = 0; i < sizeof names / sizeof *names; i++) { snprintf(p, sizeof p, "%s\\Fonts\\%s", root ? root : "C:\\Windows", names[i]); add_file(p); }
}
static span open_file(const char* p) {
    FILE* f = fopen(p, "rb");
    if (!f) return (span){0};
    fseek(f, 0, SEEK_END); long n = ftell(f); fseek(f, 0, SEEK_SET);
    uint8_t* d = n > 0 ? malloc((size_t)n) : 0;
    if (d && fread(d, 1, (size_t)n, f) != (size_t)n) { free(d); d = 0; }
    fclose(f);
    return d ? (span){ d, (uint32_t)n } : (span){0};
}
#else
static void list_dir(const char* dir, int depth) {
    DIR* d = opendir(dir);
    if (!d) return;
    for (struct dirent* e; (e = readdir(d));) {
        if (e->d_name[0] == '.') continue;
        char p[1024]; struct stat st;
        snprintf(p, sizeof p, "%s/%s", dir, e->d_name);
        if (stat(p, &st)) continue;
        if (S_ISDIR(st.st_mode)) { if (depth < 6) list_dir(p, depth + 1); continue; }
        const char* x = strrchr(e->d_name, '.');
        if (x && (!strcasecmp(x, ".ttf") || !strcasecmp(x, ".otf") || !strcasecmp(x, ".ttc") || !strcasecmp(x, ".otc"))) add_file(p);
    }
    closedir(d);
}
// Plain sans-serif faces first, so that the choice does not depend on the order of the directory.
static int rank(const char* p) {
    int r = strstr(p, "Sans") || strstr(p, "Arial") || strstr(p, "Symbols") ? 0 : 4;
    if (strstr(p, "Bold") || strstr(p, "Italic") || strstr(p, "Oblique") || strstr(p, "Light") || strstr(p, "Thin") || strstr(p, "Black") || strstr(p, "Condensed")) r += 8;
    if (strstr(p, "Serif") || strstr(p, "Mono")) r += 2;
    if (strstr(p, "Regular")) r -= 1;
    return r;
}
static int by_rank(const void* a, const void* b) { const char *p = *(char* const*)a, *q = *(char* const*)b; int d = rank(p) - rank(q); return d ? d : strcmp(p, q); }
static void list_files(void) {
    const char* home = getenv("HOME"); char p[1024];
#if defined(__APPLE__)
    list_dir("/System/Library/Fonts", 0); list_dir("/Library/Fonts", 0);
    if (home) { snprintf(p, sizeof p, "%s/Library/Fonts", home); list_dir(p, 0); }
#else
    list_dir("/usr/share/fonts", 0); list_dir("/usr/local/share/fonts", 0);
    if (home) { snprintf(p, sizeof p, "%s/.local/share/fonts", home); list_dir(p, 0); snprintf(p, sizeof p, "%s/.fonts", home); list_dir(p, 0); }
#endif
    if (s_file_count) qsort(s_files, (size_t)s_file_count, sizeof *s_files, by_rank);
}
static span open_file(const char* p) {
    int fd = open(p, O_RDONLY | O_CLOEXEC); struct stat st; void* d = MAP_FAILED;
    if (fd < 0) return (span){0};
    if (!fstat(fd, &st) && st.st_size > 0 && st.st_size < INT32_MAX) d = mmap(0, (size_t)st.st_size, PROT_READ, MAP_PRIVATE, fd, 0);
    close(fd);
    return d == MAP_FAILED ? (span){0} : (span){ d, (uint32_t)st.st_size };
}
#endif

typedef struct { uint32_t c; int16_t font; uint16_t glyph; } known;
static known s_known[1024]; // where characters outside our fonts were found; font -1: nowhere

// The font at `i`, opening one more file when it goes past those already open; null when there are no more.
static const font* font_at(int i) {
    if (!s_file_count) list_files();
    while (i >= s_font_count && s_files_seen < s_file_count && s_font_count < 4000) { span d = open_file(s_files[s_files_seen++]); if (d.n) add_font(d.d, d.n, 0); }
    return i < s_font_count ? s_fonts[i] : 0;
}
// The font for emoji; -1 when the system has none.
static int emoji_font(void) {
    static int found = -2;
    if (found > -2) return found;
    if (!s_file_count) list_files();
    found = -1;
    for (int i = 0; i < s_file_count && found < 0; i++) {
        if (!strstr(s_files[i], "moji") && !strstr(s_files[i], "seguiemj")) continue;
        span d = open_file(s_files[i]); int at = d.n ? add_font(d.d, d.n, 0) : -1;
        if (at >= 0 && has_colors(s_fonts[at])) found = at;
    }
    return found;
}
static bool resolve(uint32_t c, int want, int* fi, uint32_t* g) {
    start_fonts();
    if (!s_font_count) return false;
    if ((*g = glyph_of(s_fonts[want], c))) { *fi = want; return true; }
    if (want && (*g = glyph_of(s_fonts[0], c))) { *fi = 0; return true; }
    known* k = &s_known[mix(c) & 1023];
    if (k->c != c) {
        *k = (known){ c, -1, 0 };
        const font* f;
        for (int i = 3; k->font < 0 && (f = font_at(i)); i++) if (!has_colors(f) && (*g = glyph_of(f, c))) { k->font = (int16_t)i; k->glyph = (uint16_t)*g; }
        if (k->font < 0 && emoji_font() >= 0 && (*g = glyph_of(s_fonts[emoji_font()], c))) { k->font = (int16_t)emoji_font(); k->glyph = (uint16_t)*g; }
    }
    if (k->font < 0) { *fi = 0; *g = glyph_of(s_fonts[0], 0xfffd); return true; }
    *fi = k->font; *g = k->glyph;
    return true;
}

// ---- pictures ----

int64_t bs_gfx_new(int32_t w, int32_t h) {
    if (w < 1) w = 1;
    if (h < 1) h = 1;
    if (w > 32000 || h > 32000) bs_fail("a picture can have at most 32000 pixels on each side");
    surface* s = bs_alloc(sizeof *s);
    s->w = s->r = w; s->h = s->b = h;
    s->px = bs_alloc((int64_t)w * h * 4);
    for (size_t i = 0, n = (size_t)w * (size_t)h; i < n; i++) s->px[i] = 0xff000000;
    return (int64_t)(intptr_t)s;
}
void bs_gfx_free(int64_t p) { surface* s = (surface*)(intptr_t)p; if (s) { bs_free(s->px); bs_free(s); } }
int64_t bs_gfx_copy(int64_t p) {
    surface* s = (surface*)(intptr_t)p; int64_t q = bs_gfx_new(s->w, s->h);
    memcpy(((surface*)(intptr_t)q)->px, s->px, (size_t)s->w * (size_t)s->h * 4);
    return q;
}
int32_t bs_gfx_pixel(int64_t p, int32_t x, int32_t y) { surface* s = (surface*)(intptr_t)p; return x < 0 || y < 0 || x >= s->w || y >= s->h ? 0 : (int32_t)(s->px[(size_t)y * (size_t)s->w + (size_t)x] & 0xffffff); }
void bs_gfx_size(int64_t p, int32_t* w, int32_t* h) { surface* s = (surface*)(intptr_t)p; *w = s->w; *h = s->h; }
const uint32_t* bs_gfx_pixels(int64_t p) { return ((surface*)(intptr_t)p)->px; }

void bs_gfx_clip(int64_t p, int32_t l, int32_t t, int32_t r, int32_t b) {
    surface* s = (surface*)(intptr_t)p;
    s->l = l < 0 ? 0 : l; s->t = t < 0 ? 0 : t; s->r = r > s->w ? s->w : r; s->b = b > s->h ? s->h : b;
}

static inline uint32_t blend(uint32_t under, uint32_t c, uint32_t a) { // a: 0 to 255
    a += a >> 7;
    uint32_t rb = under & 0xff00ff, g = under & 0xff00;
    rb += (((c & 0xff00ff) - rb) * a) >> 8; g += (((c & 0xff00) - g) * a) >> 8;
    return 0xff000000 | (rb & 0xff00ff) | (g & 0xff00);
}
static inline void put(surface* s, int x, int y, uint32_t c, double cover, uint32_t alpha) {
    if (cover <= 0 || x < s->l || x >= s->r || y < s->t || y >= s->b) return;
    uint32_t* q = &s->px[(size_t)y * (size_t)s->w + (size_t)x];
    *q = blend(*q, c, (uint32_t)((cover >= 1 ? 1 : cover) * alpha + 0.5));
}
static void run(surface* s, int y, int l, int r, uint32_t c, uint32_t alpha) {
    if (y < s->t || y >= s->b) return;
    if (l < s->l) l = s->l;
    if (r > s->r) r = s->r;
    if (r <= l) return;
    uint32_t* q = &s->px[(size_t)y * (size_t)s->w];
    if (alpha < 255) { for (int x = l; x < r; x++) q[x] = blend(q[x], c, alpha); return; }
    // Doubling copies: fast even without optimization.
    q[l] = 0xff000000 | c;
    for (int done = 1, n = r - l; done < n; done *= 2) memcpy(q + l + done, q + l, (size_t)(done * 2 <= n ? done : n - done) * 4);
}

// `color` is 0xAARRGGBB in all of these.
void bs_gfx_rect(int64_t p, int32_t x, int32_t y, int32_t w, int32_t h, int32_t color) {
    surface* s = (surface*)(intptr_t)p; uint32_t c = (uint32_t)color & 0xffffff, a = (uint32_t)color >> 24;
    int t = y < s->t ? s->t : y, b = (int64_t)y + h > s->b ? s->b : y + h;
    for (int j = t; j < b; j++) run(s, j, x, x + w, c, a);
}

// Signed distance from a point to the edge of a rounded box: negative inside.
static double box_distance(double px, double py, double hw, double hh, double r) {
    double dx = fabs(px) - (hw - r), dy = fabs(py) - (hh - r), ox = dx > 0 ? dx : 0, oy = dy > 0 ? dy : 0;
    double in = dx > dy ? dx : dy;
    return sqrt(ox * ox + oy * oy) + (in < 0 ? in : 0) - r;
}
/// A box with round corners, filled (stroke 0) or only its edge, `stroke` thick on the inside.
void bs_gfx_box(int64_t p, double x, double y, double w, double h, double radius, double stroke, int32_t color) {
    surface* s = (surface*)(intptr_t)p; uint32_t c = (uint32_t)color & 0xffffff, a = (uint32_t)color >> 24;
    if (!(w > 0 && h > 0) || !(fabs(x) < 1e6 && fabs(y) < 1e6 && w < 1e6 && h < 1e6)) return;
    double hw = w / 2, hh = h / 2, cx = x + hw, cy = y + hh, r = radius > hw ? hw : radius;
    if (r > hh) r = hh;
    if (r < 0) r = 0;
    int t = (int)floor(y), b = (int)ceil(y + h), l = (int)floor(x), e = (int)ceil(x + w);
    double solid = stroke > 0 ? stroke + 1 : 1;
    if (t < s->t) t = s->t;
    if (b > s->b) b = s->b;
    for (int j = t; j < b; j++) {
        double py = j + 0.5 - cy;
        bool straight = fabs(py) < hh - r - 1 && fabs(py) < hh - solid; // no corner nor horizontal edge in this row
        // Pixels between `from` and `to` are all inside (or, for an edge, all empty).
        int margin = (int)ceil(straight ? solid : r + solid), from = l + margin, to = e - margin;
        bool uniform = to > from && (straight || (fabs(py) < hh - 1 && (stroke <= 0 || fabs(py) < hh - solid)));
        bool band = to > from && !uniform;
        double mid = band ? box_distance(0, py, hw, hh, r) : 0; // the same all along a horizontal edge
        for (int i = l; i < e; i++) {
            if ((uniform || band) && i == from) {
                if (uniform) { if (stroke <= 0) run(s, j, from, to, c, a); }
                else { double v = 0.5 - mid; v = v > 1 ? 1 : v; if (stroke > 0) { double in = 0.5 - (mid + stroke); if (in > 0) v -= in; } if (v > 0) run(s, j, from, to, c, (uint32_t)(v * a + 0.5)); }
                i = to - 1; continue;
            }
            double d = box_distance(i + 0.5 - cx, py, hw, hh, r), v = 0.5 - d;
            if (v > 1) v = 1;
            if (stroke > 0) { double in = 0.5 - (d + stroke); if (in > 0) v -= in > 1 ? 1 : in; }
            put(s, i, j, c, v, a);
        }
    }
}

void bs_gfx_line(int64_t p, double x1, double y1, double x2, double y2, double thickness, int32_t color) {
    surface* s = (surface*)(intptr_t)p; uint32_t c = (uint32_t)color & 0xffffff, a = (uint32_t)color >> 24;
    double r = (thickness < 1 ? 1 : thickness) / 2, dx = x2 - x1, dy = y2 - y1, len = dx * dx + dy * dy;
    if (!(fabs(x1) < 1e6 && fabs(x2) < 1e6 && fabs(y1) < 1e6 && fabs(y2) < 1e6)) return;
    int t = (int)floor(fmin(y1, y2) - r), b = (int)ceil(fmax(y1, y2) + r) + 1;
    if (t < s->t) t = s->t;
    if (b > s->b) b = s->b;
    double slope = fabs(dy) > 1e-9 ? dx / dy : 0, reach = fabs(dy) > 1e-9 ? (r + 1) * sqrt(len) / fabs(dy) + fabs(slope) : 1e9;
    for (int j = t; j < b; j++) {
        double at = x1 + (j + 0.5 - y1) * slope, lo = fmin(x1, x2) - r - 1, hi = fmax(x1, x2) + r + 1;
        if (reach < 1e8) { lo = fmax(lo, at - reach); hi = fmin(hi, at + reach); }
        lo = fmax(lo, s->l); hi = fmin(hi, s->r);
        for (int i = (int)lo; i < hi; i++) {
            double px = i + 0.5 - x1, py = j + 0.5 - y1, u = len > 0 ? (px * dx + py * dy) / len : 0;
            u = u < 0 ? 0 : u > 1 ? 1 : u;
            px -= u * dx; py -= u * dy;
            put(s, i, j, c, r + 0.5 - sqrt(px * px + py * py), a);
        }
    }
}

// ---- text ----

enum { TEXT_BOLD = 1, TEXT_ITALIC = 2, TEXT_MONO = 4, TEXT_RIGHT = 8, TEXT_LEFT = 16 }; // the last two: the direction of the line, when it is known

static uint32_t next_char(bs_str s, int32_t* at) {
    int32_t i = *at; uint8_t b = (uint8_t)s.p[i++]; uint32_t c = b;
    int more = b >= 0xf0 ? 3 : b >= 0xe0 ? 2 : b >= 0xc0 ? 1 : 0;
    if (more) c = b & (0x3f >> more);
    while (more-- && i < s.len && ((uint8_t)s.p[i] & 0xc0) == 0x80) c = c << 6 | ((uint8_t)s.p[i++] & 0x3f);
    *at = i;
    return c;
}
// ---- text that needs more than one glyph after another: other directions, joined letters, marks, pictures ----

typedef struct { int32_t at, end; float l, r; bool right; } cell; // where the caret can stop: before `at`, after `end`
typedef struct { float x, y; int16_t font; uint16_t glyph; } spot;
typedef struct { uint64_t key; char* text; int32_t len, style; double size; spot* v; cell* c; int n, cells; float width; } layout;
static layout s_layouts[256]; // the texts drawn lately

static bool is_plain(bs_str t) {
    int32_t i = 0;
    while (i < t.len && (uint8_t)t.p[i] < 0x80) i++;
    while (i < t.len) {
        uint32_t c = next_char(t, &i);
        if (c < 0x300) continue;
        const char_info* k = char_of(c);
        if (k->flags || k->bidi == BC_R || k->bidi == BC_AL || k->bidi == BC_AN || k->bidi >= BC_LRE || !(k->script <= SC_LATN || (k->script >= 23 && k->script <= 27))) return false;
    }
    return true;
}
static bool flag(uint32_t c) { return c >= 0x1f1e6 && c <= 0x1f1ff; } // two make the flag of a country
static int base_of(int32_t style) { return style & TEXT_RIGHT ? 1 : style & TEXT_LEFT ? 0 : -1; }

static void lay_out(layout* o, bs_str t, double size, int32_t style) {
    int want = style & TEXT_MONO ? 2 : style & TEXT_BOLD ? 1 : 0, n = 0, runs = 0, cap = 0;
    uint32_t *c = malloc((size_t)t.len * 8), *form = c + t.len; int32_t* at = malloc((size_t)(t.len + 1) * 4);
    uint8_t* level = malloc((size_t)t.len);
    int16_t *font_of = malloc((size_t)t.len * 4), *script = font_of + t.len;
    for (int32_t i = 0; i < t.len;) { int32_t from = i; c[n] = next_char(t, &i); if (c[n] < 32 || c[n] == 127) c[n] = ' '; at[n++] = from; }
    at[n] = t.len;
    bidi_levels(c, n, base_of(style), level);
    join_letters(c, n, form);
    for (int i = 0, sc = SC_COMMON; i < n; i++) {
        const char_info* k = char_of(c[i]); int fi = 0; uint32_t g;
        bool follows = i && (k->flags & (CH_MARK | CH_HIDDEN) || c[i - 1] == 0x200d || (c[i] >= 0x1f3fb && c[i] <= 0x1f3ff) || (flag(c[i]) && flag(c[i - 1]) && !(i > 1 && at[i - 1] == at[i - 2])));
        if (follows) at[i] = at[i - 1]; // the caret does not stop between a letter and its marks
        if (follows && (k->flags & CH_HIDDEN || glyph_of(s_fonts[font_of[i - 1]], c[i]))) fi = font_of[i - 1];
        else if ((k->flags & CH_EMOJI || (i + 1 < n && c[i + 1] == 0xfe0f)) && emoji_font() >= 0 && glyph_of(s_fonts[emoji_font()], c[i])) fi = emoji_font();
        else {
            resolve(c[i], want, &fi, &g);
            int first = i;
            while (first && at[first - 1] == at[i]) first--;
            const font* f; // letters and marks have to come from the same font to fit each other
            if (follows) for (int q = 3; (f = font_at(q)); q++) {
                int j = first; while (j <= i && (glyph_of(f, c[j]) || char_of(c[j])->flags & CH_HIDDEN)) j++;
                if (j > i) { fi = q; for (j = first; j < i; j++) font_of[j] = (int16_t)q; break; }
            }
        }
        if (k->script != SC_COMMON) sc = k->script;
        font_of[i] = (int16_t)fi; script[i] = (int16_t)sc;
    }
    for (int i = n - 2; i >= 0; i--) if (script[i] == SC_COMMON) script[i] = script[i + 1];
    struct { int from, to; } *part = malloc((size_t)n * sizeof *part);
    for (int i = 0; i < n; runs++) {
        int j = i + 1;
        while (j < n && level[j] == level[i] && font_of[j] == font_of[i] && script[j] == script[i]) j++;
        part[runs].from = i; part[runs].to = j; i = j;
    }
    for (int high = 126; high > 0; high--) for (int i = 0; i < runs;) { // L2: turn round what goes the other way
        if (level[part[i].from] < high) { i++; continue; }
        int j = i; while (j < runs && level[part[j].from] >= high) j++;
        for (int a = i, z = j - 1; a < z; a++, z--) { int x = part[a].from, y = part[a].to; part[a] = part[z]; part[z].from = x; part[z].to = y; }
        i = j;
    }
    double x = 0;
    o->c = malloc((size_t)n * sizeof *o->c);
    for (int r = 0; r < runs; r++) {
        int i = part[r].from, count = part[r].to - i; const font* f = s_fonts[font_of[i]];
        double k = size / f->upem;
        letters b = { .f = f, .n = count, .cap = count + 8, .rtl = level[i] & 1 };
        b.v = calloc((size_t)b.cap, sizeof *b.v);
        for (int j = 0; j < count; j++) { b.v[j].c = c[i + j]; b.v[j].at = at[i + j]; b.v[j].mask = form[i + j]; }
        shape(&b, script[i]);
        if (o->n + b.n > cap) { cap = (o->n + b.n) * 2; o->v = realloc(o->v, (size_t)cap * sizeof *o->v); }
        for (int j = 0; j < b.n;) { // glyphs of the same letters are neighbours
            double from = x; int same = b.v[j].at, stops = 0; int32_t end = at[part[r].to];
            for (; j < b.n && b.v[j].at == same; j++) {
                if (!b.v[j].hidden) o->v[o->n++] = (spot){ (float)(x + b.v[j].dx * k), (float)(b.v[j].dy * k), font_of[i], b.v[j].g };
                x += b.v[j].adv * k;
            }
            // A ligature stands for several letters: up to the next one that has a glyph of its own.
            for (int q = 0; q < b.n; q++) if (b.v[q].at > same && b.v[q].at < end) end = b.v[q].at;
            int32_t stop[32];
            for (int q = i; q < part[r].to && stops < 32; q++) if (at[q] >= same && at[q] < end && (!stops || at[q] != stop[stops - 1])) stop[stops++] = at[q];
            for (int q = 0; q < stops && o->cells < n; q++) {
                int p = b.rtl ? stops - 1 - q : q; double w = (x - from) / stops;
                o->c[o->cells++] = (cell){ stop[p], p + 1 < stops ? stop[p + 1] : end, (float)(from + q * w), (float)(from + (q + 1) * w), b.rtl };
            }
        }
        free(b.v);
    }
    o->width = (float)x;
    free(part); free(font_of); free(level); free(at); free(c);
}
static const layout* layout_of(bs_str t, double size, int32_t style) {
    uint64_t h = mix((uint64_t)(size * 64) << 8 ^ (uint64_t)style);
    for (int32_t i = 0; i < t.len; i++) h = (h ^ (uint8_t)t.p[i]) * 0x100000001b3u;
    h = mix(h) | 1;
    layout* o = &s_layouts[h >> 8 & 255];
    if (o->key == h && o->len == t.len && o->style == style && o->size == size && !memcmp(o->text, t.p, (size_t)t.len)) return o;
    free(o->text); free(o->v); free(o->c);
    *o = (layout){ .key = h, .text = malloc((size_t)t.len + 1), .len = t.len, .style = style, .size = size };
    memcpy(o->text, t.p, (size_t)t.len);
    start_fonts();
    if (s_font_count) lay_out(o, t, size, style);
    return o;
}

static void draw_glyph(surface* s, double px, double y, int fi, uint32_t g, double size, int32_t style, uint32_t color) {
    uint32_t a = color >> 24, c = color & 0xffffff;
    int whole = (int)floor(px), sub = (int)((px - whole) * 4);
    const glyph* m = glyph_at(fi, g, size, sub, (style & TEXT_ITALIC) != 0, (style & TEXT_BOLD) != 0 && fi != 1);
    int gx = whole + m->x, gy = (int)floor(y + 0.5) + m->y;
    int l = gx < s->l ? s->l - gx : 0, r = gx + m->w > s->r ? s->r - gx : m->w, top = gy < s->t ? s->t - gy : 0, b = gy + m->h > s->b ? s->b - gy : m->h;
    for (int j = top; j < b; j++) {
        uint32_t* q = &s->px[(size_t)(gy + j) * (size_t)s->w];
        if (m->rgba) {
            const uint32_t* v = m->rgba + (size_t)j * (size_t)m->w;
            for (int k = l; k < r; k++) if (v[k] >> 24) {
                uint32_t under = q[gx + k], keep = 255 - (v[k] >> 24) * a / 255, o = 0xff000000;
                for (int i = 0; i < 24; i += 8) { uint32_t p = ((v[k] >> i & 255) * a + (under >> i & 255) * keep + 127) / 255; o |= (p > 255 ? 255 : p) << i; }
                q[gx + k] = o;
            }
            continue;
        }
        const uint8_t* cov = m->a + (size_t)j * (size_t)m->w;
        for (int k = l; k < r; k++) if (cov[k]) q[gx + k] = blend(q[gx + k], c, cov[k] * a / 255);
    }
}
// Draws (when `s` is not null) and returns the width.
static double text(surface* s, double x, double y, bs_str t, double size, int32_t style, uint32_t color) {
    int want = style & TEXT_MONO ? 2 : style & TEXT_BOLD ? 1 : 0, before = -1;
    uint32_t last = 0; double at = 0;
    LOCK;
    if (!is_plain(t)) {
        const layout* o = layout_of(t, size, style);
        if (s) for (int i = 0; i < o->n; i++) draw_glyph(s, x + o->v[i].x, y - o->v[i].y, o->v[i].font, o->v[i].glyph, size, style, color);
        at = o->width;
    } else for (int32_t i = 0; i < t.len;) {
        uint32_t ch = next_char(t, &i), g; int fi;
        if (ch == '\t') ch = ' ', at += 3 * size * 0.28;
        if (ch < 32 || ch == 127 || !resolve(ch, want, &fi, &g)) continue;
        if (fi == before) at += kern_of(s_fonts[fi], last, g) * size;
        if (s && ch != ' ') draw_glyph(s, x + at, y, fi, g, size, style, color);
        at += advance_of(s_fonts[fi], g) * size;
        before = fi; last = g;
    }
    UNLOCK;
    return at;
}
/// `y` is the line the letters stand on.
void bs_gfx_text(int64_t p, double x, double y, bs_str t, double size, int32_t style, int32_t color) { text((surface*)(intptr_t)p, x, y, t, size, style, (uint32_t)color); }
double bs_gfx_text_width(bs_str t, double size, int32_t style) { return text(0, 0, 0, t, size, style, 0); }

/// Whether the text goes from right to left: its first letter does.
bool bs_gfx_text_right(bs_str t) {
    for (int32_t i = 0; i < t.len;) {
        uint32_t c = next_char(t, &i);
        int k = c < 0x590 ? ((c | 32) >= 'a' && (c | 32) <= 'z') || c >= 0xc0 ? BC_L : BC_ON : char_of(c)->bidi;
        if (k == BC_L) return false;
        if (k == BC_R || k == BC_AL) return true;
    }
    return false;
}
/// How far from the left the caret stands before the character at `at`, or after the last one.
double bs_gfx_text_caret(bs_str t, double size, int32_t style, int32_t at) {
    if (at < 0) at = 0;
    if (at > t.len) at = t.len;
    if (is_plain(t)) return bs_gfx_text_width((bs_str){ t.p, at, 0 }, size, style);
    LOCK;
    const layout* o = layout_of(t, size, style); double x = 0;
    for (int i = 0; i < o->cells; i++) {
        const cell* c = &o->c[i];
        if (at >= c->at && at < c->end) { x = c->right ? c->r : c->l; break; }
        if (at == t.len && c->end == at) { x = c->right ? c->l : c->r; break; }
    }
    UNLOCK;
    return x;
}
/// The place in the text nearest to `x`.
int32_t bs_gfx_text_at(bs_str t, double size, int32_t style, double x) {
    if (is_plain(t)) {
        double before = 0;
        for (int32_t i = 0; i < t.len;) {
            int32_t next = i; next_char(t, &next);
            double after = bs_gfx_text_width((bs_str){ t.p, next, 0 }, size, style);
            if (x < (before + after) / 2) return i;
            before = after; i = next;
        }
        return t.len;
    }
    LOCK;
    const layout* o = layout_of(t, size, style); int32_t at = 0;
    for (int i = 0; i < o->cells; i++) {
        const cell* c = &o->c[i];
        if (i + 1 < o->cells && x >= c->r) continue;
        at = (x < (c->l + c->r) / 2) != c->right ? c->at : c->end;
        break;
    }
    UNLOCK;
    return at;
}
/// The `k`th stretch covered by a part of the text, from the left. False when there are no more: mixed directions give several.
bool bs_gfx_text_span(bs_str t, double size, int32_t style, int32_t from, int32_t to, int32_t k, double* l, double* r) {
    *l = *r = 0;
    if (from >= to) return false;
    if (is_plain(t)) {
        if (k) return false;
        *l = bs_gfx_text_caret(t, size, style, from); *r = bs_gfx_text_caret(t, size, style, to);
        return true;
    }
    LOCK;
    const layout* o = layout_of(t, size, style); bool found = false;
    for (int i = 0; i < o->cells && !found; i++) {
        if (o->c[i].at < from || o->c[i].at >= to) continue;
        int j = i; while (j + 1 < o->cells && o->c[j + 1].at >= from && o->c[j + 1].at < to) j++;
        if (k-- == 0) { *l = o->c[i].l; *r = o->c[j].r; found = true; }
        i = j;
    }
    UNLOCK;
    return found;
}

// ---- saving ----

static void put32(uint8_t* p, uint32_t v) { p[0] = (uint8_t)(v >> 24); p[1] = (uint8_t)(v >> 16); p[2] = (uint8_t)(v >> 8); p[3] = (uint8_t)v; }
static uint32_t crc(uint32_t c, const uint8_t* p, size_t n) { while (n--) { c ^= *p++; for (int k = 0; k < 8; k++) c = c >> 1 ^ (0xedb88320u & (0u - (c & 1))); } return c; }
static void chunk(FILE* f, const char* kind, const uint8_t* d, uint32_t n) {
    uint8_t b[8]; put32(b, n); memcpy(b + 4, kind, 4); fwrite(b, 1, 8, f); fwrite(d, 1, n, f);
    uint32_t c = crc(0xffffffff, (const uint8_t*)kind, 4); put32(b, ~crc(c, d, n)); fwrite(b, 1, 4, f);
}
/// Writes a PNG without compression. Returns whether it worked.
bool bs_gfx_save(int64_t p, bs_str name) {
    surface* s = (surface*)(intptr_t)p;
    char* path = bs_alloc((int64_t)name.len + 1); memcpy(path, name.p, (size_t)name.len);
    FILE* f = fopen(path, "wb");
    bs_free(path);
    if (!f) return false;
    size_t row = (size_t)s->w * 3 + 1, raw = row * (size_t)s->h, blocks = raw / 65535 + 1, n = 2 + raw + 5 * blocks + 4, o = 2;
    uint8_t *d = bs_alloc_raw((int64_t)n), *u = bs_alloc_raw((int64_t)raw), *q = u, head[13] = {0};
    uint32_t a = 1, b = 0;
    for (int y = 0; y < s->h; y++) { *q++ = 0; for (int x = 0; x < s->w; x++) { uint32_t c = s->px[(size_t)y * (size_t)s->w + (size_t)x]; *q++ = (uint8_t)(c >> 16); *q++ = (uint8_t)(c >> 8); *q++ = (uint8_t)c; } }
    for (size_t i = 0; i < raw; i++) { a = (a + u[i]) % 65521; b = (b + a) % 65521; }
    d[0] = 0x78; d[1] = 1;
    for (size_t i = 0; i < blocks; i++) { size_t len = i + 1 < blocks ? 65535 : raw - i * 65535; d[o] = i + 1 == blocks; d[o + 1] = (uint8_t)len; d[o + 2] = (uint8_t)(len >> 8); d[o + 3] = (uint8_t)~len; d[o + 4] = (uint8_t)(~len >> 8); memcpy(d + o + 5, u + i * 65535, len); o += 5 + len; }
    put32(d + o, b << 16 | a);
    put32(head, (uint32_t)s->w); put32(head + 4, (uint32_t)s->h); head[8] = 8; head[9] = 2;
    fwrite("\x89PNG\r\n\x1a\n", 1, 8, f);
    chunk(f, "IHDR", head, 13); chunk(f, "IDAT", d, (uint32_t)n); chunk(f, "IEND", 0, 0);
    bs_free(d); bs_free(u);
    return fclose(f) == 0;
}
