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
# The scripts that the universal rules of runtime/gfx/universal.h shape: first those whose letters join as in Arabic.
JOINED = 'Adlm Rohg Mand Mani Phag Phlp Sogd Ougr Chrs'.split()
UNIVERSAL = JOINED + ('Buhd Hano Tglg Tagb Limb Tale Bugi Khar Sylo Tfng Bali Cham Kali Lepc Rjng Saur Sund Egyp Java Kthi Mtei Lana Tavt Batk Brah Cakm Plrd Shrd Takr Dupl Gran Khoj Sind Mahj Modi Hmng Sidd Tirh '
    'Ahom Mult Bhks Marc Newa Gonm Soyo Zanb Dogr Gong Maka Medf Sogo Elym Hmnp Nand Wcho Diak Kits Yezi Cpmn Tnsa Toto Vith Kawi Nagm').split()
FIRST_UNIVERSAL = 29

USE = 'O B N GB SUB H HVM IS SK HN R CS ZWNJ WJ CGJ VS S FABV FBLW FPST FMABV FMBLW FMPST MPRE MABV MBLW MPST CMABV CMBLW VPRE VABV VBLW VPST VMPRE VMABV VMBLW VMPST SMABV SMBLW'.split()
# Where the engine differs from what the Unicode data say.
OVERRIDES = {**{c: 'VABV' for c in (0xf74, 0xf77, 0xf79)}, **{c: 'VBLW' for c in (0xf72, 0xf7a, 0xf7b, 0xf7c, 0xf7d, 0xf80, 0xf84)}, 0xf7f: 'B', 0xf18: 'VBLW', 0xf19: 'VBLW', 0xf3e: 'VPST', 0xf3f: 'VPRE', 0xf86: 'VMABV', 0xf87: 'VMABV', 0xf71: 'CMBLW', 0xf35: 'FMABV', 0xf37: 'FMABV',
             0xdca: 'HVM', 0x193a: 'VMABV', 0xaa29: 'VMABV', 0x10a0d: 'VMBLW', 0xa9be: 'MPST', 0x10a0c: 'VPST', 0x1a18: 'VABV', 0xaa36: 'MBLW', 0x10a38: 'CMBLW', 0xaa35: 'MABV', 0x11134: 'CMABV', 0x1e94a: 'CMBLW', 0x10d27: 'CMABV', 0x16f4f: 'CMBLW', 0x11302: 'VMABV', 0x11303: 'VMABV', 0x1bf2: 'CMBLW', 0x1bf3: 'CMBLW', 0x1b6c: 'SMBLW', **{c: 'SMABV' for c in (0x1b6b, *range(0x1b6d, 0x1b74))},
             **{c: 'VMABV' for c in (*range(0x1e944, 0x1e94a), 0x10d24, 0x10d25, 0x10d26)}, 0x111da: 'GB', 0x114c1: 'VMABV', **{c: 'VABV' for c in (0x1112a, 0x1112b, 0x11131, 0x11132)}, **{c: 'VBLW' for c in (0x11127, 0x11128, 0x11129, 0x1112d, 0x11130)}, **{c: 'VBLW' for c in range(0x16f51, 0x16f88)}, **{c: 'VMBLW' for c in range(0x16f8f, 0x16f93)}}
def universal(c, insc, inpc, cat):
    """The kind of a character in the syllables of the Universal Shaping Engine, from its syllabic category and place."""
    top, bottom = inpc.startswith('Top'), inpc.startswith('Bottom') or inpc == 'Overstruck'
    left = 'Left' in inpc
    if c in OVERRIDES: return OVERRIDES[c]
    if insc == 'Joiner': return 'CGJ'
    if insc == 'Non_Joiner': return 'ZWNJ'
    if 0xfe00 <= c <= 0xfe0f: return 'VS'
    if c == 0x1a60: return 'SK'
    if insc in ('Number', 'Consonant', 'Consonant_Head_Letter', 'Tone_Letter', 'Vowel_Independent') or (cat == 'Lo' and insc in ('Avagraha', 'Bindu', 'Consonant_Final', 'Consonant_Medial', 'Consonant_Subjoined', 'Vowel', 'Vowel_Dependent')): return 'B'
    if insc == 'Brahmi_Joining_Number': return 'N'
    if insc == 'Consonant_Placeholder' or c in (0x25cc, 0xa0, 0xd7, 0x2015, 0x2022) or 0x25fb <= c <= 0x25fe: return 'GB'
    if insc in ('Consonant_Final', 'Consonant_Succeeding_Repha'): return 'FABV' if top else 'FBLW' if bottom else 'FPST'
    if insc == 'Syllable_Modifier': return 'FMABV' if top else 'FMBLW' if bottom else 'FMPST'
    if insc in ('Consonant_Medial', 'Consonant_Initial_Postfixed'): return 'MPRE' if inpc in ('Left', 'Top_And_Bottom_And_Left') else 'MABV' if top else 'MBLW' if bottom else 'MPST'
    if insc in ('Nukta', 'Gemination_Mark', 'Consonant_Killer'): return 'CMABV' if top else 'CMBLW'
    if insc == 'Consonant_Subjoined': return 'SUB'
    if insc == 'Consonant_With_Stacker': return 'CS'
    if insc == 'Virama': return 'H'
    if insc == 'Invisible_Stacker': return 'IS'
    if insc == 'Number_Joiner': return 'HN'
    if insc in ('Consonant_Preceding_Repha', 'Consonant_Prefixed'): return 'R'
    if insc in ('Pure_Killer', 'Vowel', 'Vowel_Dependent'): return 'VPRE' if left and not inpc.startswith('Bottom') else 'VABV' if top else 'VBLW' if bottom else 'VPST'
    if insc in ('Tone_Mark', 'Cantillation_Mark', 'Register_Shifter', 'Visarga', 'Bindu'): return 'VMPRE' if left else 'VMABV' if top else 'VMBLW' if bottom else 'VMPST'
    if cat == 'So': return 'S'
    if cat[0] == 'L' and (0x1e900 <= c < 0x1e960 or 0x10d00 <= c < 0x10d40 or 0x16f00 <= c < 0x16fa0): return 'B'
    return 'O'

