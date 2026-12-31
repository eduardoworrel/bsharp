#!/usr/bin/env python3
"""Builds the benchmarks in B#, C# and Blood, checks that they print the same and measures them.

    bench/run.py [names] [--runs N] [--blood PATH] [--wasm] [--write]

C# runs twice: compiled ahead of time (`aot`) and by the JIT (`jit`). Without a Blood compiler (--blood, or `blood` on PATH) its column is left out.
Runs are interleaved, so that a slow moment of the machine reaches every language. The first run of each program is not counted.
--wasm also builds each program for WebAssembly and compares sizes. --write puts the tables in bench/README.md.
"""
import argparse, gzip, os, platform, re, shutil, statistics, subprocess, sys, tempfile, time
from concurrent.futures import ThreadPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
BENCHES = {  # name: (argument, what the table calls it)
    "hello": ([], "start and print a line"),
    "nbody": (["5000000"], "floating point"),
    "matmul": (["600"], "checked array loops"),
    "trees": (["18"], "allocation"),
    "words": (["2000000"], "strings and hash table"),
    "sort": (["3000000"], "library sort"),
    "json": (["50000"], "JSON of a derived type"),
    "mandelbrot": (["2000"], "every processor"),
}
WASM = ["hello", "words", "json"]


def sh(args, **kw):
    r = subprocess.run(args, capture_output=True, text=True, **kw)
    if r.returncode: sys.exit(f"{' '.join(args)}\n{r.stdout}{r.stderr}")
    return r.stdout


def build(names, out, blood, wasm):
    """Returns {name: {language: command}} and {name: {language: size of the program}}."""
    commands, sizes = {n: {} for n in names}, {n: {} for n in names}
    if blood:
        shutil.copytree(HERE, f"{out}/blood", ignore=shutil.ignore_patterns("*.cs", "*.bs", "bench.csproj", "grep", "rinha"))
    def one(n):
        print("building", n, file=sys.stderr)
        sh([f"{ROOT}/bsharp", "build", f"{HERE}/{n}/{n}.bs", "--release", "-o", f"{out}/{n}.bs"])
        commands[n]["B#"] = [f"{out}/{n}.bs"]
        # Published from a copy, so that no obj/ appears in the repository.
        os.makedirs(f"{out}/cs/{n}")
        shutil.copy(f"{HERE}/bench.csproj", f"{out}/cs/{n}"); shutil.copytree(f"{HERE}/{n}", f"{out}/cs/{n}/{n}")
        for kind, flag in (("aot", "true"), ("jit", "false")):
            sh(["dotnet", "publish", "bench.csproj", "-nologo", "-v", "q", "-c", "Release", f"-p:Bench={n}", f"-p:PublishAot={flag}", "-o", f"{out}/{n}.{kind}"], cwd=f"{out}/cs/{n}")
            commands[n][f"C# {kind}"] = [f"{out}/{n}.{kind}/{n}"]
    with ThreadPoolExecutor(3) as pool: list(pool.map(one, names))
    for n in names:
        if blood:
            sh([blood, "build", f"bench.{n}.main", "-o", f"{out}/{n}.blood"], cwd=f"{out}/blood")
            commands[n]["Blood"] = [f"{out}/{n}.blood"]
        for lang, c in commands[n].items():
            if lang != "C# jit": sizes[n][lang] = os.path.getsize(c[0])
    modules = {}
    if wasm:
        for n in [n for n in WASM if n in names]:
            modules[n] = {"B#": f"{out}/{n}.bs.wasm"}
            sh([f"{ROOT}/bsharp", "build", f"{HERE}/{n}/{n}.bs", "--release", "--wasm", "-o", modules[n]["B#"]])
            if blood:
                modules[n]["Blood"] = f"{out}/{n}.blood.wasm"
                sh([blood, "build", f"bench.{n}.main", "--target", "wasm32-wasip1", "-o", modules[n]["Blood"]], cwd=f"{out}/blood")
    return commands, sizes, modules


def run(measure, cmd):
    """Milliseconds, peak memory in MiB and output."""
    with tempfile.TemporaryFile() as numbers:
        r = subprocess.run(["sh", "-c", f'exec "$@" 3>&{numbers.fileno()}', "sh", measure, *cmd], stdout=subprocess.PIPE, pass_fds=[numbers.fileno()])
        if r.returncode: sys.exit(f"{' '.join(cmd)} ended with {r.returncode}")
        numbers.seek(0); ns, kb = numbers.read().split()
    return int(ns) / 1e6, int(kb) / 1024, r.stdout


