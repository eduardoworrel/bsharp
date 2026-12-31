#!/usr/bin/env python3
"""Converts examples/*.cs with the real `bsharp migrate`, checks that the converted programs do what the C# does,
and writes results.json, section.html and preview.html. Nothing in the B# column or in the notes is typed by hand.

    BSHARP=/path/to/bsharp ./make.py            convert, check and write
    ./make.py --page                            write the pages again from results.json and real.json"""
import collections, html, json, os, pathlib, re, subprocess, sys, tempfile
from concurrent.futures import ThreadPoolExecutor

here = pathlib.Path(__file__).resolve().parent
EXAMPLES = [
    ("1-account", "Exceptions", "Converts completely", "The exception goes into the signature as <code>fails</code>, what changes the account says <code>mut</code>, and what it keeps says <code>move</code>. The test for null is gone: a <code>string</code> is never null in B#."),
    ("2-words", "Collections", "Converts completely", "<code>TryGetValue</code> becomes a pattern, and <code>Max</code> has to say what happens with an empty list. The report marks two places where another input could give another answer."),
    ("3-levenshtein", "A real class", "Converts completely", 'The main class of <a href="https://github.com/DanHarltey/Fastenshtein">Fastenshtein</a>, as published. Copyright (c) 2017 DanHartley, <a href="https://github.com/DanHarltey/Fastenshtein/blob/master/LICENSE">MIT license</a>. Its array is changed through a second name, so B# writes <code>mut</code> in both places.'),
    ("4-tree", "Parent and child", "Needs a person", "The parent keeps the child and the child keeps the parent. In B# a value has one owner, so somebody has to choose. The rest of the class is ready."),
    ("5-counter", "Shared state", "Needs a person", "A static counter, a <code>lock</code> and an event. Each has another form in B#, and choosing it depends on the program, so the converter leaves the C# there and says what the usual ways are."),
]
project = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><InvariantGlobalization>true</InvariantGlobalization></PropertyGroup></Project>'


def run(*command, cwd=None, text=None):
    r = subprocess.run([str(c) for c in command], cwd=cwd, input=text, capture_output=True, text=True, timeout=300)
    return r.returncode, r.stdout, r.stderr


def convert(example):
    bsharp = os.environ["BSHARP"]; name = example[0]
    source = (here / f"examples/{name}.cs").read_text(encoding="utf-8-sig")
    code, out, err = run(bsharp, "migrate", "-", "--json", text=source)
    assert code in (0, 2), out + err
    r = json.loads(out)
    assert (code == 0) == (example[2] == "Converts completely"), f"{name}: the page says {example[2]!r}"
    result = {k: r[k] for k in ("compiles", "functions", "ready", "notes")} | {"bsharp": r["files"][0]["text"]}
    if code: return name, result
    # The converted program has to print the same. The class alone gets a program that tries 20,000 pairs of texts.
    with tempfile.TemporaryDirectory() as work:
        cs, bs = pathlib.Path(work) / "cs", pathlib.Path(work) / "bs"
        cs.mkdir(); (cs / "Program.csproj").write_text(project); (cs / "Example.cs").write_text(source)
        if "Main" not in source and name.startswith("3"): (cs / "Pairs.cs").write_text((here / "check/Pairs.cs").read_text())
        code, said, err = run(bsharp, "migrate", cs, "-o", bs)
        assert code == 0, said + err
        theirs, ours = run("dotnet", "run", cwd=cs), run(bsharp, "run", cwd=bs)
        assert theirs[:2] == ours[:2] and theirs[0] == 0, f"{name}: C# printed\n{theirs[1]}\nand B#\n{ours[1]}{ours[2]}"
        result["output"] = ours[1].splitlines()
    return name, result


SHARP = "using string int var new static class record public private bool return foreach for if else in out void await async namespace partial readonly object event lock decimal long this is throw try catch get set null default char get".split()
ADDED = "move mut needs fails fail provide view".split()


def paint(code, strong=()):
    pattern = re.compile(r"(?P<c>//[^\n]*)|(?P<s>\$?\"(?:\\.|[^\"\\\n])*\")|(?P<w>\b[A-Za-z_]\w*\b)|(?P<x>.)", re.S)
    lines, inside = [], False
    for line in code.strip("\ufeff\n").split("\n"):
        tag = "mark" if "// TODO(migrate)" in line else "span"
        if inside or line.strip().startswith("/*"):
            inside = "*/" not in line; lines.append(f"<span><i>{html.escape(line, quote=False)}</i></span>"); continue
        text = ""
        for m in pattern.finditer(line):
            t = html.escape(m[0], quote=False)
            if m["c"]: t = f"<i>{t}</i>"
            elif m["s"]: t = f"<q>{t}</q>"
            elif m["w"] in strong or strong and m[0] == "?" and re.match(r"\?[;)]", line[m.start():]) and line[m.start() - 1] == ")": t = f"<b>{t}</b>"
            elif m["w"] in SHARP: t = f"<em>{t}</em>"
            text += t
        lines.append(f"<{tag}>{text or ' '}</{tag}>")
    return f"<pre tabindex=\"0\"><code>{''.join(lines)}</code></pre>"


ticks = lambda s: re.sub(r"`([^`]+)`", r"<code>\1</code>", html.escape(s, quote=False))
many = lambda n, one, more=None: f"{n:,} {one if n == 1 else more or one + 's'}"


