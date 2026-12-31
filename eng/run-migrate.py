#!/usr/bin/env python3
"""Converts the C# programs of tests/migrate, runs both versions and compares what they print and their exit codes.

NAME.notes is the report. What a program prints in another way has to be there, and in NAME.differs: nothing may change in silence.
A program with decisions left to make is not run. --write records the notes and the differences."""
import concurrent.futures as futures, difflib, os, pathlib, shutil, subprocess, sys, tempfile
root = pathlib.Path(__file__).resolve().parent.parent
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
bsharp = os.environ.get("BSHARP") or str(root / "bsharp")
write = "--write" in sys.argv
only = [a for a in sys.argv[1:] if not a.startswith("-")]
env = dict(os.environ, DOTNET_SYSTEM_GLOBALIZATION_INVARIANT="1", DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1", NO_COLOR="1")

def run(*args, cwd=None):
    r = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace", cwd=cwd, env=env, timeout=600)
    return r.returncode, r.stdout.replace("\r\n", "\n"), r.stderr.replace("\r\n", "\n")

def recorded(file, text):
    old = file.read_text(encoding="utf-8") if file.exists() else ""
    if write:
        if text: file.write_text(text, encoding="utf-8", newline="\n")
        elif file.exists(): file.unlink()
        return None
    if old == text: return None
    return "\n".join([f"{file.name} is not what the converter says now:", *difflib.unified_diff(old.splitlines(), text.splitlines(), lineterm="", n=0)])

def check(case):
    name = case.stem if case.is_file() else case.name
    with tempfile.TemporaryDirectory() as work:
        # The .NET SDK leaves files next to what it builds.
        work = pathlib.Path(work)
        source = work / "cs" / case.name
        if case.is_file(): source.parent.mkdir(); shutil.copy(case, source)
        else: shutil.copytree(case, source, ignore=shutil.ignore_patterns("bin", "obj"))
        out = work / ("out.bs" if case.is_file() else "out")
        code, said, err = run(bsharp, "migrate", str(source), "-o", str(out))
        if code not in (0, 2): return name, f"exit code {code}\n{said}{err}"
        notes = "".join(l + "\n" for l in said.splitlines() if not l.startswith("written to "))
        problem = recorded(case.parent / f"{name}.notes", notes)
        if problem: return name, problem
        if code == 2: return name, None if "to make" in notes and " 0 decisions" not in notes else "exit code 2 without a decision"
        theirs = run("dotnet", "run", case.name, cwd=source.parent) if case.is_file() else run("dotnet", "run", cwd=source)
        ours = run(bsharp, "run", str(out)) if case.is_file() else run(bsharp, "run", cwd=out)
        # The C# compiler prints its warnings with the output of the program.
        a = [l for l in theirs[1].splitlines() if ": warning " not in l] + [f"exit code {theirs[0]}"]
        b = ours[1].splitlines() + [f"exit code {ours[0]}"]
        differs = "".join(l + "\n" for l in difflib.unified_diff(a, b, lineterm="", n=0) if not l.startswith(("---", "+++", "@@")))
        if differs and ours[0] != theirs[0]: return name, differs + ours[2]
        return name, recorded(case.parent / f"{name}.differs", differs)

folder = root / "tests/migrate"
cases = sorted(c for c in folder.iterdir() if (c.suffix == ".cs" or c.is_dir()) and (not only or c.stem in only))
failed = 0
with futures.ThreadPoolExecutor(max(2, (os.cpu_count() or 2))) as pool:
    for name, problem in pool.map(check, cases):
        if problem: failed += 1; print(f"FAIL {name}\n{problem}")
print(f"{len(cases) - failed} of {len(cases)} converted programs do what the C# does")
sys.exit(1 if failed else 0)