def about(blood):
    """The date, the machine and the versions, for the top of a table."""
    cpu = next((l.split(":")[1].strip() for l in open("/proc/cpuinfo") if l.startswith("model name")), platform.processor()) if os.path.exists("/proc/cpuinfo") else platform.processor()
    versions = [f"B# {sh(['git', '-C', ROOT, 'rev-parse', '--short', 'HEAD']).strip()}", sh(["clang", "--version"]).split("\n")[0].replace("Ubuntu ", ""), f".NET {sh(['dotnet', '--version']).strip()}"]
    if blood: versions.append(sh([blood, "--version"]).split(" (")[0].replace("blood", "Blood").strip())
    return f"{time.strftime('%Y-%m-%d')}, {platform.system()} {platform.machine()}, {cpu}, {os.cpu_count()} processors, {', '.join(versions)}"


def write(file, text):
    """Puts the tables between the two marks of a README."""
    s = open(file).read()
    open(file, "w").write(re.sub(r"(<!-- results -->\n).*(<!-- end -->)", lambda m: f"{m[1]}\n{text}\n\n{m[2]}", s, flags=re.S))


def table(head, rows):
    return "\n".join(["| " + " | ".join(head) + " |", "|---|" + "---:|" * (len(head) - 1)] + ["| " + " | ".join(r) + " |" for r in rows])


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("names", nargs="*"); p.add_argument("--runs", type=int, default=9)
    p.add_argument("--blood", default=shutil.which("blood")); p.add_argument("--wasm", action="store_true"); p.add_argument("--write", action="store_true")
    o = p.parse_args()
    if set(o.names) - set(BENCHES): p.error(f"unknown benchmark; there are {', '.join(BENCHES)}")
    names = o.names or list(BENCHES)
    out = tempfile.mkdtemp(prefix="bench")
    try:
        commands, sizes, modules = build(names, out, o.blood, o.wasm)
        measure = f"{out}/measure"; sh(["clang", "-O2", f"{HERE}/measure.c", "-o", measure])
        langs = list(next(iter(commands.values())))
        times, memory = {}, {}
        for n in names:
            args = BENCHES[n][0]
            texts = {lang: run(measure, c + args)[2] for lang, c in commands[n].items()}
            if len(set(texts.values())) > 1: sys.exit(f"{n}: the programs do not print the same\n{texts}")
            for i in range(o.runs):
                for lang in langs if i % 2 == 0 else reversed(langs):
                    t, mb, _ = run(measure, commands[n][lang] + args)
                    times.setdefault((n, lang), []).append(t); memory.setdefault((n, lang), []).append(mb)
            print(n, {l: round(statistics.median(times[n, l]), 1) for l in langs}, file=sys.stderr)

        def ms(n, l):
            m = statistics.median(times[n, l]); return f"{m:.1f}" if m < 100 else f"{m:.0f}"
        def spread(n): return f"{max((max(times[n, l]) - min(times[n, l])) / statistics.median(times[n, l]) for l in langs) * 100:.0f}%"
        label = lambda n: f"[{n}]({n}/): {BENCHES[n][1]}"
        text = ["Median time of a whole run, in ms:", table(["", *langs, "widest spread"], [[label(n), *(ms(n, l) for l in langs), spread(n)] for n in names]),
                "Most memory in use, in MiB:", table(["", *langs], [[n, *(f"{statistics.median(memory[n, l]):.1f}" for l in langs)] for n in names]),
                "Size of the program, in KiB (the JIT needs the .NET runtime, 70 MB or more):",
                table(["", *(l for l in langs if l != "C# jit")], [[n, *(f"{sizes[n][l] / 1024:.0f}" for l in langs if l != "C# jit")] for n in names])]
        if modules:
            ls = [l for l in ("B#", "Blood") if l in next(iter(modules.values()))]
            def size(f): b = open(f, "rb").read(); return f"{len(b) / 1024:.0f} ({len(gzip.compress(b, 9)) / 1024:.0f})"
            text += ["Size of the WebAssembly module, in KiB (compressed with gzip):", table(["", *ls], [[n, *(size(m[l]) for l in ls)] for n, m in modules.items()])]
        text.insert(0, f"Measured on {about(o.blood)}, {o.runs} runs.")
        text = "\n\n".join(text)
        print(text)
        if o.write: write(f"{HERE}/README.md", text)
    finally: shutil.rmtree(out)


if __name__ == "__main__": main()
