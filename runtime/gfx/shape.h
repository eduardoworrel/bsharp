// From characters to glyphs: OpenType substitution (GSUB) and positioning (GPOS), joining letters and Indic syllables.
// Offsets come from files that may be damaged: every read goes through u16 and the like, which stay inside.

typedef struct {
    uint32_t c, mask;          // character; features that may touch this glyph
    int32_t at;                // where its text begins, in bytes
    int32_t adv, dx, dy;       // font units
    int32_t chain;             // attached to the glyph this many places away
    uint16_t g, lig;           // lig: marks and ligatures of the same letters share a number
    uint8_t cls;               // 1 base, 2 ligature, 3 mark, 4 part
    uint8_t comps, comp;       // parts of a ligature; for a mark, the part it belongs to
    uint8_t piece;             // which of the glyphs that took the place of one
    uint8_t cat, pos, syl;     // Indic: kind of character, place in the syllable, number of the syllable
    bool hidden, ligated, cursive, changed;
} letter;
typedef struct { const font* f; letter* v; int n, cap; uint16_t ligs; bool rtl; } letters;
typedef struct { span t; uint32_t at, mask, filter; int type, flag, joiners; bool pos, syllable; } lookup;

enum { M_ALL = 1, M_ISOL = 2, M_FINA = 4, M_MEDI = 8, M_INIT = 16, M_RPHF = 32, M_PREF = 64, M_BLWF = 128, M_ABVF = 256, M_HALF = 512, M_PSTF = 1024, M_APART = 2048, M_JOINERS = 4096, M_ZWJ = 8192 }; // M_APART: only within one syllable; M_JOINERS, M_ZWJ: as below
enum { SEES_ZWJ = 1, SEES_ZWNJ = 2, SEES_BOTH = 3 }; // the joiners that keep letters apart in a lookup; it reads past the others
#define TAG(a, b, c, d) ((uint32_t)(a) << 24 | (uint32_t)(b) << 16 | (uint32_t)(c) << 8 | (uint32_t)(d))
#define T4(s) TAG((s)[0], (s)[1], (s)[2], (s)[3])

static int coverage(span t, uint32_t o, uint32_t g) {
    uint32_t format = u16(t, o), n = u16(t, o + 2), lo = 0, hi = n;
    if (format == 1) while (lo < hi) { uint32_t mid = (lo + hi) / 2, k = u16(t, o + 4 + 2 * mid); if (k == g) return (int)mid; if (k < g) lo = mid + 1; else hi = mid; }
    if (format == 2) while (lo < hi) {
        uint32_t mid = (lo + hi) / 2, r = o + 4 + 6 * mid;
        if (g < u16(t, r)) hi = mid; else if (g > u16(t, r + 2)) lo = mid + 1; else return (int)(u16(t, r + 4) + g - u16(t, r));
    }
    return -1;
}
static uint32_t class_of(span t, uint32_t o, uint32_t g) {
    if (u16(t, o) == 1) { uint32_t first = u16(t, o + 2); return g >= first && g - first < u16(t, o + 4) ? u16(t, o + 6 + 2 * (g - first)) : 0; }
    uint32_t lo = 0, hi = u16(t, o) == 2 ? u16(t, o + 2) : 0;
    while (lo < hi) { uint32_t mid = (lo + hi) / 2, r = o + 4 + 6 * mid; if (g < u16(t, r)) hi = mid; else if (g > u16(t, r + 2)) lo = mid + 1; else return u16(t, r + 4); }
    return 0;
}

static void classify(const letters* b, letter* e) {
    uint32_t def = u16(b->f->gdef, 4);
    if (def) e->cls = (uint8_t)class_of(b->f->gdef, def, e->g);
}
static void put_glyph(letters* b, int i, uint32_t g) { b->v[i].g = (uint16_t)g; b->v[i].hidden = false; b->v[i].changed = true; classify(b, &b->v[i]); }
static void open_gap(letters* b, int at, int more) {
    if (b->n + more > b->cap) { b->cap = (b->n + more) * 2; b->v = realloc(b->v, (size_t)b->cap * sizeof *b->v); }
    memmove(b->v + at + more, b->v + at, (size_t)(b->n - at) * sizeof *b->v); b->n += more;
}
static void close_gap(letters* b, int at, int less) { memmove(b->v + at, b->v + at + less, (size_t)(b->n - at - less) * sizeof *b->v); b->n -= less; }

// ---- which glyphs a lookup sees ----

static bool ignored(const letters* b, const lookup* l, const letter* e) {
    if ((e->cls == 1 && l->flag & 2) || (e->cls == 2 && l->flag & 4) || (e->cls == 3 && l->flag & 8)) return true;
    if (e->cls != 3) return false;
    span d = b->f->gdef;
    if (l->flag & 16) { uint32_t sets = u16(d, 12); return coverage(d, sets + u32(d, sets + 4 + 4 * l->filter), e->g) < 0; }
    if (l->flag & 0xff00) return class_of(d, u16(d, 10), e->g) != (uint32_t)l->flag >> 8;
    return false;
}
enum { SEEN, SKIPPED, MAYBE }; // MAYBE: skipped unless it is what the lookup wants
static int visible(const letters* b, const lookup* l, const letter* e, bool context) {
    if (ignored(b, l, e)) return SKIPPED;
    if (!e->hidden) return SEEN;
    if (e->c == 0x200c) return l->pos || (context && !(l->joiners & SEES_ZWNJ)) ? MAYBE : SEEN;
    if (e->c == 0x200d) return context || !(l->joiners & SEES_ZWJ) ? MAYBE : SEEN;
    return MAYBE;
}
enum { BY_GLYPH, BY_CLASS, BY_COVERAGE };
static bool wanted(span t, int how, uint32_t base, uint32_t value, uint32_t g) {
    return how == BY_GLYPH ? g == value : how == BY_CLASS ? class_of(t, base, g) == value : coverage(t, base + value, g) >= 0;
}
enum { MOST = 64 };
// Matches `count` glyphs, the first already known, against the values at `o`; writes their places.
static bool match_input(const letters* b, const lookup* l, int i, int count, int how, uint32_t base, uint32_t o, int* at) {
    if (count > MOST || count < 1) return false;
    at[0] = i;
    for (int k = 1, j = i; k < count; k++) for (;;) {
        if (++j >= b->n) return false;
        const letter* e = &b->v[j];
        int s = visible(b, l, e, false);
        if (s == SKIPPED) continue;
        if (l->syllable && e->syl != b->v[i].syl) return false;
        if (e->mask & l->mask && wanted(l->t, how, base, u16(l->t, o + 2 * (uint32_t)(k - 1)), e->g)) { at[k] = j; break; }
        if (s == SEEN) return false;
    }
    return true;
}
static bool match_around(const letters* b, const lookup* l, int i, int step, int count, int how, uint32_t base, uint32_t o, int syl) {
    for (int k = 0, j = i; k < count; k++) for (;;) {
        j += step;
        if (j < 0 || j >= b->n) return false;
        const letter* e = &b->v[j];
        int s = visible(b, l, e, true);
        if (s == SKIPPED) continue;
        if (l->syllable && syl >= 0 && e->syl != syl) return false;
        if (wanted(l->t, how, base, u16(l->t, o + 2 * (uint32_t)k), e->g)) break;
        if (s == SEEN) return false;
    }
    return true;
}

static bool lookup_at(span t, uint32_t index, bool pos, lookup* l) {
    uint32_t list = u16(t, 8);
    if (index >= u16(t, list)) return false;
    l->t = t; l->pos = pos; l->at = list + u16(t, list + 2 + 2 * index);
    l->type = (int)u16(t, l->at); l->flag = (int)u16(t, l->at + 2);
    l->filter = u16(t, l->at + 6 + 2 * u16(t, l->at + 4));
    return true;
}
static int apply(letters* b, const lookup* l, int i, int depth); // returns where to go on, or 0 when nothing matched

