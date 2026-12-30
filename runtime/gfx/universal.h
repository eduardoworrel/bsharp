// The syllables of the scripts with no rules of their own here: those of the Universal Shaping Engine. Included by shape.h.
// Each character has a kind (`use` in chars.h) that says where in a syllable it may stand.

static int use_of(uint32_t c) { return char_of(c)->use; }
typedef struct { const uint8_t* k; int n; } kinds;
static int many(kinds s, int i, int kind) { while (i < s.n && s.k[i] == kind) i++; return i; }
static int one(kinds s, int i, int kind) { return i + (i < s.n && s.k[i] == kind); }
static bool has(kinds s, int i, int kind) { return i < s.n && s.k[i] == kind; }
static bool joins_letters(kinds s, int i) { return i < s.n && (s.k[i] == U_H || s.k[i] == U_HVM || s.k[i] == U_IS || s.k[i] == U_SK); }

static int after_letter(kinds s, int i, bool symbol) { // everything that may follow the first letter
    int tail = i;
    i = many(s, many(s, i, U_CMABV), U_CMBLW);
    for (;;) {
        if (has(s, i, U_SUB)) i++;
        else if (joins_letters(s, i) && has(s, i + 1, U_B)) i += 2;
        else break;
        i = many(s, many(s, one(s, i, U_VS), U_CMABV), U_CMBLW);
    }
    if (has(s, i, U_IS)) return i + 1;
    i = one(s, one(s, one(s, one(s, i, U_MPRE), U_MABV), U_MBLW), U_MPST);
    if (has(s, i, U_H)) i++;
    else i = many(s, many(s, many(s, many(s, i, U_VPRE), U_VABV), U_VBLW), U_VPST);
    i = many(s, many(s, many(s, many(s, one(s, i, U_HVM), U_VMPRE), U_VMABV), U_VMBLW), U_VMPST);
    while (has(s, i, U_SK) && has(s, i + 1, U_B)) i += 2;
    if (has(s, i, U_SK)) return i + 1;
    i = many(s, many(s, many(s, i, U_FABV), U_FBLW), U_FPST);
    if (has(s, i, U_FMPST)) i++; else i = many(s, many(s, i, U_FMABV), U_FMBLW);
    if (i == tail && symbol) i = has(s, i, U_SMABV) ? many(s, many(s, i, U_SMABV), U_SMBLW) : many(s, i, U_SMBLW);
    return i;
}
/// Where the syllable at `i` ends. `type`: a syllable, a broken one, or 0 for something that is none.
enum { NO_SYLLABLE, SYLLABLE, BROKEN };
static int universal_end(kinds s, int i, int* type) {
    int start = i;
    *type = SYLLABLE;
    if ((has(s, i, U_R) || has(s, i, U_CS)) && (has(s, i + 1, U_B) || has(s, i + 1, U_GB))) i++;
    if (has(s, i, U_B) || has(s, i, U_GB)) return after_letter(s, one(s, i + 1, U_VS), s.k[i] == U_GB);
    if (has(s, i, U_O) || has(s, i, U_S)) { int end = after_letter(s, one(s, i + 1, U_VS), true); if (end == i + 1) *type = NO_SYLLABLE; return end; }
    if (has(s, i, U_N)) {
        i++; while (has(s, i, U_HN) && has(s, i + 1, U_N)) i += 2;
        return one(s, i, U_HN);
    }
    if (has(s, i, U_HN) && has(s, i + 1, U_N)) { *type = BROKEN; while (has(s, i, U_HN) && has(s, i + 1, U_N)) i += 2; return one(s, i, U_HN); }
    if (has(s, i, U_HN)) { *type = BROKEN; return i + 1; }
    int end = after_letter(s, one(s, i, U_R), true);
    if (end > start) { *type = BROKEN; return end; }
    *type = NO_SYLLABLE; return start + 1;
}

