#!/usr/bin/env python3
"""Looks for letters that windows shape differently from HarfBuzz. For work on runtime/gfx/shape.h and eng/chars.py; eng/run-text.py is the test.

    eng/compare-letters.py random [Script...]   made-up words of each script (N=6000 words, JOINERS=0.2 puts joiners between signs)
    eng/compare-letters.py pairs                every pair of characters of Khmer, Burmese and Tibetan
    eng/compare-letters.py refused [Script...]  letters and signs that HarfBuzz does not put together (`s_mistakes` in shape.h)

Scripts have the names of ISO 15924, such as Deva or Java. Needs clang, hb-shape, perl, fontTools and the Noto fonts.
Known differences of HarfBuzz 8.3 are in eng/run-text.py."""
import os,random,re,subprocess,sys,tempfile,unicodedata
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from fontTools.ttLib import TTFont
if len(sys.argv)<2 or sys.argv[1] not in ("random","pairs","refused"): sys.exit(__doc__)
what=sys.argv.pop(1); ROOT=os.path.dirname(os.path.dirname(os.path.abspath(__file__))); JOINERS=float(os.environ.get("JOINERS","0"))
work=tempfile.TemporaryDirectory(); GL=work.name+"/glyphs"
subprocess.run(["clang","-std=gnu17","-O1","-w","-I"+ROOT+"/runtime",ROOT+"/tests/window/glyphs.c","-lm","-lpthread","-ldl","-o",GL],check=True)
src=open(ROOT+'/eng/run-text.py').read(); exec(src[src.index('def glyphs('):src.index('def color_font')])
exec(open(ROOT+'/eng/chars.py').read().split("def place(")[0])
F="/usr/share/fonts/truetype/noto/"
code='use Unicode::UCD qw(prop_values prop_value_aliases); for (prop_values("sc")) { my @a = prop_value_aliases("sc", $_); print "$a[0]=$a[1]\\n" if $a[0] }'
names=dict(l.split('=') for l in subprocess.run(['perl','-e',code],capture_output=True,text=True).stdout.split())
sc=prop('Script'); I=prop('Indic_Syllabic_Category'); only=sys.argv[1:]
def test(t):
    n=names[t]; f=F+"NotoSans"+n.replace('_','')+"-Regular.ttf"
    if not os.path.exists(f): f=f.replace("Sans","Serif")
    if not os.path.exists(f): return f"{t} {n}: no font"
    cm=TTFont(f).getBestCmap(); cs=[c for c in cm if sc[c]==n]
    rng=random.Random(3); marks=[c for c in cs if unicodedata.category(chr(c))[0]=='M'] ; base=[c for c in cs if unicodedata.category(chr(c))=='Lo'] or cs
    T=[chr(rng.choice(base))+"".join((rng.choice("\u200c\u200d") if rng.random()<JOINERS else "")+chr(rng.choice(marks if marks and rng.random()<.75 else cs)) for _ in range(rng.randint(1,3))) for _ in range(int(os.environ.get("N","6000")))]
    text="\n".join(T)+"\n"; rtl=unicodedata.bidirectional(chr(base[0])) in('R','AL')
    x=subprocess.run([GL,f,str(int(rtl))],input=text,capture_output=True,text=True).stdout.split("\n")
    y=subprocess.run(["hb-shape","--no-glyph-names","--no-clusters",f,"--text-file=/dev/stdin","--direction="+("rtl" if rtl else "ltr")],input=text,capture_output=True,text=True).stdout.split("\n")
    w=[(a,glyphs(p),glyphs(q)) for a,p,q in zip(T,x,y) if glyphs(p)!=glyphs(q)]
    w.sort(key=lambda r:len(r[0]))
    out=f"{t} {n}: {len(x)-1}/{len(y)-1} wrong {len(w)} "+str(Counter(hex(ord(c)) for a,_,_ in w[:200] for c in a).most_common(6) if w else "")
    for a,p,q in w[:3 if only else 0]: out+="\n   "+" ".join(hex(ord(c)) for c in a)+f"\n     {p}\n     {q}"
    return out
if what=="random":
    with ThreadPoolExecutor(3) as p:
        for r in p.map(test, only or UNIVERSAL): print(r,flush=True)
if what=="pairs":
    for font,base,lo,hi in (("NotoSansKhmer",0x1780,0x1780,0x17dd),("NotoSerifKhmer",0x1780,0x1780,0x17dd),("NotoSansMyanmar",0x1000,0x1000,0x109f),("NotoSerifMyanmar",0x1000,0x1000,0x109f),("NotoSansMyanmar",0x1000,0xaa60,0xaa7f),("NotoSansMyanmar",0x1000,0xa9e0,0xa9fe),("NotoSerifTibetan",0xf40,0xf00,0xfbc)):
        f=F+font+"-Regular.ttf"; cs=[c for c in [*range(lo,hi+1), *(range(0x1000,0x109f) if lo==0xaa60 else ())] if unicodedata.category(chr(c))!='Cn' and c!=0x1026]
        T=[chr(base)+chr(a)+chr(b) for a in cs for b in cs]+[chr(a)+chr(b) for a in cs for b in cs]; t="\n".join(T)+"\n"
        x=subprocess.run([GL,f,"0"],input=t,capture_output=True,text=True).stdout.split("\n")
        y=subprocess.run(["hb-shape","--no-glyph-names","--no-clusters",f,"--text-file=/dev/stdin","--direction=ltr"],input=t,capture_output=True,text=True).stdout.split("\n")
        w=[(a,glyphs(p),glyphs(q)) for a,p,q in zip(T,x,y) if glyphs(p)!=glyphs(q)]
        print(font,hex(lo),len(T),len(x)-1,len(y)-1,"wrong",len(w), Counter(hex(ord(c)) for a,_,_ in w for c in a[-2:]).most_common(12))
        for a,p,q in w[:4]: print("  ",*(hex(ord(c)) for c in a),p,q)
if what=="refused":
    def hb(f,T): return subprocess.run(["hb-shape","--no-glyph-names","--no-clusters","--no-positions",f,"--text-file=/dev/stdin"],input="\n".join(T)+"\n",capture_output=True,text=True).stdout.split("\n")
    def refused(k):
        n=names[k]; f=F+"NotoSans"+n.replace('_','')+"-Regular.ttf"
        if not os.path.exists(f): f=f.replace("Sans","Serif")
        if not os.path.exists(f): return k,None
        cm=TTFont(f).getBestCmap(); cs=[c for c in cm if sc[c]==n]
        if 0x25cc not in cm: return k,"no circle"
        circ=hb(f,["\u25cc"])[0].strip("[]"); L=[c for c in cs if unicodedata.category(chr(c))=='Lo' and I[c] in('Vowel_Independent','Consonant','Other','Consonant_Placeholder')]; M=[c for c in cs if unicodedata.category(chr(c))[0]=='M']
        T=[chr(a)+chr(b) for a in L for b in M]; R=hb(f,T); bad={}
        for x,r in zip(T,R):
            if circ in r.strip("[]").split("|"): bad.setdefault(ord(x[1]),[]).append(ord(x[0]))
        out=sorted((a,b) for b,A in bad.items() if len(A)<len(L)*.7 for a in A)
        return k,[f"{a:x}+{b:x}" for a,b in out]
    with ThreadPoolExecutor(3) as p:
        for k,r in p.map(refused,only or ['Deva','Beng','Guru','Gujr','Orya','Taml','Telu','Knda','Mlym','Sinh']+UNIVERSAL): 
            if r: print(k,r if isinstance(r,str) else " ".join(r))
