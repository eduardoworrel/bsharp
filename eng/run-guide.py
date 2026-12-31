#!/usr/bin/env python3
"""Checks the code in docs/guide/*.md and the programs in examples/, so that neither can go out of date.

A ```csharp block must compile on its own, and its tests must pass. With an ```output block right after it, it runs and must print that.
Lines that end in `//! CODE` must give exactly that error, as in tests/errors. `<!-- part -->` before a block says that it is not a whole program.
Programs in examples/ (except rejected/, see run-errors.py) and demos/ must pass their tests, and print examples/expected/NAME.out where that file exists.
The tests of examples/failing/ must fail, with the report in examples/expected/NAME.out.
Every diagnostic of the compiler must be explained in docs/guide/diagnostics.md. Arguments choose files: eng/run-guide.py ownership.md services.bs
"""
import glob, os, re, subprocess, sys, tempfile
from concurrent.futures import ThreadPoolExecutor

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TOOL = [os.environ.get("BSHARP") or ROOT + "/bsharp"]
BLOCK = re.compile(r"(<!-- part -->\n)?^```csharp\n(.*?)^```\n(?:\n```output\n(.*?)^```$)?", re.S | re.M)


def call(verb, file, *more):
    r = subprocess.run([*TOOL, verb, file, *more], capture_output=True, text=True, encoding="utf-8", timeout=120, cwd=tempfile.gettempdir())
    return r.returncode, r.stdout, r.stderr


def check(name, code, expected, folder):
    """Returns what is wrong with one block, or None."""
    file = f"{folder}/{re.sub('[^a-z0-9]+', '_', name)}.bs"
    with open(file, "w", encoding="utf-8") as f: f.write(code)
    if "//!" in code:
        _, _, err = call("check", file)
        got = {}
        for m in re.finditer(re.escape(file) + r":(\d+):\d+: error (\w+)", err): got.setdefault(int(m[1]), set()).add(m[2])
        want = {i: set(l.split("//!")[1].split()) for i, l in enumerate(code.split("\n"), 1) if "//!" in l}
        return None if got == want else f"expected errors {want}, got {got}\n{err}"
    if re.search(r'^\s*test "', code, re.M):
        status, out, err = call("test", file)
        if status: return out + err
    if expected is None:
        status, out, err = call("check", file)
        return out + err if status else None
    status, out, err = call("run", file)
    return None if (status, out) == (0, expected) else f"exit {status}, printed\n{out}{err}\ninstead of\n{expected}"


def example(file, *more):
    status, out, err = call("test", file, *more)
    if status: return out + err
    want = f"{ROOT}/examples/expected/{os.path.basename(file)[:-3]}.out"
    if not os.path.exists(want): return None
    status, out, err = call("run", file)
    return None if (status, out) == (0, open(want, encoding="utf-8").read()) else f"exit {status}, printed\n{out}{err}"


def failing(file):
    name = os.path.relpath(file, ROOT).replace(os.sep, "/")
    r = subprocess.run([*TOOL, "test", name], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8", timeout=120, cwd=ROOT)
    want = open(f"{ROOT}/examples/expected/{os.path.basename(file)[:-3]}.out", encoding="utf-8").read()
    return None if r.returncode and r.stdout == want else f"exit {r.returncode}, printed\n{r.stdout}instead of\n{want}"


def main():
    chosen = lambda f: not sys.argv[1:] or os.path.basename(f) in sys.argv[1:]
    with tempfile.TemporaryDirectory() as folder, ThreadPoolExecutor(os.cpu_count()) as pool:
        jobs = []
        for f in filter(chosen, sorted(glob.glob(ROOT + "/docs/guide/*.md"))):
            text = open(f, encoding="utf-8").read()
            for m in BLOCK.finditer(text):
                name = f"{os.path.basename(f)}:{text.count(chr(10), 0, m.start()) + 1}"
                if not m[1]: jobs.append((name, pool.submit(check, name, m[2], m[3], folder)))
        for f in filter(chosen, sorted(set(glob.glob(ROOT + "/examples/**/*.bs", recursive=True)) - set(glob.glob(ROOT + "/examples/rejected/*.bs")))):
            jobs.append((os.path.basename(f), pool.submit(failing if os.path.basename(os.path.dirname(f)) == "failing" else example, f)))
        for f, *more in (["board/board.bs"], ["particles/bsharp/particles.bs", "particles/bsharp/world.bs"]):
            if chosen(f): jobs.append((f, pool.submit(example, *(f"{ROOT}/demos/{x}" for x in (f, *more)))))
        bad = 0
        for name, job in jobs:
            if problem := job.result(): bad += 1; print(f"FAIL {name}\n" + "\n".join("     " + l for l in problem.strip().split("\n")[:25]))
    if chosen("diagnostics.md"):
        # The codes that the compiler's table defines, without the one for what is not built yet.
        codes = set(re.findall(r'\["(BS\d+)"\]', open(ROOT + "/src/compiler/Diag.cs", encoding="utf-8").read())) - {"BS9001"}
        told = set(re.findall(r"^\| `(BS\d+)`", open(ROOT + "/docs/guide/diagnostics.md", encoding="utf-8").read(), re.M))
        if codes != told: bad += 1; print(f"FAIL diagnostics.md: not explained {sorted(codes - told)}, unknown {sorted(told - codes)}")
    print(f"{len(jobs)} programs, {bad} problems")
    sys.exit(bad > 0)


main()
