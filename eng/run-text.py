#!/usr/bin/env python3
"""Compares how windows shape and order text with HarfBuzz (hb-shape) and ICU. Needs those, clang and the Noto fonts."""
import concurrent.futures, glob, os, random, re, shutil, subprocess, sys, tempfile, unicodedata

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FONTS = "/usr/share/fonts/truetype/noto/"
# Script: font, whether it goes from right to left, and words that use its rules.
WORDS = {
    'arab': ('NotoSansArabic-Regular.ttf', 1, "السلام عليكم|العربية|بِسْمِ اللَّهِ الرَّحْمَٰنِ|محمد|لا إله إلا الله|كتابٌ|شُكْرًا|يولد جميع الناس أحرارا متساوين في الكرامة والحقوق|ؤئءآ|(مرحبا)"),
    'naskh': ('NotoNaskhArabic-Regular.ttf', 1, "السلام عليكم|العربية|بِسْمِ اللَّهِ الرَّحْمَٰنِ|محمد|لا إله إلا الله|كتابٌ"),
    'nastaliq': ('NotoNastaliqUrdu-Regular.ttf', 1, "اردو|پاکستان|میں ہے|كتابٌ|محمد"),
    'hebr': ('NotoSansHebrew-Regular.ttf', 1, "שלום|בְּרֵאשִׁית בָּרָא אֱלֹהִים|(עברית)|כל בני האדם נולדו בני חורין"),
    'thai': ('NotoSansThai-Regular.ttf', 0, "สวัสดี|ภาษาไทย|น้ำ|กำลัง|ที่นี่|ผู้ใหญ่|ปั้น"),
    'lao': ('NotoSansLao-Regular.ttf', 0, "ສະບາຍດີ|ນ້ຳ|ພາສາລາວ"),
    'deva': ('NotoSansDevanagari-Regular.ttf', 0, "नमस्ते|हिन्दी|क्षत्रिय|कर्म|स्त्री|श्री|विद्यार्थी|र्कि|द्धि|प्रार्थना|सभी मनुष्यों को गौरव|ज्ञान|हूँ|ट्ट|र्\u200dय|क्\u200dष|क्\u200cष|मार्क्स|त्र्य|कि|र्त्स्न्यि|ङ्क्ष|रु|रू|हृ|ऱ्य"),
    'beng': ('NotoSansBengali-Regular.ttf', 0, "বাংলা|কর্ম|স্ত্রী|ক্ষেত্র|কো|কৌ|সমস্ত মানুষ স্বাধীনভাবে|র\u200d্যাব|র্যা|ন্ত্র|কে|বিশ্ববিদ্যালয়|ৰ্ড়ি"),
    'taml': ('NotoSansTamil-Regular.ttf', 0, "தமிழ்|கொ|கௌ|க்ஷ|ஸ்ரீ|மனிதப் பிறிவியினர்|போ"),
    'telu': ('NotoSansTelugu-Regular.ttf', 0, "తెలుగు|క్ష|స్త్రీ|ప్రతిపత్తిస్వత్వముల|కై|ర్క|ర్\u200dక|కృ"),
    'knda': ('NotoSansKannada-Regular.ttf', 0, "ಕನ್ನಡ|ಕ್ಷ|ಸ್ತ್ರೀ|ಕೋ|ಕರ್ಮ|ಎಲ್ಲಾ ಮಾನವರೂ ಸ್ವತಂತ್ರರಾಗಿಯೇ"),
    'mlym': ('NotoSansMalayalam-Regular.ttf', 0, "മലയാളം|സ്ത്രീ|കൊ|കൗ|ക്ഷ|പ്രസ്താവന|ക്ര|ൎക|മനുഷ്യരെല്ലാവരും തുല്യാവകാശങ്ങളോടും"),
    'gujr': ('NotoSansGujarati-Regular.ttf', 0, "ગુજરાતી|ક્ષ|કર્મ|સ્ત્રી|પ્રતિષ્ઠા"),
    'guru': ('NotoSansGurmukhi-Regular.ttf', 0, "ਪੰਜਾਬੀ|ਸ੍ਰੀ|ਕਿ|ਪ੍ਰਤਿਸ਼ਠਾ"),
    'orya': ('NotoSansOriya-Regular.ttf', 0, "ଓଡ଼ିଆ|କ୍ଷ|କର୍ମ|ସ୍ତ୍ରୀ|କୋ"),
    'sinh': ('NotoSansSinhala-Regular.ttf', 0, "සිංහල|ශ්\u200dරී|ක්\u200dෂ|කෝ|කර්\u200dම"),
    'khmr': ('NotoSansKhmer-Regular.ttf', 0, "ភាសាខ្មែរ|ស្រុក|ក្រុម|ស្ត្រី|កើត|បៀ|កោះ|ពៅ|ញ៉ាំ|ប៉ុន្តែ|ម្ដាយ|មនុស្សទាំងអស់ កើតមកមានសេរីភាព|ធម៌|ខ្ញុំ|សន្តិភាព|្ក|ក្រ្យ"),
    'khmr serif': ('NotoSerifKhmer-Regular.ttf', 0, "ភាសាខ្មែរ|ស្រុក|ស្ត្រី|កើត|បៀ|កោះ|ខ្ញុំ|ប៉ុន្តែ"),
    'mymr': ('NotoSansMyanmar-Regular.ttf', 0, "မြန်မာ|ဗမာစာ|ကြောင်း|အင်္ဂလိပ်|ပန်းခြံ|ကျွန်ုပ်|လူတိုင်းသည် တူညီ လွတ်လပ်သော|မင်္ဂလာပါ|ဘုန်းကြီး|သတ္တဝါ|ဣန္ဒြေ|နွှေး|ရွှေ|ေက|ၸၢၼ်ႇ|ဉ်|ဦး"),
    'mymr serif': ('NotoSerifMyanmar-Regular.ttf', 0, "မြန်မာ|ကြောင်း|အင်္ဂလိပ်|ကျွန်ုပ်|သတ္တဝါ|ရွှေ"),
    'tibt': ('NotoSerifTibetan-Regular.ttf', 0, "བོད་སྐད།|བཀྲ་ཤིས་བདེ་ལེགས།|འགྲོ་བ་མིའི་རིགས་རྒྱུད|ཨོཾ་མ་ཎི་པདྨེ་ཧཱུྃ|སངས་རྒྱས|རྫོང་ཁ|ཀཱི|ཧྲཱིཿ"),
    'latn': ('NotoSans-Regular.ttf', 0, "résumé|affine|e\u0301\u0323|AVATAR|ffi|q\u0303"),
}
RANDOM = {"arab": (0x600, 0x6FF), "nastaliq": (0x600, 0x6FF), "hebr": (0x591, 0x5F4), "latn": (0x41, 0x17F), "khmr": (0x1780, 0x17DD), "mymr": (0x1000, 0x109F), "tibt": (0xF00, 0xFC6), "deva": (0x900, 0x97F), "beng": (0x980, 0x9FD), "guru": (0xA00, 0xA76),
          "gujr": (0xA80, 0xAFF), "orya": (0xB00, 0xB77), "taml": (0xB80, 0xBFA), "telu": (0xC00, 0xC7F), "knda": (0xC80, 0xCF2), "mlym": (0xD00, 0xD7F), "sinh": (0xD80, 0xDF4)}  # any letters with any marks

