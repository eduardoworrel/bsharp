#!/usr/bin/env python3
"""Writes site/index.html from template.html, the checked cases, the compared programs and bench/README.md.

No number is typed by hand here: run bench/run.py --write or site/cases/check.py, then this."""
import html, json, os, pathlib, re, sys

site = pathlib.Path(__file__).resolve().parent
repo = pathlib.Path(os.environ.get("BSHARP_REPO", site.parent))  # the checkout, when this folder is not inside it
read = lambda path: (site / path).read_text().rstrip("\n")
SHARP = "using string int var new static class record public private bool return foreach for if in out void await namespace this is throw decimal enum type".split()
ADDED = "move mut needs fails fail provide scope fork view service layer test".split()
BLOOD = "fn let needs fails test provide assert".split()


def paint(code, words, strong=(), marked=None):
    """Code as HTML: comments, strings and words told apart, and the line that the compiler names."""
    pattern = re.compile(r"(?P<c>//[^\n]*)|(?P<s>\$?\"(?:\\.|[^\"\\\n])*\")|(?P<w>\b[A-Za-z_]\w*\b)|(?P<x>.)", re.S)
    lines = []
    for number, line in enumerate(code.split("\n"), 1):
        text = ""
        for m in pattern.finditer(line):
            t = html.escape(m[0], quote=False)
            if m["c"]: t = f"<i>{t}</i>"
            elif m["s"]: t = f"<q>{t}</q>"
            elif m["w"] in strong: t = f"<b>{t}</b>"
            elif m["w"] in words: t = f"<em>{t}</em>"
            text += t
        lines.append(f"<mark>{text}</mark>" if number == marked else f"<span>{text or ' '}</span>")
    return f"<pre><code>{''.join(lines)}</code></pre>"


CASES = [
    ("1-changed-while-reading", "Changing a list while walking it", "The loop is still reading the list when the body removes an item from it."),
    ("2-lost-update", "Two tasks adding to one number", "Both read, add and write back. When they overlap, a sale disappears."),
    ("3-used-after-close", "Using what another function closed", "<code>Finish</code> disposes the connection. Nothing in the C# call says so; in B#, <code>move</code> does."),
    ("4-ignored-failure", "Not noticing that parsing failed", "<code>TryParse</code> answers false, nobody looks, and the order costs nothing."),
    ("5-empty-slot", "Reading a slot nobody filled", "The array has three places and one passenger. Nullable checks are on, and C# still says nothing."),
]


def cases():
    results = json.loads(read("cases/results.json")); out = []
    for name, title, why in CASES:
        r = results[name]; c = r["csharp"]
        if "runs" in c:
            outcome = f"Compiles. Expected 2,000,000; in {c['runs']} runs it was wrong {c['runs'] - c['right']} times, once by as much as {2_000_000 - c['lowest']:,}."
        elif c["exit"]:
            error = next(l for l in c["output"] if l.startswith("Unhandled exception. "))
            kind, message = error.removeprefix("Unhandled exception. ").split(": ", 1)
            outcome = f"Compiles, then stops while running: <code>{html.escape(kind.split('.')[-1])}</code>. {html.escape(message)}"
        else: outcome = f"Compiles, runs, and prints <code>{html.escape(c['output'][0])}</code>."
        first = r["bsharp"][0]
        line = int(re.search(r"bug\.bs:(\d+):", first)[1])
        code, message = re.search(r"error (\w+): (.*)", first).groups()
        ticks = lambda s: re.sub(r"`([^`]+)`", r"<code>\1</code>", html.escape(s, quote=False))
        notes = "".join(f"<br>{ticks(l.strip().replace(name + '/', ''))}" for l in r["bsharp"] if l.startswith("  note: ") or l.startswith("  help: "))
        out.append(f"""<article><h3>{title}</h3><p>{why}</p>
<div class="pair"><figure><figcaption>C#</figcaption>{paint(read(f'cases/{name}/bug.cs'), SHARP)}<p class="ran">{outcome}</p></figure>
<figure><figcaption>B#</figcaption>{paint(read(f'cases/{name}/bug.bs'), SHARP, ADDED, line)}<p class="refused"><strong>Does not compile. Line {line}, {code}:</strong> {ticks(message)}{notes}</p></figure></div>
<details><summary>The version B# accepts</summary>{paint(read(f'cases/{name}/fixed.bs'), SHARP, ADDED)}<p>Prints {', '.join(f'<code>{html.escape(l, quote=False)}</code>' for l in r['fixed'])}.</p></details></article>""")
    return "\n".join(out)


