#!/usr/bin/env python3
"""Measures Jotter against Newtonsoft.Json, System.Text.Json and the JSON of the B# library.

    python3 packages/jotter/bench/run.py [--rounds 9] [--seconds 2] [--files people,compat,countries] [--write]

Needs the .NET 10 SDK and a C compiler, and the network the first time: the documents are downloaded and checked, not kept in the repository.
Rounds are interleaved, so that a slow moment of the machine reaches every library. In each process the first half of the repetitions warms up,
and the median of the rest is one sample. The table has the median of the samples and their range. --write puts the tables in README.md.
"""
import argparse, gzip, hashlib, io, json, os, pathlib, platform, re, statistics, subprocess, sys, tarfile, time, urllib.request
from concurrent.futures import ThreadPoolExecutor

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parents[2]
OUT = ROOT / 'out' / 'jotter'
FILES = {  # name: (address, member of the archive, SHA-256 of the document, what it is)
    'people': ('https://raw.githubusercontent.com/JamesNK/Newtonsoft.Json/4e13299d4b0ec96bd4df9954ef646bd2d1b5bf2a/Src/Newtonsoft.Json.Tests/large.json', None,
               '2c59d0f114d89842e3f7f710c3c8c550612e5c90389b59779cb5a3f6747f3830', 'the 5,000 records Newtonsoft.Json is tested with (MIT)'),
    'compat': ('https://registry.npmjs.org/@mdn/browser-compat-data/-/browser-compat-data-8.1.14.tgz', 'package/data.json',
               'd5cfd1af411cd650fa3900c00e44db696b5e429c888f1cde09beb444cb2f57f4', 'MDN browser compatibility data 8.1.14 (CC0): deep objects, repeated names'),
    'countries': ('https://raw.githubusercontent.com/nvkelso/natural-earth-vector/v5.1.2/geojson/ne_50m_admin_0_countries.geojson', None,
                  '3e458fc036ad0a66411f2c1e6cac49c5d7bfb81cb1123bc513b22511a2b7fdeb', 'Natural Earth 5.1.2 country borders (public domain): coordinates'),
}
TITLES = {'jotter': 'Jotter', 'library': '`System.Text.Json` of B#', 'newtonsoft': 'Newtonsoft.Json', 'newtonsoft-default': 'Newtonsoft.Json, looking for dates',
          'stj': 'System.Text.Json (.NET)', 'stj-generated': 'System.Text.Json (.NET), source generator', 'stj-document': '`JsonDocument` (.NET), read only'}
TUNED = {'DOTNET_gcConcurrent': '0', 'DOTNET_GCgen0size': '0x4000000'}
OPS = {'tree-read': ['jotter', 'library', 'newtonsoft', 'stj', 'stj-document'], 'tree-write': ['jotter', 'library', 'newtonsoft', 'stj'],
       'typed-read': ['jotter', 'library', 'newtonsoft', 'stj', 'stj-generated'], 'typed-write': ['jotter', 'library', 'newtonsoft', 'stj', 'stj-generated']}
WORDS = {'tree-read': 'Read into a tree and visit every value', 'tree-write': 'Write a tree', 'typed-read': 'Read into typed objects', 'typed-write': 'Write typed objects'}


def sh(args, **kw):
    r = subprocess.run([str(a) for a in args], capture_output=True, text=True, **kw)
    if r.returncode: sys.exit(f"{' '.join(map(str, args))}\n{r.stdout}{r.stderr}")
    return r.stdout


def fetch(name):
    address, member, digest, _ = FILES[name]
    path = OUT / 'data' / f'{name}.json'
    if not path.exists():
        print('downloading', name, file=sys.stderr)
        data = urllib.request.urlopen(address).read()
        if member: data = tarfile.open(fileobj=io.BytesIO(data), mode='r:gz').extractfile(member).read()
        if hashlib.sha256(data).hexdigest() != digest: sys.exit(f'{name}: not the document that was expected')
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data.removeprefix(b'\xef\xbb\xbf'))
    return path


