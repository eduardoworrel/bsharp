"""What is kept between two commands: checks of functions, finished programs and the tests that passed."""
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

TESTS = """int Double(int x) => x * 2;
int Triple(int x) => x * 3;
test "double" { Assert.Equal(4, Double(2)); }
test "triple" { Assert.Equal(6, Triple(2)); }
test "list" { var l = new List<int> { 1, 2 }; Assert.Equal(2, l.Count); }
"""

def test_incremental_affected(b):
    def run(text, *more, code=0):
        b.write("a.bs", text)
        return b.bsharp("test", "--affected", "a.bs", *more, code=code)
    has(run(TESTS), "3 passed, 0 failed\n")
    has(run(TESTS), "0 passed, 0 failed, 3 not affected")
    wrong = TESTS.replace("x * 3", "x * 4")
    # A failure is repeated until it is right.
    for _ in range(2): has(run(wrong, code=1), "FAIL triple", "0 passed, 1 failed, 2 not affected")
    out = run(TESTS.replace("x * 3", "3 * x"))
    has(out, "ok   triple", "1 passed, 0 failed, 2 not affected"); lacks(out, "double")
    # Going back, and moving code, change nothing a test can see.
    has(run("// moved\n\n" + TESTS), "3 not affected")
    has(run(TESTS.replace('"list"', '"items"')), "3 not affected")
    # Another way of running them is another result.
    has(run(TESTS, "--seeds", "2"), "3 passed")
    has(b.bsharp("test", "a.bs"), "3 passed, 0 failed\n")
