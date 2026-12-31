#!/usr/bin/env python3
"""Builds a small grep in B#, C# and Blood and measures it over a made-up log of 1 GB.

    bench/grep/run.py [--runs N] [--gb N] [--blood PATH] [--write]

C# has two programs: the usual one, compiled ahead of time and by the JIT, and one written for speed that stays in bytes. ripgrep is there as a
reference when it is installed. The log is written once to the cache folder. Everything is read once before, so that no run waits for the disk,
and the output goes to /dev/null, after a first run that compares it. Runs are interleaved.
"""
import argparse, hashlib, os, shutil, statistics, subprocess, sys, tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
from run import ROOT, about, sh, table, write

CACHE = os.path.join(os.environ.get("XDG_CACHE_HOME", os.path.expanduser("~/.cache")), "bsharp-bench")
RG = f", {sh(['rg', '--version']).splitlines()[0]}" if shutil.which("rg") else ""
CASES = {  # name: arguments before the file
    "a text in 0.3% of the lines": ["deadline exceeded"],
    "a text in 20% of the lines": ["Android"],
    "a regular expression with a fixed text in it": ["-e", r'"(GET|POST) /api/orders/\d+ HTTP/1\.1" 5\d\d'],
    "a regular expression of digits only": ["-e", r'[45]\d\d \d{5} [89]\d\.\d'],
}


def build(out, blood):
    commands = {}
    sh([f"{ROOT}/bsharp", "build", f"{HERE}/grep.bs", "--release", "-o", f"{out}/bs"]); commands["B#"] = f"{out}/bs"
    for name, source, aot in (("C# aot", "grep.cs", "true"), ("C# jit", "grep.cs", "false"), ("C# bytes, aot", "grep_bytes.cs", "true")):
        d = f"{out}/{source}.{aot}"; os.makedirs(d); shutil.copy(f"{ROOT}/bench/bench.csproj", d); shutil.copy(f"{HERE}/{source}", d)
        sh(["dotnet", "publish", "bench.csproj", "-nologo", "-v", "q", "-c", "Release", "-p:Bench=grep", f"-p:Source={source}", f"-p:PublishAot={aot}", "-o", f"{d}/out"], cwd=d)
        commands[name] = f"{d}/out/grep"
    if blood:
        shutil.copytree(f"{HERE}/blood", f"{out}/blood"); sh([blood, "build", "lgrep.main", "-o", f"{out}/lgrep"], cwd=f"{out}/blood"); commands["Blood"] = f"{out}/lgrep"
    return commands


def run(measure, command):
    """Seconds and peak memory in MiB."""
    with tempfile.TemporaryFile() as numbers:
        r = subprocess.run(["sh", "-c", f'exec "$@" 3>&{numbers.fileno()}', "sh", measure, *command], stdout=subprocess.DEVNULL, pass_fds=[numbers.fileno()])
        if r.returncode: sys.exit(f"{' '.join(command)} ended with {r.returncode}")
        numbers.seek(0); ns, kb = numbers.read().split()
    return int(ns) / 1e9, int(kb) / 1024


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--runs", type=int, default=9); p.add_argument("--gb", type=float, default=1); p.add_argument("--blood", default=shutil.which("blood")); p.add_argument("--write", action="store_true")
    o = p.parse_args(); os.makedirs(CACHE, exist_ok=True); log = f"{CACHE}/log-{o.gb:g}gb.txt"
    if not os.path.exists(log): sh([sys.executable, f"{HERE}/log.py", f"{log}.part", str(o.gb)]); os.rename(f"{log}.part", log)
    lines = 0; digest = hashlib.sha256()
    with open(log, "rb") as f:
        while data := f.read(1 << 20): lines += data.count(b"\n"); digest.update(data)
    out = tempfile.mkdtemp(prefix="bench")
    try:
        commands = build(out, o.blood); measure = f"{out}/measure"; sh(["clang", "-O2", f"{ROOT}/bench/measure.c", "-o", measure])
        cases = {c: {n: [e, *a, log] for n, e in commands.items() if not (a[0] == "-e" and "bytes" in n)} for c, a in CASES.items()}
        for case, programs in cases.items():
            texts = {n: hashlib.sha256(subprocess.run(c, stdout=subprocess.PIPE).stdout).hexdigest() for n, c in programs.items()}
            if len(set(texts.values())) > 1: sys.exit(f"{case}: the programs do not print the same\n{texts}")
            if shutil.which("rg"): programs["ripgrep"] = [shutil.which("rg"), "--no-config", "-N", *(["-F"] if CASES[case][0] != "-e" else []), *CASES[case], log]
        times, memory = {}, {}
        for i in range(o.runs):
            for case, programs in cases.items():
                for n in programs if i % 2 == 0 else reversed(programs):
                    t, mb = run(measure, programs[n]); times.setdefault((case, n), []).append(t); memory.setdefault((case, n), []).append(mb)
        names = [*commands, *(["ripgrep"] if shutil.which("rg") else [])]
        def seconds(c, n): v = times.get((c, n)); return f"{statistics.median(v):.2f} ({min(v):.2f} to {max(v):.2f})" if v else "none"
        def mib(c, n): v = memory.get((c, n)); return f"{statistics.median(v):.1f}" if v else "none"
        text = "\n\n".join([f"Measured on {about(o.blood)}, {o.runs} runs{RG}. The log has {os.path.getsize(log) / 1e9:.2f} GB and {lines:,} lines (SHA-256 `{digest.hexdigest()[:16]}…`).",
            "Seconds for the whole run, median (fastest to slowest):", table(["", *names], [[c, *(seconds(c, n) for n in names)] for c in cases]),
            "Most memory in use, in MiB:", table(["", *names], [[c, *(mib(c, n) for n in names)] for c in cases])])
        print(text)
        if o.write: write(f"{HERE}/README.md", text)
    finally: shutil.rmtree(out)


if __name__ == "__main__": main()