def build():
    bsharp = os.environ.get('BSHARP', str(ROOT / 'bsharp'))
    dotnet = ['dotnet', 'publish', HERE / 'dotnet', '-c', 'Release', '-v', 'q', '-nologo']
    sh([bsharp, 'build', '--release', '-o', OUT / 'bench'], cwd=HERE / 'ours')
    sh(['cc', '-O2', '-o', OUT / 'measure', ROOT / 'bench' / 'measure.c'])
    for kind, flag in (('jit', 'false'), ('aot', 'true')):
        sh(dotnet + [f'-p:PublishAot={flag}', f'-p:BaseIntermediateOutputPath={OUT}/obj-{kind}/', f'-p:BaseOutputPath={OUT}/bin-{kind}/', '-o', OUT / kind])


def program(library, kind='jit'): return [str(OUT / 'bench')] if library in ('jotter', 'library') else [str(OUT / kind / 'jsonbench')]
def env(tuned): return {**os.environ, **(TUNED if tuned else {})}


def peak(args, tuned=False):
    """Seconds and peak MiB of a whole process."""
    r, w = os.pipe()
    def give():
        os.dup2(w, 3)
    p = subprocess.run([str(OUT / 'measure'), *map(str, args)], stdout=subprocess.DEVNULL, pass_fds=(3,) if w == 3 else (), close_fds=False, preexec_fn=give, env=env(tuned))
    os.close(w)
    text = os.read(r, 100).decode(); os.close(r)
    if p.returncode: sys.exit(f'{args} failed')
    ns, kib = map(int, text.split())
    return ns / 1e9, kib / 1024


def verify(path, op, library):
    """What was written has to mean the same as what was read."""
    out = OUT / 'written.json'
    sh(program(library) + [library, op, path, 0, out])
    if json.loads(out.read_text()) != json.loads(path.read_text()): sys.exit(f'{library} {op} {path.name}: the text written is another document')


def spread(xs, f): return f'{f(statistics.median(xs))} ({f(min(xs))} to {f(max(xs))})'


def main():
    p = argparse.ArgumentParser()
    p.add_argument('--rounds', type=int, default=9)
    p.add_argument('--seconds', type=float, default=2)
    p.add_argument('--files', default='people,compat,countries')
    p.add_argument('--starts', type=int, default=30)
    p.add_argument('--write', action='store_true')
    p.add_argument('--again', action='store_true', help='only the tables, from the last results')
    a = p.parse_args()
    OUT.mkdir(parents=True, exist_ok=True)
    results = OUT / 'results.json'
    if a.again: return report(json.loads(results.read_text()), a.write)
    build()
    files = {n: fetch(n) for n in a.files.split(',')}
    jobs = []
    for n in files:
        for op, libraries in OPS.items():
            if op.startswith('typed') and n != 'people': continue
            for l in libraries + (['newtonsoft-default'] if op == 'tree-read' and n == 'people' else []):
                jobs.append((n, op, l, False))
                if program(l) != program('jotter'): jobs.append((n, op, l, True))
                if op.endswith('write'): verify(files[n], op, l)
    samples, checks = {j: [] for j in jobs}, {}
    for r in range(a.rounds):
        print(f'round {r + 1} of {a.rounds}', file=sys.stderr)
        for j in jobs:
            n, op, l, tuned = j
            ns, check = sh(program(l) + [l, op, files[n], a.seconds], env=env(tuned)).split()
            if op.endswith('read') and checks.setdefault((n, op), check) != check: sys.exit(f'{j}: read something else')
            samples[j].append(files[n].stat().st_size / int(ns) * 1e3)  # MB/s
    memory = {}
    for r in range(3):
        for j in jobs:
            if j[1].endswith('read'): memory.setdefault(j, []).append(peak(program(j[2]) + [j[2], j[1], files[j[0]], 0], j[3])[1])
    starts = {}
    small = [('jotter', 'jit'), ('newtonsoft', 'jit'), ('stj', 'jit'), ('newtonsoft', 'aot'), ('stj', 'aot')]
    for r in range(a.starts + 1):
        for l, kind in small:
            s = peak(program(l, kind) + [l, 'small', HERE / 'small.json', 0])
            if r: starts.setdefault((l, kind), []).append(s)
    cpu = next((x.split(':')[1].strip() for x in open('/proc/cpuinfo') if x.startswith('model name')), platform.processor()) if os.path.exists('/proc/cpuinfo') else platform.processor()
    data = {
        'date': time.strftime('%Y-%m-%d'), 'machine': f'{cpu}, {os.cpu_count()} processors, {platform.system()} {platform.release()}',
        'versions': {'bsharp': sh(['git', 'rev-parse', '--short', 'HEAD'], cwd=ROOT).strip(), 'dotnet': sh(['dotnet', '--version']).strip(), 'newtonsoft': '13.0.4', 'clang': sh(['clang', '--version']).split('\n')[0]},
        'rounds': a.rounds, 'seconds': a.seconds, 'starts': a.starts,
        'files': {n: {'bytes': f.stat().st_size, 'what': FILES[n][3], 'from': FILES[n][0], 'sha256': FILES[n][2]} for n, f in files.items()},
        'throughput_mb_s': [dict(zip(('file', 'op', 'library', 'tuned_gc'), j), samples=[round(x, 1) for x in s]) for j, s in samples.items()],
        'peak_memory_mib': [dict(zip(('file', 'op', 'library', 'tuned_gc'), j), samples=[round(x, 1) for x in s]) for j, s in memory.items()],
        'whole_program': [dict(library=l, kind=k, milliseconds=[round(x * 1e3, 2) for x, _ in s], mib=[round(y, 1) for _, y in s]) for (l, k), s in starts.items()],
        'program_bytes': {'jotter': (OUT / 'bench').stat().st_size, 'aot': (OUT / 'aot' / 'jsonbench').stat().st_size},
    }
    results.write_text(json.dumps(data, indent=1))
    report(data, a.write)


