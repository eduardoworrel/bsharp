"""lint, benchmark and profile."""
import json, shutil
from run import ROOT, has, lacks

LINT = {
    # One finding for each line that ends with `//! RULE`; the other lines must give none.
    "a.bs": '''using System.Threading.Tasks; //! unused-using
service Clock { long Now(); }
service Log { void Write(string text); }
class Box
{
    public int V;
    public mut void Set(int v) { V = v; }
    public mut int Get() => V; //! needless-mut
    public int Twice() => V * 2;
}
class Bad(string m) { public override string ToString() => m.Clone(); }
class Shape { public virtual int Area(int unit) => 0; }
class Square(int n) : Shape { private int _n = n; public override int Area(int unit) => _n * _n * unit; }
static class P
{
    static int Len(string s) => s.Length;
    static void Keep(mut List<string> l, move string s) { l.Add(move s); }
    static int Count(mut List<string> l) => l.Count; //! needless-mut
    static void Bump(mut int x) { x++; }
    static void Pass(mut int x) { Bump(mut x); }
    static void SetBox(mut Box b) { b.Set(1); }
    static void Field(mut Box b) { b.V = 2; }
    static int Safe(int a) fails Bad => a + 1; //! needless-fails
    static int Risky(int a) fails Bad { if (a > 1) fail new Bad("x"); return a; }
    static int Through(int a) fails Bad => Risky(a)?;
    static long Time(int unused) needs Clock => Clock.Now(); //! unused-parameter
    static long Later() needs Clock, Log { return Time(1); } //! unused-service unused-function
    static int bad_name(int Value) => Value; //! naming
    static int Apply(Func<int, int> f) => f(1);
    static int Ignore(int x) => 7;
    static void Main()
    {
        var l = new List<string>();
        var name = "a" + "b";
        int n = 3;
        int z = move n; //! needless-move
        Keep(mut l, name.Clone());
        Console.WriteLine(name.Clone()); //! needless-clone
        Console.WriteLine($"{name.Clone()} {z}"); //! needless-clone
        bool same = Len(name) == 2;
        if (same == true) Console.WriteLine("yes"); //! bool-comparison
        if (false == same) Console.WriteLine("no"); //! bool-comparison
        var dead = Len(name); //! unused-variable
        var text = "";
        foreach (var s in l)
        {
            text += s; //! string-append-in-loop
            var once = "";
            once += s;
            Console.WriteLine(once);
        }
        Console.WriteLine(text);
        Pass(mut z);
        var b = new Box();
        SetBox(mut b);
        Field(mut b);
        Console.WriteLine($"{Count(mut l)} {b.Get()} {b.Twice()} {bad_name(1)} {Safe(1) ?? 0} {Through(1) ?? 0} {Apply(Ignore)} {new Square(2).Area(1)}");
        try { Risky(3)?; } catch (Bad) { } //! empty-catch
        try { Risky(3)?; } catch (Bad) { /* the default is fine */ }
        // lint: allow unused-variable
        var kept = Len(name);
    }
}
'''}

def test_lint_rules(b):
    f = b.write("a.bs", LINT["a.bs"])
    want = [(i, r) for i, l in enumerate(LINT["a.bs"].split("\n"), 1) if "//!" in l for r in l.split("//!")[1].split()]
    found = [json.loads(l) for l in b.bsharp("lint", "--json", "a.bs").splitlines()]
    have = sorted({(x["line"], x["rule"]) for x in found})
    assert have == sorted(want), f"missing {sorted(set(want) - set(have))}, unexpected {sorted(set(have) - set(want))}"

def test_lint_fix(b):
    b.write("a.bs", LINT["a.bs"])
    before = b.bsharp("run", "a.bs")
    has(b.bsharp("lint", "--fix", "--dry-run", "a.bs"), "-using System.Threading.Tasks;", "would fix"); assert b.read("a.bs") == LINT["a.bs"]
    b.bsharp("lint", "--fix", "a.bs")
    text = b.read("a.bs")
    has(text, "int z = n;", "Console.WriteLine(name);", 'if (!same)', "Later() needs Clock {"); lacks(text, "using System")
    assert b.bsharp("run", "a.bs") == before
    assert not [l for l in b.bsharp("lint", "--json", "a.bs").splitlines() if json.loads(l)["fixable"]]

def test_lint_keeps_clones_that_matter(b):
    code = '''static class P
{
    static void Both(mut List<string> l, string s) { l.Add(s.Clone()); }
    static void Main()
    {
        var l = new List<string>();
        l.Add("a" + "b");
        Both(mut l, l[0].Clone());
        Console.WriteLine($"{l.Count}");
    }
}
'''
    b.write("a.bs", code)
    b.bsharp("lint", "--fix", "a.bs")
    assert b.read("a.bs") == code, b.read("a.bs")

def test_lint_levels(b):
    b.bsharp("new", "a"); b.write("a/src/Bad.bs", "static class Q { public static int bad_name() => 1; }\n")
    has(b.bsharp("lint", cwd="a"), "Bad.bs:1:36: warning naming"); b.bsharp("lint", "--deny-warnings", cwd="a", code=1)
    text = b.read("a/bsharp.toml")
    b.write("a/bsharp.toml", text + '\n[lint]\nnaming = "error"\nunused-function = "off"\n'); has(b.bsharp("lint", cwd="a", code=1), "error naming")
    b.write("a/bsharp.toml", text + '\n[lint]\nnaming = "off"\nunused-function = "off"\n'); has(b.bsharp("lint", cwd="a"), "no findings")
    b.write("a/bsharp.toml", text + '\n[lint]\nnamin = "off"\n'); has(b.bsharp("lint", cwd="a", code=2), "did you mean `naming`?")