def tables():
    """The tables of bench/README.md as {title: (columns, {row: [values]})}."""
    text = (repo / "bench/README.md").read_text(); found = {}
    for title, table in re.findall(r"^([^\n|]+):\n\n((?:\|[^\n]*\n)+)", text, re.M):
        rows = [[c.strip() for c in l.strip().strip("|").split("|")] for l in table.strip().split("\n")]
        found[title.split(",")[0]] = (rows[0][1:], {re.sub(r"\[(\w+)\].*", r"\1", r[0]): r[1:] for r in rows[2:]})
    return found, re.search(r"^Measured on .*$", text, re.M)[0]


WHAT = {"hello": "start and print a line", "nbody": "floating point", "matmul": "checked array loops", "trees": "many small objects", "words": "text and a hash table",
        "sort": "the library's sort", "json": "write and read JSON", "mandelbrot": "every processor at once"}


def figures():
    found, measured = tables()
    time, memory, size, wasm = (found[k] for k in ("Median time of a whole run", "Most memory in use", "Size of the program", "Size of the WebAssembly module"))
    number = lambda t, row, column: float(t[1][row][t[0].index(column)])
    spread = {n: float(r[-1].rstrip("%")) for n, r in time[1].items()}

    def verdict(n, other):
        a, b = number(time, n, "B#"), number(time, n, other)
        return "tie" if abs(a - b) / min(a, b) * 100 <= spread[n] else "win" if a < b else "loss"
    say = {"win": "B# faster than C# aot", "tie": "Too close to call against C# aot", "loss": "B# slower than C# aot"}
    data = {"time": time, "memory": memory, "size": size}
    charts = []
    for n in time[1]:
        rows = {k: {c: number(t, n, c) for c in t[0] if c != "widest spread"} for k, t in data.items()}
        charts.append({"name": n, "what": WHAT[n], "note": f"{say[verdict(n, 'C# aot')]}. Spread {spread[n]:.0f}%.", **rows})
    count = lambda other, v: sum(verdict(n, other) == v for n in time[1])
    names = lambda other, v: ", ".join(n for n in time[1] if verdict(n, other) == v) or "none"
    total = len(charts)
    less = [n for n in memory[1] if number(memory, n, "B#") < number(memory, n, "C# aot")]
    more = [n for n in memory[1] if n not in less]
    listed = "; ".join(f"{n}, {number(memory, n, 'B#'):g} MiB against {number(memory, n, 'C# aot'):g}" for n in more)
    small = {n: [re.search(r"\((\d+)\)", c)[1] for c in r] for n, r in wasm[1].items()}
    return {
        "CHARTS": json.dumps(charts, ensure_ascii=False), "MEASURED": html.escape(measured), "TOTAL": str(total),
        "AOT_WIN": str(count("C# aot", "win")), "AOT_TIE": names("C# aot", "tie"), "AOT_LOSS": names("C# aot", "loss"),
        "BLOOD_TIE": str(count("Blood", "tie")), "BLOOD_WIN": names("Blood", "win"), "BLOOD_LOSS": names("Blood", "loss"),
        "MEM_LESS": str(len(less)), "MEM_MORE": f"<li>More memory than C# aot: {listed}.</li>\n" if more else "",
        "TREES": f"{number(memory, 'trees', 'B#'):g} MiB against {number(memory, 'trees', 'Blood'):g}",
        "HELLO_KB": f"{number(size, 'hello', 'B#'):g}", "HELLO_AOT": f"{number(size, 'hello', 'C# aot'):,.0f}",
        "WASM": "; ".join(f"{n}, {b} KB against {o}" for n, (b, o) in small.items()),
    }