def place(p):
    if 'Left' in p: return 1
    if p.startswith('Top') and p != 'Top_And_Right': return 2
    if p.startswith('Bottom'): return 3
    return 4 if p in ('Right', 'Top_And_Right') else 0

def main():
    short = {'Left_To_Right': 'L', 'Right_To_Left': 'R', 'Arabic_Letter': 'AL', 'European_Number': 'EN'}
    bc, jt, insc, inpc, emoji, script = map(prop, ['Bidi_Class', 'Joining_Type', 'InSC', 'InPC', 'Emoji_Presentation', 'Script'])
    names = {'Non_Joining': 'U', 'Join_Causing': 'C', 'Dual_Joining': 'D', 'Right_Joining': 'R', 'Left_Joining': 'L', 'Transparent': 'T'}
    # Marks on the same letter are put in this order, which is not quite the canonical one: it is what fonts expect.
    order = {10: 22, 11: 15, 12: 16, 13: 17, 14: 23, 15: 18, 16: 19, 17: 20, 18: 21, 19: 14, 20: 24, 21: 12, 22: 25, 23: 13, 24: 10, 25: 11,
             27: 28, 28: 29, 29: 30, 30: 31, 31: 32, 32: 33, 33: 27, 84: 4, 91: 5, 103: 3, 130: 132, 132: 131}
    codes = dict(reversed(l.split('=')) for l in subprocess.run(['perl', '-e', 'use Unicode::UCD qw(prop_values prop_value_aliases); for (prop_values("sc")) { my @a = prop_value_aliases("sc", $_); print "$a[0]=$a[1]\n" if $a[0] }'], capture_output=True, text=True, check=True).stdout.split())
    known = {t.strip() for t in TAGS} | {'deva', 'beng', 'guru', 'gujr', 'orya', 'taml', 'telu', 'knda', 'mlym', 'mymr', 'laoo', 'nkoo', 'hira', 'zyyy', 'zinh', 'zzzz'}
    more = UNIVERSAL + sorted(c for c in codes.values() if c not in UNIVERSAL and c.lower() not in known)
    scripts = {**{name: FIRST_UNIVERSAL + more.index(c) for name, c in codes.items() if c in more}, **SCRIPTS}
    tags = TAGS + ['DFLT'] + [{'Vaii': 'vai ', 'Yiii': 'yi  '}.get(c, c.lower()) for c in more]
    records, index, ranges, last = [], {}, [], None
    for c in range(0x110000):
        cat = unicodedata.category(chr(c))
        ignorable = c in (0xad, 0x34f, 0x61c, 0x3164) or 0x200b <= c <= 0x200f or 0x202a <= c <= 0x202e or 0x2060 <= c <= 0x206f or c in (0x17b4, 0x17b5) or 0x180b <= c <= 0x180f or 0xfff0 <= c <= 0xfff8 or 0xfe00 <= c <= 0xfe0f or c == 0xfeff or 0xe0000 <= c <= 0xe0fff
        flags = (1 if cat[0] == 'M' else 0) | (2 if emoji[c] in ('Y', 'Yes') else 0) | (4 if ignorable else 0)
        kind = SYLLABIC.get(insc[c], 'X')
        if kind in ('SM', 'A') and cat[0] != 'M' and cat != 'Lm': kind = 'PLACE'  # a sign that stands by itself
        if c in (0x953, 0x954): kind = 'SM'
        if c == 0xb55: kind = 'N'
        if c in (0xa72, 0xa73): kind = 'C'
        if c == 0xa51: kind = 'M'
        if c in (0xafb, 0xafd, 0xafe, 0xaff): kind = 'N'
        if 0xa8f2 <= c <= 0xa8f7: kind = 'SYM'
        r = (BIDI.index(short.get(bc[c], bc[c])), JOIN.index(names.get(jt[c], jt[c])), SYLS.index(kind), place(inpc[c]), scripts.get(script[c], OTHER), flags, 127 if c == 0xf39 else 254 if c == 0xfc6 else 254 if c == 0x1a60 else order.get(unicodedata.combining(chr(c)), unicodedata.combining(chr(c))))
        r += (USE.index(universal(c, insc[c], inpc[c], cat)),)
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
             'enum { SC_COMMON, SC_LATN, SC_ARAB, SC_HEBR, SC_SYRC, SC_NKO, SC_THAA, SC_MONG, SC_DEVA, SC_BENG, SC_GURU, SC_GUJR, SC_ORYA, SC_TAML, SC_TELU, SC_KNDA, SC_MLYM, SC_SINH, SC_TIBT = 20, SC_MYMR, SC_KHMR, SC_JOINED = %d, SC_UNIVERSAL = %d, SC_REST = %d };' % (FIRST_UNIVERSAL, FIRST_UNIVERSAL + len(JOINED), FIRST_UNIVERSAL + len(UNIVERSAL)),
             'enum { ' + ', '.join('U_' + u for u in USE) + ' };',
             'static const uint32_t s_script_tags[] = {', rows([str(int.from_bytes(t.encode(), 'big')) + 'u' for t in tags]), '};',
             'typedef struct { uint8_t bidi, joining, syllabic, place, script, flags, order, use; } char_info;',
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
