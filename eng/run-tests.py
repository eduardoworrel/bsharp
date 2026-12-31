#!/usr/bin/env python3
"""Runs tests/run/*.bs (or the given names) and compares what they print.
-w runs them on WebAssembly, -W on Windows, through Wine, -s with the sanitizers of Clang, and -r optimised; -d DIR takes the programs of another directory. BSHARP chooses the compiler."""
import argparse, concurrent.futures as futures, difflib, os, pathlib, subprocess, sys
root = pathlib.Path(__file__).resolve().parent.parent
a = argparse.ArgumentParser(); a.add_argument("-w", action="store_true"); a.add_argument("-W", action="store_true"); a.add_argument("-s", action="store_true"); a.add_argument("-r", action="store_true"); a.add_argument("-d", default="tests/run"); a.add_argument("names", nargs="*")
a = a.parse_args()
bsharp = os.environ.get("BSHARP") or str(root / "bsharp")

def one(name):
    base = root / a.d / name
    if a.w and "Not for WebAssembly" in base.with_suffix(".bs").read_text(encoding="utf-8").split("\n")[0]: return f"ok   {name} (not for WebAssembly)"
    if name in {"linux-arm64": ["child"]}.get(os.environ.get("BSHARP_EMULATED"), []): return f"skip {name} (starts itself, which an emulator cannot do)"
    if a.s and "Not for sanitizers" in base.with_suffix(".bs").read_text(encoding="utf-8").split("\n")[0]: return f"ok   {name} (not for sanitizers)"
    want, code = base.with_suffix(".out").read_text(encoding="utf-8").rstrip("\n"), 0
    if base.with_suffix(".code").exists(): code = int(base.with_suffix(".code").read_text())
    try:
        r = subprocess.run([bsharp, "run", str(base) + ".bs", *["--wasm"] * a.w, *["--windows"] * a.W, *["--sanitize"] * a.s, *["--release"] * a.r], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=240)
        got, exit = r.stdout.decode("utf-8", "replace").replace(str(root) + os.sep, "").rstrip("\n"), r.returncode
    except subprocess.TimeoutExpired as e: got, exit = (e.stdout or b"").decode("utf-8", "replace") + "\ntook more than 4 minutes", None
    if got == want and exit == code: return f"ok   {name}"
    return "\n".join([f"FAIL {name} (exit {exit}, expected {code})", *list(difflib.unified_diff(want.split("\n"), got.split("\n"), "expected", "printed", lineterm=""))[:40]])

names = a.names or sorted(p.stem for p in (root / a.d).glob("*.bs"))
with futures.ThreadPoolExecutor(os.cpu_count()) as pool:
    failed = 0
    for text in pool.map(one, names): print(text, flush=True); failed += text.startswith("FAIL")
sys.exit(failed > 0)
