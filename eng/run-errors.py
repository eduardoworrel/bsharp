#!/usr/bin/env python3
"""Checks tests/errors/*.bs and examples/rejected/*.bs: a line ending in `//! CODE...` must give exactly those codes; other lines none.
Files that end in `_generic.bs` are built: some errors come from the instances of generic code."""
import glob, os, re, subprocess, sys
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
bsharp = os.environ.get("BSHARP") or root + "/bsharp"
bad = 0
for f in sorted(glob.glob(root + "/tests/errors/*.bs")) + sorted(glob.glob(root + "/examples/rejected/*.bs")):
    if sys.argv[1:] and os.path.basename(f)[:-3] not in sys.argv[1:]: continue
    if os.environ.get("BSHARP_EMULATED") and os.path.basename(f) == "dotnet.bs": print("skip dotnet.bs (there is no .NET in the emulator)"); continue
    text = open(f).read().split("\n")
    out = subprocess.run([bsharp, *(["build", "-o", os.devnull] if f.endswith("_generic.bs") else ["check"]), f], capture_output=True, text=True)
    got = {}
    for m in re.finditer(re.escape(f) + r":(\d+):\d+: error (\w+): (.*)", out.stderr): got.setdefault(int(m[1]), {}).setdefault(m[2], m[3])
    n = 0
    for i, line in enumerate(text, 1):
        want = set(line.split("//!")[1].split()) if "//!" in line else set()
        have = got.get(i, {})
        n += bool(want)
        if want != set(have):
            bad += 1
            print(f"FAIL {os.path.basename(f)}:{i}: expected {sorted(want) or 'nothing'}, got {have or 'nothing'}\n     {line.strip()[:150]}")
    if not got: print(out.stderr[:800], out.stdout[:800])
    print(f"{os.path.basename(f)}: {n} expected errors")
sys.exit(bad > 0)