# Scripts shaped by the universal rules, with the characters that fonts tend to have. Text is made up of any letters and marks.
REGIONAL = """Adlam:1E900-1E94B SerifAhom:11700-1173F Balinese:1B00-1B73 Batak:1BC0-1BFF Bhaiksuki:11C00-11C6C Brahmi:11000-11075 Buginese:1A00-1A1F Buhid:1740-1753 Chakma:11100-11146 Cham:AA00-AA5F SerifDogra:11800-1183B Grantha:11300-11374
    GunjalaGondi:11D60-11DA9 HanifiRohingya:10D00-10D39 Hanunoo:1720-1734 Javanese:A980-A9DF Kaithi:11080-110C2 KayahLi:A900-A92D Kharoshthi:10A00-10A58 Khojki:11200-1123E Khudawadi:112B0-112F9 Lepcha:1C00-1C4F Limbu:1900-194F
    Mandaic:840-85B Manichaean:10AC0-10AF6 Marchen:11C70-11CB6 MasaramGondi:11D00-11D59 MeeteiMayek:ABC0-ABF9 Miao:16F00-16F9F Modi:11600-11659 Newa:11400-11461 PhagsPa:A840-A877 Rejang:A930-A95F Saurashtra:A880-A8D9
    Sharada:11180-111DF Siddham:11580-115DD Sogdian:10F30-10F59 Soyombo:11A50-11AA2 Sundanese:1B80-1BBF SylotiNagri:A800-A82C Tagalog:1700-1715 Tagbanwa:1760-1773 TaiTham:1A20-1AAD TaiViet:AA80-AADF Takri:11680-116C9 Tifinagh:2D30-2D7F
    Tirhuta:11480-114D9 ZanabazarSquare:11A00-11A47""".split()

