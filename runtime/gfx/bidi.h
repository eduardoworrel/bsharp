// The order of characters on a line that mixes directions: the Unicode Bidirectional Algorithm (UAX #9).
#include "chars.h"

static const char_info* char_of(uint32_t c) {
    uint32_t lo = 0, hi = sizeof s_char_ranges / sizeof *s_char_ranges;
    if (c > 0x10ffff) c = 0x10ffff;
    while (hi - lo > 1) { uint32_t mid = (lo + hi) / 2; if (s_char_ranges[mid] >> 11 <= c) lo = mid; else hi = mid; }
    return &s_char_infos[s_char_ranges[lo] & 2047];
}
static uint32_t mirror_of(uint32_t c) { // with the kind of bracket in the high bits; 0: none
    uint32_t lo = 0, hi = sizeof s_char_mirrors / sizeof *s_char_mirrors;
    while (lo < hi) { uint32_t mid = (lo + hi) / 2, k = s_char_mirrors[mid][0]; if (k == c) return s_char_mirrors[mid][1]; if (k < c) lo = mid + 1; else hi = mid; }
    return 0;
}

#define IS(c, set) ((1u << (c)) & (set))
enum {
    B_ISOLATE = 1u << BC_LRI | 1u << BC_RLI | 1u << BC_FSI,
    B_GONE = 1u << BC_LRE | 1u << BC_LRO | 1u << BC_RLE | 1u << BC_RLO | 1u << BC_PDF | 1u << BC_BN,
    B_NEUTRAL = 1u << BC_B | 1u << BC_S | 1u << BC_WS | 1u << BC_ON | B_ISOLATE | 1u << BC_PDI,
    B_RIGHT = 1u << BC_R | 1u << BC_EN | 1u << BC_AN,
    B_BRACKETS = 63,
};

// The first strong direction from `i` to the end or the matching PDI: 0, 1 or -1.
static int first_strong(const uint8_t* cls, int i, int n, bool isolate) {
    for (int depth = 0; i < n; i++) {
        if (IS(cls[i], B_ISOLATE)) depth++;
        else if (cls[i] == BC_PDI) { if (depth) depth--; else if (isolate) return -1; }
        else if (!depth) { if (cls[i] == BC_L) return 0; if (cls[i] == BC_R || cls[i] == BC_AL) return 1; }
    }
    return -1;
}

