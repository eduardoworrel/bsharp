// The syllables of Khmer, Burmese and Tibetan: signs written before the letter they follow in speech, letters under others, and the
// dotted circle under signs with no letter. Included by shape.h.

// Kinds that these scripts have besides those of chars.h.
enum { SY_RA = SY_PLACE + 1, SY_ABOVE, SY_BELOW, SY_BEFORE, SY_AFTER, SY_ROBAT, SY_SIGN, SY_LAST, SY_ASAT, SY_YA, SY_MRA, SY_WA, SY_HA, SY_LA, SY_TONE, SY_VS };
static int sign_place(const char_info* k) { return k->place == PLACE_LEFT ? SY_BEFORE : k->place == PLACE_TOP ? SY_ABOVE : k->place == PLACE_BOTTOM ? SY_BELOW : SY_AFTER; }

static int khmer_kind(uint32_t c) {
    const char_info* k = char_of(c);
    switch (c) {
        case 0x179a: return SY_RA;
        case 0x17c9: case 0x17ca: case 0x17cc: return SY_ROBAT;
        case 0x17c6: case 0x17cb: case 0x17cd: case 0x17ce: case 0x17cf: case 0x17d0: case 0x17d1: return SY_SIGN;
        case 0x17c7: case 0x17c8: case 0x17d3: case 0x17dd: return SY_LAST;
        case 0x17d2: return SY_H;
        case 0x17be: return SY_ABOVE;
        case 0x17bf: case 0x17c0: case 0x17c4: case 0x17c5: return SY_AFTER;
        case 0x17d9: case 0x25cc: return SY_PLACE;
    }
    return k->syllabic == SY_M ? sign_place(k) : k->syllabic;
}
static int burmese_kind(uint32_t c) {
    const char_info* k = char_of(c);
    switch (c) {
        case 0x1004: case 0x101b: case 0x105a: return SY_RA;
        case 0x1032: case 0x1036: return SY_A;
        case 0x1037: case 0xaa7c: case 0xaa7d: return SY_N;
        case 0x1039: return SY_H;
        case 0x103a: return SY_ASAT;
        case 0x109c: return SY_SM;
        case 0x103b: case 0x105e: case 0x105f: return SY_YA;
        case 0x103c: return SY_MRA;
        case 0x103d: case 0x1082: return SY_WA;
        case 0x103e: return SY_HA;
        case 0x1060: return SY_LA;
        case 0x1063: case 0x1064: case 0xaa7b: return SY_TONE;
        case 0x104a: case 0x25cc: return SY_PLACE;
    }
    if (c >= 0x1069 && c <= 0x106d) return SY_TONE;
    if (c >= 0xfe00 && c <= 0xfe0f) return SY_VS;
    return k->syllabic == SY_M ? sign_place(k) : k->syllabic;
}