# `joiners`: how often one stands before a mark. Not for a font without them, where HarfBuzz leaves the glyph of a space,
# nor for Nastaliq: with more than four rules for a letter, HarfBuzz 8.3 does not look past a joiner that its own rules ask to skip.
def made_up(first, last, count, joiners=0):
    rng = random.Random(5)
    # HarfBuzz takes these letters apart when no mark follows them, for the same picture.
    chars = [chr(c) for c in range(first, last + 1) if c not in (0x1026, 0x1109a, 0x1109c, 0x110ab)]
    letters = [c for c in chars if unicodedata.category(c) in ("Lo", "Ll", "Lu")]
    marks = [c for c in chars if unicodedata.category(c)[0] == "M"] or ["\u0301", "\u0323", "\u0308"]
    return ["".join(rng.choice(letters) + "".join((rng.choice("\u200c\u200d") if rng.random() < joiners else "") + rng.choice(marks) for _ in range(rng.choice((0, 0, 1, 1, 2)))) for _ in range(rng.randint(1, 4))) for _ in range(count)]

def glyphs(line):  # glyph, advance and offset; without the empty glyphs of invisible characters
    out = [(int(g), int(x or 0), int(y or 0), int(a)) for g, x, y, a in re.findall(r"(-?\d+)(?:@(-?\d+),(-?\d+))?\+(-?\d+)", line)]
    return [g for g in out if g[0] != -1 and not (g[0] in (1, 2, 3) and g[1:] == (0, 0, 0))]

def color_font(path, version):
    """A font whose letters are gradients and layers (COLR), with the colours that the middle of some cells must have."""
    from fontTools.fontBuilder import FontBuilder
    from fontTools.pens.ttGlyphPen import TTGlyphPen
    from fontTools.colorLib.builder import buildCOLR, buildCPAL
    from fontTools.ttLib.tables.otTables import PaintFormat as F
    def box(x0, y0, x1, y1):
        p = TTGlyphPen(None); p.moveTo((x0, y0)); p.lineTo((x0, y1)); p.lineTo((x1, y1)); p.lineTo((x1, y0)); p.closePath(); return p.glyph()
    line = {"Extend": "pad", "ColorStop": [{"StopOffset": 0.0, "PaletteIndex": 0, "Alpha": 1.0}, {"StopOffset": 1.0, "PaletteIndex": 1, "Alpha": 1.0}]}
    fill = lambda g, p: {"Format": F.PaintGlyph, "Glyph": g, "Paint": p}
    solid = lambda i, a=1.0: {"Format": F.PaintSolid, "PaletteIndex": i, "Alpha": a}
    half = {"a": fill("big", {"Format": F.PaintLinearGradient, "ColorLine": line, "x0": 0, "y0": 0, "x1": 1000, "y1": 0, "x2": 0, "y2": 1000}),
            "b": fill("big", {"Format": F.PaintRadialGradient, "ColorLine": line, "x0": 550, "y0": 450, "r0": 0, "x1": 550, "y1": 450, "r1": 400}),
            "c": fill("big", {"Format": F.PaintSweepGradient, "ColorLine": line, "centerX": 500, "centerY": 500, "startAngle": 0, "endAngle": 360}),
            "d": {"Format": F.PaintColrLayers, "Layers": [fill("big", solid(0)), {"Format": F.PaintRotateAroundCenter, "Paint": fill("left", solid(1, 0.5)), "angle": 90, "centerX": 500, "centerY": 500}]},
            "e": {"Format": F.PaintComposite, "SourcePaint": fill("big", solid(0)), "CompositeMode": "src_out", "BackdropPaint": fill("left", solid(1))}}
    names = [".notdef", "big", "left", *half]
    fb = FontBuilder(1000, isTTF=True); fb.setupGlyphOrder(names); fb.setupCharacterMap({ord(k): k for k in half})
    fb.setupGlyf({n: box(0, 0, 500 if n == "left" else 1000, 1000) for n in names}); fb.setupHorizontalMetrics({n: (1000, 0) for n in names})
    fb.setupHorizontalHeader(ascent=1000, descent=0); fb.setupOS2(); fb.setupPost(); fb.setupNameTable({"familyName": "Colours", "styleName": "Regular"})
    layers = half if version else {k: [("big", 0), ("left", 1)] for k in half}
    fb.font["COLR"] = buildCOLR(layers, version=version, glyphMap=fb.font.getReverseGlyphMap()); fb.font["CPAL"] = buildCPAL([[(1, 0, 0, 1), (0, 0, 1, 1)]]); fb.save(path)
    red, blue, mixed, white = (255, 0, 0), (0, 0, 255), (128, 0, 128), (255, 255, 255)
    if not version: return {(k, x, y): blue if x < 5 else red for k in range(5) for x in (0, 4, 5, 9) for y in (0, 9)}
    return {(0, 0, 3): (242, 0, 13), (0, 9, 3): (13, 0, 242), (0, 4, 8): (140, 0, 115), (1, 5, 5): red, (1, 3, 5): mixed, (1, 0, 0): blue,
            (2, 9, 4): (250, 0, 5), (2, 0, 5): (124, 0, 131), (2, 9, 5): (5, 0, 250), (3, 2, 2): red, (3, 7, 2): red, (3, 2, 7): mixed, (3, 7, 7): mixed, (4, 2, 5): white, (4, 7, 5): red}

