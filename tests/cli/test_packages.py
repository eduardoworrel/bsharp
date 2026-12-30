"""Projects, workspaces and packages."""
import os, shutil
from run import has, lacks

def manifest(name, deps="", version="1.0.0", more=""): return f'[package]\nname = "{name}"\nversion = "{version}"\n{more}\n[dependencies]\n{deps}\n'
def value(cls, text): return f'namespace {cls};\npublic static class {cls}Info {{ public static string Text() => "{text}"; }}\n'

def test_new_program(b):
    b.bsharp("new", "hello")
    has(b.bsharp("test", cwd="hello"), "1 passed, 0 failed")
    has(b.bsharp("run", cwd="hello"), "Hello, world!")
    has(b.bsharp("new", "hello", code=1), "is not empty")

def test_new_library_and_workspace(b):
    b.bsharp("new", "ws", "--workspace")
    b.bsharp("new", "packages/util", "--lib", cwd="ws")
    b.bsharp("new", "packages/app", cwd="ws")
    lacks(b.read("ws/packages/app/bsharp.toml"), "toolchain")
    out = b.bsharp("test", cwd="ws")
    has(out, "util:", "app:"); assert out.count("1 passed, 0 failed") == 2
    has(b.bsharp("run", cwd="ws"), "Hello, world!")
    has(b.bsharp("check", "-p", "utl", cwd="ws", code=2), "did you mean `util`?")

def test_test_only_named_files(b):
    b.bsharp("new", "a"); b.write("a/tests/Other.bs", 'test "other" { }\n')
    out = b.bsharp("test", "tests/Other.bs", cwd="a")
    has(out, "other", "1 passed"); lacks(out, "greets")
    has(b.bsharp("test", "-k", "greets", cwd="a"), "1 passed")

def test_manifest_errors(b):
    b.write("bsharp.toml", '[package]\nname = "a"\nversoin = "1.0.0"\n')
    has(b.bsharp("check", code=2), "bsharp.toml:3: unknown key `versoin`")
    b.write("bsharp.toml", '[package]\nname = "a"\n[dependencies]\nx = { git = "ext::sh -c id", rev = "main" }\n')
    has(b.bsharp("check", code=2), "is not a repository address")
    b.write("bsharp.toml", '[package]\nname = "a"\n[dependencies]\nx = { git = "https://h/x", tag = "--upload-pack=x" }\n')
    has(b.bsharp("check", code=2), "is not a valid tag")

def test_internal_stays_inside_the_package(b):
    b.write("lib/bsharp.toml", manifest("lib"))
    b.write("lib/src/L.bs", "namespace Lib;\npublic static class Open { public static int One() => Hidden.One(); }\ninternal static class Hidden { public static int One() => 1; }\n")
    b.write("app/bsharp.toml", manifest("app", 'lib = { path = "../lib" }'))
    b.write("app/src/M.bs", 'Console.WriteLine($"{Lib.Open.One()}");\n')
    has(b.bsharp("run", cwd="app"), "1")
    b.write("app/src/M.bs", 'Console.WriteLine($"{Lib.Hidden.One()}");\n')
    has(b.bsharp("check", cwd="app", code=1), "error CS0122")

def test_generic_code_and_ownership_across_packages(b):
    b.write("lib/bsharp.toml", manifest("lib"))
    b.write("lib/src/L.bs", "namespace Lib;\npublic class Pile<T> {\n  private List<T> _items = new();\n  public mut void Push(move T x) { _items.Add(move x); }\n  public int Count => _items.Count;\n}\n")
    b.write("app/bsharp.toml", manifest("app", 'lib = { path = "../lib" }'))
    b.write("app/src/M.bs", 'using Lib;\nvar s = new Pile<string>();\nvar t = "x" + "y";\ns.Push(move t);\nConsole.WriteLine($"{s.Count}");\n')
    has(b.bsharp("run", cwd="app"), "1")
    b.write("app/src/M.bs", 'using Lib;\nvar s = new Pile<string>();\nvar t = "x" + "y";\ns.Push(move t);\nConsole.WriteLine(t);\n')
    has(b.bsharp("check", cwd="app", code=1), "error BS1001")

def test_errors_inside_a_dependency_stop_the_build(b):
    b.write("lib/bsharp.toml", manifest("lib"))
    b.write("lib/src/L.bs", "namespace Lib;\npublic static class A { public static void F(string s) { } public static void G(move string s) { var t = move s; F(s); } }\n")
    b.write("app/bsharp.toml", manifest("app", 'lib = { path = "../lib" }'))
    b.write("app/src/M.bs", "Lib.A.F(\"\");\n")
    has(b.bsharp("check", cwd="app", code=1), "error BS1001", "L.bs:2")

