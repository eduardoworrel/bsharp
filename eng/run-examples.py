#!/usr/bin/env python3
"""Tests each example. Every file is a program of its own, so they are not compiled together."""
import concurrent.futures as futures, os, pathlib, subprocess, sys
root = pathlib.Path(__file__).resolve().parent.parent
bsharp = os.environ.get("BSHARP") or str(root / "bsharp")

def one(f):
    r = subprocess.run([bsharp, "test", str(f)], stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    return f"ok   {f.relative_to(root)}" if r.returncode == 0 else f"FAIL {f.relative_to(root)}\n" + r.stdout.decode("utf-8", "replace")

with futures.ThreadPoolExecutor(os.cpu_count()) as pool: results = list(pool.map(one, sorted((root / "examples").rglob("*.bs"))))
print("\n".join(results))
sys.exit(any(r.startswith("FAIL") for r in results))
