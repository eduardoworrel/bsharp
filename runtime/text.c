// Text segmentation and column width, for terminals and text editing.
#include "bsrt.h"
#include "unicode_width.h"

static bool within(uint32_t c, const uint32_t (*t)[2], int n) {
    int lo = 0, hi = n - 1;
    while (lo <= hi) {
        int mid = (lo + hi) / 2;
        if (c < t[mid][0]) hi = mid - 1; else if (c > t[mid][1]) lo = mid + 1; else return true;
    }
    return false;
}
#define WITHIN(c, t) within(c, t, (int)(sizeof t / sizeof *t))

int32_t bs_text_char_width(uint32_t c) {
    if (c < 0x20 || (c >= 0x7f && c < 0xa0)) return 0;
    if (c < 0x300) return 1;
    return WITHIN(c, s_zero_width) ? 0 : WITHIN(c, s_wide) ? 2 : 1;
}

#include "graphemes.inc"
static int kind_of(uint32_t c) {
    int lo = 0, hi = (int)(sizeof s_graphemes / sizeof *s_graphemes) - 1;
    while (lo < hi) { int mid = (lo + hi + 1) / 2; if (s_graphemes[mid] >> 8 <= c) lo = mid; else hi = mid - 1; }
    int k = (int)(s_graphemes[lo] & 0xff);
    return k == G_LV && c >= 0xac00 && (c - 0xac00) % 28 != 0 ? G_LVT : k;
}

// End of the character the reader sees at `at` (one extended grapheme cluster of UAX #29), and the columns it takes.
int32_t bs_text_cluster(bs_str s, int32_t at, int32_t* width) {
    if (at < 0 || at >= s.len) { *width = 0; return s.len; }
    // Two letters of ASCII in a row are always apart.
    if ((uint8_t)s.p[at] >= 0x20 && (uint8_t)s.p[at] < 0x7f && (at + 1 == s.len || (uint8_t)s.p[at + 1] < 0x80)) { *width = 1; return at + 1; }
    uint32_t c;
    int32_t i = bs_string_decode(s, at, &c), next;
    int w = bs_text_char_width(c), before = kind_of(c);
    bool flag = before == G_REGIONAL;           // an odd number of regional letters so far
    bool picture = before == G_PICTURE;         // a picture, perhaps with marks, so far
    bool joins = false;                         // that picture has a joiner right after
    int indic = before == G_CONSONANT ? 1 : 0;  // 1 after a consonant and marks, 2 once one of them links
    for (; i < s.len; i = next) {
        next = bs_string_decode(s, i, &c);
        int k = kind_of(c);
        if (before == G_CR) { if (k != G_LF) break; }
        else if (before == G_LF || before == G_CONTROL || k == G_CONTROL || k == G_CR || k == G_LF) break;
        else if (k == G_EXTEND || k == G_ZWJ || k == G_LINKER || k == G_SPACING || before == G_PREPEND) { }
        else if (before == G_L && (k == G_L || k == G_V || k == G_LV || k == G_LVT)) { }
        else if ((before == G_LV || before == G_V) && (k == G_V || k == G_T)) { }
        else if ((before == G_LVT || before == G_T) && k == G_T) { }
        else if (k == G_CONSONANT && indic == 2) { }
        else if (k == G_PICTURE && joins) { }
        else if (k == G_REGIONAL && flag) w = 2;
        else break;

        if (w == 0) w = bs_text_char_width(c);
        if (c == 0xfe0f && picture) w = 2;
        if (k == G_SPACING && bs_text_char_width(c)) w = 2; // a mark with room of its own, as in Devanagari
        flag = k == G_REGIONAL && !flag;
        joins = picture && k == G_ZWJ;
        picture = k == G_PICTURE || (picture && (k == G_EXTEND || k == G_ZWJ));
        if (k == G_CONSONANT) indic = 1;
        else if (k == G_LINKER) indic = indic ? 2 : 0;
        else if (k != G_EXTEND && k != G_ZWJ) indic = 0;
        before = k;
    }
    *width = w;
    return i;
}

int32_t bs_text_width(bs_str s) {
    int32_t total = 0, w;
    for (int32_t i = 0; i < s.len;) {
        if ((uint8_t)s.p[i] >= 0x20 && (uint8_t)s.p[i] < 0x7f && (i + 1 == s.len || (uint8_t)s.p[i + 1] < 0x80)) { total++; i++; continue; }
        i = bs_text_cluster(s, i, &w);
        total += w;
    }
    return total;
}