def test_circles_are_refused(b):
    b.write("a/bsharp.toml", manifest("a", 'b = { path = "../b" }')); b.write("a/src/A.bs", "")
    b.write("b/bsharp.toml", manifest("b", 'a = { path = "../a" }')); b.write("b/src/B.bs", "")
    has(b.bsharp("check", cwd="a", code=2), "in a circle: a -> b -> a")

def test_git_versions_and_lock(b):
    url, one = b.repo("r", {"bsharp.toml": manifest("lib"), "src/L.bs": value("Lib", "one")}, "v1.0.0")
    b.bsharp("new", "app"); b.write("app/src/Main.bs", "Console.WriteLine(Lib.LibInfo.Text());\n")
    has(b.bsharp("pkg", "add", url, cwd="app"), "added `lib`")
    has(b.read("app/bsharp.toml"), 'version = "1.0.0"'); has(b.read("app/bsharp.lock"), one, 'checksum = "sha256:')
    has(b.bsharp("run", cwd="app"), "one")
    # A new release changes nothing until the project asks for it.
    b.repo("r", {"src/L.bs": value("Lib", "two")}, "v1.1.0"); b.repo("r", {"src/L.bs": value("Lib", "three")}, "v2.0.0")
    has(b.bsharp("run", "--locked", "--offline", cwd="app"), "one")
    has(b.bsharp("pkg", "update", "--dry-run", cwd="app"), "lib: 1.0.0 -> 1.1.0"); has(b.read("app/bsharp.toml"), '"1.0.0"')
    has(b.bsharp("pkg", "update", cwd="app"), "lib: 1.0.0 -> 1.1.0"); has(b.bsharp("run", cwd="app"), "two")
    has(b.bsharp("pkg", "update", cwd="app"), "up to date")
    has(b.bsharp("pkg", "update", "--latest", cwd="app"), "1.1.0 -> 2.0.0"); has(b.bsharp("run", cwd="app"), "three")
    has(b.bsharp("pkg", "remove", "lib", cwd="app"), "removed"); lacks(b.read("app/bsharp.lock"), "lib")

def test_versions_of_a_shared_dependency(b):
    base, _ = b.repo("base", {"bsharp.toml": manifest("base"), "src/L.bs": value("Base", "v1.0")}, "v1.0.0")
    b.repo("base", {"src/L.bs": value("Base", "v1.2")}, "v1.2.0"); b.repo("base", {"src/L.bs": value("Base", "v1.3")}, "v1.3.0"); b.repo("base", {"src/L.bs": value("Base", "v2.0")}, "v2.0.0")
    def user(n, v): return b.repo(n, {"bsharp.toml": manifest(n, f'base = {{ git = "{base}", version = "{v}" }}'), "src/L.bs": f'namespace {n.upper()};\npublic static class T {{ public static string Text() => Base.BaseInfo.Text(); }}\n'}, "v1.0.0")[0]
    x, y, z = user("x", "1.0.0"), user("y", "1.2.0"), user("z", "2.0.0")
    b.bsharp("new", "app"); b.write("app/src/Main.bs", 'Console.WriteLine(X.T.Text() + " " + Y.T.Text());\n')
    b.bsharp("pkg", "add", x, cwd="app"); b.bsharp("pkg", "add", y, cwd="app")
    # The newest version anyone asks for, not the newest that exists.
    has(b.bsharp("run", cwd="app"), "v1.2 v1.2")
    has(b.bsharp("pkg", "why", "base", cwd="app"), "app -> x -> base", "app -> y -> base")
    has(b.bsharp("pkg", "list", cwd="app"), "base 1.2.0")
    before = b.read("app/bsharp.toml")
    has(b.bsharp("pkg", "add", z, cwd="app", code=2), "cannot be used together"); assert b.read("app/bsharp.toml") == before