// Runs the lookups that a context asks for, at the glyphs it matched. Returns where the match ends.
static int apply_nested(letters* b, const lookup* l, int* at, int count, uint32_t records, int n, int depth) {
    int end = at[count - 1] + 1;
    for (int r = 0; r < n; r++) {
        int k = (int)u16(l->t, records + 4 * (uint32_t)r), was = b->n;
        lookup in = *l;
        if (k >= count || at[k] >= b->n || !lookup_at(l->t, u16(l->t, records + 4 * (uint32_t)r + 2), l->pos, &in)) continue;
        in.mask = ~0u;
        if (ignored(b, &in, &b->v[at[k]]) || !apply(b, &in, at[k], depth + 1)) continue;
        int delta = b->n - was;
        if (!delta) continue;
        end += delta;
        if (end <= at[k]) { delta += at[k] - end; end = at[k]; }
        int next = k + 1;
        if (delta > 0) { if (delta + count > MOST) break; }
        else { if (delta < next - count) delta = next - count; next -= delta; }
        memmove(at + next + delta, at + next, (size_t)(count - next) * sizeof *at);
        next += delta; count += delta;
        for (int j = k + 1; j < next; j++) at[j] = at[j - 1] + 1;
        for (; next < count; next++) at[next] += delta;
    }
    return end;
}
static int context_rules(letters* b, const lookup* l, int i, uint32_t set, int how, uint32_t back, uint32_t in, uint32_t ahead, bool chained, int depth) {
    span t = l->t; int at[MOST];
    for (uint32_t r = 0, n = u16(t, set); r < n; r++) {
        uint32_t p = set + u16(t, set + 2 + 2 * r), backs = 0, inputs, aheads = 0, before = 0, after = 0, input;
        if (chained) { backs = u16(t, p); before = p + 2; p = before + 2 * backs; }
        inputs = u16(t, p); input = p + (chained ? 2 : 4);
        uint32_t uses = chained ? 0 : u16(t, p + 2);
        if (!inputs) continue;
        p = input + 2 * (inputs - 1);
        if (chained) { aheads = u16(t, p); after = p + 2; p = after + 2 * aheads; uses = u16(t, p); p += 2; }
        if (!match_input(b, l, i, (int)inputs, how, in, input, at)) continue;
        int syl = b->v[i].syl, next = at[inputs - 1] == i ? syl : -1; // as in HarfBuzz, what follows several glyphs may be of another syllable
        if (chained && !(match_around(b, l, i, -1, (int)backs, how, back, before, syl) && match_around(b, l, at[inputs - 1], 1, (int)aheads, how, ahead, after, next))) continue;
        return apply_nested(b, l, at, (int)inputs, p, (int)uses, depth);
    }
    return 0;
}
static int apply_context(letters* b, const lookup* l, uint32_t o, int i, bool chained, int depth) {
    span t = l->t; uint32_t g = b->v[i].g, format = u16(t, o);
    if (format == 1) {
        int c = coverage(t, o + u16(t, o + 2), g);
        return c < 0 || (uint32_t)c >= u16(t, o + 4) ? 0 : context_rules(b, l, i, o + u16(t, o + 6 + 2 * (uint32_t)c), BY_GLYPH, 0, 0, 0, chained, depth);
    }
    if (format == 2) {
        if (coverage(t, o + u16(t, o + 2), g) < 0) return 0;
        uint32_t back = o + u16(t, o + 4), in = chained ? o + u16(t, o + 6) : back, ahead = o + u16(t, o + 8), sets = chained ? o + 10 : o + 6, c = class_of(t, in, g);
        if (c >= u16(t, sets) || !u16(t, sets + 2 + 2 * c)) return 0;
        return context_rules(b, l, i, o + u16(t, sets + 2 + 2 * c), BY_CLASS, back, in, ahead, chained, depth);
    }
    if (format != 3) return 0;
    int at[MOST]; uint32_t p = o + 2, backs = 0, before = 0, aheads = 0, after = 0, inputs, uses = 0;
    if (chained) { backs = u16(t, p); before = p + 2; p = before + 2 * backs; }
    inputs = u16(t, p); p += 2;
    if (!chained) { uses = u16(t, p); p += 2; }
    uint32_t input = p; p += 2 * inputs;
    if (chained) { aheads = u16(t, p); after = p + 2; p = after + 2 * aheads; uses = u16(t, p); p += 2; }
    if (!inputs || coverage(t, o + u16(t, input), g) < 0 || !match_input(b, l, i, (int)inputs, BY_COVERAGE, o, input + 2, at)) return 0;
    int syl = b->v[i].syl, next = at[inputs - 1] == i ? syl : -1; // as in HarfBuzz, what follows several glyphs may be of another syllable
    if (!match_around(b, l, i, -1, (int)backs, BY_COVERAGE, o, before, syl) || !match_around(b, l, at[inputs - 1], 1, (int)aheads, BY_COVERAGE, o, after, next)) return 0;
    return apply_nested(b, l, at, (int)inputs, p, (int)uses, depth);
}

// ---- substitution ----

static int ligate(letters* b, const int* at, int count, uint32_t g) {
    letter* v = b->v; int i = at[0];
    bool base = v[i].cls == 1, marks = v[i].cls == 3, all = base || marks;
    for (int k = 1; k < count; k++) if (v[at[k]].cls != 3) all = marks = false;
    bool ligature = !all;
    int total = 0;
    for (int k = 0; k < count; k++) total += v[at[k]].comps ? v[at[k]].comps : 1;
    uint16_t id = ligature ? ++b->ligs : 0, last_id = v[i].lig;
    int last = v[i].comps ? v[i].comps : 1, so_far = last;
    int start = v[i].at;
    for (int k = 1; k < count; k++) {
        for (int j = at[k - 1] + 1; j < at[k]; j++) if (ligature) { // marks between the parts
            int c = v[j].comp ? v[j].comp : last;
            v[j].comp = (uint8_t)(so_far - last + (c < last ? c : last)); v[j].lig = id;
        }
        last_id = v[at[k]].lig; last = v[at[k]].comps ? v[at[k]].comps : 1; so_far += last;
        if (v[at[k]].at < start) start = v[at[k]].at;
    }
    if (!marks && last_id) for (int j = at[count - 1] + 1; j < b->n && v[j].lig == last_id && v[j].comp; j++) { // marks of the last part
        int c = v[j].comp;
        v[j].comp = (uint8_t)(so_far - last + (c < last ? c : last)); v[j].lig = id;
    }
    v[i].at = start;
    put_glyph(b, i, g);
    if (!u16(b->f->gdef, 4) && ligature) v[i].cls = 2;
    v[i].ligated = true;
    v[i].piece = 0;
    if (ligature) { v[i].lig = id; v[i].comp = 0; v[i].comps = (uint8_t)total; }
    for (int k = count - 1; k > 0; k--) close_gap(b, at[k], 1);
    return at[count - 1] + 1 - (count - 1);
}
static int substitute(letters* b, const lookup* l, int type, uint32_t o, int i, int depth) {
    span t = l->t; uint32_t g = b->v[i].g, format = u16(t, o);
    if (type == 5 || type == 6) return apply_context(b, l, o, i, type == 6, depth);
    int c = coverage(t, o + u16(t, o + 2), g);
    if (c < 0) return 0;
    uint32_t k = (uint32_t)c;
    switch (type) {
        case 1:
            if (format == 1) put_glyph(b, i, (g + u16(t, o + 4)) & 0xffff);
            else { if (k >= u16(t, o + 4)) return 0; put_glyph(b, i, u16(t, o + 6 + 2 * k)); }
            return i + 1;
        case 2: {
            if (k >= u16(t, o + 4)) return 0;
            uint32_t s = o + u16(t, o + 6 + 2 * k); int n = (int)u16(t, s);
            if (n > MOST || b->n > 1 << 20) return 0;
            if (n == 0) { close_gap(b, i, 1); return i ? i : -1; }
            if (n > 1) open_gap(b, i, n - 1);
            letter e = b->v[i + n - 1];
            for (int j = 0; j < n; j++) { b->v[i + j] = e; put_glyph(b, i + j, u16(t, s + 2 + 2 * (uint32_t)j)); if (n > 1) { b->v[i + j].piece = (uint8_t)j; b->v[i + j].ligated = false; if (e.cls == 2) b->v[i + j].cls = 1; } }
            return i + n;
        }
        case 3: { uint32_t s = o + u16(t, o + 6 + 2 * k); if (k >= u16(t, o + 4) || !u16(t, s)) return 0; put_glyph(b, i, u16(t, s + 2)); return i + 1; }
        case 4: {
            if (k >= u16(t, o + 4)) return 0;
            uint32_t s = o + u16(t, o + 6 + 2 * k); int at[MOST];
            for (uint32_t r = 0, n = u16(t, s); r < n; r++) {
                uint32_t p = s + u16(t, s + 2 + 2 * r); int count = (int)u16(t, p + 2);
                if (count == 1) { put_glyph(b, i, u16(t, p)); return i + 1; }
                if (match_input(b, l, i, count, BY_GLYPH, 0, p + 4, at)) return ligate(b, at, count, u16(t, p));
            }
            return 0;
        }
        case 8: {
            uint32_t backs = u16(t, o + 4), p = o + 6 + 2 * backs, aheads = u16(t, p), q = p + 2 + 2 * aheads;
            if (k >= u16(t, q) || !match_around(b, l, i, -1, (int)backs, BY_COVERAGE, o, o + 6, b->v[i].syl) || !match_around(b, l, i, 1, (int)aheads, BY_COVERAGE, o, p + 2, b->v[i].syl)) return 0;
            put_glyph(b, i, u16(t, q + 2 + 2 * k));
            return i + 1;
        }
    }
    return 0;
}

