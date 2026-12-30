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

static bool pictographic(uint32_t c) { return (c >= 0x2190 && c <= 0x2bff) || (c >= 0x1f000 && c <= 0x1faff) || c == 0x3030 || c == 0x303d || c == 0xa9 || c == 0xae; }

// End of the character the reader sees at `at` (one grapheme cluster), and the columns it takes.
int32_t bs_text_cluster(bs_str s, int32_t at, int32_t* width) {
    if (at < 0 || at >= s.len) { *width = 0; return s.len; }
    uint32_t base, c;
    int32_t i = bs_string_decode(s, at, &base), next;
    int w = bs_text_char_width(base);
    if (base == '\r' && i < s.len && s.p[i] == '\n') { *width = 0; return i + 1; }
    if (base < 0x20) { *width = 0; return i; }
    if (base >= 0x1f1e6 && base <= 0x1f1ff && i < s.len) {
        next = bs_string_decode(s, i, &c);
        if (c >= 0x1f1e6 && c <= 0x1f1ff) { i = next; w = 2; }
    }
    while (i < s.len) {
        next = bs_string_decode(s, i, &c);
        if (c == 0x200d) {
            i = next;
            if (i < s.len && pictographic(base)) { next = bs_string_decode(s, i, &c); if (pictographic(c)) i = next; }
        }
        else if (c == 0xfe0f) { i = next; if (pictographic(base)) w = 2; }
        else if ((c >= 0x1f3fb && c <= 0x1f3ff && pictographic(base)) || (c >= 0x300 && WITHIN(c, s_zero_width) && c != 0x200b)) i = next;
        else if (c >= 0x900 && WITHIN(c, s_spacing_marks)) { i = next; w = 2; }
        else break;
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