// Rules W1 to N2 over one sequence: `at` lists its `m` characters.
static void bidi_sequence(const uint32_t* text, uint8_t* cls, uint8_t* level, const int* at, int m, int sos, int eos) {
    int own = level[at[0]], e = own & 1 ? BC_R : BC_L;
    int before = sos, strong = sos;
    for (int k = 0; k < m; k++) { // W1, W2, W3
        uint8_t* c = &cls[at[k]];
        if (*c == BC_NSM) *c = (uint8_t)(IS(before, B_ISOLATE | 1u << BC_PDI) ? BC_ON : before);
        before = *c;
        if (*c == BC_L || *c == BC_R || *c == BC_AL) strong = *c;
        else if (*c == BC_EN && strong == BC_AL) *c = BC_AN;
    }
    for (int k = 0; k < m; k++) if (cls[at[k]] == BC_AL) cls[at[k]] = BC_R;
    for (int k = 1; k + 1 < m; k++) { // W4
        uint8_t* c = &cls[at[k]]; int a = cls[at[k - 1]], b = cls[at[k + 1]];
        if (a == b && ((a == BC_EN && (*c == BC_ES || *c == BC_CS)) || (a == BC_AN && *c == BC_CS))) *c = (uint8_t)a;
    }
    for (int k = 0; k < m;) { // W5
        if (cls[at[k]] != BC_ET) { k++; continue; }
        int end = k; while (end < m && cls[at[end]] == BC_ET) end++;
        bool number = (k && cls[at[k - 1]] == BC_EN) || (end < m && cls[at[end]] == BC_EN);
        for (; k < end; k++) cls[at[k]] = number ? BC_EN : BC_ON;
    }
    strong = sos;
    for (int k = 0; k < m; k++) { // W6, W7
        uint8_t* c = &cls[at[k]];
        if (*c == BC_ES || *c == BC_CS || *c == BC_ET) *c = BC_ON;
        if (*c == BC_L || *c == BC_R) strong = *c;
        else if (*c == BC_EN && strong == BC_L) *c = BC_L;
    }
    struct { uint32_t c; int k; } open[B_BRACKETS]; int opens = 0, pairs = 0;
    int (*pair)[2] = 0;
    for (int k = 0; k < m; k++) { // N0: brackets take a direction together
        if (cls[at[k]] != BC_ON) continue;
        uint32_t c = text[at[k]], mir = mirror_of(c), kind = mir >> 24;
        // Two shapes of angle bracket are the same character.
        #define SAME(x) ((x) == 0x2329 ? 0x3008u : (x) == 0x232a ? 0x3009u : (x))
        if (kind == 1) { if (opens == B_BRACKETS) break; open[opens].c = SAME(mir & 0xffffff); open[opens++].k = k; }
        else if (kind == 2) for (int o = opens - 1; o >= 0; o--) if (open[o].c == SAME(c)) {
            if (!(pairs & 15)) pair = realloc(pair, (size_t)(pairs + 16) * sizeof *pair);
            // Kept in the order of the opening ones.
            int p = pairs++; while (p && pair[p - 1][0] > open[o].k) { pair[p][0] = pair[p - 1][0]; pair[p][1] = pair[p - 1][1]; p--; }
            pair[p][0] = open[o].k; pair[p][1] = k; opens = o; break;
        }
    }
    for (int p = 0; p < pairs; p++) {
        int a = pair[p][0], b = pair[p][1], found = -1;
        for (int k = a + 1; k < b; k++) {
            int c = cls[at[k]], d = c == BC_L ? BC_L : IS(c, B_RIGHT) ? BC_R : -1;
            if (d < 0) continue;
            found = d; if (d == e) break;
        }
        if (found < 0) continue;
        if (found != e) { // the other direction only when the text before goes that way too
            int d = sos;
            for (int k = a - 1; k >= 0; k--) { int c = cls[at[k]]; if (c == BC_L) { d = BC_L; break; } if (IS(c, B_RIGHT)) { d = BC_R; break; } }
            if (d != found) found = e;
        }
        cls[at[a]] = cls[at[b]] = (uint8_t)found;
        for (int s = 0; s < 2; s++) for (int k = (s ? b : a) + 1; k < m && char_of(text[at[k]])->bidi == BC_NSM; k++) cls[at[k]] = (uint8_t)found;
    }
    free(pair);
    for (int k = 0; k < m;) { // N1, N2
        if (!IS(cls[at[k]], B_NEUTRAL)) { k++; continue; }
        int end = k; while (end < m && IS(cls[at[end]], B_NEUTRAL)) end++;
        int a = k ? (cls[at[k - 1]] == BC_L ? BC_L : BC_R) : sos, b = end < m ? (cls[at[end]] == BC_L ? BC_L : BC_R) : eos;
        if (a == BC_AL) a = BC_R;
        for (; k < end; k++) cls[at[k]] = (uint8_t)(a == b ? a : e);
    }
    for (int k = 0; k < m; k++) { // I1, I2
        int c = cls[at[k]], l = level[at[k]];
        level[at[k]] = (uint8_t)(l & 1 ? l + (c != BC_R) : l + (c == BC_R ? 1 : c == BC_L ? 0 : 2));
    }
}