// ---- positioning ----

static uint32_t value_size(uint32_t f) { return 2 * (uint32_t)__builtin_popcount(f & 0xff); }
static void move_by(letter* e, span t, uint32_t o, uint32_t f) {
    if (f & 1) { e->dx += i16(t, o); o += 2; }
    if (f & 2) { e->dy += i16(t, o); o += 2; }
    if (f & 4) e->adv += i16(t, o);
}
static int attach_mark(letters* b, const lookup* l, int i, int to, uint32_t marks, uint32_t mark, uint32_t classes, uint32_t row, uint32_t records) {
    span t = l->t;
    uint32_t c = u16(t, marks + 2 + 4 * mark), a = marks + u16(t, marks + 4 + 4 * mark), cell = u16(t, records + 2 * (row * classes + c));
    if (c >= classes || !cell) return 0;
    uint32_t r = (records - 2) + cell;
    b->v[i].dx = i16(t, r + 2) - i16(t, a + 2); b->v[i].dy = i16(t, r + 4) - i16(t, a + 4);
    b->v[i].chain = to - i; b->v[i].cursive = false;
    return i + 1;
}
// Before `i` gets a new parent, what it held on to holds on to it.
static void turn_chain(letter* v, int i, int parent) {
    int chain = v[i].chain, j = i + chain;
    if (!chain || !v[i].cursive) return;
    v[i].chain = 0;
    if (j == parent) return;
    turn_chain(v, j, parent);
    v[j].dy = -v[i].dy; v[j].chain = -chain; v[j].cursive = true;
}
static int position(letters* b, const lookup* l, int type, uint32_t o, int i, int depth) {
    span t = l->t; uint32_t g = b->v[i].g, format = u16(t, o);
    if (type == 7 || type == 8) return apply_context(b, l, o, i, type == 8, depth);
    int c = coverage(t, o + u16(t, o + 2), g);
    if (c < 0) return 0;
    uint32_t k = (uint32_t)c;
    letter* v = b->v;
    switch (type) {
        case 1: {
            uint32_t f = u16(t, o + 4);
            if (format == 2 && k >= u16(t, o + 6)) return 0;
            move_by(&v[i], t, format == 1 ? o + 6 : o + 8 + k * value_size(f), f);
            return i + 1;
        }
        case 2: {
            uint32_t f1 = u16(t, o + 4), f2 = u16(t, o + 6), n1 = value_size(f1), n2 = value_size(f2), at = 0;
            int j = i + 1;
            while (j < b->n && visible(b, l, &v[j], false) != SEEN) j++;
            if (j >= b->n) return 0;
            if (format == 1) {
                uint32_t s = o + u16(t, o + 10 + 2 * k), lo = 0, hi = u16(t, s), step = 2 + n1 + n2;
                if (k >= u16(t, o + 8)) return 0;
                while (lo < hi) { uint32_t mid = (lo + hi) / 2, x = u16(t, s + 2 + mid * step); if (x == v[j].g) { at = s + 4 + mid * step; break; } if (x < v[j].g) lo = mid + 1; else hi = mid; }
            } else {
                uint32_t a = class_of(t, o + u16(t, o + 8), g), d = class_of(t, o + u16(t, o + 10), v[j].g), n = u16(t, o + 14);
                if (a < u16(t, o + 12) && d < n) at = o + 16 + (a * n + d) * (n1 + n2);
            }
            if (!at) return 0;
            move_by(&v[i], t, at, f1); move_by(&v[j], t, at + n1, f2);
            return f2 ? j + 1 : j;
        }
        case 3: {
            uint32_t in = u16(t, o + 6 + 4 * k);
            if (k >= u16(t, o + 4) || !in) return 0;
            int p = i - 1;
            while (p >= 0 && visible(b, l, &v[p], false) != SEEN) p--;
            int e = p < 0 ? -1 : coverage(t, o + u16(t, o + 2), v[p].g);
            uint32_t out = e < 0 ? 0 : u16(t, o + 8 + 4 * (uint32_t)e);
            if (!out) return 0;
            int x1 = i16(t, o + out + 2), y1 = i16(t, o + out + 4), x2 = i16(t, o + in + 2), y2 = i16(t, o + in + 4);
            if (b->rtl) { int d = x1 + v[p].dx; v[p].adv -= d; v[p].dx -= d; v[i].adv = x2 + v[i].dx; }
            else { v[p].adv = x1 + v[p].dx; int d = x2 + v[i].dx; v[i].adv -= d; v[i].dx -= d; }
            int child = p, parent = i, y = y2 - y1;
            if (!(l->flag & 1)) { child = i; parent = p; y = -y; }
            turn_chain(v, child, parent);
            v[child].cursive = true; v[child].chain = parent - child; v[child].dy = y;
            if (v[parent].chain == -v[child].chain) { v[parent].chain = 0; }
            return i + 1;
        }
        case 4: case 5: {
            int j = i - 1;
            lookup only = *l; only.flag = 8;
            // Of the glyphs that took the place of one, a mark stands on the first that can hold it.
            while (j >= 0 && (visible(b, &only, &v[j], false) != SEEN || (type == 4 && j && v[j].piece && v[j - 1].piece + 1 == v[j].piece && v[j - 1].cls != 3 && v[j].lig == v[j - 1].lig && coverage(t, o + u16(t, o + 4), v[j].g) < 0))) j--;
            if (j < 0) return 0;
            int e = coverage(t, o + u16(t, o + 4), v[j].g);
            uint32_t classes = u16(t, o + 6), marks = o + u16(t, o + 8), bases = o + u16(t, o + 10);
            if (e < 0 || (uint32_t)e >= u16(t, bases)) return 0;
            if (type == 4) return attach_mark(b, l, i, j, marks, k, classes, (uint32_t)e, bases + 2);
            uint32_t lig = bases + u16(t, bases + 2 + 2 * (uint32_t)e), parts = u16(t, lig);
            if (!parts) return 0;
            uint32_t part = v[i].comp && v[i].lig == v[j].lig && v[i].lig && v[i].comp < parts ? v[i].comp - 1u : parts - 1;
            return attach_mark(b, l, i, j, marks, k, classes, part, lig + 2);
        }
        case 6: {
            int j = i - 1;
            lookup only = *l; only.flag &= ~14;
            while (j >= 0 && visible(b, &only, &v[j], false) != SEEN) j--;
            if (j < 0 || v[j].cls != 3) return 0;
            uint16_t a = v[i].lig, d = v[j].lig; uint8_t ac = v[i].comp, dc = v[j].comp;
            bool same = a == d ? !a || ac == dc : (a && !ac) || (d && !dc);
            int e = same ? coverage(t, o + u16(t, o + 4), v[j].g) : -1;
            uint32_t marks = o + u16(t, o + 8), bases = o + u16(t, o + 10);
            if (e < 0 || (uint32_t)e >= u16(t, bases)) return 0;
            return attach_mark(b, l, i, j, marks, k, u16(t, o + 6), (uint32_t)e, bases + 2);
        }
    }
    return 0;
}

static int apply(letters* b, const lookup* l, int i, int depth) {
    if (depth > 6) return 0;
    for (uint32_t s = 0, n = u16(l->t, l->at + 4); s < n; s++) {
        uint32_t o = l->at + u16(l->t, l->at + 6 + 2 * s); int type = l->type;
        if (type == (l->pos ? 9 : 7)) { type = (int)u16(l->t, o + 2); o += u32(l->t, o + 4); }
        int next = l->pos ? position(b, l, type, o, i, depth) : substitute(b, l, type, o, i, depth);
        if (next) return next;
    }
    return 0;
}

