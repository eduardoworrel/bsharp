import concurrent.futures as f, pathlib, re, subprocess
here=pathlib.Path('/tmp/audit/tests/audit'); want=dict(l.split(' ',1) for l in (here/'expected.txt').read_text().splitlines() if l)
def one(p):
    r=subprocess.run(['/home/claude/bsharp/bsharp','check',str(p)],capture_output=True,text=True,errors='replace',timeout=60)
    t=r.stdout+r.stderr; c=sorted(set(re.findall(r'error ((?:BS|CS)\d+)',t)))
    if 'Unhandled' in t or 'internal error' in t: c.append('CRASH')
    return p.stem,' '.join(c) or '-'
n=0
with f.ThreadPoolExecutor(4) as x:
    for name,got in x.map(one,sorted(here.glob('*.bs'))):
        exp=want.get(name,'? ?').split(' ',1)[1]; n+=1
        if exp!=got: print(name,'| expected',want.get(name),'| got',got)
print(n,'checked')