def particles():
    """The bars of the particles, from the table of demos/README.md."""
    text = (repo / "demos/README.md").read_text()
    rows = dict((r[0], r[1:]) for r in re.findall(r"^\| ([^|]+) \| ([^|]+) \| ([^|]+) \|$", text, re.M))
    def size(label):
        n = [float(x.replace(",", "")) for x in re.findall(r"[\d.,]+", label)]
        return sum(n) / len(n) * (1000 if "MB" in label else 1)
    out = []
    for key, title in [("Download with gzip", "Download, compressed"), ("Until the first picture, without a network", "Until the first picture, not counting the network"),
                       ("Calculation in each frame, 4,700 particles", "Calculation in each frame, 4,700 particles"), ("Particles that fit in 60 frames per second", "Particles that fit in 60 frames per second (more is better)")]:
        a, b = rows[key]; top = max(size(a), size(b))
        out.append(f"<p>{title}</p>" + "".join(f'<div class="row{c}"><span>{n}</span><div><u style="width:calc((100% - 130px)*{size(v) / top:.4f})"></u>{v}</div></div>' for n, v, c in (("B#", a, " b"), ("C#", b, ""))))
    return "".join(out)


def log_search():
    """The bars of the search in 1 GB, from bench/grep/README.md: medians, with the range of the runs beside B#."""
    text = (repo / "bench/grep/README.md").read_text()
    def table(title):
        lines = re.search(rf"^{title}[^\n]*:\n\n((?:\|[^\n]*\n)+)", text, re.M)[1].strip().split("\n")
        rows = [[c.strip() for c in l.strip("|").split("|")] for l in lines]
        return rows[0][1:], {r[0]: r[1:] for r in rows[2:]}
    names, rows = table("Seconds for the whole run"); memory = table("Most memory in use")[1]
    short = {"C# bytes, aot": "C# bytes"}
    out = []
    for title, cells in rows.items():
        values = [(short.get(n, n), float(c.split()[0]), re.search(r"\((.*)\)", c)[1]) for n, c in zip(names, cells) if c != "none"]
        top = max(v for _, v, _ in values)
        out.append(f"<div><h3>{title[0].upper() + title[1:].replace('regular expression', 'regex')}</h3>" + "".join(
            f'<div class="row{" b" if n == "B#" else ""}" title="{n}: {r} s"><span>{n}</span><div><u style="width:calc((100% - 52px)*{v / top:.4f})"></u>{v:.2f}</div></div>' for n, v, r in values) + "</div>")
    first = dict(zip(names, memory["a text in 0.3% of the lines"]))
    measured = re.search(r"^Measured on .*$", text, re.M)[0]
    measured = re.sub(r" \(SHA-256[^)]*\)", "", measured)
    return "".join(out), first["B#"], first["C# aot"], first["C# bytes, aot"], html.escape(measured)


def cinnabar():
    """The bars of the cache server, from apps/cinnabar/bench/results.json: medians, with the range of the rounds as a title."""
    data = json.loads((repo / "apps/cinnabar/bench/results.json").read_text()); all_, disk = data["summary"], data["program_mb"]
    servers = ("Cinnabar", "Garnet", "Redis")
    charts = [("fixed_rate.server_cpu_us_per_op", "Processor time per command", "µs, at 60,000 commands a second", 1, "{:.1f}"),
              ("million_texts_mb", "Memory, a million texts", "MB, 100 bytes each", 1, "{:,.0f}"), ("start_ms", "Start until the first answer", "ms", 1, "{:,.1f}"),
              ("single.ops", "Throughput, one at a time", "thousand commands a second, more is better", 1e3, "{:,.0f}"),
              ("pipeline_32.ops", "Throughput, 32 at a time", "thousand commands a second, more is better", 1e3, "{:,.0f}"),
              ("fixed_rate.p50_ms", "Median answer", "ms, at 60,000 commands a second", 1, "{:.2f}"), ("fixed_rate.p99_ms", "1% of answers take longer than", "ms, at 60,000 a second; tie with Garnet", 1, "{:.2f}"),
              ("hashes_mb", "Memory, 100,000 hashes", "MB", 1, "{:,.0f}")]
    out = []
    for key, title, unit, by, form in charts:
        row = all_[key]; top = max(row[n]["median"] for n in servers)
        out.append(f"<div><h3>{title}</h3><p>{unit}</p>" + "".join(
            f'<div class="row{" b" if n == "Cinnabar" else ""}" title="{n}: {form.format(row[n]["min"] / by)} to {form.format(row[n]["max"] / by)}"><span>{n}</span><div><u style="width:calc((100% - 52px)*{row[n]["median"] / top:.4f})"></u>{form.format(row[n]["median"] / by)}</div></div>' for n in servers) + "</div>")
    return "".join(out), f"{disk['Cinnabar']:.1f} MB; Redis, {disk['Redis']:.1f} MB; Garnet, {disk['Garnet']:.1f} MB and a .NET runtime of {disk['.NET runtime Garnet needs']:.1f} MB"