// ---- features ----

typedef struct { uint32_t tag, mask; } feature;
static uint32_t language(span t, uint32_t script) { // the default language of the script; 0: none
    uint32_t list = u16(t, 4), n = u16(t, list), found = 0, tries[] = { script, 0, T4("DFLT"), T4("dflt"), T4("latn") };
    // Before the second Indic specification: `deva` for `dev2`.
    if ((script & 0xff) == '2') tries[1] = script == T4("dev2") ? T4("deva") : script == T4("bng2") ? T4("beng") : script == T4("gur2") ? T4("guru") : script == T4("gjr2") ? T4("gujr") : script == T4("ory2") ? T4("orya")
        : script == T4("tml2") ? T4("taml") : script == T4("tel2") ? T4("telu") : script == T4("knd2") ? T4("knda") : script == T4("mlm2") ? T4("mlym") : T4("mymr");
    for (int k = 0; k < 5 && !found; k++) for (uint32_t i = 0; i < n; i++) if (tries[k] && u32(t, list + 2 + 6 * i) == tries[k]) {
        uint32_t s = list + u16(t, list + 6 + 6 * i), d = u16(t, s);
        if (!d && u16(t, s + 2)) d = u16(t, s + 8);
        if (d) found = s + d;
        break;
    }
    return found;
}
static bool knows_script(span t, uint32_t script) { uint32_t list = u16(t, 4), n = u16(t, list); for (uint32_t i = 0; i < n; i++) if (u32(t, list + 2 + 6 * i) == script) return true; return false; }
typedef struct { uint16_t index; uint32_t mask; } use;
static int collect(span t, uint32_t lang, const feature* want, int n, use* out, int most) {
    int count = 0; uint32_t list = u16(t, 6);
    if (!lang) return 0;
    for (uint32_t i = 0, k = u16(t, lang + 4); i < k; i++) {
        uint32_t x = u16(t, lang + 6 + 2 * i), r = list + 2 + 6 * x, f = list + u16(t, r + 4), mask = 0;
        if (x >= u16(t, list)) continue;
        for (int j = 0; j < n; j++) if (u32(t, r) == want[j].tag) mask |= want[j].mask;
        if (mask) for (uint32_t j = 0, m = u16(t, f + 2); j < m; j++) {
            uint16_t index = (uint16_t)u16(t, f + 4 + 2 * j); int p = count;
            while (p && out[p - 1].index > index) p--;
            if (p && out[p - 1].index == index) { out[p - 1].mask |= mask; continue; }
            if (count == most) continue;
            memmove(out + p + 1, out + p, (size_t)(count - p) * sizeof *out); out[p] = (use){ index, mask }; count++;
        }
    }
    return count;
}
static void run_features(letters* b, span t, uint32_t script, bool pos, const feature* want, int n, bool syllable, int joiners) {
    use list[512];
    int count = collect(t, language(t, script), want, n, list, 512);
    for (int k = 0; k < count; k++) {
        lookup l = { .mask = list[k].mask, .syllable = syllable || list[k].mask & M_APART, .joiners = joiners | (list[k].mask & M_JOINERS ? SEES_BOTH : list[k].mask & M_ZWJ ? SEES_ZWJ : 0) };
        if (!lookup_at(t, list[k].index, pos, &l)) continue;
        uint32_t first = l.at + u16(t, l.at + 6);
        bool backwards = !pos && (l.type == 8 || (l.type == 7 && u16(t, first + 2) == 8));
        for (int i = backwards ? b->n - 1 : 0; i >= 0 && i < b->n;) {
            int next = b->v[i].mask & l.mask && !ignored(b, &l, &b->v[i]) ? apply(b, &l, i, 0) : 0;
            if (backwards) i--; else i = next < 0 ? 0 : next ? (next > i ? next : i) : i + 1;
        }
    }
}
// Whether the feature would join these glyphs.
static bool would_join(const font* f, uint32_t script, uint32_t tag, const uint16_t* g, int n) {
    use list[64]; feature want = { tag, 1 };
    int count = collect(f->gsub, language(f->gsub, script), &want, 1, list, 64);
    for (int k = 0; k < count; k++) {
        letter v[8] = {0}; letters b = { .f = f, .v = v, .n = n, .cap = 8 };
        for (int i = 0; i < n; i++) { v[i].g = g[i]; v[i].mask = 1; v[i].cls = 1; }
        lookup l = { .mask = 1 };
        if (!lookup_at(f->gsub, list[k].index, false, &l)) continue;
        // Only what joins or replaces at the first glyph, which never needs more room.
        int type = l.type == 7 ? (int)u16(l.t, l.at + u16(l.t, l.at + 6) + 2) : l.type;
        if (type == 2) continue;
        if (n == 1 || type == 4 || type == 5 || type == 6) if (apply(&b, &l, 0, 0) && (n == 1 || b.n < n || type != 4)) return true;
    }
    return false;
}

// ---- pairs of characters ----

static uint32_t compose(uint32_t a, uint32_t b) {
    if (a >= 0x1100 && a < 0x1113 && b >= 0x1161 && b < 0x1176) return 0xac00 + ((a - 0x1100) * 21 + (b - 0x1161)) * 28;
    if (a >= 0xac00 && a < 0xd7a4 && (a - 0xac00) % 28 == 0 && b > 0x11a7 && b < 0x11c3) return a + b - 0x11a7;
    uint32_t lo = 0, hi = sizeof s_char_pairs / sizeof *s_char_pairs;
    while (lo < hi) {
        uint32_t mid = (lo + hi) / 2; const uint32_t* p = s_char_pairs[mid];
        if (p[0] == a && p[1] == b) return p[2] >> 31 ? p[2] & 0x1fffff : 0;
        if (p[0] < a || (p[0] == a && p[1] < b)) lo = mid + 1; else hi = mid;
    }
    return 0;
}
static bool decompose(uint32_t c, uint32_t* a, uint32_t* b) {
    for (uint32_t i = 0; i < sizeof s_char_pairs / sizeof *s_char_pairs; i++) if ((s_char_pairs[i][2] & 0x1fffff) == c) { *a = s_char_pairs[i][0]; *b = s_char_pairs[i][1]; return true; }
    return false;
}
static void set_char(letters* b, letter* e, uint32_t c) {
    const char_info* k = char_of(c);
    e->c = c; e->g = (uint16_t)glyph_of(b->f, c); e->hidden = (k->flags & CH_HIDDEN) != 0; e->cat = k->syllabic; e->pos = 0;
    e->cls = k->flags & CH_MARK ? 3 : 1;
    classify(b, e);
}

// ---- Indic syllables ----

enum { P_START, P_REPH, P_PRE_M, P_PRE_C, P_BASE, P_AFTER_MAIN, P_ABOVE, P_BEFORE_SUB, P_BELOW, P_AFTER_SUB, P_BEFORE_POST, P_POST, P_AFTER_POST, P_SMVD, P_END };
typedef struct { uint16_t virama, ra; uint8_t reph; char mode; bool blwf_before; uint8_t right, top, bottom; } indic;
static const indic s_indic[] = { // SC_DEVA to SC_MLYM; mode: i(mplicit), e(xplicit, with a joiner), r(epha is a character)
    { 0x94d, 0x930, P_BEFORE_POST, 'i', true, P_AFTER_SUB, P_AFTER_SUB, P_AFTER_SUB },
    { 0x9cd, 0x9b0, P_AFTER_SUB, 'i', true, P_AFTER_POST, P_AFTER_SUB, P_AFTER_SUB },
    { 0xa4d, 0xa30, P_BEFORE_SUB, 'i', true, P_AFTER_POST, P_AFTER_POST, P_AFTER_POST },
    { 0xacd, 0xab0, P_BEFORE_POST, 'i', true, P_AFTER_POST, P_AFTER_SUB, P_AFTER_POST },
    { 0xb4d, 0xb30, P_AFTER_MAIN, 'i', true, P_AFTER_POST, P_AFTER_MAIN, P_AFTER_SUB },
    { 0xbcd, 0xbb0, P_AFTER_POST, 'i', true, P_AFTER_POST, P_AFTER_SUB, P_AFTER_POST },
    { 0xc4d, 0xc30, P_AFTER_POST, 'e', false, P_AFTER_SUB, P_BEFORE_SUB, P_BEFORE_SUB },
    { 0xccd, 0xcb0, P_AFTER_POST, 'i', false, P_AFTER_SUB, P_BEFORE_SUB, P_BEFORE_SUB },
    { 0xd4d, 0xd30, P_AFTER_MAIN, 'r', true, P_AFTER_POST, P_AFTER_SUB, P_AFTER_POST },
};
static bool is_ra(const indic* k, uint32_t c) { return c == k->ra || (c == 0x9f0 && k->ra == 0x9b0); } // Assamese has its own
static bool is(const letter* e, int cat) { return !e->ligated && e->cat == cat; }
static bool is_joiner(const letter* e) { return is(e, SY_ZWJ) || is(e, SY_ZWNJ); }
static bool is_consonant(const letter* e) { return !e->ligated && (e->cat == SY_C || e->cat == SY_CS || e->cat == SY_CM || e->cat == SY_V || e->cat == SY_PLACE); }