BENCH = '''[Benchmark] static void Concat(mut Bencher b) { var n = "abc"; while (b.Step()) { var s = n + "def"; Bencher.Keep(s); } }
[Benchmark] static void Push(mut Bencher b) { while (b.Step()) { var l = new List<int>(); for (int i = 0; i < SIZE; i++) l.Add(i); Bencher.Keep(l.Count); } }
Console.WriteLine("the program itself does not run");
'''
FAST = ["--samples", "5", "--sample-ms", "1"]
def test_benchmark(b):
    b.write("a.bs", BENCH.replace("SIZE", "10"))
    out = b.bsharp("benchmark", "a.bs", "--json", *FAST, "--save", "base")
    r = {x["name"]: x for x in map(json.loads, out.splitlines())}
    assert r["Concat"]["allocations"] == 1 and r["Concat"]["bytes"] == 6 and len(r["Concat"]["times_ns"]) == 5, out
    assert 0 < r["Concat"]["median_ns"] < 5000, out
    b.write("a.bs", BENCH.replace("SIZE", "1000"))
    out = b.bsharp("benchmark", "a.bs", "--samples", "31", "--sample-ms", "4", "--compare", "base", "-k", "push", code=1) # enough to see through what else the machine does
    has(out, "slower", "allocations rose from", "1 benchmark got worse"); lacks(out, "Concat")
    assert b.bsharp("benchmark", "--list", "a.bs").split() == ["Concat", "Push"]

def test_benchmark_mistakes(b):
    b.write("a.bs", "[Benchmark] static void Bad(int x) { }\n")
    has(b.bsharp("benchmark", "a.bs", code=1), "error BS8503: benchmark `Bad` must take one parameter")
    b.write("a.bs", "[Benchmark] static void Never(mut Bencher b) { }\n")
    has(b.bsharp("benchmark", "a.bs", code=1), "a benchmark must loop with `while (b.Step())`", "failed")
    has(b.bsharp("benchmark", "a.bs", "--save", "../x", code=2), "not a valid name")

def test_benchmark_in_a_project(b):
    b.bsharp("new", "a")
    b.write("a/benchmarks/G.bs", 'static class GreetingBenchmarks { [Benchmark] internal static void Greet(mut Bencher b) { while (b.Step()) Bencher.Keep(Greeting.For("x")); } }\n')
    has(b.bsharp("benchmark", *FAST, "--save", "m", cwd="a"), "GreetingBenchmarks.Greet"); assert (b.path / "a/.bsharp/benchmarks/m.jsonl").exists()

PROFILE = '''static int Fib(int n) => n < 2 ? n : Fib(n - 1) + Fib(n - 2);
static string Join(int n)
{
    var s = "";
    for (int i = 0; i < n; i++)
        s = s + "x";
    return s;
}
Console.WriteLine($"{Fib(36)} {Join(100).Length}");
'''
def test_profile_time(b):
    b.write("a.bs", PROFILE)
    out = b.bsharp("profile", "a.bs", "--folded", "f.txt"); has(out, "14930352 100", "samples", "Globals.Fib(int)")
    first = next(l for l in out.splitlines() if "%" in l); has(first, "Fib"); assert float(first.split("%")[0]) > 50, out
    has(b.read("f.txt"), "Globals.Fib(int)")
    has(b.bsharp("profile", "a.bs", "--lines"), "a.bs:1  static int Fib")

def test_profile_allocations(b):
    b.write("a.bs", PROFILE.replace("Fib(36)", "Fib(3)"))
    out = b.bsharp("profile", "--alloc", "--lines", "a.bs"); has(out, "a.bs:6  s = s + \"x\";")
    row = next(l for l in out.splitlines() if "a.bs:6" in l).split(); assert row[2] == "100", out
    has(b.bsharp("profile", "--alloc", "--live", "a.bs"), "nothing was allocated")

def test_tests_affected(b):
    b.write("a/bsharp.toml", '[package]\nname = "a"\nversion = "0.1.0"\n')
    b.write("a/src/A.bs", "public static class A { public static int Twice(int x) => x * 2; public static int Half(int x) => x / 2; }\n")
    b.write("a/tests/T.bs", 'test "twice" { Assert.Equal(4, A.Twice(2)); }\ntest "half" (int x) { Assert.True(A.Half(x) < 5); }\n')
    out = b.bsharp("test", cwd="a", code=1)
    has(out, "1 passed, 1 failed", "x = 10\n")
    replay = next(l for l in out.split("\n") if "replay: bsharp " in l).split("replay: bsharp ")[1].replace('"', "").split()
    has(b.bsharp(*replay, cwd="a", code=1), "FAIL half", "x = 10\n")
    b.write("a/src/A.bs", "public static class A { public static int Twice(int x) => x * 2; public static int Half(int x) => x > 4 ? 4 : x; }\n")
    has(b.bsharp("test", cwd="a"), "1 passed, 0 failed, 1 unchanged")
    has(b.bsharp("test", cwd="a"), "0 passed, 0 failed, 2 unchanged")
    has(b.bsharp("test", "--all", cwd="a"), "2 passed, 0 failed")
    has(b.bsharp("test", "--list", cwd="a"), "twice\nhalf\n")

def test_broken_library(b):
    (b.path / "home").mkdir()
    (b.path / "home/runtime").symlink_to(ROOT / "runtime")
    shutil.copytree(ROOT / "lib", b.path / "home/lib")
    with open(b.path / "home/lib/System/Args.bs", "a", encoding="utf-8") as f: f.write("public class Broken { public int F( { }\n")
    b.write("a.bs", "Console.WriteLine(1);\n")
    for command in ("build", "check", "run"):
        has(b.bsharp(command, "a.bs", env={"BSHARP_HOME": str(b.path / "home")}, code=1), "the base library has errors", "Args.bs", "CS1026")