// Where the syllable at `i` ends. `broken`: signs with no letter to stand on.
#define AKIN(j, x) ((j) < n && v[j].cat == (x))
#define LETTER(j) (AKIN(j, SY_C) || AKIN(j, SY_RA) || AKIN(j, SY_V))
static int khmer_signs(const letter* v, int n, int i) { for (;;) { int j = i; while (JOINER(j)) j++; if (!AKIN(j, SY_SIGN)) return i; i = j + 1; } }
static int khmer_end(const letters* b, int i, bool* broken) {
    const letter* v = b->v; int n = b->n, s = i;
    *broken = !LETTER(i) && !AKIN(i, SY_PLACE);
    if (!*broken) { i++; if (AKIN(i, SY_ROBAT)) i++; else if (JOINER(i) && AKIN(i + 1, SY_ROBAT)) i += 2; }
    if (AKIN(i, SY_ROBAT)) i++;
    while (AKIN(i, SY_H) && LETTER(i + 1)) { i += 2; if (AKIN(i, SY_ROBAT)) i++; else if (JOINER(i) && AKIN(i + 1, SY_ROBAT)) i += 2; }
    if (AKIN(i, SY_H)) return i + 1;
    i = khmer_signs(v, n, i); if (AKIN(i, SY_BEFORE)) i++;
    i = khmer_signs(v, n, i); if (AKIN(i, SY_BELOW)) i++;
    i = khmer_signs(v, n, i); if (AKIN(i, SY_ABOVE)) i++; else if (JOINER(i) && AKIN(i + 1, SY_ABOVE)) i += 2;
    i = khmer_signs(v, n, i); if (AKIN(i, SY_AFTER)) i++;
    i = khmer_signs(v, n, i);
    if (AKIN(i, SY_H) && LETTER(i + 1)) i += 2;
    while (AKIN(i, SY_LAST)) i++;
    if (i == s) { *broken = false; return s + 1; }
    return i;
}
static int burmese_end(const letters* b, int i, bool* broken) {
    const letter* v = b->v; int n = b->n, s = i;
    *broken = false;
    if (JOINER(i)) return i + 1;
    bool kinzi = AKIN(i, SY_RA) && AKIN(i + 1, SY_ASAT) && AKIN(i + 2, SY_H);
    if (kinzi) i += 3; else if (AKIN(i, SY_CS) && (LETTER(i + 1) || AKIN(i + 1, SY_PLACE))) i++;
    if (LETTER(i) || AKIN(i, SY_PLACE)) i++; else *broken = true;
    if (AKIN(i, SY_VS)) i++;
    while (AKIN(i, SY_H) && LETTER(i + 1)) { i += 2; if (AKIN(i, SY_VS)) i++; }
    if (AKIN(i, SY_H)) return i + 1;
    while (AKIN(i, SY_ASAT)) i++;
    if (AKIN(i, SY_YA)) i++;
    if (AKIN(i, SY_ASAT)) i++;
    if (AKIN(i, SY_MRA)) i++;
    if (AKIN(i, SY_WA) || AKIN(i, SY_HA) || AKIN(i, SY_LA)) {
        if (AKIN(i, SY_WA)) i++;
        if (AKIN(i, SY_HA)) i++;
        if (AKIN(i, SY_LA)) i++;
        if (AKIN(i, SY_ASAT)) i++;
    }
    while (AKIN(i, SY_BEFORE)) { i++; if (AKIN(i, SY_VS)) i++; }
    for (bool after = false;; after = true) {
        if (after) { if (!AKIN(i, SY_AFTER)) break; i++; if (AKIN(i, SY_HA)) i++; if (AKIN(i, SY_LA)) i++; while (AKIN(i, SY_ASAT)) i++; }
        while (AKIN(i, SY_ABOVE)) i++;
        if (!after) while (AKIN(i, SY_BELOW)) i++;
        while (AKIN(i, SY_A)) i++;
        if (AKIN(i, SY_N)) { i++; if (AKIN(i, SY_ASAT)) i++; }
    }
    while (AKIN(i, SY_TONE)) { i++; while (AKIN(i, SY_A)) i++; if (AKIN(i, SY_N)) i++; if (AKIN(i, SY_ASAT)) i++; }
    while (AKIN(i, SY_SM)) i++;
    if (JOINER(i)) i++;
    if (i == s) { *broken = false; return s + 1; }
    return i;
}
// Signs of Tibetan stand in this order: letters below, vowels, what stands above the vowels, and the rest.
static int tibetan_rank(uint32_t c) {
    if (c == 0xf39 || c == 0xf71 || (c >= 0xf8d && c <= 0xfbc)) return 1;
    if (c == 0xf3f) return 2;
    if (c == 0xf74 || c == 0xf77 || c == 0xf79) return 3;
    if (c == 0xf72 || (c >= 0xf7a && c <= 0xf7d) || c == 0xf80 || c == 0xf84) return 4;
    if (c == 0xf18 || c == 0xf19) return 5;
    if (c == 0xf3e) return 6;
    if (c == 0xf7e || c == 0xf82 || c == 0xf83 || c == 0xf86 || c == 0xf87) return 7;
    return c == 0xf35 || c == 0xf37 ? 8 : 0;
}
static int tibetan_end(const letters* b, int i, bool* broken) {
    int n = b->n, rank = tibetan_rank(b->v[i].c);
    *broken = rank > 0;
    for (i++; i < n && char_of(b->v[i].c)->flags & CH_MARK && b->v[i].c != 0xf7f; i++) { int r = tibetan_rank(b->v[i].c); if (r && r < rank) break; rank = r; }
    return i;
}