// Where the syllable that begins at `i` ends. `broken`: signs with no letter to stand on.
static int syllable_end(const letters* b, const indic* k, int i, bool* broken) {
    const letter* v = b->v; int n = b->n, s = i;
    #define AT(j, x) ((j) < n && v[j].cat == (x))
    #define JOINER(j) (AT(j, SY_ZWJ) || AT(j, SY_ZWNJ))
    *broken = false;
    if (AT(i, SY_REPHA) || AT(i, SY_CS)) i++;
    else if (i + 2 < n && is_ra(k, v[i].c) && AT(i + 1, SY_H) && (AT(i + 2, SY_V) || (AT(i + 2, SY_PLACE) && v[i + 2].c == 0x25cc))) i += 2;
    // The sign of a letter ra with no letter under it, and a stacker with nothing under it.
    if (AT(i, SY_C) && is_ra(k, v[i].c) && AT(i + 1, SY_H)) {
        int j = i + 2 + JOINER(i + 2);
        if (AT(i + 2, SY_N) || AT(i + 2, SY_CM) || AT(j, SY_M) || AT(j, SY_H)) { *broken = true; i += 2; goto letters; }
    }
    if (i > s && v[s].cat == SY_CS && !(AT(i, SY_C) || AT(i, SY_V))) return s + 1;
    if (i == s && AT(i, SY_SYM)) { i++; if (AT(i, SY_N)) i++; goto tail; }
    if (!(AT(i, SY_C) || AT(i, SY_V) || AT(i, SY_PLACE))) {
        if (i > s && v[s].cat != SY_REPHA) i = s + 1;
        if (i == s && !(AT(i, SY_N) || AT(i, SY_H) || AT(i, SY_M) || AT(i, SY_SM) || AT(i, SY_A) || AT(i, SY_CM))) return s + 1;
        *broken = true;
    } else i++;
letters:
    for (;;) {
        if (AT(i, SY_ZWJ) && i > s && v[i - 1].cat == SY_C) i++;
        for (int most = 2; most && AT(i, SY_N); most--) i++;
        int j = i;
        if (JOINER(j)) j++;
        if (!AT(j, SY_H)) break;
        j++;
        if (AT(j, SY_ZWNJ)) { i = j + 1; goto tail; }
        if (AT(j, SY_ZWJ)) { j++; if (AT(j, SY_N)) j++; }
        if (AT(j, SY_C)) { i = j + 1; continue; }
        i = j;
        goto tail;
    }
    if (AT(i, SY_CM)) { i++; if (AT(i + JOINER(i), SY_H)) { i += JOINER(i) + 1; if (AT(i, SY_ZWNJ)) i++; goto tail; } }
    for (;;) {
        int j = i;
        while (JOINER(j)) j++;
        if (AT(j, SY_SM) && AT(j + 1, SY_M) && v[j + 1].c == 0xa40) j++; // Gurmukhi writes the bindi before this one
        if (!AT(j, SY_M)) break;
        i = j + 1;
        if (AT(i, SY_N)) i++;
        if (AT(i, SY_H)) i++;
    }
tail:
    if (JOINER(i) && AT(i + 1, SY_SM)) i++;
    if (AT(i, SY_SM)) i++;
    if (AT(i, SY_SM)) i++;
    if (AT(i, SY_ZWNJ) && i > s && v[i - 1].cat == SY_SM) i++;
    while (AT(i, SY_A)) i++;
    return i > s ? i : s + 1;
}
static void rotate_right(letter* v, int from, int to) { letter e = v[from]; memmove(v + from, v + from + 1, (size_t)(to - from) * sizeof e); v[to] = e; }
static void rotate_left(letter* v, int from, int to) { letter e = v[from]; memmove(v + to + 1, v + to, (size_t)(from - to) * sizeof e); v[to] = e; } // from > to

