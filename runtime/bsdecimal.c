// System.Decimal: 96-bit whole number, scale from 0 to 28 and sign. Results round half to even, as in .NET.
#include "bsrt.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef unsigned __int128 u128;
typedef struct { uint32_t flags, hi; uint64_t lo; } bs_dec; // flags: sign in bit 31, scale in bits 16 to 23
typedef struct { uint32_t w[8]; } u256;

#define NEG(d) ((d).flags >> 31)
#define SCALE(d) ((int32_t)((d).flags >> 16 & 0xff))
#define MAX_SCALE 28
static const u128 max96 = ((u128)0xffffffffu << 64) | 0xffffffffffffffffu;

static u128 whole(const bs_dec* d) { return (u128)d->hi << 64 | d->lo; }
static bs_dec make(u128 n, int32_t scale, bool neg) {
    return (bs_dec){ (neg ? 0x80000000u : 0) | (uint32_t)scale << 16, (uint32_t)(n >> 64), (uint64_t)n };
}
static u128 pow10(int32_t n) { u128 r = 1; while (n-- > 0) r *= 10; return r; }

static u256 widen(u128 n) { u256 r = {{0}}; for (int i = 0; i < 4; i++) r.w[i] = (uint32_t)(n >> (32 * i)); return r; }
static u256 times(u256 a, uint32_t m) { uint64_t c = 0; for (int i = 0; i < 8; i++) { c += (uint64_t)a.w[i] * m; a.w[i] = (uint32_t)c; c >>= 32; } return a; }
static u256 times10(u256 a, int32_t n) { for (; n >= 9; n -= 9) a = times(a, 1000000000u); return n > 0 ? times(a, (uint32_t)pow10(n)) : a; }
static uint32_t divide(u256* a, uint32_t d) { uint64_t r = 0; for (int i = 7; i >= 0; i--) { r = r << 32 | a->w[i]; a->w[i] = (uint32_t)(r / d); r %= d; } return (uint32_t)r; }
static int compare(u256 a, u256 b) { for (int i = 7; i >= 0; i--) if (a.w[i] != b.w[i]) return a.w[i] < b.w[i] ? -1 : 1; return 0; }
static u256 plus(u256 a, u256 b) { uint64_t c = 0; for (int i = 0; i < 8; i++) { c += (uint64_t)a.w[i] + b.w[i]; a.w[i] = (uint32_t)c; c >>= 32; } return a; }
static u256 minus(u256 a, u256 b) { int64_t c = 0; for (int i = 0; i < 8; i++) { c += (int64_t)a.w[i] - b.w[i]; a.w[i] = (uint32_t)c; c >>= 32; } return a; }
static bool fits(u256 a) { for (int i = 3; i < 8; i++) if (a.w[i]) return false; return true; }

/// Drops digits until the number fits in 96 bits and 28 decimals. False when it is too large.
static bool settle(u256 n, int32_t scale, bool neg, bs_dec* out) {
    while (scale > MAX_SCALE || !fits(n)) {
        uint32_t last = 0; bool rest = false;
        do {
            if (scale == 0) return false;
            rest |= last != 0;
            last = divide(&n, 10);
            scale--;
        } while (scale > MAX_SCALE || !fits(n));
        if (last > 5 || (last == 5 && (rest || (n.w[0] & 1)))) n = plus(n, widen(1));
    }
    *out = make((u128)n.w[2] << 64 | (u128)n.w[1] << 32 | n.w[0], scale, neg);
    return true;
}

bool bsdecimal_add(bs_dec* out, const bs_dec* a, const bs_dec* b, bool subtract) {
    int32_t sa = SCALE(*a), sb = SCALE(*b), s = sa > sb ? sa : sb;
    u256 x = times10(widen(whole(a)), s - sa), y = times10(widen(whole(b)), s - sb);
    bool na = NEG(*a), nb = NEG(*b) != subtract;
    if (na == nb) return settle(plus(x, y), s, na, out);
    int c = compare(x, y);
    if (c == 0) { *out = make(0, s, false); return true; }
    return c > 0 ? settle(minus(x, y), s, na, out) : settle(minus(y, x), s, nb, out);
}