static bool under_joiner(const letter* e) { return !e->ligated && (e->cat == U_H || e->cat == U_HVM || e->cat == U_IS); }
static bool after_base(const letter* e) { return e->cat >= U_FABV && e->cat <= U_VMPST && e->cat != U_CMABV && e->cat != U_CMBLW; }
static void universal_order(letters* b, int start, int end) {
    letter* v = b->v;
    if (v[start].cat == U_R) for (int i = start + 1; i < end; i++) { // the repha goes behind the letters
        bool stop = after_base(&v[i]) || under_joiner(&v[i]);
        if (stop || i == end - 1) { rotate_right(v, start, stop ? i - 1 : i); break; }
    }
    for (int i = start, to = start; i < end; i++) {
        if (under_joiner(&v[i])) to = i + 1;
        else if ((v[i].cat == U_VPRE || v[i].cat == U_VMPRE) && !v[i].piece && to < i) rotate_left(v, i, to);
    }
}
static void universal(letters* b, int script) {
    const font* f = b->f; uint32_t tag = s_script_tags[script], circle = glyph_of(f, 0x25cc);
    // Joiners of other kinds do not count, except where nothing hangs on them.
    uint8_t* kind = malloc((size_t)b->n + 1); int* at = malloc(((size_t)b->n + 1) * sizeof *at); int n = 0, count = 0;
    for (int i = 0; i < b->n; i++) {
        int k = b->v[i].cat = use_of(b->v[i].c);
        if (k == U_CGJ) continue;
        if (k == U_ZWNJ) { int j = i + 1; while (j < b->n && use_of(b->v[j].c) == U_CGJ) j++; if (j < b->n && char_of(b->v[j].c)->flags & CH_MARK) continue; }
        kind[n] = (uint8_t)k; at[n++] = i;
    }
    at[n] = b->n;
    for (int i = 0, from = 0; i < n;) {
        int type, end = universal_end((kinds){ kind, n }, i, &type), to = at[end];
        for (int j = from; j < to; j++) { b->v[j].syl = (uint8_t)(count % 254 + 1); b->v[j].pos = (uint8_t)type; }
        count++; from = to; i = end;
    }
    for (int i = 0; i < b->n; i++) b->v[i].cat = use_of(b->v[i].c);
    static const feature first[] = { { T4("locl"), 1 }, { T4("ccmp"), 1 }, { T4("nukt"), 1 }, { T4("akhn"), 1 | M_ZWJ } }, rphf[] = { { T4("rphf"), M_RPHF } }, pref[] = { { T4("pref"), 1 } },
        forms[] = { { T4("rkrf"), 1 }, { T4("abvf"), 1 }, { T4("blwf"), 1 }, { T4("half"), 1 }, { T4("pstf"), 1 }, { T4("vatu"), 1 }, { T4("cjct"), 1 } },
        joined[] = { { T4("isol"), M_ISOL }, { T4("fina"), M_FINA }, { T4("medi"), M_MEDI }, { T4("init"), M_INIT } },
        last[] = { { T4("abvs"), 1 | M_ZWJ }, { T4("blws"), 1 | M_ZWJ }, { T4("haln"), 1 | M_ZWJ }, { T4("pres"), 1 | M_ZWJ }, { T4("psts"), 1 | M_ZWJ }, { T4("rlig"), 1 }, { T4("calt"), 1 }, { T4("clig"), 1 }, { T4("rclt"), 1 }, { T4("liga"), 1 } };
    if (script >= SC_UNIVERSAL || script == SC_SINH || script == SC_TIBT) { // what a syllable looks like depends on those beside it
        int before = -1, was = 0;
        EACH_SYLLABLE(b, s, e) {
            bool is_one = b->v[s].pos != NO_SYLLABLE;
            for (int i = s; i < e; i++) b->v[i].mask &= ~(uint32_t)(M_ISOL | M_FINA | M_MEDI | M_INIT);
            if (!is_one) { before = -1; continue; }
            int form = M_ISOL;
            if (before >= 0) { int now = was == M_FINA ? M_MEDI : M_INIT; for (int i = before; i < s; i++) b->v[i].mask = (b->v[i].mask & ~(uint32_t)was) | (uint32_t)now; form = M_FINA; }
            for (int i = s; i < e; i++) b->v[i].mask |= (uint32_t)form;
            before = s; was = form;
        }
    }
    EACH_SYLLABLE(b, s, e) for (int i = s, limit = b->v[s].cat == U_R ? 1 : e - s < 3 ? e - s : 3; i < s + limit; i++) b->v[i].mask |= M_RPHF;
    RUN(first, true, 0);
    #define REMEMBER() for (int i = 0; i < b->n; i++) b->v[i].changed = false
    REMEMBER(); RUN(rphf, true, SEES_ZWJ);
    { EACH_SYLLABLE(b, s, e) for (int i = s; i < e && b->v[i].mask & M_RPHF; i++) if (b->v[i].changed) { b->v[i].cat = U_R; break; } }
    REMEMBER(); RUN(pref, true, SEES_ZWJ);
    { EACH_SYLLABLE(b, s, e) for (int i = s; i < e; i++) if (b->v[i].changed) { b->v[i].cat = U_VPRE; break; } }
    #undef REMEMBER
    RUN(forms, true, SEES_ZWJ);
    for (int s = 0; s < b->n;) {
        int e = s; while (e < b->n && b->v[e].syl == b->v[s].syl) e++;
        if (b->v[s].pos == BROKEN && circle) {
            int p = b->v[s].cat == U_R ? s + 1 : s;
            open_gap(b, p, 1); e++; b->v[p] = b->v[p + 1 < e ? p + 1 : p - 1]; b->v[p].ligated = false; b->v[p].piece = 0; set_char(b, &b->v[p], 0x25cc); b->v[p].cat = U_B;
        }
        s = e;
    }
    { EACH_SYLLABLE(b, s, e) universal_order(b, s, e); }
    RUN(joined, false, 0);
    RUN(last, false, 0);
    if (script != SC_TIBT) { EACH_SYLLABLE(b, s, e) { int first_at = b->v[s].at; for (int i = s; i < e; i++) if (b->v[i].at < first_at) first_at = b->v[i].at; for (int i = s; i < e; i++) b->v[i].at = first_at; } } // the caret does not stop inside
    free(at); free(kind);
}