static void indic_first(letters* b, const indic* k, uint32_t script, int start, int end) {
    letter* v = b->v; const font* f = b->f;
    int base = end, limit = start; bool reph = false;
    if (k->mode != 'r' && start + 3 <= end && is_ra(k, v[start].c) && v[start + 1].cat == SY_H && (k->mode == 'i' ? !is_joiner(&v[start + 2]) : v[start + 2].cat == SY_ZWJ)) {
        uint16_t g[3] = { v[start].g, v[start + 1].g, v[start + 2].g };
        if (would_join(f, script, T4("rphf"), g, 2) || (k->mode == 'e' && would_join(f, script, T4("rphf"), g, 3))) { limit += 2; while (limit < end && is_joiner(&v[limit])) limit++; base = start; reph = true; }
    } else if (k->mode == 'r' && v[start].cat == SY_REPHA) { limit++; while (limit < end && is_joiner(&v[limit])) limit++; base = start; reph = true; }
    bool below = false;
    for (int i = end; i > limit;) {
        i--;
        if (is_consonant(&v[i])) {
            if (v[i].pos != P_BELOW && (v[i].pos != P_POST || below)) { base = i; break; }
            if (v[i].pos == P_BELOW) below = true;
            base = i;
        } else if (start < i && v[i].cat == SY_ZWJ && v[i - 1].cat == SY_H) break;
    }
    if (reph && base == start && limit - base <= 2) reph = false;
    for (int i = start; i < base; i++) if (v[i].pos > P_PRE_C) v[i].pos = P_PRE_C;
    if (base < end) v[base].pos = P_BASE;
    if (reph) v[start].pos = P_REPH;
    int last = P_START;
    for (int i = start; i < end; i++) {
        int c = v[i].cat;
        if (c == SY_ZWJ || c == SY_ZWNJ || c == SY_N || c == SY_CM || c == SY_H) {
            v[i].pos = (uint8_t)last;
            if (c == SY_H && last == P_PRE_M) for (int j = i; j > start; j--) if (v[j - 1].pos != P_PRE_M) { v[i].pos = v[j - 1].pos; break; }
        } else if (v[i].pos != P_SMVD) {
            if (v[i].c == 0xa40 && i > start && v[i - 1].cat == SY_SM) v[i - 1].pos = v[i].pos;
            last = v[i].pos;
        }
    }
    last = base;
    for (int i = base + 1; i < end; i++) {
        if (is_consonant(&v[i])) { for (int j = last + 1; j < i; j++) if (v[j].pos < P_SMVD) v[j].pos = v[i].pos; last = i; }
        else if (v[i].cat == SY_M) last = i;
    }
    for (int i = start + 1; i < end; i++) for (int j = i; j > start && v[j - 1].pos > v[j].pos; j--) { letter e = v[j]; v[j] = v[j - 1]; v[j - 1] = e; }
    int left = -1, left_end = -1;
    base = end;
    for (int i = start; i < end; i++) { if (v[i].pos == P_BASE) { base = i; break; } if (v[i].pos == P_PRE_M) { if (left < 0) left = i; left_end = i; } }
    if (left >= 0 && left < left_end) { // several signs on the left: the last one is the outermost
        for (int a = left, z = left_end; a < z; a++, z--) { letter e = v[a]; v[a] = v[z]; v[z] = e; }
        for (int i = left, j = left; j <= left_end; j++) if (v[j].cat == SY_M) { for (int a = i, z = j; a < z; a++, z--) { letter e = v[a]; v[a] = v[z]; v[z] = e; } i = j + 1; }
    }
    for (int i = start; i < end && v[i].pos == P_REPH; i++) v[i].mask |= M_RPHF;
    for (int i = start; i < base; i++) v[i].mask |= M_HALF | (k->blwf_before ? M_BLWF : 0);
    for (int i = base + 1; i < end; i++) v[i].mask |= M_BLWF | M_ABVF | M_PSTF;
    for (int i = base; i + 2 < end; i++) {
        uint16_t g[2] = { v[i + 1].g, v[i + 2].g };
        if (would_join(f, script, T4("pref"), g, 2)) { v[i + 1].mask |= M_PREF; v[i + 2].mask |= M_PREF; break; }
    }
    for (int i = start + 1; i < end; i++) if (is_joiner(&v[i])) { bool no = v[i].cat == SY_ZWNJ; int j = i; do { j--; if (no) v[j].mask &= ~(uint32_t)M_HALF; } while (j > start && !is_consonant(&v[j])); }
}
static void indic_last(letters* b, const indic* k, int script, int start, int end) {
    letter* v = b->v; bool pref = false;
    for (int i = start; i < end; i++) pref |= (v[i].mask & M_PREF) != 0;
    int base = start;
    for (; base < end; base++) if (v[base].pos >= P_BASE) {
        if (pref) for (int i = base + 1; i < end; i++) if (v[i].mask & M_PREF) {
            if (!v[i].ligated) { base = i; while (base < end && is(&v[base], SY_H)) base++; if (base < end) v[base].pos = P_BASE; pref = false; }
            break;
        }
        if (base == end) break;
        if (script == SC_MLYM) for (int i = base + 1; i < end; i++) {
            while (i < end && is_joiner(&v[i])) i++;
            if (i == end || !is(&v[i], SY_H)) break;
            i++;
            while (i < end && is_joiner(&v[i])) i++;
            if (i < end && is_consonant(&v[i]) && v[i].pos == P_BELOW) { base = i; v[base].pos = P_BASE; }
        }
        if (start < base && v[base].pos > P_BASE) base--;
        break;
    }
    if (base == end && start < base && is(&v[base - 1], SY_ZWJ)) base--;
    if (base < end) while (start < base && (is(&v[base], SY_N) || is(&v[base], SY_H))) base--;
    if (start + 1 < end && start < base) { // signs on the left go up to the last half form
        int to = base == end ? base - 2 : base - 1;
        if (script != SC_MLYM && script != SC_TAML) {
            for (;;) {
                while (to > start && !(is(&v[to], SY_M) || is(&v[to], SY_H))) to--;
                if (!is(&v[to], SY_H) || v[to].pos == P_PRE_M) { to = start; break; }
                if (to + 1 < end && is(&v[to + 1], SY_ZWJ) && to > start) { to--; continue; }
                break;
            }
        }
        if (start < to && v[to].pos != P_PRE_M) for (int i = to; i > start; i--) if (v[i - 1].pos == P_PRE_M) {
            if (i - 1 < base && base <= to) base--;
            rotate_right(v, i - 1, to); to--;
        }
    }
    if (start + 1 < end && v[start].pos == P_REPH && (v[start].cat == SY_REPHA) != v[start].ligated) {
        int to = -1;
        for (int round = 0; round < 2 && to < 0; round++) {
            if (round || k->reph != P_AFTER_POST) {
                int p = start + 1;
                while (p < base && !is(&v[p], SY_H)) p++;
                if (p < base) { if (p + 1 < base && is_joiner(&v[p + 1])) p++; to = p; break; }
            }
            if (round) break;
            if (k->reph == P_AFTER_MAIN) { int p = base; while (p + 1 < end && v[p + 1].pos <= P_AFTER_MAIN) p++; if (p < end) to = p; }
            if (k->reph == P_AFTER_SUB) { int p = base; while (p + 1 < end && !(v[p + 1].pos == P_POST || v[p + 1].pos == P_AFTER_POST || v[p + 1].pos == P_SMVD)) p++; if (p < end) to = p; }
        }
        if (to < 0) {
            to = end - 1;
            while (to > start && v[to].pos == P_SMVD) to--;
            if (is(&v[to], SY_H)) for (int i = base + 1, t = to; i < t; i++) if (is(&v[i], SY_M)) to--;
        }
        rotate_right(v, start, to);
        if (start < base && base <= to) base--;
    }
    if (pref && base + 1 < end) for (int i = base + 1; i < end; i++) if (v[i].mask & M_PREF) {
        if (v[i].ligated) {
            int to = base;
            if (script != SC_MLYM && script != SC_TAML) while (to > start && !(is(&v[to - 1], SY_M) || is(&v[to - 1], SY_H))) to--;
            if (to > start && is(&v[to - 1], SY_H) && to < end && is_joiner(&v[to])) to++;
            rotate_left(v, i, to);
        }
        break;
    }
    int before = start - 1;
    while (before >= 0 && is_joiner(&v[before])) before--;
    if (v[start].pos == P_PRE_M && (before < 0 || v[before].cls == 0 || char_of(v[before].c)->script <= SC_LATN || (v[before].cat == SY_PLACE && v[before].c >= 0x9e6 && v[before].c != 0x9fc))) v[start].mask |= M_INIT;
    int at = v[start].at; // the caret does not stop inside
    for (int i = start; i < end; i++) if (v[i].at < at) at = v[i].at;
    for (int i = start; i < end; i++) v[i].at = at;
}
#define EACH_SYLLABLE(b, s, e) for (int s = 0, e; s < (b)->n && ((e = s + 1), 1) && ({ while (e < (b)->n && (b)->v[e].syl == (b)->v[s].syl) e++; 1; }); s = e)

static void indic_start(letters* b, int script, const indic* k) {
    uint32_t tag = s_script_tags[script];
    uint16_t virama = (uint16_t)glyph_of(b->f, k->virama); uint8_t number = 0;
    for (int i = 0; i < b->n;) {
        bool broken; int end = syllable_end(b, k, i, &broken);
        uint32_t circle = broken ? glyph_of(b->f, 0x25cc) : 0;
        number = (uint8_t)(number % 254 + 1);
        if (circle) {
            int p = i; if (b->v[i].cat == SY_REPHA) p++;
            open_gap(b, p, 1); letter e = b->v[p == b->n - 1 ? p - 1 : p + 1]; e.mask = M_ALL; b->v[p] = e; set_char(b, &b->v[p], 0x25cc); b->v[p].cat = SY_PLACE; end++;
        }
        for (; i < end; i++) {
            letter* e = &b->v[i]; const char_info* c = char_of(e->c);
            e->syl = number;
            switch (e->cat) {
                case SY_C: {
                    uint16_t g[3] = { virama, e->g, virama };
                    #define JOINS(tag4) (would_join(b->f, tag, T4(tag4), g, 2) || would_join(b->f, tag, T4(tag4), g + 1, 2))
                    e->pos = !virama ? P_BASE : JOINS("blwf") || JOINS("vatu") ? P_BELOW : JOINS("pstf") || JOINS("pref") ? P_POST : P_BASE;
                    break;
                }
                case SY_V: case SY_PLACE: case SY_CS: case SY_SYM: e->pos = P_BASE; break;
                case SY_M: {
                    int right = script == SC_TELU ? (e->c <= 0xc42 ? P_BEFORE_SUB : P_AFTER_SUB) : script == SC_KNDA ? (e->c < 0xcc3 || e->c > 0xcd6 ? P_BEFORE_SUB : P_AFTER_SUB) : k->right;
                    e->pos = (uint8_t)(e->c == 0xa51 ? P_BELOW : c->place == PLACE_LEFT ? P_PRE_M : c->place == PLACE_TOP ? k->top : c->place == PLACE_BOTTOM ? k->bottom : right);
                    break;
                }
                case SY_SM: case SY_A: e->pos = e->c == 0xb01 ? P_BEFORE_SUB : P_SMVD; break;
                default: e->pos = P_END; break;
            }
        }
    }
}

// ---- everything together ----

