// Glyphs with colours of their own, as emoji have: pictures inside the font (CBDT, sbix) and coloured outlines (COLR 0 and 1).
// All give premultiplied 0xAARRGGBB pixels.

// ---- PNG ----

typedef struct { const uint8_t* d; size_t n, at; uint32_t bits; int have; bool bad; } bits_in;
static uint32_t take(bits_in* b, int n) {
    while (b->have < n) { if (b->at >= b->n) { b->bad = true; return 0; } b->bits |= (uint32_t)b->d[b->at++] << b->have; b->have += 8; }
    uint32_t v = b->bits & ((1u << n) - 1); b->bits >>= n; b->have -= n;
    return v;
}
typedef struct { uint16_t count[16], symbol[288]; } codes;
static void make_codes(codes* c, const uint8_t* len, int n) {
    uint16_t at[16] = {0};
    memset(c->count, 0, sizeof c->count);
    for (int i = 0; i < n; i++) c->count[len[i]]++;
    c->count[0] = 0;
    for (int i = 1; i < 15; i++) at[i + 1] = (uint16_t)(at[i] + c->count[i]);
    for (int i = 0; i < n; i++) if (len[i]) c->symbol[at[len[i]]++] = (uint16_t)i;
}
static int symbol(bits_in* b, const codes* c) {
    int code = 0, first = 0, index = 0;
    for (int len = 1; len < 16; len++) {
        code |= (int)take(b, 1);
        int n = c->count[len];
        if (code - n < first) return c->symbol[index + code - first];
        index += n; first = (first + n) << 1; code <<= 1;
    }
    b->bad = true;
    return 0;
}
/// Expands zlib data into exactly `n` bytes.
static bool expand(const uint8_t* d, size_t len, uint8_t* out, size_t n) {
    static const uint16_t base[] = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 },
        distance[] = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577 };
    static const uint8_t more[] = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 }, order[] = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
    bits_in b = { .d = d, .n = len, .at = 2 }; size_t o = 0; codes lit, dist;
    for (bool last = false; !last && !b.bad;) {
        last = take(&b, 1); uint32_t kind = take(&b, 2); uint8_t l[320];
        if (kind == 0) {
            b.bits = 0; b.have = 0;
            if (b.at + 4 > len) return false;
            size_t k = (size_t)(d[b.at] | d[b.at + 1] << 8); b.at += 4;
            if (k > len - b.at || k > n - o) return false;
            memcpy(out + o, d + b.at, k); o += k; b.at += k;
            continue;
        }
        if (kind == 3) return false;
        if (kind == 1) {
            memset(l, 8, 144); memset(l + 144, 9, 112); memset(l + 256, 7, 24); memset(l + 280, 8, 8); make_codes(&lit, l, 288);
            memset(l, 5, 30); make_codes(&dist, l, 30);
        } else {
            int nl = (int)take(&b, 5) + 257, nd = (int)take(&b, 5) + 1, nc = (int)take(&b, 4) + 4, i = 0;
            if (nl > 286 || nd > 30) return false;
            memset(l, 0, 19);
            for (int k = 0; k < nc; k++) l[order[k]] = (uint8_t)take(&b, 3);
            make_codes(&lit, l, 19);
            while (i < nl + nd && !b.bad) {
                int s = symbol(&b, &lit);
                if (s < 16) { l[i++] = (uint8_t)s; continue; }
                if (s == 16 && !i) return false;
                uint8_t v = s == 16 ? l[i - 1] : 0; int k = s == 16 ? 3 + (int)take(&b, 2) : s == 17 ? 3 + (int)take(&b, 3) : 11 + (int)take(&b, 7);
                if (i + k > nl + nd) return false;
                while (k--) l[i++] = v;
            }
            make_codes(&dist, l + nl, nd); make_codes(&lit, l, nl);
        }
        while (!b.bad) {
            int s = symbol(&b, &lit);
            if (s < 256) { if (o >= n) return false; out[o++] = (uint8_t)s; continue; }
            if (s == 256) break;
            if ((s -= 257) > 28) return false;
            size_t k = base[s] + take(&b, more[s]); int e = symbol(&b, &dist);
            if (e > 29) return false;
            size_t back = distance[e] + take(&b, e < 2 ? 0 : e / 2 - 1);
            if (back > o || k > n - o) return false;
            for (; k--; o++) out[o] = out[o - back];
        }
    }
    return !b.bad && o == n;
}
static uint32_t premultiply(uint32_t r, uint32_t g, uint32_t b, uint32_t a) { return a << 24 | (r * a + 127) / 255 << 16 | (g * a + 127) / 255 << 8 | (b * a + 127) / 255; }
static uint32_t* read_png(span s, int* w, int* h) {
    if (s.n < 45 || memcmp(s.d, "\x89PNG\r\n\x1a\n", 8)) return 0;
    uint32_t width = u32(s, 16), height = u32(s, 20), depth = u8(s, 24), kind = u8(s, 25);
    static const uint8_t parts[] = { 1, 0, 3, 1, 2, 0, 4 };
    if (!width || !height || width > 2048 || height > 2048 || kind > 6 || !parts[kind] || (depth != 8 && !(kind == 3 && (depth == 1 || depth == 2 || depth == 4))) || u8(s, 28)) return 0;
    span palette = {0}, clear = {0}; uint8_t* data = malloc(s.n); size_t n = 0;
    for (uint32_t at = 8; at + 12 <= s.n;) {
        uint32_t len = u32(s, at), tag = u32(s, at + 4);
        span body = part(s, at + 8, len);
        if (body.n != len || tag == TAG('I', 'E', 'N', 'D')) break;
        if (tag == TAG('P', 'L', 'T', 'E')) palette = body;
        if (tag == TAG('t', 'R', 'N', 'S')) clear = body;
        if (tag == TAG('I', 'D', 'A', 'T')) { memcpy(data + n, body.d, len); n += len; }
        at += 12 + len;
    }
    size_t step = parts[kind], row = (width * step * depth + 7) / 8, total = (row + 1) * height;
    uint8_t* raw = malloc(total); uint32_t* px = 0;
    if (n > 2 && expand(data, n, raw, total)) {
        px = malloc((size_t)width * height * 4);
        for (uint32_t y = 0; y < height; y++) {
            uint8_t *q = raw + y * (row + 1) + 1, *up = y ? q - row - 1 : 0, filter = q[-1];
            for (size_t i = 0; i < row; i++) {
                int a = i >= step ? q[i - step] : 0, b = up ? up[i] : 0, c = up && i >= step ? up[i - step] : 0, p = a + b - c, pa = abs(p - a), pb = abs(p - b), pc = abs(p - c);
                q[i] = (uint8_t)(q[i] + (filter == 1 ? a : filter == 2 ? b : filter == 3 ? (a + b) / 2 : filter == 4 ? pa <= pb && pa <= pc ? a : pb <= pc ? b : c : 0));
            }
            for (uint32_t x = 0; x < width; x++) {
                const uint8_t* e = q + x * step; uint32_t i, v = 0;
                switch (kind) {
                    case 0: v = premultiply(e[0], e[0], e[0], 255); break;
                    case 2: v = premultiply(e[0], e[1], e[2], 255); break;
                    case 3: i = depth == 8 ? e[0] : (uint32_t)(q[x * depth / 8] >> (8 - depth - x * depth % 8)) & ((1u << depth) - 1);
                        v = premultiply(u8(palette, 3 * i), u8(palette, 3 * i + 1), u8(palette, 3 * i + 2), i < clear.n ? clear.d[i] : 255); break;
                    case 4: v = premultiply(e[0], e[0], e[0], e[1]); break;
                    case 6: v = premultiply(e[0], e[1], e[2], e[3]); break;
                }
                px[(size_t)y * width + x] = v;
            }
        }
        *w = (int)width; *h = (int)height;
    }
    free(raw); free(data);
    return px;
}