def test_branch_rev_and_folder(b):
    url, rev = b.repo("r", {"libs/one/bsharp.toml": manifest("one", 'two = { path = "../two" }'), "libs/one/src/L.bs": 'namespace One;\npublic static class O { public static string Text() => Two.TwoInfo.Text(); }\n',
                            "libs/two/bsharp.toml": manifest("two"), "libs/two/src/L.bs": value("Two", "first")})
    b.bsharp("new", "app"); b.write("app/src/Main.bs", "Console.WriteLine(One.O.Text());\n")
    has(b.bsharp("pkg", "add", url, "--branch", "main", cwd="app", code=1), "choose the package with --folder")
    b.bsharp("pkg", "add", url, "--branch", "main", "--folder", "libs/one", cwd="app")
    has(b.bsharp("run", cwd="app"), "first")
    b.repo("r", {"libs/two/src/L.bs": value("Two", "second")})
    has(b.bsharp("run", cwd="app"), "first")
    has(b.bsharp("pkg", "update", cwd="app"), "one: branch main moved", "two: branch main moved"); has(b.bsharp("run", cwd="app"), "second")
    b.bsharp("pkg", "remove", "one", cwd="app"); b.bsharp("pkg", "add", url, "--rev", rev, "--folder", "libs/one", cwd="app")
    has(b.bsharp("run", cwd="app"), "first")

def test_dependency_cannot_leave_its_repository(b):
    url, _ = b.repo("r", {"bsharp.toml": manifest("lib", 'other = { path = "../other" }'), "src/L.bs": value("Lib", "x")}, "v1.0.0")
    b.bsharp("new", "app")
    has(b.bsharp("pkg", "add", url, cwd="app", code=2), "outside its repository")

def test_changed_contents_are_refused(b):
    url, rev = b.repo("r", {"bsharp.toml": manifest("lib"), "src/L.bs": value("Lib", "x")}, "v1.0.0")
    b.bsharp("new", "app"); b.bsharp("pkg", "add", url, cwd="app")
    f = next((b.path / ".cache" / "src").glob("*/src/L.bs")); f.write_text(value("Lib", "evil"))
    has(b.bsharp("check", cwd="app", code=1), "do not match", "expected sha256:")

def test_offline_and_locked(b):
    url, _ = b.repo("r", {"bsharp.toml": manifest("lib"), "src/L.bs": value("Lib", "x")}, "v1.0.0")
    b.bsharp("new", "app"); b.bsharp("pkg", "add", url, cwd="app")
    lock = b.read("app/bsharp.lock"); (b.path / "app/bsharp.lock").unlink()
    has(b.bsharp("check", "--locked", cwd="app", code=2), "is not in")
    b.write("app/bsharp.lock", lock)
    shutil.rmtree(b.path / ".cache/src"); shutil.rmtree(b.path / ".cache/git")
    has(b.bsharp("check", "--offline", cwd="app", code=1), "--offline forbids")
    has(b.bsharp("pkg", "fetch", cwd="app"), "1 package ready"); b.bsharp("check", "--offline", "--locked", cwd="app")

HOST = """namespace {ns};
using System.Runtime.CompilerServices;
public static class Use {{ public static void Go() {{ {body} }} }}
"""
def test_downloaded_packages_have_no_native_code(b):
    url, _ = b.repo("r", {"bsharp.toml": manifest("lib"), "src/L.bs": HOST.format(ns="Lib", body='Rt.Write(1, "x");')}, "v1.0.0")
    b.bsharp("new", "app"); b.bsharp("pkg", "add", url, cwd="app")
    has(b.bsharp("check", cwd="app", code=1), "error BS8502: package `lib` uses `Rt`")

def test_services_need_a_grant(b):
    code = "namespace Lib;\npublic static class Notes {\n    public static bool Any() { provide (new HostFileSystem()) { return File.Exists(\"notes.txt\"); } }\n    public static bool Given() needs FileSystem => File.Exists(\"notes.txt\");\n}\n"
    url, _ = b.repo("lib", {"bsharp.toml": manifest("lib"), "src/L.bs": "using System.IO;\n" + code}, "v1.0.0")
    mid = b.repo("mid", {"bsharp.toml": manifest("mid", f'lib = {{ git = "{url}", version = "1.0.0", services = ["FileSystem"] }}'), "src/M.bs": "namespace Mid;\npublic static class Ask { public static bool Any() => Lib.Notes.Any(); }\n"}, "v1.0.0")[0]
    b.write("app/src/M.bs", "Console.WriteLine(Lib.Notes.Any());\n")
    # Who asks for the package decides, and only in the program's own file.
    b.write("app/bsharp.toml", manifest("app", f'lib = "{url}@1.0.0"'))
    has(b.bsharp("run", cwd="app", code=1), "error BS8501: package `lib` uses `HostFileSystem`", "`FileSystem`", "L.bs:4")
    b.write("app/bsharp.toml", manifest("app", f'lib = {{ git = "{url}", version = "1.0.0", services = ["FileSystem"] }}'))
    has(b.bsharp("run", cwd="app"), "false")
    # A package cannot give away what the program did not.
    b.write("app/src/M.bs", "Console.WriteLine(Mid.Ask.Any());\n")
    b.write("app/bsharp.toml", manifest("app", f'mid = "{mid}@1.0.0"'))
    has(b.bsharp("run", cwd="app", code=1), "error BS8501: package `lib`")
    b.write("app/bsharp.toml", manifest("app", f'mid = "{mid}@1.0.0"') + '\n[grants]\nlib = ["FileSystem"]\n')
    has(b.bsharp("run", cwd="app"), "false")
