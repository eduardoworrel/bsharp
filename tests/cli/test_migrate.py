"""bsharp migrate: text, JSON, folders and exit codes. What it converts is in tests/migrate."""
import json, subprocess
from run import BSHARP, has, lacks

def text(b, code, *more, want=0):
    r = subprocess.run([BSHARP, "migrate", "-", *more], input=code, capture_output=True, text=True, encoding="utf-8", env=b.env, cwd=b.path, timeout=180)
    if r.returncode != want: raise AssertionError(f"exit {r.returncode}, expected {want}\n{r.stdout}{r.stderr}")
    return r.stdout, r.stderr

def test_migrate_reads_text(b):
    out, report = text(b, 'class A { int n; public void Up() { n++; } }\n')
    has(out, "public mut void Up()"); has(report, "1 of 1 function ready", "The result compiles.")

def test_migrate_answers_in_json(b):
    out, _ = text(b, 'class A { static int n; public string S = "é"; public int Up() => ++n; }\n', "--json", want=2)
    r = json.loads(out)
    assert r["files"][0]["from"] == "program.cs" and "é" in r["files"][0]["text"], out
    assert not r["compiles"] and r["notes"][0]["kind"] == "decision" and r["notes"][0]["code"] == "static" and r["notes"][0]["fromLine"] == 1, out
    out, _ = text(b, 'int x = "a";', "--json", want=1)
    assert "CS0029" in json.loads(out)["errors"][0], out

def test_migrate_says_what_is_wrong_with_the_csharp(b):
    out, err = text(b, 'int x = "a";', want=1)
    has(err, "program.cs:1:9: error CS0029", "make it compile first"); assert out == "", out

def test_migrate_writes_a_package(b):
    b.write("in/A.cs", "using System;\nnamespace N;\npublic class A { public static int F(int x) { if (x < 0) throw new ArgumentException(\"no\"); return x; } }\n")
    b.write("in/deep/P.cs", "using System;\nclass P { static void Main() { Console.WriteLine(N.A.F(3)); N.A.F(-1); } }\n")
    b.write("in/bin/Old.cs", "not C#")
    has(b.bsharp("migrate", "in", "-o", "out"), "The result compiles.", "written to out")
    has(b.bsharp("run", cwd="out", code=134), "3", "Unhandled exception. System.ArgumentException: no")
    has(b.read("out/MIGRATION.md"), "# From C# to B#: in"); has(b.read("out/src/CSharp.bs"), "class ArgumentException")
    has(b.bsharp("migrate", "in", "-o", "out", code=2), "is not empty", "--force")
    b.bsharp("migrate", "in", "-o", "out", "--force")

def test_migrate_reads_a_library_for_several_frameworks(b):
    b.write("lib/Lib.csproj", '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>netstandard2.0;net10.0;net99.0</TargetFrameworks></PropertyGroup></Project>')
    b.write("lib/A.cs", "public class A\n{\n#if NET10_0_OR_GREATER\n    public int N() { return 1; }\n#else\n    public int N() { return 2; }\n#endif\n}\n")
    has(b.bsharp("migrate", "lib", "-o", "out"), "1 of 1 function ready", "of each `#if`")
    out = b.read("out/src/A.bs"); has(out, "return 1;"); lacks(out, "return 2;", "#if", "#endif")
