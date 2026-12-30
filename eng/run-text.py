#!/usr/bin/env python3
"""Compares how windows shape and order text with HarfBuzz (hb-shape) and ICU. Needs those, clang and the Noto fonts."""
import glob, os, random, re, shutil, subprocess, sys, tempfile, unicodedata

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
    'latn': ('NotoSans-Regular.ttf', 0, "résumé|affine|e\u0301\u0323|AVATAR|ffi|q\u0303"),
}
RANDOM = {"arab": (0x600, 0x6FF), "nastaliq": (0x600, 0x6FF), "hebr": (0x591, 0x5F4), "latn": (0x41, 0x17F)}  # any letters with any marks

def made_up(first, last, count):
    rng = random.Random(5)
    chars = [chr(c) for c in range(first, last + 1)]
    letters = [c for c in chars if unicodedata.category(c) in ("Lo", "Ll", "Lu")]
    marks = [c for c in chars if unicodedata.category(c)[0] == "M"] or ["\u0301", "\u0323", "\u0308"]
    return ["".join(rng.choice(letters) + "".join(rng.choice(marks) for _ in range(rng.choice((0, 0, 1, 1, 2)))) for _ in range(rng.randint(1, 4))) for _ in range(count)]

def glyphs(line):  # glyph, advance and offset; without the empty glyphs of invisible characters
    out = [(int(g), int(x or 0), int(y or 0), int(a)) for g, x, y, a in re.findall(r"(-?\d+)(?:@(-?\d+),(-?\d+))?\+(-?\d+)", line)]
    return [g for g in out if g[0] != -1 and not (g[0] in (1, 2, 3) and g[1:] == (0, 0, 0))]

def main():
    if not shutil.which("hb-shape") or not all(os.path.exists(FONTS + f) for f, _, _ in WORDS.values()):
        print("skipped: needs hb-shape (libharfbuzz-bin) and the Noto fonts (fonts-noto-core)"); return 0
    failed = 0
    with tempfile.TemporaryDirectory() as work:
        ours = os.path.join(work, "glyphs")
        subprocess.run(["clang", "-std=gnu17", "-O1", "-g", "-w", "-fsanitize=address,undefined", "-fno-sanitize-recover=undefined", "-I" + os.path.join(ROOT, "runtime"), os.path.join(ROOT, "tests/window/glyphs.c"), "-lm", "-lpthread", "-ldl", "-o", ours], check=True)
        for name, (font, right, words) in WORDS.items():
            words = words.split("|") + (made_up(*RANDOM[name], 400) if name in RANDOM else [])
            text = "\n".join(words) + "\n"
            a = subprocess.run([ours, FONTS + font, str(right)], input=text, capture_output=True, text=True)
            b = subprocess.run(["hb-shape", "--no-glyph-names", "--no-clusters", FONTS + font, "--text-file=/dev/stdin", "--direction=" + ("rtl" if right else "ltr")], input=text, capture_output=True, text=True, check=True)
            x, y = ([glyphs(l) for l in r.stdout.splitlines()] for r in (a, b))
            wrong = [(w, p, q) for w, p, q in zip(words, x, y) if p != q]
            ok = a.returncode == 0 and len(x) == len(y) == len(words) and all(y) and not wrong
            print("ok  " if ok else "FAIL", name, len(words))
            if not ok: failed += 1; print(a.stderr[:2000]); print(*(f"  {w}\n    ours     {p}\n    HarfBuzz {q}" for w, p, q in wrong[:5]), sep="\n")
        icu = [l for l in glob.glob("/usr/lib/*/libicuuc.so.*") if re.search(r"so\.\d+$", l)]
        if icu:
            r = subprocess.run([ours, "--order", icu[0], icu[0].rsplit(".", 1)[1]], capture_output=True, text=True, env={**os.environ, "ASAN_OPTIONS": "detect_leaks=0"})
            print("ok  " if r.returncode == 0 else "FAIL", "order of mixed directions"); failed += r.returncode != 0
            if r.returncode: print(r.stdout[:3000], r.stderr[:2000])
    return 1 if failed else 0

sys.exit(main())