bool bsdecimal_mul(bs_dec* out, const bs_dec* a, const bs_dec* b) {
    u256 x = widen(whole(a)), sum = {{0}};
    uint32_t y[3] = { (uint32_t)b->lo, (uint32_t)(b->lo >> 32), b->hi };
    for (int i = 0; i < 3; i++) {
        u256 part = times(x, y[i]), moved = {{0}};
        for (int k = 0; k + i < 8; k++) moved.w[k + i] = part.w[k];
        sum = plus(sum, moved);
    }
    return settle(sum, SCALE(*a) + SCALE(*b), NEG(*a) != NEG(*b), out);
}

/// The divisor is not zero.
bool bsdecimal_div(bs_dec* out, const bs_dec* a, const bs_dec* b) {
    u128 d = whole(b), n = whole(a), q = n / d, r = n % d;
    int32_t scale = SCALE(*a) - SCALE(*b), wanted = scale > 0 ? scale : 0;
    bool neg = NEG(*a) != NEG(*b);
    while (scale < 0 || (r != 0 && scale < MAX_SCALE)) {
        // As many digits at a time as fit in the quotient.
        int32_t k = scale < 0 ? -scale : MAX_SCALE - scale;
        if (k > 9) k = 9;
        while (k > 0 && q * pow10(k) + pow10(k) - 1 > max96) k--;
        if (k == 0) { if (scale < 0) return false; break; }
        u128 p = pow10(k);
        r *= p;
        q = q * p + r / d;
        r %= d;
        scale += k;
    }
    if (r != 0) {
        if (r * 2 > d || (r * 2 == d && (q & 1))) q++;
        if (q > max96) return settle(widen(q), scale, neg, out);
    }
    while (scale > wanted && q % 10 == 0) { q /= 10; scale--; }
    *out = make(q, scale, neg);
    return true;
}

/// Remainder with the sign of the dividend. The divisor is not zero.
void bsdecimal_rem(bs_dec* out, const bs_dec* a, const bs_dec* b) {
    int32_t sa = SCALE(*a), sb = SCALE(*b), s = sa > sb ? sa : sb;
    u256 x = times10(widen(whole(a)), s - sa), y = times10(widen(whole(b)), s - sb);
    if (compare(x, y) < 0) { *out = *a; return; }
    u256 r = {{0}};
    for (int i = 255; i >= 0; i--) {
        r = plus(r, r);
        r.w[0] |= x.w[i / 32] >> (i % 32) & 1;
        if (compare(r, y) >= 0) r = minus(r, y);
    }
    // The remainder is below both numbers written with the larger scale, and one of them fits.
    if (!settle(r, s, NEG(*a), out)) bs_fail("decimal overflow");
}

int32_t bsdecimal_compare(const bs_dec* a, const bs_dec* b) {
    u128 x = whole(a), y = whole(b);
    if (x == 0 && y == 0) return 0;
    bool na = x != 0 && NEG(*a), nb = y != 0 && NEG(*b);
    if (na != nb) return na ? -1 : 1;
    int32_t sa = SCALE(*a), sb = SCALE(*b), s = sa > sb ? sa : sb;
    int c = compare(times10(widen(x), s - sa), times10(widen(y), s - sb));
    return na ? -c : c;
}

/// Without trailing zeros in the decimals, so that equal numbers have equal parts.
void bsdecimal_normalize(bs_dec* d) {
    u128 n = whole(d); int32_t s = SCALE(*d);
    if (n == 0) { *d = make(0, 0, false); return; }
    while (s > 0 && n % 10 == 0) { n /= 10; s--; }
    *d = make(n, s, NEG(*d));
}