def notes(r):
    """The report, with the notes that say the same put together."""
    same = collections.OrderedDict()
    for n in r["notes"]: same.setdefault((n["kind"], n["reason"], n["advice"]), []).append(n["fromLine"])
    out = []
    for (kind, reason, advice), lines in sorted(same.items(), key=lambda x: x[0][0] != "decision"):
        where = f"line {lines[0]}" if len(lines) == 1 else "lines " + ", ".join(map(str, lines))
        out.append(f"<li><strong>{'Decide' if kind == 'decision' else 'Check'}</strong>, {where}: {ticks(reason)}." + (f" <span>Usual ways: {ticks(advice)}.</span>" if advice else "") + "</li>")
    return f"<ul>{''.join(out)}</ul>" if out else ""


def section():
    results = json.loads((here / "results.json").read_text()); real = json.loads((here / "real.json").read_text())
    buttons, panels = [], []
    for i, (name, tab, state, why) in enumerate(EXAMPLES):
        r = results[name]; source = (here / f"examples/{name}.cs").read_text(encoding="utf-8-sig")
        left = sum(n["kind"] == "decision" for n in r["notes"]); checks = len(r["notes"]) - left
        if left: said = f"{many(left, 'decision')} left to a person. {r['ready']} of {many(r['functions'], 'function')} ready."
        elif name.startswith("3"): said = f"Compiles. For 20,000 pairs of made-up texts, the C# and the B# gave the same distances. {many(checks, 'place')} to check."
        else: said = f"Compiles, and prints the same as the C#: {' / '.join(f'<code>{html.escape(l, quote=False)}</code>' for l in r['output'])}. {many(checks, 'place') if checks else 'Nothing'} to check."
        helpers = r['bsharp'].partition('// What this program expects from .NET')[2].strip().count('\n') + 1 if '// What this program expects from .NET' in r['bsharp'] else 0
        if helpers: said += f" It also wrote {helpers} lines of helpers at the end, not shown here."
        buttons.append(f'<button type="button" aria-pressed="{str(i == 0).lower()}" data-m="{name}">{tab}</button>')
        panels.append(f"""<div class="mig" id="m-{name}"{'' if i == 0 else ' hidden'}><h3>{state}</h3><p>{why}</p>
<div class="pair"><figure><figcaption>C#, as written</figcaption>{paint(source)}</figure>
<figure><figcaption>B#, as the command wrote it</figcaption>{paint(r['bsharp'].split('// What this program expects from .NET')[0].rstrip(), ADDED)}</figure></div>
<div class="{'refused' if left else 'ran'}"><strong>{said}</strong>{notes(r)}</div></div>""")
    rows = []
    for r in real:
        top = list(r["blocked"].items())[:3]
        rows.append(f"""<tr><th><a href="https://github.com/{r['repository']}/tree/{r['commit']}">{r['name']}</a></th><td data-l="Size">{r['lines']:,} lines, {many(r['functions'], 'function')}</td><td data-l="Ready">{r['ready']:,}, or {r['ready'] * 100 // r['functions']}%</td><td data-l="What stops the rest">{'; '.join(f'{reason} ({n:,})' for reason, n in top)}</td></tr>""")
    return f"""<section class="band" id="migrate"><h2>Bring your C#, and see what is left to decide</h2>
<p><span><code>bsharp migrate</code> reads C#, writes B#, compiles it and says what it could not decide. All the B# below came out of that command. Words that C# leaves unsaid are in red.</span></p>
<div class="pick" role="group" aria-label="Examples">{''.join(buttons)}</div>
{chr(10).join(panels)}
<h3 class="after">On real libraries, it gets you part of the way</h3>
<p>Three open source libraries, converted as they are. “Ready” means that nothing is left to decide in the function and that the B# compiler accepts it. None of the three compiles as a whole yet, so their tests did not run in B#.</p>
<table class="libs"><thead><tr><th>Library</th><th>Size</th><th>Functions ready</th><th>What stops the rest (places)</th></tr></thead><tbody>{''.join(rows)}</tbody></table>
<p class="note">Lines include comments and blank lines. The three libraries were also used to improve the converter, so expect less from code that it has never seen.</p>
</section>
<script>{{const all=[...document.querySelectorAll('[data-m]')];for(const b of all)b.addEventListener('click',()=>{{for(const x of all){{x.setAttribute('aria-pressed',x===b);document.getElementById('m-'+x.dataset.m).hidden=x!==b}}}})}}</script>"""


CSS = """.mig pre{max-height:560px;overflow:auto}.mig .pair{align-items:stretch}.mig>div:last-child{border-top:2px solid var(--line);margin-top:20px}.mig>.refused{border-color:var(--red)}.mig ul{margin-top:8px;max-width:none}.mig li span{color:var(--soft)}.after{margin-top:56px;font-size:26px}.libs th:first-child{width:16%}.libs td{width:auto}.libs td:nth-child(4){font-weight:400;width:44%}"""

if "--page" not in sys.argv:
    with ThreadPoolExecutor(3) as pool: results = dict(pool.map(convert, EXAMPLES))
    (here / "results.json").write_text(json.dumps(results, indent=1, ensure_ascii=False) + "\n")
    for n, r in results.items(): print(n, r["ready"], "of", r["functions"], "ready,", len(r["notes"]), "notes,", "same output" if "output" in r else "not run")
(here / "section.html").write_text(f"<style>{CSS}</style>\n{section()}\n")
# The page as it is now, with only this section in it, to look at.
template = (pathlib.Path(sys.argv[sys.argv.index("--template") + 1]) if "--template" in sys.argv else here.parent / "template.html").read_text()
head = template[:template.index("<header>")]
(here / "preview.html").write_text(re.sub(r"\{\{\w+\}\}", "", head) + f"<main>{(here / 'section.html').read_text()}</main></body></html>\n")