def rinha():
    """The bars of the back-end contest, from bench/rinha/results.json: medians, with the range of the runs as a title."""
    runs = json.loads((repo / "bench/rinha/results.json").read_text())["runs"]; out = []
    for title, unit, get, form in [("Score", "more is better; B# and C# tie", lambda r: r["profit"], "{:,.0f}"), ("p99 that is scored", "ms; B# and C# tie", lambda r: r["official_p99_ms"], "{:.1f}"),
                                   ("Processor time", "seconds, the three API containers", lambda r: r["api_cpu_s"], "{:.0f}"), ("Peak memory", "MiB, the three API containers", lambda r: r["api_memory_mib"]["peak"], "{:.0f}")]:
        values = {e: sorted(get(r) for r in runs if r["entry"] == e) for e in ("B#", "C#", "Blood")}
        top = max(v[len(v) // 2] for v in values.values()); room = 78 if title == "Score" else 52
        out.append(f"<div><h3>{title}</h3><p>{unit}</p>" + "".join(
            f'<div class="row{" b" if e == "B#" else ""}" title="{e}: {form.format(v[0])} to {form.format(v[-1])}"><span>{e}</span><div><u style="width:calc((100% - {room}px)*{v[len(v) // 2] / top:.4f})"></u>{form.format(v[len(v) // 2])}</div></div>' for e, v in values.items()) + "</div>")
    return "".join(out)


def jotter():
    """The bars of the JSON library, from the tables of packages/jotter/README.md, with the range of the processes beside each median."""
    text = (repo / "packages/jotter/README.md").read_text(); out = []
    show = [("Jotter", "Jotter"), ("Newtonsoft.Json", "Newtonsoft"), ("Newtonsoft.Json, tuned GC", "+ tuned GC"), ("System.Text.Json (.NET)", ".NET"), ("System.Text.Json (.NET), tuned GC", "+ tuned GC"), ("`JsonDocument` (.NET), read only", "JsonDocument")]
    for verb, title in (("Read", "Read into a tree and visit every value"), ("Write", "Write a tree")):
        lines = re.search(rf"^\*\*{title}\*\* \(MB/s[^\n]*\n\n((?:\|[^\n]*\n)+)", text, re.M)[1].strip().split("\n")
        rows = {c[0]: c[1:] for c in ([x.strip() for x in l.strip("|").split("|")] for l in lines)}
        for i, column in enumerate(next(iter(rows.values()))):
            cells = [(label, *re.match(r"(\d+) \((.*)\)", rows[name][i]).groups()) for name, label in show if name in rows]
            top = max(int(v) for _, v, _ in cells); name, size = column.split(", ")
            out.append(f"<div><h3>{verb} {name}</h3><p>MB/s; {size} document</p>" + "".join(
                f'<div class="row{" b" if l == "Jotter" else ""}"><span>{l}</span><div><u style="width:calc((100% - 118px)*{int(v) / top:.4f})"></u>{v}<small>{r}</small></div></div>' for l, v, r in cells) + "</div>")
    return "".join(out)


page = read("template.html")
values = {"CASES": cases(), "MIGRATE": read("migrate/section.html"), "CODE_CS": paint(read("compare/PageSize.cs"), SHARP), "CODE_BLOOD": paint(read("compare/page_size.blood"), BLOOD),
          "CODE_BS": paint(read("compare/page_size.bs"), SHARP, ADDED), **dict(zip(("LOG", "LOG_B", "LOG_CS", "LOG_BYTES", "LOG_MEASURED"), log_search())), **dict(zip(("CINNABAR", "CINNABAR_DISK"), cinnabar())), "JOTTER": jotter(), "RINHA": rinha(), "PARTICLES": particles(), "BOARD_LINES": str(len((repo / "demos/board/board.bs").read_text().rstrip("\n").split("\n"))), "PW": "1200", "PH": "480", **figures()}
page = re.sub(r"\{\{(\w+)\}\}", lambda m: values[m[1]], page)
(site / "index.html").write_text(page + "\n")
print({k: v for k, v in values.items() if len(v) < 200}, file=sys.stderr)