// Puts a picture of `w` by `h` at a place and size in pixels of the screen; each pixel is the mean of what it covers.
static void fit_picture(const uint32_t* px, int w, int h, double left, double top, double wide, double high, glyph* out) {
    int x0 = (int)floor(left), y0 = (int)floor(top), nw = (int)ceil(left + wide) - x0, nh = (int)ceil(top + high) - y0;
    if (nw < 1 || nh < 1 || nw > 4000 || nh > 4000) return;
    out->rgba = calloc((size_t)nw * (size_t)nh, 4); out->x = (int16_t)x0; out->y = (int16_t)y0; out->w = (int16_t)nw; out->h = (int16_t)nh;
    double sx = w / wide, sy = h / high;
    for (int y = 0; y < nh; y++) for (int x = 0; x < nw; x++) {
        double l = (x + x0 - left) * sx, r = l + sx, t = (y + y0 - top) * sy, b = t + sy, sum[4] = {0};
        if (sx < 1) { double m = (l + r) / 2; l = m - 0.5; r = m + 0.5; } // larger than it is: between its pixels
        if (sy < 1) { double m = (t + b) / 2; t = m - 0.5; b = m + 0.5; }
        double area = (r - l) * (b - t);
        for (int j = (int)fmax(0, floor(t)); j < h && j < b; j++) for (int i = (int)fmax(0, floor(l)); i < w && i < r; i++) {
            double part = (fmin(r, i + 1) - fmax(l, i)) * (fmin(b, j + 1) - fmax(t, j)); uint32_t v = px[(size_t)j * (size_t)w + (size_t)i];
            for (int k = 0; k < 4; k++) sum[k] += part * (v >> (8 * k) & 255);
        }
        uint32_t v = 0;
        for (int k = 0; k < 4; k++) v |= (uint32_t)(sum[k] / area + 0.5) << (8 * k);
        out->rgba[y * nw + x] = v;
    }
}
static bool bitmap_glyph(const font* f, uint32_t g, double size, glyph* out) {
    span t = f->cblc, d = f->cbdt; span png = {0}; double x = 0, y = 0, ppem = 0; int w, h;
    if (t.n && d.n) {
        uint32_t best = 0;
        for (uint32_t i = 0, n = u32(t, 4); i < n && i < 64; i++) { // the smallest that is large enough, or the largest
            uint32_t p = u8(t, 8 + 48 * i + 45), b = best ? u8(t, best + 45) : 0;
            if (g >= u16(t, 8 + 48 * i + 40) && g <= u16(t, 8 + 48 * i + 42) && u8(t, 8 + 48 * i + 46) == 32 && (!best || (b < size ? p > b : p >= size && p < b))) best = 8 + 48 * i;
        }
        uint32_t list = best ? u32(t, best) : 0; ppem = best ? u8(t, best + 45) : 0;
        for (uint32_t i = 0, n = best ? u32(t, best + 8) : 0; i < n && !png.n; i++) {
            uint32_t e = list + 8 * i, first = u16(t, e), last = u16(t, e + 2), s = list + u32(t, e + 4), from = 0, metrics = 0;
            if (g < first || g > last) { if (e > t.n) break; continue; }
            uint32_t kind = u16(t, s), image = u16(t, s + 2), base = u32(t, s + 4), k = g - first;
            if (kind == 1) { from = u32(t, s + 8 + 4 * k); if (from == u32(t, s + 12 + 4 * k)) return false; }
            else if (kind == 3) { from = u16(t, s + 8 + 2 * k); if (from == u16(t, s + 10 + 2 * k)) return false; }
            else if (kind == 2) { from = u32(t, s + 8) * k; metrics = s + 12; }
            else if (kind == 4 || kind == 5) {
                uint32_t list4 = s + (kind == 4 ? 12 : 24), count = u32(t, list4 - 4), step = kind == 4 ? 4 : 2, j = 0;
                while (j < count && j < 65536 && u16(t, list4 + step * j) != g) j++;
                if (j >= count) return false;
                from = kind == 4 ? u16(t, list4 + 4 * j + 2) : u32(t, s + 8) * j; if (kind == 5) metrics = s + 12;
            } else return false;
            uint32_t at = base + from; span m = image == 19 ? t : d; uint32_t mp = image == 19 ? metrics : at;
            x = (int8_t)u8(m, mp + 2); y = -(double)(int8_t)u8(m, mp + 3);
            at += image == 17 ? 5 : image == 18 ? 8 : 0;
            if (image < 17 || image > 19) return false;
            png = part(d, at + 4, u32(d, at));
        }
    } else if (f->sbix.n) {
        t = f->sbix; uint32_t best = 0;
        for (uint32_t i = 0, n = u32(t, 4); i < n && i < 64; i++) { uint32_t s = u32(t, 8 + 4 * i), p = u16(t, s), b = best ? u16(t, best) : 0; if (!best || (b < size ? p > b : p >= size && p < b)) best = s; }
        for (int again = 0; again < 4 && best; again++) {
            uint32_t a = u32(t, best + 4 + 4 * g), b = u32(t, best + 8 + 4 * g), kind = u32(t, best + a + 4);
            if (b < a + 8) return false;
            if (kind == TAG('d', 'u', 'p', 'e')) { g = u16(t, best + a + 8); continue; }
            if (kind != TAG('p', 'n', 'g', ' ')) return false;
            ppem = u16(t, best); x = i16(t, best + a); y = i16(t, best + a + 2); png = part(t, best + a + 8, b - a - 8);
            break;
        }
    }
    uint32_t* px = png.n && ppem > 0 ? read_png(png, &w, &h) : 0;
    if (!px) return false;
    double k = size / ppem;
    if (f->sbix.n) y = -(y + h);
    fit_picture(px, w, h, x * k, y * k, w * k, h * k, out);
    free(px);
    return out->rgba != 0;
}

