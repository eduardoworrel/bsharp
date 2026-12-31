#!/usr/bin/env python3
"""Checks the claim of the page: C# builds every bug.cs with no warning, B# refuses every bug.bs, and fixed.bs runs.

Needs the .NET 10 SDK and the compiler built by eng/b.sh. Writes what each one printed to results.json."""
import json, os, pathlib, subprocess, sys, tempfile
from concurrent.futures import ThreadPoolExecutor

here = pathlib.Path(__file__).resolve().parent
bsharp = str(here.parent.parent / "bsharp")
project = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><InvariantGlobalization>true</InvariantGlobalization></PropertyGroup></Project>"""


def run(*command, cwd=here):
    done = subprocess.run(command, cwd=cwd, capture_output=True, text=True, timeout=300, env={**os.environ, "DOTNET_DbgEnableMiniDump": "0"})
    return done.returncode, (done.stdout + done.stderr).strip()


def check(case):
    with tempfile.TemporaryDirectory() as folder:
        folder = pathlib.Path(folder)
        (folder / "Program.cs").write_text((case / "bug.cs").read_text())
        (folder / "bug.csproj").write_text(project)
        built, text = run("dotnet", "build", "--nologo", cwd=folder)
        assert built == 0 and "0 Warning(s)" in text, f"{case.name}: C# complained\n{text}"
        # The lost update depends on timing, so it runs many times; the others always do the same.
        runs = [run("dotnet", "bin/Debug/net10.0/bug.dll", cwd=folder) for _ in range(200 if "lost-update" in case.name else 3)]
        first = {"exit": runs[0][0], "output": runs[0][1].replace(str(folder) + "/", "").splitlines()}
        if "lost-update" in case.name:
            sums = [int(out) for _, out in runs]
            assert min(sums) < 2_000_000, f"{case.name}: no run lost an update"
            first = {"runs": len(sums), "right": sums.count(2_000_000), "lowest": min(sums)}
        else:
            assert len(set(runs)) == 1, f"{case.name}: the runs differ"
    refused, error = run(bsharp, "run", f"{case.name}/bug.bs")
    assert refused != 0 and "error " in error, f"{case.name}: B# accepted it\n{error}"
    fixed, output = run(bsharp, "run", f"{case.name}/fixed.bs")
    assert fixed == 0, f"{case.name}: the corrected program failed\n{output}"
    return case.name, {"csharp": first, "bsharp": error.splitlines(), "fixed": output.splitlines()}


cases = sorted(p for p in here.iterdir() if (p / "bug.cs").exists())
with ThreadPoolExecutor(3) as pool:
    results = dict(pool.map(check, cases))
(here / "results.json").write_text(json.dumps(results, indent=1) + "\n")
print(f"{len(results)} cases: C# builds them without a warning, B# refuses them")