def report(d, write):
    whole = lambda x: f'{x:,.0f}'
    lines = [f"{d['date']}, {d['machine']}. B# at {d['versions']['bsharp']} with {d['versions']['clang']}, .NET SDK {d['versions']['dotnet']} (JIT, tiered PGO), Newtonsoft.Json {d['versions']['newtonsoft']}. "
             f"{d['rounds']} processes of {d['seconds']:g} s for each number: median, and range in parentheses.", '']
    def cell(rows, n, op, l, tuned):
        x = next((r for r in rows if (r['file'], r['op'], r['library'], r['tuned_gc']) == (n, op, l, tuned)), None)
        return spread(x['samples'], whole) if x else ''
    for key, unit in (('throughput_mb_s', 'MB/s, more is better'), ('peak_memory_mib', 'peak memory of a process that does it once, MiB, less is better')):
        rows = d[key]
        for op in OPS:
            files = list(dict.fromkeys(r['file'] for r in rows if r['op'] == op))
            if not files: continue
            lines += [f'**{WORDS[op]}** ({unit})', '', '| | ' + ' | '.join(f"{n}, {d['files'][n]['bytes'] / 1e6:.1f} MB" for n in files) + ' |', '|---|' + '--:|' * len(files)]
            for l in OPS[op] + ['newtonsoft-default']:
                for tuned in (False, True):
                    cells = [cell(rows, n, op, l, tuned) for n in files]
                    if any(cells): lines.append(f"| {TITLES[l]}{', tuned GC' if tuned else ''} | " + ' | '.join(cells) + ' |')
            lines.append('')
    lines += [f"**A whole short program** (reads `bench/small.json`, changes a number, writes it indented; {d['starts']} starts)", '', '| | ms | peak MiB |', '|---|--:|--:|']
    for r in d['whole_program']:
        lines.append(f"| {TITLES[r['library']]}{'' if r['library'] == 'jotter' else ', JIT' if r['kind'] == 'jit' else ', Native AOT'} | {spread(r['milliseconds'], lambda x: f'{x:.1f}')} | {statistics.median(r['mib']):.1f} |")
    text = '\n'.join(lines) + '\n'
    print(text)
    if write:
        (HERE / 'results.json').write_text(json.dumps(d, indent=1) + '\n')
        readme = HERE.parent / 'README.md'
        s = readme.read_text()
        readme.write_text(re.sub(r'(?s)(<!-- results -->\n).*?(<!-- /results -->)', lambda m: m[1] + text + m[2], s))


main()