def colors_of(program, font, text):
    r = subprocess.run([program, "--colors", font, text], capture_output=True, text=True)
    return [[tuple(bytes.fromhex(c)) for c in l.split()] for l in r.stdout.splitlines()], r.stderr[:2000]

def main():
    if not shutil.which("hb-shape") or not all(os.path.exists(FONTS + f) for f, _, _ in WORDS.values()):
        print("skipped: needs hb-shape (libharfbuzz-bin) and the Noto fonts (fonts-noto-core)"); return 0
    failed = 0
    with tempfile.TemporaryDirectory() as work:
        ours = os.path.join(work, "glyphs")
        subprocess.run(["clang", "-std=gnu17", "-O1", "-g", "-w", "-fsanitize=address,undefined", "-fno-sanitize-recover=undefined", "-I" + os.path.join(ROOT, "runtime"), os.path.join(ROOT, "tests/window/glyphs.c"), "-lm", "-lpthread", "-ldl", "-o", ours], check=True)
        def compare(name, font, right, words):
            text = "\n".join(words) + "\n"
            a = subprocess.run([ours, FONTS + font, str(right)], input=text, capture_output=True, text=True)
            b = subprocess.run(["hb-shape", "--no-glyph-names", "--no-clusters", FONTS + font, "--text-file=/dev/stdin", "--direction=" + ("rtl" if right else "ltr")], input=text, capture_output=True, text=True, check=True)
            x, y = ([glyphs(l) for l in r.stdout.splitlines()] for r in (a, b))
            wrong = [(w, p, q) for w, p, q in zip(words, x, y) if p != q]
            ok = a.returncode == 0 and len(x) == len(y) == len(words) and all(y) and not wrong
            return ok, f"{'ok  ' if ok else 'FAIL'} {name} {len(words)}" + ("" if ok else "\n" + a.stderr[:2000] + "\n".join(f"  {w}\n    ours     {p}\n    HarfBuzz {q}" for w, p, q in wrong[:5]))
        jobs = [(name, font, right, words.split("|") + (made_up(*RANDOM[name], 1500, 0 if name in ("hebr", "latn", "nastaliq") else 0.1) if name in RANDOM else [])) for name, (font, right, words) in WORDS.items()]
        for r in REGIONAL:
            name, _, span = r.partition(":"); first, last = (int(x, 16) for x in span.split("-")); font = f"Noto{'Serif' if name.startswith('Serif') else 'Sans'}{name.removeprefix('Serif')}-Regular.ttf"
            if not os.path.exists(FONTS + font): print("missing", font); failed += 1; continue
            jobs.append((name, font, int(unicodedata.bidirectional(chr(first)) in ("R", "AL")), made_up(first, last, 600)))
        with concurrent.futures.ThreadPoolExecutor(3) as pool:
            for ok, said in pool.map(lambda j: compare(*j), jobs): print(said, flush=True); failed += not ok
        icu = [l for l in glob.glob("/usr/lib/*/libicuuc.so.*") if re.search(r"so\.\d+$", l)]
        if icu:
            r = subprocess.run([ours, "--order", icu[0], icu[0].rsplit(".", 1)[1]], capture_output=True, text=True, env={**os.environ, "ASAN_OPTIONS": "detect_leaks=0"})
            print("ok  " if r.returncode == 0 else "FAIL", "order of mixed directions"); failed += r.returncode != 0
            if r.returncode: print(r.stdout[:3000], r.stderr[:2000])
        try: import fontTools
        except ImportError: fontTools = None
        for version in (0, 1) if fontTools else ():
            path = os.path.join(work, f"colours{version}.ttf"); want = color_font(path, version); got, err = colors_of(ours, path, "abcde")
            wrong = [(k, c, got[k[0]][k[2] * 10 + k[1]] if len(got) == 5 else err) for k, c in want.items() if len(got) != 5 or max(abs(a - b) for a, b in zip(c, got[k[0]][k[2] * 10 + k[1]])) > 6]
            print("FAIL" if wrong else "ok  ", f"colours, version {version}", *wrong); failed += bool(wrong)
        if os.path.exists(FONTS + "NotoColorEmoji.ttf"):
            got, err = colors_of(ours, FONTS + "NotoColorEmoji.ttf", "\U0001f600\U0001f49a"); face, heart = got[0][55] if got else (0, 0, 0), got[1][55] if got else (0, 0, 0)
            ok = face[0] > 200 and face[1] > 120 and face[2] < 120 and heart[1] > heart[0] + 40
            print("ok  " if ok else "FAIL", "emoji", *(() if ok else (face, heart, err))); failed += not ok
    return 1 if failed else 0

sys.exit(main())