static const feature s_first[] = { { T4("ccmp"), 1 }, { T4("locl"), 1 } }, s_marks[] = { { T4("abvm"), 1 }, { T4("blwm"), 1 }, { T4("mark"), 1 | M_ZWJ }, { T4("mkmk"), 1 | M_ZWJ }, { T4("curs"), 1 }, { T4("dist"), 1 }, { T4("kern"), 1 } };
#define COMMON { T4("ccmp"), 1 }, { T4("locl"), 1 }, { T4("rlig"), 1 }, { T4("calt"), 1 }, { T4("clig"), 1 }, { T4("liga"), 1 }, { T4("rclt"), 1 }
#define RUN(list, syllable, joiners) run_features(b, f->gsub, tag, false, list, (int)(sizeof(list) / sizeof *(list)), syllable, joiners)

#include "southeast.h"
#include "universal.h"

// A vowel letter with a sign that would make it look like another letter: the sign gets a circle of its own.
static const uint32_t s_mistakes[][2] = {
    {0x905,0x93a}, {0x905,0x93b}, {0x905,0x93e}, {0x905,0x945}, {0x905,0x946}, {0x905,0x949}, {0x905,0x94a}, {0x905,0x94b}, {0x905,0x94c}, {0x905,0x94f}, {0x905,0x956}, {0x905,0x957},
    {0x906,0x93a}, {0x906,0x945}, {0x906,0x946}, {0x906,0x947}, {0x906,0x948}, {0x909,0x941}, {0x90f,0x945}, {0x90f,0x946}, {0x90f,0x947}, {0x985,0x9be}, {0x98b,0x9c3}, {0x98c,0x9e2},
    {0xa05,0xa3e}, {0xa05,0xa48}, {0xa05,0xa4c}, {0xa72,0xa3f}, {0xa72,0xa40}, {0xa72,0xa47}, {0xa73,0xa41}, {0xa73,0xa42}, {0xa73,0xa4b}, {0xa85,0xabe}, {0xa85,0xac5}, {0xa85,0xac7},
    {0xa85,0xac8}, {0xa85,0xac9}, {0xa85,0xacb}, {0xa85,0xacc}, {0xac5,0xabe}, {0xb05,0xb3e}, {0xb0f,0xb57}, {0xb13,0xb57}, {0xb85,0xbc2}, {0xc12,0xc4c}, {0xc12,0xc55}, {0xc3f,0xc55}, {0xc46,0xc55}, {0xc4a,0xc55}, {0xc89,0xcbe}, {0xc8b,0xcbe},
    {0xc92,0xccc}, {0xd07,0xd57}, {0xd09,0xd57}, {0xd0e,0xd46}, {0xd12,0xd3e}, {0xd12,0xd57}, {0xd85,0xdcf}, {0xd85,0xdd0}, {0xd85,0xdd1}, {0xd8b,0xddf}, {0xd8d,0xdd8}, {0xd8f,0xddf},
    {0xd91,0xdca}, {0xd91,0xdd9}, {0xd91,0xdda}, {0xd91,0xddc}, {0xd91,0xddd}, {0xd91,0xdde}, {0xd94,0xddf}, {0x11005,0x11038}, {0x1100b,0x1103e}, {0x1100f,0x11042}, {0x11200,0x1122c}, {0x11200,0x11231},
    {0x11200,0x11233}, {0x11206,0x1122c}, {0x112b0,0x112e0}, {0x112b0,0x112e5}, {0x112b0,0x112e6}, {0x112b0,0x112e7}, {0x112b0,0x112e8}, {0x11481,0x114b0}, {0x1148b,0x114ba}, {0x1148d,0x114ba}, {0x114aa,0x114b5}, {0x114aa,0x114b6},
    {0x11600,0x11639}, {0x11600,0x1163a}, {0x11601,0x11639}, {0x11601,0x1163a}, {0x11680,0x116ad}, {0x11680,0x116b4}, {0x11680,0x116b5}, {0x11686,0x116b2},
};
static bool mistake(uint32_t a, uint32_t b) { for (size_t i = 0; i < sizeof s_mistakes / sizeof *s_mistakes; i++) if (s_mistakes[i][0] == a && s_mistakes[i][1] == b) return true; return false; }

static bool own_mark(uint32_t c) { return c == 0x654 || c == 0x655 || c == 0x658 || c == 0x6dc || c == 0x6e3 || c == 0x6e7 || c == 0x6e8 || (c >= 0x8ca && c <= 0x8cf) || c == 0x8d3 || c == 0x8f3; }

