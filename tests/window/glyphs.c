// Shows how the runtime shapes and orders text, for eng/run-text.py.
#include "gfx.c"
#include <dlfcn.h>

void bs_fail(const char* m) { puts(m); abort(); }
void* bs_alloc(int64_t n) { return calloc(1, (size_t)n); }
void* bs_alloc_raw(int64_t n) { return malloc((size_t)n); }
void* bs_realloc(void* p, int64_t n) { return realloc(p, (size_t)n); }
void bs_free(void* p) { free(p); }

// glyphs FONT RIGHT: shapes each line of the input. Each glyph is GLYPH@X,Y+ADVANCE.
static int show(const char* path, bool right) {
    static font f; char line[8192];
    span d = open_file(path);
    if (!load_font(&f, d.d, d.n, 0)) return 1;
    while (fgets(line, sizeof line, stdin)) {
        uint32_t c[1024], form[1024]; int n = 0, script = 0; bs_str s = { line, (int32_t)strcspn(line, "\n"), 0 };
        for (int32_t i = 0; i < s.len;) c[n++] = next_char(s, &i);
        join_letters(c, n, form);
        letters b = { .f = &f, .rtl = right, .n = n, .cap = n + 8 }; b.v = calloc((size_t)b.cap, sizeof *b.v);
        for (int i = 0; i < n; i++) { b.v[i].c = c[i]; b.v[i].at = i; b.v[i].mask = form[i]; if (!script) script = char_of(c[i])->script; }
        shape(&b, script);
        for (int i = 0; i < b.n; i++) printf("%s%d@%d,%d+%d", i ? "|" : "", b.v[i].hidden ? -1 : b.v[i].g, b.v[i].dx, b.v[i].dy, b.v[i].adv);
        puts(""); free(b.v);
    }
    return 0;
}

// glyphs --order LIBRARY VERSION: compares the order of random lines with ICU.
static int order(const char* library, const char* version) {
    void* h = dlopen(library, RTLD_NOW); char name[64];
    if (!h) { puts(dlerror()); return 1; }
    #define FROM(f) (snprintf(name, sizeof name, "%s_%s", f, version), dlsym(h, name))
    void* (*open_bidi)(void) = FROM("ubidi_open");
    void (*set)(void*, const uint16_t*, int, uint8_t, uint8_t*, int*) = FROM("ubidi_setPara");
    void (*visual)(void*, int*, int*) = FROM("ubidi_getVisualMap");
    static const uint16_t pool[] = { 'a', 'b', 0x5d0, 0x5d1, 0x627, 0x628, '1', '2', '+', '-', '$', '%', 0x661, 0x662, ',', '.', 0x300, 0x64b, ' ', '\t', '!', '(', ')', '[', ']', 0x2329, 0x3009,
        0x202a, 0x202b, 0x202c, 0x2066, 0x2067, 0x2068, 0x2069, 0x200e, 0x200f };
    void* bidi = open_bidi(); int wrong = 0; uint32_t seed = 3;
    #define NEXT(n) ((seed = seed * 1103515245u + 12345u, seed >> 16) % (uint32_t)(n))
    for (int t = 0; t < 300000 && wrong < 5; t++) {
        uint32_t s[24]; uint16_t u[24]; uint8_t m[24]; int n = 1 + (int)NEXT(t % 3 ? 10 : 23), o[24], map[24], error = 0, base = t % 3 - 1; bool skip = false;
        for (int i = 0; i < n; i++) s[i] = u[i] = pool[NEXT(t % 2 ? 27 : sizeof pool / sizeof *pool)];
        // ICU does not move a mark together with the bracket before it, and the standard does.
        for (int i = 1; i < n; i++) {
            if (char_of(s[i])->bidi == BC_NSM) { int j = i - 1; while (j && (char_of(s[j])->bidi == BC_NSM || char_of(s[j])->bidi == BC_BN)) j--; skip |= mirror_of(s[j]) >> 24 != 0; }
        }
        if (skip) continue;
        set(bidi, u, n, base < 0 ? 0xfe : (uint8_t)base, 0, &error); visual(bidi, map, &error);
        bidi_levels(s, n, base, m);
        for (int i = 0; i < n; i++) o[i] = i;
        for (int high = 126; high > 0; high--) for (int i = 0; i < n;) {
            if (m[o[i]] < high) { i++; continue; }
            int j = i; while (j < n && m[o[j]] >= high) j++;
            for (int a = i, z = j - 1; a < z; a++, z--) { int x = o[a]; o[a] = o[z]; o[z] = x; }
            i = j;
        }
        bool same = true;
        for (int a = 0, b = 0;; a++, b++) { // what the algorithm removes may be anywhere
            while (a < n && IS(char_of(s[o[a]])->bidi, B_GONE)) a++;
            while (b < n && IS(char_of(s[map[b]])->bidi, B_GONE)) b++;
            if (a >= n || b >= n) break;
            same &= o[a] == map[b];
        }
        if (!same) { wrong++; printf("direction %d:", base); for (int i = 0; i < n; i++) printf(" %x", s[i]); puts(""); }
    }
    return wrong > 0;
}
// glyphs --colors FONT TEXT: the picture of each character at 100 pixels, as the colour of the middle of each cell of 10 by 10.
static int colors(const char* path, bs_str text) {
    start_fonts();
    span d = open_file(path); int fi = d.n ? add_font(d.d, d.n, 0) : -1;
    if (fi < 0) return 1;
    for (int32_t i = 0; i < text.len;) {
        uint32_t c = next_char(text, &i); int64_t p = bs_gfx_new(100, 100);
        bs_gfx_rect(p, 0, 0, 100, 100, (int32_t)0xffffffff);
        draw_glyph((surface*)(intptr_t)p, 0, 100, fi, glyph_of(s_fonts[fi], c), 100, 0, 0xff000000);
        for (int k = 0; k < 100; k++) printf("%s%06x", k ? " " : "", (unsigned)bs_gfx_pixel(p, k % 10 * 10 + 5, k / 10 * 10 + 5) & 0xffffff);
        puts(""); bs_gfx_free(p);
    }
    return 0;
}
int main(int argc, char** argv) {
    if (argc == 4 && !strcmp(argv[1], "--colors")) return colors(argv[2], (bs_str){ argv[3], (int32_t)strlen(argv[3]), 0 });
    return argc == 4 && !strcmp(argv[1], "--order") ? order(argv[2], argv[3]) : argc == 3 ? show(argv[1], argv[2][0] == '1') : 2;
}