/// Finds the level of each character of a line: odd ones go from right to left. `base` is 0, 1, or -1 to use the first
/// strong character. Returns the level of the line.
static int bidi_levels(const uint32_t* text, int n, int base, uint8_t* level) {
    uint8_t* cls = malloc((size_t)n * 2 + 1); uint8_t* first = cls + n;
    for (int i = 0; i < n; i++) cls[i] = first[i] = char_of(text[i])->bidi;
    if (base < 0) base = first_strong(cls, 0, n, false) == 1;
    // X1 to X8: levels from the characters that ask for a direction.
    enum { DEPTH = 125 };
    struct { uint8_t level; int8_t force; bool isolate; } st[DEPTH + 2] = { { (uint8_t)base, -1, false } };
    int top = 0, over_isolate = 0, over_embed = 0, isolates = 0;
    int* match = malloc((size_t)(n + 1) * sizeof *match * 2); int* line = match + n + 1; // match: the PDI of each isolate, and back
    for (int i = 0; i < n; i++) match[i] = -1;
    int isolate_at[DEPTH + 2];
    for (int i = 0; i < n; i++) {
        int c = cls[i];
        level[i] = st[top].level;
        if (c == BC_LRE || c == BC_RLE || c == BC_LRO || c == BC_RLO || IS(c, B_ISOLATE)) {
            bool isolate = IS(c, B_ISOLATE) != 0;
            bool right = c == BC_RLE || c == BC_RLO || c == BC_RLI || (c == BC_FSI && first_strong(first, i + 1, n, true) == 1);
            if (isolate && st[top].force >= 0) cls[i] = (uint8_t)st[top].force;
            int next = right ? (st[top].level + 1) | 1 : (st[top].level + 2) & ~1;
            if (next <= DEPTH && !over_isolate && !over_embed) {
                top++; st[top].level = (uint8_t)next; st[top].isolate = isolate;
                st[top].force = c == BC_RLO ? BC_R : c == BC_LRO ? BC_L : -1;
                if (isolate) { isolates++; isolate_at[top] = i; }
            } else if (isolate) over_isolate++;
            else if (!over_isolate) over_embed++;
        } else if (c == BC_PDI) {
            if (over_isolate) over_isolate--;
            else if (isolates) {
                over_embed = 0;
                while (!st[top].isolate) top--;
                match[isolate_at[top]] = i; match[i] = isolate_at[top];
                top--; isolates--;
            }
            level[i] = st[top].level;
            if (st[top].force >= 0) cls[i] = (uint8_t)st[top].force;
        } else if (c == BC_PDF) {
            if (!over_isolate) { if (over_embed) over_embed--; else if (!st[top].isolate && top) top--; }
        } else if (c == BC_B) { level[i] = (uint8_t)base; }
        else if (c != BC_BN && st[top].force >= 0) cls[i] = (uint8_t)st[top].force;
    }
    // X10: sequences of runs with the same level, going on after an isolate where it ends.
    uint8_t* was = malloc((size_t)n + 1); memcpy(was, level, (size_t)n); // solving a sequence raises its levels
    for (int i = 0, last = -1; i < n; i++) { // `i` begins a run when its neighbour before has another level
        if (IS(first[i], B_GONE)) continue;
        bool begins = last < 0 || was[last] != was[i];
        int before = last; last = i;
        if (!begins || (first[i] == BC_PDI && match[i] >= 0)) continue;
        int m = 0, own = was[i], end = i, k = i;
        for (;;) {
            for (; k < n; k++) { if (IS(first[k], B_GONE)) continue; if (was[k] != own) break; line[m++] = k; end = k; }
            if (IS(first[end], B_ISOLATE) && match[end] >= 0) { k = match[end]; continue; }
            break;
        }
        int a = before < 0 ? base : was[before], b = base;
        if (!IS(first[end], B_ISOLATE)) for (k = end + 1; k < n; k++) if (!IS(first[k], B_GONE)) { b = was[k]; break; }
        if (own > a) a = own;
        if (own > b) b = own;
        bidi_sequence(text, cls, level, line, m, a & 1 ? BC_R : BC_L, b & 1 ? BC_R : BC_L);
    }
    free(was);
    for (int i = 0; i < n; i++) if (IS(first[i], B_GONE)) level[i] = i ? level[i - 1] : (uint8_t)base;
    for (int i = n - 1, end = 1; i >= 0; i--) { // L1: spaces at the end and before separators
        if (first[i] == BC_S || first[i] == BC_B) { level[i] = (uint8_t)base; end = 1; }
        else if (first[i] == BC_WS || IS(first[i], B_ISOLATE | 1u << BC_PDI | B_GONE)) { if (end) level[i] = (uint8_t)base; }
        else end = 0;
    }
    free(match); free(cls);
    return base;
}
