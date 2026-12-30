#!/usr/bin/env python3
"""Makes the fonts that window apps carry: python3 eng/fonts.py Inter-Regular.otf Inter-SemiBold.otf JetBrainsMono.woff2
Keeps the scripts below, turns outlines into TrueType curves and kerning into the simple `kern` table. Needs fonttools and brotli."""
import os, sys
from fontTools import subset
from fontTools.pens.cu2quPen import Cu2QuPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.ttLib import TTFont, newTable
from fontTools.ttLib.tables._k_e_r_n import KernTable_format_0

KEEP = [(0x20, 0x7e), (0xa0, 0x17f), (0x18f, 0x192), (0x1a0, 0x1b0), (0x218, 0x21b), (0x2c6, 0x2dd), (0x300, 0x304), (0x370, 0x3ff), (0x400, 0x45f), (0x490, 0x491),
        (0x1ea0, 0x1ef9), (0x2010, 0x2044), (0x20a0, 0x20bf), (0x2113, 0x2126), (0x2190, 0x2199), (0x2200, 0x2265), (0x25a0, 0x25cf), (0x2713, 0x2717), (0xfffd, 0xfffd)]
KERN = set(range(0x21, 0x7f)) | {0x2019, 0x201c, 0x201d, 0x2013, 0x2014}

def kerning(font):
    names = {font.getBestCmap()[c] for c in KERN if c in font.getBestCmap()}
    if "GPOS" not in font: return {}
    gpos, pairs = font["GPOS"].table, {}
    wanted = {i for f in gpos.FeatureList.FeatureRecord if f.FeatureTag == "kern" for i in f.Feature.LookupListIndex}
    for i in sorted(wanted):
        seen = {}
        for st in gpos.LookupList.Lookup[i].SubTable:
            st = getattr(st, "ExtSubTable", st)
            if type(st).__name__ != "PairPos": continue
            first = [g for g in st.Coverage.glyphs if g in names]
            if st.Format == 1:
                for g in first:
                    for p in st.PairSet[st.Coverage.glyphs.index(g)].PairValueRecord:
                        if p.SecondGlyph in names: seen.setdefault((g, p.SecondGlyph), p.Value1.XAdvance if p.Value1 else 0)
            else:
                for g in first:
                    row = st.Class1Record[st.ClassDef1.classDefs.get(g, 0)].Class2Record
                    for h in names:
                        v = row[st.ClassDef2.classDefs.get(h, 0)].Value1
                        seen.setdefault((g, h), getattr(v, "XAdvance", 0) if v else 0)
        for k, v in seen.items():
            if v: pairs.setdefault(k, v)
    return pairs

def convert(source, target):
    font = TTFont(source)
    options = subset.Options(layout_features=["kern"], name_IDs=[0, 1, 2, 13, 14], notdef_outline=True, hinting=False, glyph_names=False)
    s = subset.Subsetter(options)
    s.populate(unicodes=[c for a, b in KEEP for c in range(a, b + 1)])
    s.subset(font)
    pairs = kerning(font)
    if "CFF " in font:
        glyphs, order, glyf = font.getGlyphSet(), font.getGlyphOrder(), {}
        for name in order:
            pen = TTGlyphPen(None)
            glyphs[name].draw(Cu2QuPen(pen, 1.0, reverse_direction=True))
            glyf[name] = pen.glyph()
        del font["CFF "]
        font["loca"] = newTable("loca")
        table = font["glyf"] = newTable("glyf")
        table.glyphOrder, table.glyphs = order, glyf
        m = font["maxp"]
        m.tableVersion = 0x00010000
        for k in "maxZones maxTwilightPoints maxStorage maxFunctionDefs maxInstructionDefs maxStackElements maxSizeOfInstructions maxComponentElements maxPoints maxContours maxCompositePoints maxCompositeContours maxComponentDepth".split(): setattr(m, k, 1 if k == "maxZones" else 0)
        font["post"].formatType = 3.0
        font.sfntVersion = "\0\1\0\0"
        for name in order:
            g = table[name]
            g.recalcBounds(table)
            font["hmtx"][name] = (font["hmtx"][name][0], getattr(g, "xMin", 0) or 0)
    for t in ("GPOS", "GSUB", "GDEF"):
        if t in font: del font[t]
    if pairs:
        k = font["kern"] = newTable("kern")
        t = KernTable_format_0(apple=False)
        t.coverage, t.kernTable = 1, pairs
        k.version, k.kernTables = 0, [t]
    font.flavor = None
    font.save(target)
    print(f"{os.path.basename(target)}: {os.path.getsize(target)} bytes, {len(font.getGlyphOrder())} glyphs, {len(pairs)} kerning pairs")

out = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "runtime", "fonts")
for source, name in zip(sys.argv[1:], ("regular.ttf", "bold.ttf", "mono.ttf")): convert(source, os.path.join(out, name))
