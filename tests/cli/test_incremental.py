"""What is kept between two commands: checks of functions and finished programs."""
from run import has, lacks

LIB = """class Item { public int N; }
static class Pick { public static view Item One(view Item a, view Item b) => a; }
"""
USE = """static class Use
{
    public static view Item Kept(view Item a) { var t = new Item(); return Pick.One(a, t); }
    public static int Other(view Item a) => a.N;
}
Console.WriteLine(Use.Kept(new Item { N = 4 }).N + Use.Other(new Item { N = 1 }));
"""

def test_incremental_check(b):
    b.write("lib.bs", LIB); b.write("use.bs", USE)
    check = lambda code=0: b.bsharp("check", "lib.bs", "use.bs", code=code)
    check(); check()
    # An error in a body that changed, reported as long as it is there.
    b.write("use.bs", USE.replace("a.N;", "a.M;"))
    for _ in range(2): has(check(1), "use.bs:4:", "'M'")
    # A function that did not change is wrong because the one it calls lends something else.
    b.write("use.bs", USE); check()
    b.write("lib.bs", LIB.replace("=> a;", "=> b;"))
    for _ in range(2): has(check(1), "use.bs:3:", "error BS")
    # A declaration that others use.
    b.write("lib.bs", LIB.replace("int N", "string N"))
    has(check(1), "use.bs:4:")
    b.write("lib.bs", LIB.replace("int N", "long N"))
    has(check(1), "use.bs:4:")
    b.write("lib.bs", LIB); check()
    has(b.bsharp("run", "lib.bs", "use.bs"), "5")

def test_incremental_errors_in_order(b):
    b.write("a.bs", "".join(f"static class C{i} {{ public static int F() => x{i}; }}\n" for i in range(40)))
    out = b.bsharp("check", "a.bs", code=1)
    lines = [int(l.split(":")[1]) for l in out.splitlines() if ": error " in l]
    assert lines == list(range(1, 41)), out

def test_incremental_programs(b):
    b.write("a.bs", 'Console.WriteLine("one");\n')
    for _ in range(2): has(b.bsharp("run", "a.bs"), "one")
    b.write("a.bs", 'Console.WriteLine("two");\n')
    has(b.bsharp("run", "a.bs"), "two")
    b.write("a.bs", 'Console.WriteLine("one");\n')
    has(b.bsharp("run", "a.bs"), "one")
    b.write("a.bs", 'using System.Threading;\nint[] a = [1];\nConsole.WriteLine(a[args.Length + 1]);\n')
    # The options are part of what is kept.
    for o in [[], ["--release"], []]: has(b.bsharp("run", *o, "a.bs", code=None), "index")

def test_processor(b):
    b.write("a.bs", 'Console.WriteLine("runs");\n')
    has(b.bsharp("run", "--release", "--cpu", "native", "a.bs"), "runs")
    has(b.bsharp("run", "--cpu", "no-such-thing", "a.bs", code=None), "does not know the processor `no-such-thing`")
    has(b.bsharp("build", "--cpu", "native", "--wasm", "a.bs", code=None), "--cpu does not go with --wasm")

def test_incremental_packages(b):
    b.bsharp("new", "--workspace", "w")
    b.bsharp("new", "core", "--lib", cwd="w"); b.bsharp("new", "app", cwd="w")
    for f in (b.path / "w").rglob("*.bs"): f.unlink()
    (b.path / "w/app/bsharp.toml").write_text(b.read("w/app/bsharp.toml") + '\n[dependencies]\ncore = { path = "../core" }\n' if "[dependencies]" not in b.read("w/app/bsharp.toml") else b.read("w/app/bsharp.toml").replace("[dependencies]", '[dependencies]\ncore = { path = "../core" }'))
    b.write("w/core/src/core.bs", "namespace Core;\npublic static class C { public static int N() => 1; }\n")
    b.write("w/app/src/main.bs", "using Core;\nConsole.WriteLine($\"n {C.N()}\");\n")
    for _ in range(2): has(b.bsharp("run", cwd="w/app"), "n 1")
    b.write("w/core/src/core.bs", "namespace Core;\npublic static class C { public static int N() => 2; }\n")
    has(b.bsharp("run", cwd="w/app"), "n 2")
    b.write("w/core/src/core.bs", "namespace Core;\npublic static class C { public static string M() => \"\"; }\n")
    for _ in range(2): has(b.bsharp("check", cwd="w/app", code=1), "'N'")