// ---- coloured outlines ----

typedef struct { double a, b, c, d, e, f; } matrix; // x' = a x + c y + e, y' = b x + d y + f
static matrix times(matrix m, matrix n) { return (matrix){ m.a * n.a + m.c * n.b, m.b * n.a + m.d * n.b, m.a * n.c + m.c * n.d, m.b * n.c + m.d * n.d, m.a * n.e + m.c * n.f + m.e, m.b * n.e + m.d * n.f + m.f }; }
typedef struct { const font* f; uint32_t text; int x, y, w, h; int work; } canvas;
typedef struct { double r, g, b, a; } tint; // premultiplied, 0 to 1

static tint palette_color(const canvas* c, uint32_t index, double alpha) {
    uint32_t v = c->text; span p = c->f->cpal;
    if (index != 0xffff) { uint32_t o = u32(p, 8) + 4 * (u16(p, 12) + index); v = u8(p, o + 3) << 24 | u8(p, o + 2) << 16 | u8(p, o + 1) << 8 | u8(p, o); }
    double a = (v >> 24) / 255.0 * fmin(1, fmax(0, alpha));
    return (tint){ (v >> 16 & 255) / 255.0 * a, (v >> 8 & 255) / 255.0 * a, (v & 255) / 255.0 * a, a };
}
static float* cover_of(const canvas* c, uint32_t g, matrix m, const float* inside) {
    path o = { .a = m.a, .b = m.b, .c = m.c, .d = m.d, .e = m.e - c->x, .f = m.f - c->y };
    outline(c->f, g, &o, 0);
    int w = c->w + 3; // room to the sides for the running sum
    float* a = calloc((size_t)w * (size_t)c->h + 4, sizeof *a), *out = malloc((size_t)c->w * (size_t)c->h * sizeof *out);
    for (int i = 0; i < o.n; i += 4) {
        float* p = o.p + i; bool ok = true;
        for (int k = 0; k < 4; k++) ok &= p[k] > -30000 && p[k] < 30000;
        if (ok) add_segment(a, w, c->h, p[0], p[1], p[2], p[3]);
    }
    for (int y = 0; y < c->h; y++) { float sum = 0; for (int x = 0; x < c->w; x++) { sum += a[y * w + x]; out[y * c->w + x] = fminf(1, fabsf(sum)) * (inside ? inside[y * c->w + x] : 1); } }
    bs_free(o.p); free(a);
    return out;
}
static double f2(span t, uint32_t o) { return i16(t, o) / 16384.0; }
static double fixed(span t, uint32_t o) { return (int32_t)u32(t, o) / 65536.0; }

