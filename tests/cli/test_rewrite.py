"""bsharp rewrite: rules by meaning and by shape, built-in passes, moving to a version."""
import pathlib, shutil
from run import ROOT, has, lacks
from test_packages import manifest

def rewrite(b, code, rules, *more):
    b.write("a.bs", code); b.write("rules.toml", rules)
    out = b.bsharp("rewrite", "rules.toml", "a.bs", "--apply", "--allow-dirty", *more)
    return b.read("a.bs"), out

CLASSES = """sealed class Tank { public int Level; public int Read() => Level; public int Twice() => Read() + this.Read(); }
sealed class Other { public int Read() => 1; }
"""

def test_rewrite_renames_by_meaning(b):
    code, _ = rewrite(b, CLASSES + 'static int Read(Tank t) => t.Read();\nvar t = new Tank { Level = 3 };\nvar o = new Other();\nConsole.WriteLine($"{t.Read()} {o.Read()} {Read(t)}"); // Read\n',
        '[[rename]]\nfrom = "Tank.Read"\nto = "Measure"\n')
    assert code == CLASSES.replace("Read", "Measure", 3).replace("sealed class Other { public int Measure", "sealed class Other { public int Read") + 'static int Read(Tank t) => t.Measure();\nvar t = new Tank { Level = 3 };\nvar o = new Other();\nConsole.WriteLine($"{t.Measure()} {o.Read()} {Read(t)}"); // Read\n', code
    has(b.bsharp("run", "a.bs"), "3 1 3")

def test_rewrite_renames_what_the_library_no_longer_has(b):
    # `Appendix` and `StringMaker` do not exist, as if the library had renamed them.
    code, out = rewrite(b, 'static string Make() { var s = new StringMaker(); s.Append("a"); return s.ToString(); }\nvar b = new StringBuilder();\nb.Appendix("x");\nvar xs = new List<int>();\nxs.Appendix(1);\nConsole.WriteLine(Make() + b.ToString());\n',
        '[[rename]]\nfrom = "System.Text.StringBuilder.Appendix"\nto = "Append"\n[[rename]]\nfrom = "System.Text.StringMaker"\nto = "StringBuilder"\nkind = "type"\n')
    has(code, "new StringBuilder(); s.Append", 'b.Append("x")', "xs.Appendix(1)")
    has(out, "changed 1 file", "1 error left")

def test_rewrite_moves_a_type_to_another_namespace(b):
    b.write("lib.bs", "namespace New.Place;\npublic sealed class Pump { public int Go() => 4; }\n")
    b.write("a.bs", "using Old;\nvar p = new Engine();\nvar q = new Old.Engine();\nConsole.WriteLine(p.Go() + q.Go());\n")
    b.write("rules.toml", '[[rename]]\nfrom = "Old.Engine"\nto = "New.Place.Pump"\n')
    b.bsharp("rewrite", "rules.toml", "a.bs", "lib.bs", "--apply", "--allow-dirty")
    assert b.read("a.bs") == "using Old;\nusing New.Place;\nvar p = new Pump();\nvar q = new New.Place.Pump();\nConsole.WriteLine(p.Go() + q.Go());\n", b.read("a.bs")

def test_rewrite_replaces_by_shape(b):
    code, out = rewrite(b, """static int Twice(int x) => x * 2;
static int Sum(int a, int b, int c) => a + b + c;
static int Total(int a, int b, int c) => a + b + c;
int n = 3;
Console.WriteLine(Twice(n + 1) - Twice( Twice(2) ));
Console.WriteLine(Sum(n, /* why */ 2, Sum(1, 1, 1)));
Console.WriteLine(n - n);
Console.WriteLine(n - 1);
Console.WriteLine("abc".Length - "abc".Length);
""", """[[replace]]
pattern = "Twice($x)"
with = "$x + $x"
[[replace]]
pattern = "Sum($a, $..rest)"
with = "Total($a, $..rest)"
[[replace]]
pattern = "$x - $x"
with = "0"
where = { x = "int" }
[[note]]
pattern = "$x - 1"
text = "one less"
""")
    # A result with an operator is protected where it goes into another operation.
    has(code, "WriteLine(((n + 1) + (n + 1)) - ((2 + 2) + (2 + 2)))", "Total(n, 2, Total(1, 1, 1))", "WriteLine(0);\nConsole.WriteLine(n - 1);\nConsole.WriteLine(0);", "static int Twice(int x) => x * 2;")
    has(out, "a.bs:8: note: one less")

def test_rewrite_types_limit_a_pattern(b):
    code, _ = rewrite(b, 'static int Size(string s) => s.Length;\nstatic int Size2(int[] s) => s.Length;\nConsole.WriteLine(Size("ab") + Size2([1]));\n',
        '[[replace]]\npattern = "$s.Length"\nwith = "$s.AsSpan().Length"\nwhere = { s = "string" }\n')
    has(code, "string s) => s.AsSpan().Length", "int[] s) => s.Length")

