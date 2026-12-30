#!/usr/bin/env python3
"""Runs the programs of the scope audit with --sanitize and compares each with expected.txt.

A line of expected.txt is: NAME EXIT CODES. EXIT is the exit code, and CODES the diagnostics that `bsharp run` printed, or `-`.
--write records what happens now: read the difference before committing it.
Usage: tests/audit/run.py [--write] [NAME...]        BSHARP names the compiler; without it, ./bsharp of this repository."""
import concurrent.futures as futures, os, pathlib, re, subprocess, sys
here = pathlib.Path(__file__).resolve().parent
tool = os.environ.get("BSHARP") or str(here.parent.parent / "bsharp")
write = "--write" in sys.argv
names = [a for a in sys.argv[1:] if a != "--write"] or sorted(p.stem for p in here.glob("*.bs"))

def run(name):
    try: r = subprocess.run([tool, "run", "--sanitize", str(here / (name + ".bs"))], capture_output=True, text=True, errors="replace", stdin=subprocess.DEVNULL, timeout=60)
    except subprocess.TimeoutExpired: return name, "timeout -"
    text = r.stdout + r.stderr
    codes = sorted(set(re.findall(r"error ((?:BS|CS)\d+)", text)))
    if "AddressSanitizer" in text or "runtime error:" in text: codes.append("MEMORY")
    if "Unhandled exception" in text or "internal error" in text: codes.append("COMPILER-CRASH")
    return name, f"{r.returncode} {' '.join(codes) or '-'}"

with futures.ThreadPoolExecutor(3) as pool: got = dict(pool.map(run, names))
book = here / "expected.txt"
want = dict(l.split(" ", 1) for l in book.read_text().splitlines() if l) if book.exists() else {}
if write:
    want.update(got)
    book.write_text("".join(f"{n} {want[n]}\n" for n in sorted(want)))
bad = [n for n in names if want.get(n) != got[n]]
for n in bad: print(f"FAIL {n}: expected {want.get(n, 'nothing')}, got {got[n]}")
print(f"{len(names) - len(bad)} as expected, {len(bad)} not")
sys.exit(bool(bad))
