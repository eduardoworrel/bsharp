#!/usr/bin/env python3
"""Converts three open source libraries with `bsharp migrate` and writes what became of them to real.json.

    BSHARP=/path/to/bsharp ./measure.py FOLDER     FOLDER has a clone of each repository, as OWNER/NAME"""
import collections, json, os, pathlib, subprocess, sys, tempfile, time
from concurrent.futures import ThreadPoolExecutor

here = pathlib.Path(__file__).resolve().parent
clones = pathlib.Path(sys.argv[1]); bsharp = os.environ["BSHARP"]
LIBRARIES = [("Fastenshtein", "DanHarltey/Fastenshtein", "danharltey/fastenshtein", "src/Fastenshtein", "MIT", "distance between two texts"),
             ("Markdig", "xoofx/markdig", "xoofx/markdig", "src/Markdig", "BSD 2-Clause", "Markdown"),
             ("Stateless", "dotnet-state-machine/stateless", "dotnet-state-machine/stateless", "src/Stateless", "Apache 2.0", "state machines")]


def group(note):
    code, reason = note["code"], note["reason"]
    if code in ("library", "culture", "attribute"): return "a part of .NET that B# does not have"
    if code == "ownership" or any(s in reason for s in ("two owners", "only looks at it", "used after it was given", "BS1")): return "who owns a value, or may change it"
    if code in ("errors", "constructor", "property"): return "an exception where B# does not let one out"
    if code in ("static", "threads", "async", "event", "dynamic", "reflection", "unsafe"): return "static state, events, reflection, tasks or unsafe code"
    return "other places that the B# compiler refuses"


def measure(library):
    name, repository, folder, part, license, what = library
    source = clones / folder / part
    commit = subprocess.run(["git", "-C", clones / folder, "rev-parse", "HEAD"], capture_output=True, text=True, check=True).stdout.strip()
    done = subprocess.run([bsharp, "migrate", source, "--json"], capture_output=True, text=True)
    assert done.returncode in (0, 2), done.stderr[-2000:]
    r = json.loads(done.stdout)
    decisions = [n for n in r["notes"] if n["kind"] == "decision"]
    lines = sum(len(f.read_text(encoding="utf-8-sig").splitlines()) for f in source.rglob("*.cs") if not {"bin", "obj"} & set(f.relative_to(source).parts))
    return dict(name=name, repository=repository, commit=commit, license=license, what=what, files=sum(1 for f in r["files"] if f["from"]), lines=lines, functions=r["functions"], ready=r["ready"],
                decisions=len(decisions), checks=len(r["notes"]) - len(decisions), blocked=dict(collections.Counter(map(group, decisions)).most_common()))


with ThreadPoolExecutor(3) as pool: results = list(pool.map(measure, LIBRARIES))
(here / "real.json").write_text(json.dumps(results, indent=1) + "\n")
for r in results: print(r["name"], f"{r['ready']} of {r['functions']}", r["lines"], "lines", r["blocked"])