/// Keeps at most `decimals`. Mode: 0 half to even, 1 half away from zero, 2 toward zero, 3 down, 4 up.
void bsdecimal_round(bs_dec* d, int32_t decimals, int32_t mode) {
    int32_t s = SCALE(*d);
    if (s <= decimals) return;
    u128 p = pow10(s - decimals), n = whole(d), q = n / p, r = n % p;
    bool neg = NEG(*d);
    bool up = mode == 0 ? r * 2 > p || (r * 2 == p && (q & 1)) : mode == 1 ? r * 2 >= p : mode == 3 ? neg && r != 0 : mode == 4 ? !neg && r != 0 : false;
    *d = make(q + up, decimals, neg);
}

/// Digits of the whole number behind the scale, without leading zeros. Zero is empty.
bs_str bsdecimal_digits(const bs_dec* d) {
    char b[32]; int i = 32; u128 n = whole(d);
    while (n != 0) { b[--i] = (char)('0' + (int)(n % 10)); n /= 10; }
    return bs_string_new(b + i, 32 - i);
}

/// Sign, digits with an optional point, and an optional exponent.
bool bsdecimal_parse(bs_str s, bs_dec* out) {
    int32_t i = 0, scale = 0; bool neg = false, any = false, point = false, rest = false; u256 n = {{0}}; int dropped = 0;
    if (i < s.len && (s.p[i] == '-' || s.p[i] == '+')) neg = s.p[i++] == '-';
    for (; i < s.len; i++) {
        char c = s.p[i];
        if (c == '.' && !point) { point = true; continue; }
        if (c < '0' || c > '9') break;
        any = true;
        // 40 digits are more than a decimal holds; of the others only "not zero" matters.
        if (n.w[4] < 0x10) { n = plus(times(n, 10), widen((u128)(c - '0'))); scale += point; }
        else { rest |= c != '0'; if (!point) dropped++; }
    }
    if (!any) return false;
    int32_t e = 0;
    if (i < s.len && (s.p[i] == 'e' || s.p[i] == 'E')) {
        i++;
        bool minus = false, digits = false;
        if (i < s.len && (s.p[i] == '-' || s.p[i] == '+')) minus = s.p[i++] == '-';
        for (; i < s.len && s.p[i] >= '0' && s.p[i] <= '9'; i++) { digits = true; if (e < 100000) e = e * 10 + (s.p[i] - '0'); }
        if (!digits) return false;
        if (minus) e = -e;
    }
    if (i != s.len) return false;
    if (rest) { n = plus(times(n, 10), widen(1)); scale++; }
    bool zero = compare(n, widen(0)) == 0;
    scale -= e + dropped;
    if (zero) { *out = make(0, scale < 0 ? 0 : scale > MAX_SCALE ? MAX_SCALE : scale, neg); return true; }
    if (scale < 0) { if (scale < -30) return false; if (!fits(n)) return false; n = times10(n, -scale); scale = 0; }
    if (scale > 120) { *out = make(0, MAX_SCALE, neg); return true; }
    return settle(n, scale, neg, out);
}

/// From a floating-point number, with the digits it is sure of: 15 for `double`, 7 for `float`.
bool bsdecimal_from_double(double v, int32_t digits, bs_dec* out) {
    char b[40];
    if (v != v || v > 1e29 || v < -1e29) return false;
    int n = snprintf(b, sizeof b, "%.*e", digits - 1, v);
    if (!bsdecimal_parse((bs_str){ b, n, 0 }, out)) return false;
    bsdecimal_normalize(out);
    return true;
}
double bsdecimal_to_double(const bs_dec* d) {
    char b[64]; int i = 63; u128 n = whole(d); b[i] = 0;
    char e[8]; snprintf(e, sizeof e, "e-%d", SCALE(*d));
    i -= (int)strlen(e); memcpy(b + i, e, strlen(e));
    do { b[--i] = (char)('0' + (int)(n % 10)); n /= 10; } while (n != 0);
    if (NEG(*d)) b[--i] = '-';
    return strtod(b + i, NULL);
}

/// The whole part as a 64-bit magnitude; false when it does not fit.
bool bsdecimal_to_whole(const bs_dec* d, uint64_t* out) {
    u128 n = whole(d) / pow10(SCALE(*d));
    *out = (uint64_t)n;
    return n >> 64 == 0;
}