static void split_syllables(letters* b, int script) {
    uint8_t number = 0; uint32_t circle = glyph_of(b->f, 0x25cc);
    for (int i = 0; i < b->n; i++) b->v[i].cat = (uint8_t)(script == SC_KHMR ? khmer_kind(b->v[i].c) : script == SC_MYMR ? burmese_kind(b->v[i].c) : b->v[i].cat);
    for (int i = 0; i < b->n;) {
        bool broken; int end = (script == SC_KHMR ? khmer_end : script == SC_MYMR ? burmese_end : tibetan_end)(b, i, &broken);
        number = (uint8_t)(number % 254 + 1);
        if (broken && circle) { open_gap(b, i, 1); b->v[i] = b->v[i + 1]; b->v[i].mask = M_ALL; set_char(b, &b->v[i], 0x25cc); b->v[i].cat = SY_PLACE; end++; }
        for (; i < end; i++) b->v[i].syl = number;
    }
}
static void khmer_order(letters* b, int start, int end) {
    letter* v = b->v; int under = 0;
    for (int i = start + 1; i < end; i++) v[i].mask |= M_BLWF | M_ABVF | M_PSTF;
    for (int i = start + 1; i < end; i++) {
        if (v[i].cat == SY_H && under <= 2 && i + 1 < end) {
            under++;
            if (v[i + 1].cat != SY_RA) continue;
            v[i].mask |= M_PREF; v[i + 1].mask |= M_PREF; // the letter ro under another is written before it
            letter h = v[i], ro = v[i + 1];
            memmove(v + start + 2, v + start, (size_t)(i - start) * sizeof h); v[start] = h; v[start + 1] = ro;
            for (int j = i + 2; j < end; j++) v[j].mask |= M_HALF; // cfar
            under = 3;
        }
        else if (v[i].cat == SY_BEFORE) rotate_left(v, i, start);
    }
}
static void burmese_order(letters* b, int start, int end) {
    letter* v = b->v; int limit = start, base = end;
    bool kinzi = start + 3 <= end && v[start].cat == SY_RA && v[start + 1].cat == SY_ASAT && v[start + 2].cat == SY_H;
    if (kinzi) { limit += 3; base = start; }
    else base = limit;
    for (int i = limit; i < end; i++) if (v[i].cat == SY_C || v[i].cat == SY_RA || v[i].cat == SY_V || v[i].cat == SY_CS || v[i].cat == SY_PLACE) { base = i; break; }
    int i = start, pos = P_AFTER_MAIN;
    for (; i < start + (kinzi ? 3 : 0); i++) v[i].pos = P_AFTER_MAIN;
    for (; i < base; i++) v[i].pos = P_PRE_C;
    if (i < end) v[i++].pos = P_BASE;
    for (; i < end; i++) {
        int c = v[i].cat;
        if (c == SY_MRA) v[i].pos = P_PRE_C;
        else if (c == SY_BEFORE) v[i].pos = P_PRE_M;
        else if (c == SY_VS) v[i].pos = v[i - 1].pos;
        else if (pos == P_BELOW && c == SY_A) v[i].pos = P_BEFORE_SUB;
        else { if (c == SY_BELOW) { if (pos == P_AFTER_MAIN) pos = P_BELOW; } else if (pos == P_BELOW) pos = P_AFTER_SUB; v[i].pos = (uint8_t)pos; }
    }
    for (int k = start + 1; k < end; k++) for (int j = k; j > start && v[j - 1].pos > v[j].pos; j--) { letter e = v[j]; v[j] = v[j - 1]; v[j - 1] = e; }
    int first = -1, last = -1;
    for (int k = start; k < end; k++) if (v[k].pos == P_PRE_M) { if (first < 0) first = k; last = k; }
    if (first < last) { // several signs on the left: the last one is the outermost
        for (int a = first, z = last; a < z; a++, z--) { letter e = v[a]; v[a] = v[z]; v[z] = e; }
        for (int k = first, j = first; j <= last; j++) if (v[j].cat == SY_BEFORE) { for (int a = k, z = j; a < z; a++, z--) { letter e = v[a]; v[a] = v[z]; v[z] = e; } k = j + 1; }
    }
}
#undef AKIN
#undef LETTER

static void southeast(letters* b, int script) {
    const font* f = b->f; uint32_t tag = s_script_tags[script];
    static const feature last[] = { { T4("pres"), 1 }, { T4("abvs"), 1 }, { T4("blws"), 1 }, { T4("psts"), 1 }, { T4("haln"), 1 }, { T4("rlig"), 1 }, { T4("calt"), 1 }, { T4("clig"), 1 }, { T4("rclt"), 1 }, { T4("liga"), 1 } };
    split_syllables(b, script);
    if (script == SC_KHMR) {
        EACH_SYLLABLE(b, s, e) { int k = b->v[s].cat; if (k == SY_C || k == SY_RA || k == SY_V || k == SY_PLACE) khmer_order(b, s, e); }
        static const feature basic[] = { { T4("ccmp"), 1 }, { T4("locl"), 1 }, { T4("pref"), M_PREF }, { T4("blwf"), M_BLWF }, { T4("abvf"), M_ABVF }, { T4("pstf"), M_PSTF }, { T4("cfar"), M_HALF } };
        RUN(basic, true, true);
        run_features(b, f->gsub, tag, false, last, 9, false, true); // without `liga`
    } else if (script == SC_MYMR) {
        RUN(s_first, true, false);
        EACH_SYLLABLE(b, s, e) burmese_order(b, s, e);
        static const feature basic[][1] = { { { T4("rphf"), 1 } }, { { T4("pref"), 1 } }, { { T4("blwf"), 1 } }, { { T4("pstf"), 1 } } };
        for (size_t i = 0; i < sizeof basic / sizeof *basic; i++) RUN(basic[i], true, true);
        RUN(last, false, true);
    } else {
        static const feature first[] = { { T4("locl"), 1 }, { T4("ccmp"), 1 }, { T4("nukt"), 1 }, { T4("akhn"), 1 } }, forms[] = { { T4("rkrf"), 1 }, { T4("abvf"), 1 }, { T4("blwf"), 1 }, { T4("half"), 1 }, { T4("pstf"), 1 }, { T4("vatu"), 1 }, { T4("cjct"), 1 } };
        RUN(first, true, false); RUN(forms, true, true);
        EACH_SYLLABLE(b, s, e) for (int i = s + 1; i < e; i++) if (b->v[i].c == 0xf3f && !b->v[i].ligated) rotate_left(b->v, i, s); // written on the left
        RUN(last, false, true);
    }
    EACH_SYLLABLE(b, s, e) if (script != SC_TIBT) { int at = b->v[s].at; for (int i = s; i < e; i++) if (b->v[i].at < at) at = b->v[i].at; for (int i = s; i < e; i++) b->v[i].at = at; } // the caret does not stop inside
}
