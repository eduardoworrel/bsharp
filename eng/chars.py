#!/usr/bin/env python3
"""Writes runtime/gfx/chars.h: what drawing text needs to know about each character. Uses the Unicode data that comes with Perl."""
import os, subprocess, unicodedata

def prop(name):
    code = 'use Unicode::UCD "prop_invmap"; my ($l,$m)=prop_invmap($ARGV[0]); print join("\n", map { "$$l[$_] $$m[$_]" } 0..$#$l)'
    out = {}
    rows = [r.partition(' ') for r in subprocess.run(['perl', '-e', code, name], capture_output=True, text=True, check=True).stdout.split('\n')]
    vals = [None] * 0x110000
    for i, (start, _, v) in enumerate(rows):
        end = int(rows[i + 1][0]) if i + 1 < len(rows) else 0x110000
        for c in range(int(start), min(end, 0x110000)): vals[c] = v
    return vals

BIDI = 'L R AL EN ES ET AN CS NSM BN B S WS ON LRE LRO RLE RLO PDF LRI RLI FSI PDI'.split()
JOIN = 'U C D R L T'.split()
SYLLABIC = {'Consonant': 'C', 'Consonant_Dead': 'C', 'Consonant_Placeholder': 'PLACE', 'Vowel_Independent': 'V', 'Vowel': 'V', 'Nukta': 'N', 'Virama': 'H', 'Invisible_Stacker': 'H',
            'Vowel_Dependent': 'M', 'Pure_Killer': 'M', 'Bindu': 'SM', 'Visarga': 'SM', 'Syllable_Modifier': 'SM', 'Tone_Mark': 'SM', 'Gemination_Mark': 'SM', 'Cantillation_Mark': 'A',
            'Joiner': 'ZWJ', 'Non_Joiner': 'ZWNJ', 'Consonant_Preceding_Repha': 'REPHA', 'Consonant_Prefixed': 'CS', 'Consonant_With_Stacker': 'CS', 'Consonant_Medial': 'CM', 'Avagraha': 'SYM', 'Number': 'PLACE'}
SYLS = 'X C V N H M SM A ZWJ ZWNJ REPHA CS CM SYM PLACE'.split()
PLACES = 'NONE LEFT TOP BOTTOM RIGHT'.split()
SCRIPTS = {'Common': 0, 'Inherited': 0, 'Unknown': 0, 'Latin': 1, 'Arabic': 2, 'Hebrew': 3, 'Syriac': 4, 'Nko': 5, 'Thaana': 6, 'Mongolian': 7, 'Devanagari': 8, 'Bengali': 9, 'Gurmukhi': 10, 'Gujarati': 11, 'Oriya': 12, 'Tamil': 13,
           'Telugu': 14, 'Kannada': 15, 'Malayalam': 16, 'Sinhala': 17, 'Thai': 18, 'Lao': 19, 'Tibetan': 20, 'Myanmar': 21, 'Khmer': 22, 'Greek': 23, 'Cyrillic': 24, 'Han': 25, 'Hiragana': 26, 'Katakana': 26, 'Hangul': 27}
TAGS = ['DFLT', 'latn', 'arab', 'hebr', 'syrc', 'nko ', 'thaa', 'mong', 'dev2', 'bng2', 'gur2', 'gjr2', 'ory2', 'tml2', 'tel2', 'knd2', 'mlm2', 'sinh', 'thai', 'lao ', 'tibt', 'mym2', 'khmr', 'grek', 'cyrl', 'hani', 'kana', 'hang']
OTHER = 28

def place(p):
    if 'Left' in p: return 1
    if p.startswith('Top'): return 2
    if p.startswith('Bottom'): return 3
    return 4 if p == 'Right' else 0