def test_rewrite_shows_before_it_writes(b):
    b.bsharp("new", "app"); b.git("init", "-q", cwd="app"); b.git("add", "-A", cwd="app"); b.git("commit", "-q", "-m", "x", cwd="app")
    b.write("app/src/N.bs", "namespace App\n{\n    public static class N\n    {\n        public static string Text() => \"\"\"\n            a\n              b\n            \"\"\";\n    }\n}\n")
    before = b.read("app/src/N.bs")
    has(b.bsharp("rewrite", "--pass", "file-scoped-namespace", cwd="app"), "-namespace App", "+namespace App;", "would change 1 file; add --apply")
    assert b.read("app/src/N.bs") == before
    has(b.bsharp("rewrite", "--pass", "file-scoped-namespace", "--apply", cwd="app", code=2), "not committed (src/N.bs)")
    b.git("add", "-A", cwd="app"); b.git("commit", "-q", "-m", "y", cwd="app")
    has(b.bsharp("rewrite", "--pass", "file-scoped-namespace", "--apply", cwd="app"), "changed 1 file")
    has(b.read("app/src/N.bs"), "namespace App;\n\npublic static class N\n{\n    public static string Text()")
    has(b.bsharp("rewrite", "--pass", "file-scoped-namespace", cwd="app"), "nothing to change")
    b.bsharp("check", cwd="app")

def test_rewrite_from_csharp(b):
    b.write("a.bs", "static void Grow(ref int x) { x++; }\nstatic async int Two() { int n = 1; Grow(ref n); return n; }\nstatic void Get(out int x) { x = 1; }\nConsole.WriteLine(await Two());\n")
    has(b.bsharp("rewrite", "--pass", "from-csharp", "a.bs", "--apply", "--allow-dirty"), "a.bs:3: note: B# has no `out`")
    has(b.read("a.bs"), "Grow(mut int x)", "static int Two()", "Grow(mut n)", "WriteLine(Two())")

def test_rewrite_to_a_version(b):
    b.write("app/bsharp.toml", '[package]\nname = "app"\ntoolchain = "0.0.1" # pinned\n'); b.write("app/src/M.bs", "Console.WriteLine(1);\n")
    has(b.bsharp("rewrite", "--to", "0.1.0", cwd="app"), '-toolchain = "0.0.1"', '+toolchain = "0.1.0"')
    has(b.bsharp("rewrite", "--to", "0.1.0", "--apply", "--allow-dirty", cwd="app"), "changed 1 file")
    has(b.read("app/bsharp.toml"), 'toolchain = "0.1.0"')
    has(b.bsharp("rewrite", "--to", "0.1.0", cwd="app"), "nothing to change")
    has(b.bsharp("rewrite", "--to", "0.0.1", cwd="app", code=2), "already uses 0.1.0")
    has(b.bsharp("rewrite", "--to", "9.0.0", cwd="app", code=2), "run `bsharp update` first")

def test_rewrite_applies_the_migrations_in_between(b):
    home = b.path / "home"; home.mkdir()
    for part in ("lib", "runtime"): (home / part).symlink_to(ROOT / part)
    for v, new in (("0.0.1", "Zero"), ("0.0.2", "Second"), ("0.1.0", "Third")):
        old = {"Zero": "None", "Second": "First", "Third": "Second"}[new]
        b.write(f"home/migrations/to-{v}.toml", f'summary = "names of {v}"\n[[rename]]\nfrom = "Names.{old}"\nto = "{new}"\n')
    b.write("app/bsharp.toml", '[package]\nname = "app"\ntoolchain = "0.0.1"\n')
    b.write("app/src/M.bs", "Console.WriteLine(Names.First());\nstatic class Names { public static int First() => 5; }\n")
    env = {"BSHARP_HOME": str(home)}
    has(b.bsharp("rewrite", "--list", env=env), "file-scoped-namespace", "--to 0.0.2", "names of 0.0.2")
    has(b.bsharp("rewrite", "--to", "0.1.0", "--apply", "--allow-dirty", cwd="app", env=env), "changed 2 files")
    has(b.read("app/src/M.bs"), "Names.Third()", "int Third() => 5")

def test_rewrite_explains_bad_rules(b):
    b.write("a.bs", "Console.WriteLine(1);\n")
    for rules, text in (('[[replace]]\npattern = "f($x)"\nwith = "$y"\n', "uses `$y`"), ('[[replace]]\npattern = "f($x"\nwith = "1"\n', "is not an expression"), ('[[renam]]\nfrom = "a"\n', "unknown key `renam`"),
                        ('[[rename]]\nfrom = "a"\n', "needs `to`"), ('[[pass]]\nname = "x"\n', "there is no pass `x`"), ('[[note]]\ntext = "x"\n', "either `symbol` or `pattern`")):
        b.write("rules.toml", rules)
        has(b.bsharp("rewrite", "rules.toml", "a.bs", code=2), text)
    has(b.bsharp("rewrite", "a.bs", code=2), "needs one of")
