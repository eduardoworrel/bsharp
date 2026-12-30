// The four normal forms of Unicode text (UAX #15).
#include "bsrt.h"
#include <stdlib.h>
#include <string.h>

typedef struct { uint32_t c; uint16_t at, count; } bs_parts;
typedef struct { uint32_t first, last, order; } bs_class;
typedef struct { uint32_t a, b, c; } bs_pair;
#include "normalize.inc"
#define COUNT(t) ((int)(sizeof t / sizeof *t))
enum { S = 0xac00, L = 0x1100, V = 0x1161, T = 0x11a7, LS = 19, VS = 21, TS = 28, SS = LS * VS * TS };

typedef struct { uint32_t* c; uint8_t* order; int64_t count, room; } list;

static const bs_parts* find(const bs_parts* t, int n, uint32_t c) {
    int lo = 0, hi = n - 1;
    while (lo <= hi) { int mid = (lo + hi) / 2; if (t[mid].c == c) return t + mid; if (t[mid].c < c) lo = mid + 1; else hi = mid - 1; }
    return 0;
}
static uint8_t order_of(uint32_t c) {
    if (c < 0x300) return 0;
    int lo = 0, hi = COUNT(s_classes) - 1;
    while (lo <= hi) { int mid = (lo + hi) / 2; if (c < s_classes[mid].first) hi = mid - 1; else if (c > s_classes[mid].last) lo = mid + 1; else return (uint8_t)s_classes[mid].order; }
    return 0;
}
static uint32_t together(uint32_t a, uint32_t b) {
    if (a - L < LS && b - V < VS) return S + ((a - L) * VS + (b - V)) * TS;
    if (a - S < SS && (a - S) % TS == 0 && b > T && b < T + TS) return a + (b - T);
    int lo = 0, hi = COUNT(s_pairs) - 1;
    while (lo <= hi) {
        int mid = (lo + hi) / 2; const bs_pair* p = s_pairs + mid;
        if (p->a == a && p->b == b) return p->c;
        if (p->a < a || (p->a == a && p->b < b)) lo = mid + 1; else hi = mid - 1;
    }
    return 0;
}
static void add(list* l, uint32_t c) {
    if (l->count == l->room) {
        l->room = l->room * 2 + 64;
        l->c = realloc(l->c, (size_t)l->room * 4); l->order = realloc(l->order, (size_t)l->room);
        if (!l->c || !l->order) bs_fail("out of memory");
    }
    l->order[l->count] = order_of(c);
    l->c[l->count++] = c;
}
/// Marks after a letter go in the order of their classes; marks of one class keep their places.
static void sort(list* l) {
    for (int64_t from = 0, to; from < l->count; from = to) {
        to = from + 1;
        if (l->order[from] == 0) continue;
        while (to < l->count && l->order[to]) to++;
        if (to - from <= 16) {
            for (int64_t k = from + 1; k < to; k++) {
                uint32_t c = l->c[k]; uint8_t o = l->order[k]; int64_t i = k;
                for (; i > from && l->order[i - 1] > o; i--) { l->c[i] = l->c[i - 1]; l->order[i] = l->order[i - 1]; }
                l->c[i] = c; l->order[i] = o;
            }
            continue;
        }
        int64_t place[256] = { 0 }, sum = 0;
        for (int64_t k = from; k < to; k++) place[l->order[k]]++;
        for (int o = 0; o < 256; o++) { int64_t n = place[o]; place[o] = sum; sum += n; }
        uint32_t* sorted = malloc((size_t)(to - from) * 4); uint8_t* orders = malloc((size_t)(to - from));
        if (!sorted || !orders) bs_fail("out of memory");
        for (int64_t k = from; k < to; k++) { int64_t at = place[l->order[k]]++; sorted[at] = l->c[k]; orders[at] = l->order[k]; }
        memcpy(l->c + from, sorted, (size_t)(to - from) * 4); memcpy(l->order + from, orders, (size_t)(to - from));
        free(sorted); free(orders);
    }
}
static void apart(list* l, uint32_t c, bool compatible) {
    if (c < 0xa0) { add(l, c); return; }
    if (c - S < SS) {
        uint32_t i = c - S;
        add(l, L + i / (VS * TS)); add(l, V + i % (VS * TS) / TS);
        if (i % TS) add(l, T + i % TS);
        return;
    }
    const bs_parts* p = compatible ? find(s_compatible, COUNT(s_compatible), c) : 0;
    if (!p) p = find(s_canonical, COUNT(s_canonical), c);
    if (!p) { add(l, c); return; }
    for (int i = 0; i < p->count; i++) add(l, s_pool[p->at + i]);
}
static void compose(list* l) {
    int64_t out = 0, base = -1; int last = -1; // order of the last mark that stayed after the base
    for (int64_t i = 0; i < l->count; i++) {
        uint32_t c = l->c[i], joined; uint8_t o = l->order[i];
        if (base >= 0 && last < (o ? o : 1) && (o || last < 0) && (joined = together(l->c[base], c)) != 0) { l->c[base] = joined; continue; }
        if (o == 0) { base = out; last = -1; } else last = o;
        l->c[out] = c; l->order[out++] = o;
    }
    l->count = out;
}

/// Form: 1 C, 2 D, 5 KC, 6 KD, as in .NET.
bs_str bs_normalize_text(bs_str s, int32_t form) {
    int32_t i = 0; bool composed = form == 1 || form == 5;
    // Below 0x300 nothing joins, and below 0xa0 nothing comes apart either.
    while (i < s.len && (uint8_t)s.p[i] < (form == 1 ? 0xcc : 0x80)) i++;
    if (i == s.len) return bs_string_new(s.p, s.len);
    list l = { 0 };
    for (i = 0; i < s.len;) { uint32_t c; i = bs_string_decode(s, i, &c); apart(&l, c, form > 4); }
    sort(&l);
    if (composed) compose(&l);
    char* b = malloc((size_t)l.count * 4 + 1); int64_t n = 0;
    if (!b) bs_fail("out of memory");
    for (int64_t k = 0; k < l.count; k++) {
        uint32_t c = l.c[k];
        if (c < 0x80) b[n++] = (char)c;
        else if (c < 0x800) { b[n++] = (char)(0xc0 | c >> 6); b[n++] = (char)(0x80 | (c & 63)); }
        else if (c < 0x10000) { b[n++] = (char)(0xe0 | c >> 12); b[n++] = (char)(0x80 | (c >> 6 & 63)); b[n++] = (char)(0x80 | (c & 63)); }
        else { b[n++] = (char)(0xf0 | c >> 18); b[n++] = (char)(0x80 | (c >> 12 & 63)); b[n++] = (char)(0x80 | (c >> 6 & 63)); b[n++] = (char)(0x80 | (c & 63)); }
    }
    bs_str r = bs_string_new(b, n);
    free(b); free(l.c); free(l.order);
    return r;
}