typedef struct { int n, extend; double at[64]; tint c[64]; } ramp;
static void read_ramp(const canvas* c, uint32_t o, bool varies, ramp* r) {
    span t = c->f->colr; uint32_t n = u16(t, o + 1), step = varies ? 10 : 6;
    r->extend = (int)u8(t, o); r->n = 0;
    for (uint32_t i = 0; i < n && r->n < 64; i++) {
        uint32_t p = o + 3 + step * i; double at = f2(t, p); tint k = palette_color(c, u16(t, p + 2), f2(t, p + 4)); int j = r->n++;
        for (; j && r->at[j - 1] > at; j--) { r->at[j] = r->at[j - 1]; r->c[j] = r->c[j - 1]; }
        r->at[j] = at; r->c[j] = k;
    }
}
static tint ramp_at(const ramp* r, double t) {
    if (!r->n) return (tint){0};
    double lo = r->at[0], hi = r->at[r->n - 1], span_ = hi - lo;
    if (r->extend && span_ > 0) { double u = (t - lo) / span_; if (r->extend == 1) u -= floor(u); else { u = fabs(u - 2 * floor(u / 2 + 0.5)); } t = lo + u * span_; }
    if (t <= lo) return r->c[0];
    for (int i = 1; i < r->n; i++) if (t < r->at[i]) {
        double k = (t - r->at[i - 1]) / (r->at[i] - r->at[i - 1]); tint a = r->c[i - 1], b = r->c[i];
        return (tint){ a.r + (b.r - a.r) * k, a.g + (b.g - a.g) * k, a.b + (b.b - a.b) * k, a.a + (b.a - a.a) * k };
    }
    return r->c[r->n - 1];
}
static double blend_part(int mode, double s, double b) { // not premultiplied; the separable modes of the standard
    switch (mode) {
        case 13: return s + b - s * b;
        case 14: return b <= 0.5 ? 2 * s * b : 1 - 2 * (1 - s) * (1 - b);
        case 15: return fmin(s, b);
        case 16: return fmax(s, b);
        case 17: return b <= 0 ? 0 : s >= 1 ? 1 : fmin(1, b / (1 - s));
        case 18: return b >= 1 ? 1 : s <= 0 ? 0 : 1 - fmin(1, (1 - b) / s);
        case 19: return s <= 0.5 ? 2 * s * b : 1 - 2 * (1 - s) * (1 - b);
        case 20: { double d = b <= 0.25 ? ((16 * b - 12) * b + 4) * b : sqrt(b); return s <= 0.5 ? b - (1 - 2 * s) * b * (1 - b) : b + (2 * s - 1) * (d - b); }
        case 21: return fabs(s - b);
        case 22: return s + b - 2 * s * b;
        case 23: return s * b;
        default: return s;
    }
}
static double light_of(const double* c) { return 0.3 * c[0] + 0.59 * c[1] + 0.11 * c[2]; }
static double range_of(const double* c) { return fmax(c[0], fmax(c[1], c[2])) - fmin(c[0], fmin(c[1], c[2])); }
static void with_light(double* c, double l) {
    double d = l - light_of(c); for (int i = 0; i < 3; i++) c[i] += d;
    double lo = fmin(c[0], fmin(c[1], c[2])), hi = fmax(c[0], fmax(c[1], c[2]));
    if (lo < 0 && l > lo) for (int i = 0; i < 3; i++) c[i] = l + (c[i] - l) * l / (l - lo);
    if (hi > 1 && hi > l) for (int i = 0; i < 3; i++) c[i] = l + (c[i] - l) * (1 - l) / (hi - l);
}
static void with_range(double* c, double s) { double lo = fmin(c[0], fmin(c[1], c[2])), k = range_of(c); for (int i = 0; i < 3; i++) c[i] = k > 0 ? (c[i] - lo) * s / k : 0; }
static tint combine(int mode, tint s, tint b) {
    double fs = 1, fb = 1;
    switch (mode) { // Porter and Duff
        case 0: fs = fb = 0; break; case 1: fb = 0; break; case 2: fs = 0; break; case 3: fb = 1 - s.a; break; case 4: fs = 1 - b.a; break;
        case 5: fs = b.a; fb = 0; break; case 6: fs = 0; fb = s.a; break; case 7: fs = 1 - b.a; fb = 0; break; case 8: fs = 0; fb = 1 - s.a; break;
        case 9: fs = b.a; fb = 1 - s.a; break; case 10: fs = 1 - b.a; fb = s.a; break; case 11: fs = 1 - b.a; fb = 1 - s.a; break; case 12: break;
        default: {
            double x[3] = { s.r, s.g, s.b }, y[3] = { b.r, b.g, b.b }, o[3], z[3];
            for (int i = 0; i < 3; i++) { o[i] = s.a > 0 ? x[i] / s.a : 0; z[i] = b.a > 0 ? y[i] / b.a : 0; }
            double mixed[3];
            if (mode < 24) for (int i = 0; i < 3; i++) mixed[i] = blend_part(mode, o[i], z[i]);
            else if (mode == 24) { memcpy(mixed, o, sizeof o); with_range(mixed, range_of(z)); with_light(mixed, light_of(z)); }
            else if (mode == 25) { memcpy(mixed, z, sizeof z); with_range(mixed, range_of(o)); with_light(mixed, light_of(z)); }
            else if (mode == 26) { memcpy(mixed, o, sizeof o); with_light(mixed, light_of(z)); }
            else { memcpy(mixed, z, sizeof z); with_light(mixed, light_of(o)); }
            for (int i = 0; i < 3; i++) x[i] = x[i] * (1 - b.a) + y[i] * (1 - s.a) + s.a * b.a * mixed[i];
            return (tint){ x[0], x[1], x[2], s.a + b.a - s.a * b.a };
        }
    }
    return (tint){ fmin(1, s.r * fs + b.r * fb), fmin(1, s.g * fs + b.g * fb), fmin(1, s.b * fs + b.b * fb), fmin(1, s.a * fs + b.a * fb) };
}

