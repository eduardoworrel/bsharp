#!/usr/bin/env python3
"""Checks what `bsharp test` prints: tests/testing/NAME.bs against NAME.out, with the options in NAME.args; then that only
affected tests run again. `-w` runs on WebAssembly, `-W` as Windows programs in Wine, `--update` rewrites the expected output."""
import concurrent.futures, difflib, os, shutil, subprocess, sys, tempfile
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
here = root + "/tests/testing/"
flag, update = "--wasm" if "-w" in sys.argv else "--windows" if "-W" in sys.argv else None, "--update" in sys.argv
names = [a for a in sys.argv[1:] if a[0] != "-"]
cache = tempfile.mkdtemp()

def bsharp(files, options=(), cwd=root):
    env = dict(os.environ, BSHARP_CACHE=cache)
    r = subprocess.run([os.environ.get("BSHARP") or root + "/bsharp", "test", *files, *([flag] if flag else []), "--", *options], cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8")
    return f"{r.stdout}exit {r.returncode}\n".replace(f" {flag}", "")

def expected(name):
    args = open(here + name + ".args", encoding="utf-8").read().split() if os.path.exists(here + name + ".args") else []
    out = bsharp([f"tests/testing/{name}.bs"], args)
    if update: open(here + name + ".out", "w", encoding="utf-8", newline="\n").write(out)
    want = open(here + name + ".out", encoding="utf-8").read()
    return name, "" if out == want else "\n".join(difflib.unified_diff(want.split("\n"), out.split("\n"), "expected", "got", lineterm=""))

def affected():
    """Edits a program step by step and checks how many tests run."""
    d = tempfile.mkdtemp()
    text = """
static int Twice(int x) => x * 2;
static int Half(int x) => x / 2;
test "twice" { Assert.Equal(4, Twice(2)); }
test "half" { Assert.Equal(1, Half(2)); }
test "table" { Assert.Equal(3, Table.Three); }
class Table { public static readonly int Three = 3; }
"""
    steps = [
        ("the first run", text, "3 passed, 0 failed"),
        ("nothing changed", None, "0 passed, 0 failed, 3 unchanged"),
        ("a comment and a new line", lambda t: "// note\n\n" + t, "0 passed, 0 failed, 3 unchanged"),
        ("a new test", lambda t: 'test "new" (string s) { Assert.True(s.Length >= 0); }\n' + t, "1 passed, 0 failed, 3 unchanged"),
        ("a function one test uses", lambda t: t.replace("x * 2", "x + x"), "1 passed, 0 failed, 3 unchanged"),
        ("a static one test uses", lambda t: t.replace("Three = 3", "Three = 1 + 2 * 1 + 0 * Table.Two; public static readonly int Two = 2"), "1 passed, 0 failed, 3 unchanged"),
        ("a mistake", lambda t: t.replace("x / 2", "x / 3"), "0 passed, 1 failed, 3 unchanged"),
        ("still wrong", None, "0 passed, 1 failed, 3 unchanged"),
        ("fixed", lambda t: t.replace("x / 3", "x / 2"), "0 passed, 0 failed, 4 unchanged"),
    ]
    bad = ""
    for what, change, want in steps:
        if change: text = change(text) if callable(change) else change
        open(d + "/a.bs", "w", encoding="utf-8", newline="\n").write(text)
        out = bsharp(["a.bs"], cwd=d)
        if want + "\n" not in out: bad += f"{what}: expected {want}\n{out}"
    shutil.rmtree(d)
    return "affected", bad

jobs = [lambda n=n: expected(n) for n in sorted(f[:-3] for f in os.listdir(here) if f.endswith(".bs")) if (not names or n in names)]
if not names or "affected" in names: jobs.append(affected)
failed = False
with concurrent.futures.ThreadPoolExecutor(4) as pool:
    for name, diff in pool.map(lambda j: j(), jobs):
        print(("FAIL " if diff else "ok   ") + name + ("\n" + diff if diff else ""))
        failed |= bool(diff)
shutil.rmtree(cache)
sys.exit(failed)