def main():
    short = {'Left_To_Right': 'L', 'Right_To_Left': 'R', 'Arabic_Letter': 'AL', 'European_Number': 'EN'}
    bc, jt, insc, inpc, emoji, script = map(prop, ['Bidi_Class', 'Joining_Type', 'InSC', 'InPC', 'Emoji_Presentation', 'Script'])
    names = {'Non_Joining': 'U', 'Join_Causing': 'C', 'Dual_Joining': 'D', 'Right_Joining': 'R', 'Left_Joining': 'L', 'Transparent': 'T'}
    # Marks on the same letter are put in this order, which is not quite the canonical one: it is what fonts expect.
    order = {10: 22, 11: 15, 12: 16, 13: 17, 14: 23, 15: 18, 16: 19, 17: 20, 18: 21, 19: 14, 20: 24, 21: 12, 22: 25, 23: 13, 24: 10, 25: 11,
             27: 28, 28: 29, 29: 30, 30: 31, 31: 32, 32: 33, 33: 27, 84: 0, 91: 0, 103: 3, 130: 132, 132: 131}
    records, index, ranges, last = [], {}, [], None
    for c in range(0x110000):
        cat = unicodedata.category(chr(c))
        ignorable = c in (0xad, 0x34f, 0x61c, 0x3164) or 0x200b <= c <= 0x200f or 0x202a <= c <= 0x202e or 0x2060 <= c <= 0x206f or c in (0x17b4, 0x17b5) or 0x180b <= c <= 0x180f or 0xfff0 <= c <= 0xfff8 or 0xfe00 <= c <= 0xfe0f or c == 0xfeff or 0xe0000 <= c <= 0xe0fff
        flags = (1 if cat[0] == 'M' else 0) | (2 if emoji[c] in ('Y', 'Yes') else 0) | (4 if ignorable else 0)
        kind = SYLLABIC.get(insc[c], 'X')
        if kind in ('SM', 'A') and cat[0] != 'M' and cat != 'Lm': kind = 'PLACE'  # a sign that stands by itself
        r = (BIDI.index(short.get(bc[c], bc[c])), JOIN.index(names.get(jt[c], jt[c])), SYLS.index(kind), place(inpc[c]), SCRIPTS.get(script[c], OTHER), flags, 127 if c == 0xf39 else order.get(unicodedata.combining(chr(c)), unicodedata.combining(chr(c))))
        if r != last:
            if r not in index: index[r] = len(records); records.append(r)
            ranges.append((c, index[r])); last = r
    pairs = []
    for c in range(0x110000):
        d = unicodedata.decomposition(chr(c))
        if d and d[0] != '<' and len(d.split()) == 2:
            a, b = (int(x, 16) for x in d.split())
            pairs.append((a, b, c, unicodedata.normalize('NFC', chr(a) + chr(b)) == chr(c)))
    mirror = [(c, int(v)) for c, v in enumerate(prop('Bidi_Mirroring_Glyph')) if v and v.isdigit()]
    kinds = prop('Bidi_Paired_Bracket_Type')
    mirror = [(c, m, 1 if kinds[c].startswith('O') else 2 if kinds[c].startswith('C') else 0) for c, m in mirror]
    for c, v in enumerate(prop('Bidi_Paired_Bracket')):  # brackets whose pair is not their mirror image
        if v and v.isdigit(): assert dict((a, b) for a, b, _ in mirror).get(c) == int(v), hex(c)

    def rows(items, per=12): return '\n'.join('    ' + ' '.join(i + ',' for i in items[k:k + per]) for k in range(0, len(items), per))
    lines = ['// Written by eng/chars.py. Do not edit.',
             'enum { ' + ', '.join('BC_' + b for b in BIDI) + ' };', 'enum { ' + ', '.join('JT_' + j for j in JOIN) + ' };', 'enum { ' + ', '.join('SY_' + s for s in SYLS) + ' };',
             'enum { ' + ', '.join('PLACE_' + p for p in PLACES) + ' };', 'enum { CH_MARK = 1, CH_EMOJI = 2, CH_HIDDEN = 4 };',
             'enum { SC_COMMON, SC_LATN, SC_ARAB, SC_HEBR, SC_SYRC, SC_NKO, SC_THAA, SC_MONG, SC_DEVA, SC_BENG, SC_GURU, SC_GUJR, SC_ORYA, SC_TAML, SC_TELU, SC_KNDA, SC_MLYM, SC_SINH, SC_TIBT = 20, SC_MYMR, SC_KHMR };',
             'static const uint32_t s_script_tags[] = {', rows([str(int.from_bytes(t.encode(), 'big')) + 'u' for t in TAGS + ['DFLT']]), '};',
             'typedef struct { uint8_t bidi, joining, syllabic, place, script, flags, order; } char_info;',
             'static const char_info s_char_infos[] = {', rows(['{%s}' % ','.join(map(str, r)) for r in records]), '};',
             '// The first character of each stretch, and its information in the low 11 bits.',
             'static const uint32_t s_char_ranges[] = {', rows([hex(c << 11 | i) for c, i in ranges]), '};',
             '// Characters made of two others: first, second, whole, and whether the pair becomes the whole.',
             'static const uint32_t s_char_pairs[][3] = {', rows(['{%#x,%#x,%#x}' % (a, b, c | (0x80000000 if ok else 0)) for a, b, c, ok in sorted(pairs)], 6), '};',
             '// Mirror images; the high bits say whether it opens (1) or closes (2) a pair.',
             'static const uint32_t s_char_mirrors[][2] = {', rows(['{%#x,%#x}' % (c, m | k << 24) for c, m, k in mirror]), '};', '']
    assert len(records) < 2048
    print(len(records), len(ranges), len(pairs), len(mirror))
    out = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'runtime', 'gfx', 'chars.h') if os.path.basename(os.path.dirname(os.path.abspath(__file__))) == 'eng' else 'chars.h'
    os.makedirs(os.path.dirname(out) or '.', exist_ok=True)
    open(out, 'w').write('\n'.join(lines))
main()