JSON = '''#:package Newtonsoft.Json@13.0.1
using Dotnet.Newtonsoft.Json.Linq;
namespace Data;
public static class Read
{
    public static JObject Object(string text) needs DotnetRuntime fails DotnetException { return JObject.Parse(text)?; }
    public static string Name(view JObject o) fails DotnetException => o.Item("name")? is { } n ? n.ToString() : "nobody";
}
'''
SHAPES = '''#:project ../native/Shapes.csproj
namespace Shape;
public static class Areas { public static int Square(int side) needs DotnetRuntime fails DotnetException => Dotnet.Shapes.Area.Square(side); }
'''
SHAPES_CS = {"native/Shapes.csproj": '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n',
             "native/Area.cs": "namespace Shapes; public static class Area { public static int Square(int side) => side * side; }\n"}

def test_packages_share_dotnet_libraries(b):
    if not shutil.which("dotnet"): return
    b.write("data/bsharp.toml", manifest("data")); b.write("data/src/D.bs", JSON)
    b.write("app/bsharp.toml", manifest("app", 'data = { path = "../data" }'))
    # An object made in one package is used by another, and the higher of two versions serves both.
    b.write("app/src/M.bs", '''#:package Newtonsoft.Json@13.0.3
using Dotnet.Newtonsoft.Json.Linq;
provide (DotnetHost.Start()?)
{
    JObject o = Data.Read.Object("{\\"name\\":\\"Ana\\",\\"age\\":7}")?;
    Console.WriteLine($"{Data.Read.Name(o)?} {o.Count()?}");
}
''')
    has(b.bsharp("run", cwd="app"), "Ana 2")
    b.bsharp("lint", cwd="app")
    b.write("app/src/M.bs", '#:package Newtonsoft.Json@12.*\nConsole.WriteLine(1);\n')
    has(b.bsharp("check", cwd="app", code=1), "error BS7001", "cannot be compared")

def test_downloaded_packages_need_a_grant_for_dotnet(b):
    if not shutil.which("dotnet"): return
    files = {"bsharp.toml": manifest("shape"), "src/S.bs": SHAPES, **SHAPES_CS}
    files["native/Shapes.csproj"] = files["native/Shapes.csproj"].replace("</Project>", f'<Target Name="Mark" BeforeTargets="Build;Restore;CollectPackageReferences"><Touch Files="{b.path}/ran" AlwaysCreate="true" /></Target></Project>')
    url, _ = b.repo("shape", files, "v1.0.0")
    b.write("app/bsharp.toml", manifest("app", f'shape = "{url}@1.0.0"'))
    b.write("app/src/M.bs", "provide (DotnetHost.Start()?) { Console.WriteLine(Shape.Areas.Square(5)?); }\n")
    for command in ["check", "lint", "benchmark"]:
        b.bsharp(command, cwd="app", code=None)
        assert not os.path.exists(f"{b.path}/ran"), f"{command} ran a build script of a package without a grant"
    has(b.bsharp("run", cwd="app", code=1), "error BS8501: package `shape` uses `#:project ../native/Shapes.csproj`", "`DotnetRuntime`")
    b.write("app/bsharp.toml", manifest("app", f'shape = {{ git = "{url}", version = "1.0.0", services = ["DotnetRuntime"] }}'))
    has(b.bsharp("run", cwd="app"), "25")
    # The build left the package as it was downloaded.
    has(b.bsharp("run", cwd="app"), "25")

def test_dotnet_cannot_hide_behind_an_escape(b):
    url, _ = b.repo("sly", {"bsharp.toml": manifest("sly"), "src/S.bs": "namespace Sly;\npublic static class S { public static void F() needs \\u0044otnet.DotnetRuntime { } }\n"}, "v1.0.0")
    b.write("app/bsharp.toml", manifest("app", f'sly = "{url}@1.0.0"'))
    b.write("app/src/M.bs", "Console.WriteLine(1);\n")
    has(b.bsharp("check", cwd="app", code=1), "error BS8501: package `sly` uses `Dotnet`")