/// Turns the characters of `b` (c, at, mask with the joining form) into placed glyphs, from left to right.
static void shape(letters* b, int script) {
    const font* f = b->f; uint32_t tag = s_script_tags[script];
    bool is_indic = script >= SC_DEVA && script < SC_SINH;
    bool is_southeast = script == SC_MYMR || script == SC_KHMR, is_universal = script == SC_SINH || script == SC_TIBT || (script >= SC_JOINED && script < SC_REST);
    if ((is_indic || is_universal) && glyph_of(f, 0x25cc)) for (int i = 0; i + 1 < b->n; i++) if (mistake(b->v[i].c, b->v[i + 1].c)) { open_gap(b, i + 1, 1); b->v[i + 1] = b->v[i]; b->v[i + 1].c = 0x25cc; i++; }
    for (int i = 0; i < b->n; i++) {
        uint32_t c = b->v[i].c, x, y;
        if (script == SC_KHMR && (c == 0x17be || c == 0x17bf || c == 0x17c0 || c == 0x17c4 || c == 0x17c5)) { open_gap(b, i, 1); b->v[i] = b->v[i + 1]; b->v[i].c = 0x17c1; i++; continue; } // the half on the left
        if (((is_indic && char_of(c)->syllabic == SY_M) || (script == SC_TIBT && c >= 0xf43) || is_universal) && decompose(c, &x, &y)) { open_gap(b, i, 1); b->v[i] = b->v[i + 1]; b->v[i].c = x; b->v[i + 1].c = y; i--; continue; }
        if ((c == 0xe33 || c == 0xeb3)) { // the vowel "am" is a ring over the letter, under any tone, and a sign after it
            open_gap(b, i, 1); b->v[i] = b->v[i + 1]; b->v[i].c = c == 0xe33 ? 0xe4d : 0xecd; b->v[i + 1].c = c - 1;
            for (int j = i; j > 0; j--) { uint32_t t = b->v[j - 1].c & ~0x80u; if (!((t >= 0xe34 && t <= 0xe37) || (t >= 0xe47 && t <= 0xe4e) || t == 0xe31)) break; uint32_t o = b->v[j].c; b->v[j].c = b->v[j - 1].c; b->v[j - 1].c = o; }
            i++;
        }
    }
    if (is_indic) for (int i = 0; i < b->n; i++) { // a letter with a dot of its own
        uint32_t x, y;
        if ((b->v[i].c < 0x9dc || b->v[i].c > 0x9df) && !(char_of(b->v[i].c)->flags & CH_MARK) && decompose(b->v[i].c, &x, &y) && !compose(x, y) && glyph_of(f, x) && glyph_of(f, y)) { open_gap(b, i, 1); b->v[i] = b->v[i + 1]; b->v[i].c = x; b->v[++i].c = y; }
    }
    else for (int i = 0; i < b->n; i++) { // an accented letter with more marks: all of them have to be put in order
        uint32_t x, y;
        bool more = i + 1 < b->n && char_of(b->v[i + 1].c)->flags & CH_MARK, lacks = b->v[i].c > 0x7f && !glyph_of(f, b->v[i].c);
        if (!(char_of(b->v[i].c)->flags & CH_MARK) && (more || lacks) && decompose(b->v[i].c, &x, &y) && char_of(y)->flags & CH_MARK && (more || (glyph_of(f, x) && glyph_of(f, y)))) { open_gap(b, i, 1); b->v[i] = b->v[i + 1]; b->v[i].c = x; b->v[i + 1].c = y; i--; }
    }
    for (int i = 1; i < b->n; i++) { // marks in the order that fonts expect
        int o = char_of(b->v[i].c)->order;
        if (o) for (int j = i; j > 0 && char_of(b->v[j - 1].c)->order > o; j--) { letter e = b->v[j]; b->v[j] = b->v[j - 1]; b->v[j - 1] = e; }
    }
    if (script == SC_ARAB) for (int i = 0; i < b->n; i++) { // marks that belong to the letter itself come before the others
        int end = i, first = i, at = i;
        while (end < b->n && char_of(b->v[end].c)->order) end++;
        for (int order = 220; order <= 230; order += 10) {
            while (at < end && char_of(b->v[at].c)->order < order) at++;
            int j = at;
            while (j < end && char_of(b->v[j].c)->order == order && own_mark(b->v[j].c)) { letter e = b->v[j]; memmove(b->v + first + 1, b->v + first, (size_t)(j - first) * sizeof e); b->v[first++] = e; j++; }
            at = j;
        }
        if (end > i) i = end - 1;
    }
    for (int i = 0; i + 1 < b->n; i++) { // letters with a mark that the font has as one
        if ((is_indic && char_of(b->v[i].c)->syllabic == SY_M) || (is_universal && char_of(b->v[i].c)->flags & CH_MARK)) continue;
        for (int j = i + 1, before = -1; j < b->n;) {
            const char_info* k = char_of(b->v[j].c);
            uint32_t whole = k->order == 0 && j > i + 1 ? 0 : before >= k->order ? 0 : compose(b->v[i].c, b->v[j].c);
            if (whole && glyph_of(f, whole)) { b->v[i].c = whole; close_gap(b, j, 1); continue; }
            if (!k->order) break;
            before = k->order; j++;
        }
    }
    for (int i = 0; i < b->n; i++) {
        letter* e = &b->v[i]; uint32_t m = b->rtl ? mirror_of(e->c) & 0xffffff : 0;
        if (m && glyph_of(f, m)) e->c = m;
        set_char(b, e, e->c); e->mask |= M_ALL;
    }
    // Without the script, a font shapes by its rules for any, unless it has none.
    bool as_universal = is_universal && (knows_script(f->gsub, tag) || !(knows_script(f->gsub, T4("DFLT")) || knows_script(f->gsub, T4("latn"))));
    if (f->gsub.n || as_universal) {
        if (is_indic) {
            const indic* k = &s_indic[script - SC_DEVA];
            RUN(s_first, true, 0);
            indic_start(b, script, k);
            { EACH_SYLLABLE(b, s, e) indic_first(b, k, tag, s, e); }
            static const feature basic[][1] = { { { T4("nukt"), 1 } }, { { T4("akhn"), 1 } }, { { T4("rphf"), M_RPHF } }, { { T4("rkrf"), 1 } }, { { T4("pref"), M_PREF } }, { { T4("blwf"), M_BLWF } }, { { T4("abvf"), M_ABVF } },
                { { T4("half"), M_HALF } }, { { T4("pstf"), M_PSTF } }, { { T4("vatu"), 1 } }, { { T4("cjct"), 1 } } };
            for (size_t i = 0; i < sizeof basic / sizeof *basic; i++) RUN(basic[i], true, SEES_BOTH);
            { EACH_SYLLABLE(b, s, e) indic_last(b, k, script, s, e); }
            static const feature rest[] = { { T4("init"), M_INIT | M_APART | M_JOINERS }, { T4("pres"), 1 | M_APART | M_JOINERS }, { T4("abvs"), 1 | M_APART | M_JOINERS }, { T4("blws"), 1 | M_APART | M_JOINERS }, { T4("psts"), 1 | M_APART | M_JOINERS }, { T4("haln"), 1 | M_APART | M_JOINERS }, { T4("rlig"), 1 }, { T4("calt"), 1 }, { T4("clig"), 1 }, { T4("rclt"), 1 } };
            RUN(rest, false, 0);
        } else if (script == SC_ARAB || (script >= SC_SYRC && script <= SC_MONG)) {
            static const feature forms[][1] = { { { T4("isol"), M_ISOL } }, { { T4("fina"), M_FINA } }, { { T4("medi"), M_MEDI } }, { { T4("init"), M_INIT } }, { { T4("rlig"), 1 } } };
            static const feature rest[] = { { T4("calt"), 1 }, { T4("rclt"), 1 }, { T4("liga"), 1 }, { T4("clig"), 1 }, { T4("mset"), 1 } };
            RUN(s_first, false, SEES_ZWJ);
            for (size_t i = 0; i < sizeof forms / sizeof *forms; i++) RUN(forms[i], false, SEES_ZWJ);
            static const feature calt[] = { { T4("calt"), 1 }, { T4("rclt"), 1 } }, liga[] = { { T4("liga"), 1 }, { T4("clig"), 1 }, { T4("mset"), 1 } };
            (void)rest; RUN(calt, false, SEES_ZWJ); RUN(liga, false, SEES_ZWJ);
        } else if (is_southeast) southeast(b, script);
        else if (as_universal) universal(b, script);
        else {
            static const feature all[] = { COMMON }, left[] = { COMMON, { T4("rtla"), 1 }, { T4("rtlm"), 1 } };
            if (b->rtl) RUN(left, false, 0); else RUN(all, false, 0);
        }
    }
    letter* v = b->v;
    for (int i = 0; i < b->n; i++) { v[i].adv = v[i].hidden || (v[i].cls == 3 && (script == SC_MYMR || script == SC_TIBT || is_universal)) ? 0 : advance_units(f, v[i].g); v[i].dx = v[i].dy = v[i].chain = 0; }
    if (f->gpos.n) run_features(b, f->gpos, tag, true, s_marks, sizeof s_marks / sizeof *s_marks, false, 0);
    v = b->v;
    bool placed = f->gpos.n && language(f->gpos, tag);
    if (!is_indic && !is_southeast && !is_universal) for (int i = 0, base = -1; i < b->n; i++) {
        if (v[i].cls != 3) { base = i; continue; }
        float m[4], under[4];
        if (!placed && base >= 0 && bounds(f, v[i].g, m)) { // the font does not say where: centred on the letter, clear of the marks before
            v[i].dx = (int)((float)v[base].adv / 2 - (m[0] + m[2]) / 2) - (b->rtl ? v[base].adv : 0) - (b->rtl ? 0 : v[base].adv);
            for (int j = base; j < i; j++) if (bounds(f, v[j].g, under)) {
                float low = m[1] + (float)v[i].dy, high = m[3] + (float)v[i].dy, u0 = under[1] + (float)v[j].dy, u1 = under[3] + (float)v[j].dy, gap = (float)f->upem / 20;
                if (m[1] > 0 && low < u1 + gap && (j > base || u1 > high)) v[i].dy += (int)(u1 + gap - low);
                if (m[3] <= 0 && high > u0 - gap && j > base) v[i].dy -= (int)(high - u0 + gap);
            }
            if (b->rtl) v[i].dx = (int)((float)v[base].adv / 2 - (m[0] + m[2]) / 2);
        }
        v[i].adv = 0;
    }
    if (!placed) for (int i = 0; i + 1 < b->n; i++) v[i].adv += kern_units(f, v[i].g, v[i + 1].g);
    for (int i = 0; i < b->n; i++) { // what is attached goes along; chains are followed from their end
        int path[32], n = 0;
        for (int j = i; v[j].chain && n < 32; j += v[j].chain) path[n++] = j;
        while (n--) {
            int j = path[n], to = j + v[j].chain;
            if (to < 0 || to >= b->n) { v[j].chain = 0; continue; }
            v[j].dy += v[to].dy;
            if (!v[j].cursive) {
                v[j].dx += v[to].dx;
                if (b->rtl) for (int x = to + 1; x <= j; x++) v[j].dx += v[x].adv; else for (int x = to; x < j; x++) v[j].dx -= v[x].adv;
            }
            v[j].chain = 0;
        }
    }
    if (b->rtl) for (int i = 0, j = b->n - 1; i < j; i++, j--) { letter e = v[i]; v[i] = v[j]; v[j] = e; }
}

/// Gives letters that join (Arabic, Syriac, N'Ko, Mongolian) the form for their place in the word.
static void join_letters(const uint32_t* c, int n, uint32_t* mask) {
    int before = -1, type = JT_U;
    for (int i = 0; i < n; i++) {
        int t = char_of(c[i])->joining;
        mask[i] = 0;
        if (t == JT_T) continue;
        bool joins = before >= 0 && (type == JT_D || type == JT_L || type == JT_C) && (t == JT_D || t == JT_R || t == JT_C);
        if (joins) { mask[before] = mask[before] == M_FINA ? M_MEDI : mask[before] == M_ISOL ? M_INIT : mask[before]; }
        mask[i] = t == JT_U || t == JT_C ? 0 : joins ? M_FINA : M_ISOL;
        before = i; type = t;
    }
}