static void paint(canvas* c, uint32_t o, matrix m, const float* inside, tint* to, int depth) {
    span t = c->f->colr; uint32_t kind = u8(t, o); size_t area = (size_t)c->w * (size_t)c->h;
    if (depth > 24 || ++c->work > 2000 || !o) return;
    #define NEXT (o + (u8(t, o + 1) << 16 | u16(t, o + 2)))
    #define AROUND(turn, x, y) paint(c, NEXT, times(times(times(m, (matrix){ 1, 0, 0, 1, x, y }), turn), (matrix){ 1, 0, 0, 1, -(x), -(y) }), inside, to, depth + 1)
    switch (kind) {
        case 1: {
            uint32_t n = u8(t, o + 1), first = u32(t, o + 2), list = u32(t, 18);
            for (uint32_t i = 0; i < n && first + i < u32(t, list); i++) paint(c, list + u32(t, list + 4 + 4 * (first + i)), m, inside, to, depth + 1);
            return;
        }
        case 2: case 3: {
            tint k = palette_color(c, u16(t, o + 1), f2(t, o + 3));
            for (size_t i = 0; i < area; i++) { double p = inside ? inside[i] : 1; if (p > 0) to[i] = combine(3, (tint){ k.r * p, k.g * p, k.b * p, k.a * p }, to[i]); }
            return;
        }
        case 4: case 5: case 6: case 7: case 8: case 9: {
            ramp* r = malloc(sizeof *r); double v[6]; read_ramp(c, NEXT, kind & 1, r);
            for (uint32_t i = 0; i < 6; i++) v[i] = i16(t, o + 4 + 2 * i);
            if (kind == 6 || kind == 7) { v[2] = u16(t, o + 8); v[3] = i16(t, o + 10); v[4] = i16(t, o + 12); v[5] = u16(t, o + 14); }
            double det = m.a * m.d - m.b * m.c;
            if (fabs(det) > 1e-12) for (int y = 0; y < c->h; y++) for (int x = 0; x < c->w; x++) {
                size_t i = (size_t)y * (size_t)c->w + (size_t)x; double p = inside ? inside[i] : 1, dx = x + c->x + 0.5 - m.e, dy = y + c->y + 0.5 - m.f, at; bool none = false;
                if (p <= 0) continue;
                double px = (dx * m.d - dy * m.c) / det, py = (dy * m.a - dx * m.b) / det;
                if (kind < 6) { // along p0 p1, turned so that lines go in the direction p0 p2
                    double ax = v[2] - v[0], ay = v[3] - v[1], bx = v[4] - v[0], by = v[5] - v[1], nx = by, ny = -bx, k = ax * nx + ay * ny;
                    none = k == 0; at = none ? 0 : ((px - v[0]) * nx + (py - v[1]) * ny) / k;
                } else if (kind < 8) {
                    double cx = v[3] - v[0], cy = v[4] - v[1], cr = v[5] - v[2], qx = px - v[0], qy = py - v[1];
                    double qa = cx * cx + cy * cy - cr * cr, qb = qx * cx + qy * cy + v[2] * cr, qc = qx * qx + qy * qy - v[2] * v[2];
                    if (fabs(qa) < 1e-9) { none = qb == 0; at = none ? 0 : qc / (2 * qb); none |= v[2] + at * cr < 0; }
                    else { double q = qb * qb - qa * qc; none = q < 0; q = sqrt(fmax(0, q)); double hi = fmax((qb + q) / qa, (qb - q) / qa), lo = fmin((qb + q) / qa, (qb - q) / qa); at = v[2] + hi * cr >= 0 ? hi : lo; none |= v[2] + at * cr < 0; }
                } else {
                    double start = (f2(t, o + 8) + 1) * 180, end = (f2(t, o + 10) + 1) * 180, angle = atan2(py - v[1], px - v[0]) * 180 / M_PI;
                    if (angle < 0) angle += 360;
                    none = start == end; at = none ? 0 : (angle - start) / (end - start);
                }
                if (none) continue;
                tint k = ramp_at(r, at);
                to[i] = combine(3, (tint){ k.r * p, k.g * p, k.b * p, k.a * p }, to[i]);
            }
            free(r);
            return;
        }
        case 10: { float* a = cover_of(c, u16(t, o + 4), m, inside); paint(c, NEXT, m, a, to, depth + 1); free(a); return; }
        case 11: {
            uint32_t g = u16(t, o + 1), list = u32(t, 14), lo = 0, hi = u32(t, list);
            while (lo < hi) { uint32_t mid = (lo + hi) / 2, k = u16(t, list + 4 + 6 * mid); if (k == g) { paint(c, list + u32(t, list + 6 + 6 * mid), m, inside, to, depth + 1); return; } if (k < g) lo = mid + 1; else hi = mid; }
            return;
        }
        case 12: case 13: {
            uint32_t p = o + (u8(t, o + 4) << 16 | u16(t, o + 5));
            paint(c, NEXT, times(m, (matrix){ fixed(t, p), fixed(t, p + 4), fixed(t, p + 8), fixed(t, p + 12), fixed(t, p + 16), fixed(t, p + 20) }), inside, to, depth + 1);
            return;
        }
        case 14: case 15: paint(c, NEXT, times(m, (matrix){ 1, 0, 0, 1, i16(t, o + 4), i16(t, o + 6) }), inside, to, depth + 1); return;
        case 16: case 17: AROUND(((matrix){ f2(t, o + 4), 0, 0, f2(t, o + 6), 0, 0 }), 0.0, 0.0); return;
        case 18: case 19: AROUND(((matrix){ f2(t, o + 4), 0, 0, f2(t, o + 6), 0, 0 }), i16(t, o + 8), i16(t, o + 10)); return;
        case 20: case 21: AROUND(((matrix){ f2(t, o + 4), 0, 0, f2(t, o + 4), 0, 0 }), 0.0, 0.0); return;
        case 22: case 23: AROUND(((matrix){ f2(t, o + 4), 0, 0, f2(t, o + 4), 0, 0 }), i16(t, o + 6), i16(t, o + 8)); return;
        case 24: case 25: case 26: case 27: {
            double a = f2(t, o + 4) * M_PI, x = kind > 25 ? i16(t, o + 6) : 0, y = kind > 25 ? i16(t, o + 8) : 0;
            AROUND(((matrix){ cos(a), sin(a), -sin(a), cos(a), 0, 0 }), x, y);
            return;
        }
        case 28: case 29: case 30: case 31: {
            double a = f2(t, o + 4) * M_PI, b = f2(t, o + 6) * M_PI, x = kind > 29 ? i16(t, o + 8) : 0, y = kind > 29 ? i16(t, o + 10) : 0;
            AROUND(((matrix){ 1, tan(b), -tan(a), 1, 0, 0 }), x, y);
            return;
        }
        case 32: {
            uint32_t back = o + (u8(t, o + 5) << 16 | u16(t, o + 6)); int mode = (int)u8(t, o + 4);
            tint *s = calloc(area, sizeof *s), *b = calloc(area, sizeof *b);
            paint(c, NEXT, m, 0, s, depth + 1); paint(c, back, m, 0, b, depth + 1);
            for (size_t i = 0; i < area; i++) { double p = inside ? inside[i] : 1; tint k = combine(mode, s[i], b[i]); if (p > 0) to[i] = combine(3, (tint){ k.r * p, k.g * p, k.b * p, k.a * p }, to[i]); }
            free(s); free(b);
            return;
        }
    }
}
static bool outline_glyph(const font* f, uint32_t g, double size, double shift, uint32_t text, glyph* out) {
    span t = f->colr; double k = size / f->upem; uint32_t root = 0, first = 0, layers = 0; float box[4] = {0}, b[4]; bool some = false;
    if (!t.n || !f->cpal.n) return false;
    if (u16(t, 0) >= 1 && u32(t, 14)) {
        uint32_t list = u32(t, 14), lo = 0, hi = u32(t, list);
        while (lo < hi) { uint32_t mid = (lo + hi) / 2, x = u16(t, list + 4 + 6 * mid); if (x == g) { root = list + u32(t, list + 6 + 6 * mid); break; } if (x < g) lo = mid + 1; else hi = mid; }
    }
    if (!root) {
        uint32_t base = u32(t, 4), lo = 0, hi = u16(t, 2);
        while (lo < hi) { uint32_t mid = (lo + hi) / 2, x = u16(t, base + 6 * mid); if (x == g) { first = u32(t, 8) + 4 * u16(t, base + 6 * mid + 2); layers = u16(t, base + 6 * mid + 4); break; } if (x < g) lo = mid + 1; else hi = mid; }
        if (!layers) return false;
        for (uint32_t i = 0; i < layers; i++) if (bounds(f, u16(t, first + 4 * i), b)) {
            if (!some) memcpy(box, b, sizeof b);
            box[0] = fminf(box[0], b[0]); box[1] = fminf(box[1], b[1]); box[2] = fmaxf(box[2], b[2]); box[3] = fmaxf(box[3], b[3]); some = true;
        }
    } else {
        uint32_t clips = u32(t, 22);
        for (uint32_t i = 0, n = clips ? u32(t, clips + 1) : 0; i < n && i < 65536; i++) {
            uint32_t e = clips + 5 + 7 * i, c = clips + (u8(t, e + 4) << 16 | u16(t, e + 5));
            if (g >= u16(t, e) && g <= u16(t, e + 2)) { for (uint32_t j = 0; j < 4; j++) box[j] = (float)i16(t, c + 1 + 2 * j); some = true; break; }
        }
        if (!some) { box[0] = -(float)f->upem / 4; box[1] = -(float)f->upem / 2; box[2] = (float)advance_units(f, g) + (float)f->upem / 4; box[3] = (float)f->upem * 1.25f; }
        some = true;
    }
    if (!some) return false;
    canvas c = { .f = f, .text = text, .x = (int)floor(box[0] * k + shift) - 1, .y = (int)floor(-box[3] * k) - 1 };
    c.w = (int)ceil(box[2] * k + shift) + 1 - c.x; c.h = (int)ceil(-box[1] * k) + 1 - c.y;
    if (c.w < 1 || c.h < 1 || c.w > 2000 || c.h > 2000) return false;
    size_t area = (size_t)c.w * (size_t)c.h; tint* px = calloc(area, sizeof *px); matrix m = { k, 0, 0, -k, shift, 0 };
    if (root) paint(&c, root, m, 0, px, 0);
    else for (uint32_t i = 0; i < layers; i++) {
        float* a = cover_of(&c, u16(t, first + 4 * i), m, 0); tint p = palette_color(&c, u16(t, first + 4 * i + 2), 1);
        for (size_t j = 0; j < area; j++) if (a[j] > 0) px[j] = combine(3, (tint){ p.r * a[j], p.g * a[j], p.b * a[j], p.a * a[j] }, px[j]);
        free(a);
    }
    out->rgba = malloc(area * 4); out->x = (int16_t)c.x; out->y = (int16_t)c.y; out->w = (int16_t)c.w; out->h = (int16_t)c.h;
    #define BYTE(v) (uint32_t)(fmin(1, fmax(0, v)) * 255 + 0.5)
    for (size_t i = 0; i < area; i++) out->rgba[i] = BYTE(px[i].a) << 24 | BYTE(px[i].r) << 16 | BYTE(px[i].g) << 8 | BYTE(px[i].b);
    free(px);
    return true;
}
