#!/usr/bin/env python3
"""Debugger tests. A line ending in `//@ name` can be used as a breakpoint by that name."""
import json, os, shutil, sys, tempfile
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from protocol import Stream, run, test

TRACE = os.environ.get("TRACE")
DIR = os.path.realpath(tempfile.mkdtemp(prefix="bsharp-dap"))


class Session:
    count = 0

    def __init__(self, text, breaks=(), functions=(), filters=("panic",), name="main.bs", others={}, **launch):
        """`text` goes to a file called `name`; `others` are more files, by path."""
        Session.count += 1
        self.dir = f"{DIR}/t{Session.count}"
        self.path = f"{self.dir}/{name}"
        for file, content in {**others, name: text}.items():
            os.makedirs(os.path.dirname(f"{self.dir}/{file}"), exist_ok=True)
            open(f"{self.dir}/{file}", "w").write(content)
        self.lines = {l.split("//@")[1].strip(): i + 1 for i, l in enumerate(text.split("\n")) if "//@" in l}
        self.stream = Stream(["dap"], cwd=self.dir)
        self.seq = 0
        self.output = ""
        self.events = []
        self.capabilities = self.request("initialize", {"adapterID": "bsharp"})
        launched = self.send("launch", {"program": self.path, "cwd": self.dir, **launch})
        first = self.until(lambda m: m.get("event") == "initialized" or m.get("request_seq") == launched and not m["success"])
        self.error = first.get("message")
        if self.error:
            return
        self.breakpoints = self.request("setBreakpoints", {"source": {"path": self.path}, "breakpoints": [b if isinstance(b, dict) else {"line": self.lines.get(b, b)} for b in breaks]})["breakpoints"]
        if functions:
            self.functions = self.request("setFunctionBreakpoints", {"breakpoints": [{"name": f} for f in functions]})["breakpoints"]
        self.request("setExceptionBreakpoints", {"filters": list(filters)})
        self.request("configurationDone", {})

    def send(self, command, arguments):
        self.seq += 1
        self.stream.send({"seq": self.seq, "type": "request", "command": command, "arguments": arguments})
        return self.seq

    def until(self, wanted):
        for i, m in enumerate(self.events):
            if wanted(m):
                return self.events.pop(i)
        while True:
            m = self.stream.receive()
            if TRACE:
                print(json.dumps(m)[:600], file=sys.stderr)
            if m.get("event") == "output":
                self.output += m["body"]["output"]
            if wanted(m):
                return m
            if m["type"] == "event" and m["event"] in ("stopped", "terminated", "exited"):
                self.events.append(m)

    def raw(self, command, arguments):
        n = self.send(command, arguments)
        return self.until(lambda m: m.get("type") == "response" and m["request_seq"] == n)

    def request(self, command, arguments=None):
        r = self.raw(command, arguments or {})
        assert r["success"], r["message"]
        return r["body"]

    def stop(self):
        """Waits for the next stop; returns the name of its line."""
        m = self.until(lambda m: m.get("event") in ("stopped", "terminated"))
        assert m["event"] == "stopped", f"the program ended instead of stopping; output: {self.output!r}"
        self.stopped = m["body"]
        self.thread = m["body"]["threadId"]
        self.stack = self.request("stackTrace", {"threadId": self.thread})["stackFrames"]
        self.frame = self.stack[0]["id"]
        return self.where()

    def where(self):
        line = self.stack[0]["line"]
        return next((n for n, l in self.lines.items() if l == line and self.stack[0]["source"]["path"] == self.path), line)

    def go(self, command="continue"):
        self.request(command, {"threadId": self.thread})
        return self

    def variables(self, reference, **more):
        return self.request("variables", {"variablesReference": reference, **more})["variables"]

    def scope(self, name="Locals"):
        s = next(s for s in self.request("scopes", {"frameId": self.frame})["scopes"] if s["name"] == name)
        return self.variables(s["variablesReference"])

    def values(self, name="Locals"):
        return {v["name"]: v["value"] for v in self.scope(name)}

    def eval(self, expression, context="watch"):
        r = self.raw("evaluate", {"expression": expression, "frameId": self.frame, "context": context})
        return r["body"]["result"] if r["success"] else "error: " + r["message"]

    def end(self):
        """Lets the program finish; returns its exit code."""
        code = self.until(lambda m: m.get("event") == "exited")["body"]["exitCode"]
        self.until(lambda m: m.get("event") == "terminated")
        self.close()
        return code

    def close(self):
        self.request("disconnect", {"terminateDebuggee": True})
        assert self.stream.process.wait(20) == 0


def equal(want, got):
    assert want == got, f"expected {want!r}\n  got {got!r}"


@test
def stops_at_a_breakpoint_and_finishes(_):
    s = Session('int x = 1;\nint y = x + 1; //@ a\nConsole.WriteLine(y);\n', ["a"])
    assert s.breakpoints[0]["verified"]
    equal("a", s.stop())
    equal("program", s.stack[0]["name"])
    equal("1", s.values()["x"])
    equal(0, s.go().end())
    assert "2\n" in s.output, s.output


@test
def shows_every_kind_of_value(_):
    s = Session('''enum Shape { Circle(double Radius), Rect(double W, double H), Empty }
enum Expr { Num(int Value), Add(Expr L, Expr R) }
enum Color { Red, Green = 5, Blue }
type Port = int where value > 0;
record struct Item(string Name, int Count);
class Node { public int Id = 7; public Node? Next; private List<int> _all = new(); public int Size => _all.Count; public mut void Add(int n) { _all.Add(n); } }
class Oops { }
static int Risky(int n) fails Oops { if (n > 1) fail new Oops(); return n; }
static void F()
{
    int n = -3; long big = 9000000000; byte b = 200; bool t = true; char c = 'é'; double d = 2.0; float f = 1.5f; ulong u = 18446744073709551615;
    string s = "héllo\\n"; string? none = null; int? maybe = 4; int? nothing = null;
    var list = new List<int>(); for (int i = 0; i < 9; i++) list.Add(i);
    var names = new List<string>(); names.Add("a"); names.Add("b");
    var array = new[] { 1, 2, 3 };
    Shape rect = Shape.Rect(1.0, 2.5); Shape empty = Shape.Empty;
    var e = Expr.Add(Expr.Num(2), Expr.Num(3));
    Color color = Color.Blue; Port port = 443;
    var item = new Item("nail", 2); var pair = (1, "two");
    var node = new Node(); node.Add(5);
    Option<string> some = Option<string>.Some("x"); Option<string> no = Option<string>.None;
    var ok = Risky(1); var bad = Risky(2);
    Func<int, int> twice = x => x * 2;
    Console.WriteLine($"{n}{big}{b}{t}{c}{d}{f}{u}{s}{none}{maybe}{nothing}{list.Count}{names.Count}{array.Length}{rect}{empty}{e}{color}{port}{item}{pair}{node.Size}{some}{no}{ok ?? 0}{bad ?? 0}{twice(1)}"); //@ a
}
F();
''', ["a"])
    s.stop()
    want = {
        "n": "-3", "big": "9000000000", "b": "200", "t": "true", "c": "'é'", "d": "2.0", "f": "1.5", "u": "18446744073709551615", "s": '"héllo\\n"', "none": "null", "maybe": "4", "nothing": "null",
        "list": "(9) [0, 1, 2, 3, 4, 5, …]", "names": '(2) ["a", "b"]', "array": "(3) [1, 2, 3]", "rect": "Rect(1.0, 2.5)", "empty": "Empty", "e": "Add(Num(2), Num(3))", "color": "Blue", "port": "443",
        "item": 'Item { Name = "nail", Count = 2 }', "pair": '(1, "two")', "node": "Node { Id = 7, Next = null, _all = (1) [5] }", "some": 'Some("x")', "no": "None", "ok": "1", "bad": "error: Oops",
    }
    got = s.values()
    for k, v in want.items():
        equal((k, v), (k, got[k]))
    assert got["twice"].startswith("closure in F (main.bs:"), got["twice"]
    types = {v["name"]: v["type"] for v in s.scope()}
    equal(["int", "List<int>", "Shape", "Item"], [types[k] for k in ["n", "list", "rect", "item"]])
    equal(0, s.go().end())


@test
def opens_values(_):
    s = Session('''enum Shape { Rect(double W, double H), Empty }
class Box { public List<Shape> Shapes = new(); public string Name = "b"; }
var box = new Box(); box.Shapes.Add(Shape.Rect(1.0, 2.0)); box.Shapes.Add(Shape.Empty);
Console.WriteLine(box.Name); //@ a
''', ["a"])
    s.stop()
    box = next(v for v in s.scope() if v["name"] == "box")
    fields = s.variables(box["variablesReference"])
    equal(["Shapes", "Name"], [f["name"] for f in fields])
    shapes = s.variables(fields[0]["variablesReference"])
    equal([("[0]", "Rect(1.0, 2.0)"), ("[1]", "Empty")], [(x["name"], x["value"]) for x in shapes])
    equal("box.Shapes[0]", shapes[0]["evaluateName"])
    equal([("W", "1.0"), ("H", "2.0")], [(x["name"], x["value"]) for x in s.variables(shapes[0]["variablesReference"])])
    equal(0, shapes[1]["variablesReference"])
    equal(["[1]"], [x["name"] for x in s.variables(fields[0]["variablesReference"], start=1, count=1)])
    s.close()


@test
def shows_collections(_):
    s = Session('''var ages = new Dictionary<string, int>(); ages["ana"] = 30; ages["rui"] = 41; ages["eva"] = 7; ages.Remove("rui");
var seen = new HashSet<int>(); seen.Add(5); seen.Add(6);
var line = new Queue<string>(); for (int i = 0; i < 4; i++) line.Enqueue($"q{i}"); line.Dequeue(); line.Dequeue(); for (int i = 4; i < 6; i++) line.Enqueue($"q{i}");
var pile = new Stack<int>(); pile.Push(1); pile.Push(2);
var empty = new Dictionary<int, int>();
Console.WriteLine($"{ages.Count}{seen.Count}{line.Count}{pile.Count}{empty.Count}"); //@ a
''', ["a"])
    s.stop()
    got = s.values()
    want = {"ages": '(2) { "ana": 30, "eva": 7 }', "seen": "(2) [5, 6]", "line": '(4) ["q2", "q3", "q4", "q5"]', "pile": "(2) [2, 1]", "empty": "(0) {}"}
    equal(want, {k: got[k] for k in want})
    ages = next(v for v in s.scope() if v["name"] == "ages")
    equal([('["ana"]', "30"), ('["eva"]', "7")], [(v["name"], v["value"]) for v in s.variables(ages["variablesReference"])])
    equal("7", s.eval('ages["eva"]'))
    assert "no key" in s.eval('ages["rui"]')
    equal("6", s.eval("seen.Count + line.Count"))
    s.close()


@test
def shows_sorted_collections(_):
    s = Session("""var ages = new SortedDictionary<string, int>(); ages["rui"] = 41; ages["ana"] = 30;
var many = new SortedSet<int>(); for (int i = 500; i > 0; i--) many.Add(i);
var none = new SortedDictionary<int, int>(); var empty = new SortedSet<string>();
Console.WriteLine($"{ages.Count}{many.Count}{none.Count}{empty.Count}"); //@ a
""", ["a"])
    s.stop()
    got = s.values()
    equal(('(2) { "ana": 30, "rui": 41 }', "(0) {}", "(0) []"), (got["ages"], got["none"], got["empty"]))
    equal(("41", "1", "300", "500"), tuple(s.eval(e) for e in ['ages["rui"]', "many[0]", "many[299]", "many[499]"]))
    s.close()


@test
def says_when_a_value_was_moved(_):
    s = Session('static void Take(move string s) { }\nstatic void F()\n{\n    string s = "a" + 1; //@ a\n    Take(move s); //@ b\n    Console.WriteLine("x"); //@ c\n}\nF();\n', ["a", "b", "c"])
    s.stop()
    equal("<not set yet>", s.values()["s"])
    s.go().stop()
    equal('"a1"', s.values()["s"])
    s.go().stop()
    equal("<moved>", s.values()["s"])
    s.close()


@test
def steps_over_into_and_out(_):
    s = Session('''static int Twice(int x)
{
    int r = x * 2; //@ body
    return r; //@ return
}
int a = 1; //@ a
int b = Twice(a); //@ b
Console.WriteLine(b); //@ c
Console.WriteLine("end"); //@ d
''', ["a"])
    equal("a", s.stop())
    equal("b", s.go("next").stop())
    s.go("stepIn").stop()
    equal("Twice", s.stack[0]["name"])
    equal(["Twice", "program"], [f["name"] for f in s.stack])
    while s.where() != "body":
        s.go("next").stop()
    equal("return", s.go("next").stop())
    s.go("stepOut").stop()
    equal("program", s.stack[0]["name"])
    while s.where() == "b":
        s.go("next").stop()
    equal("c", s.where())
    equal("d", s.go("stepIn").stop())  # the library is stepped over
    equal(0, s.go().end())


@test
def steps_into_the_library_when_asked(_):
    s = Session('var l = new List<int>();\nl.Add(1); //@ a\nConsole.WriteLine(l.Count);\n', ["a"], justMyCode=False)
    s.stop()
    s.go("stepIn").stop()
    equal("List<int>.Add", s.stack[0]["name"])
    assert s.stack[0]["source"]["path"].endswith("List.bs")
    equal("1", s.values()["item"])
    s.close()


@test
def steps_through_a_loop_in_order(_):
    s = Session('int t = 0;\nfor (int i = 0; i < 2; i++) //@ for\n{\n    t += i; //@ add\n}\nConsole.WriteLine(t); //@ end\n', ["for"])
    s.stop()
    s.request("setBreakpoints", {"source": {"path": s.path}, "breakpoints": []})
    seen = []
    while s.where() != "end":
        s.go("next").stop()
        if s.where() in s.lines:
            seen.append(s.where())
    equal(["add", "for", "add", "for", "end"], [x for i, x in enumerate(seen) if i == 0 or seen[i - 1] != x])
    s.close()


@test
def evaluates_expressions(_):
    s = Session('''enum Shape { Circle(double Radius), Empty }
enum Color { Red, Green }
class Counter { private List<int> _all = new(); public int Count => _all.Count; public bool Many => Count > 1 && !IsEmpty; public bool IsEmpty => _all.IsEmpty; public string Name = "n"; public mut void Add(int n) { _all.Add(n); Console.WriteLine(n); } } //@ add
static int s_total = 41;
var c = new Counter(); c.Add(4); c.Add(6);
var xs = new List<string>(); xs.Add("ab"); Shape shape = Shape.Circle(2.0); Color color = Color.Green; string? none = null; int i = 3;
Console.WriteLine($"{c.Count}{xs.Count}{shape}{color}{none}{i}"); //@ a
'''.replace("static int s_total = 41;\n", ""), ["a"])
    s.stop()
    for e, want in {
        "i * 2 + 1": "7", "i > 2 && i != 4": "true", "xs[0]": '"ab"', "xs[0].Length": "2", "xs[0] == \"ab\"": "true", "xs.Count": "1", "c.Count": "2", "c.Many": "true", "c._all[1]": "6", "c.Name + \"!\"": '"n!"',
        "shape is Circle": "true", "shape is Empty": "false", "shape is Circle(2.0)": "true", "shape.Radius": "2.0", "color == Color.Green": "true", "none == null": "true", "none is null": "true", "none ?? \"d\"": '"d"', "i / 2.0": "1.5", "(i)": "3", "i == 3 ? 10 : 20": "10", "-i": "-3", "xs[0][0]": "97",
    }.items():
        equal((e, want), (e, s.eval(e)))
    for e, want in {"nope": "`nope` is not visible here", "xs[5]": "index 5 is out of range for length 1", "c.Add(1)": "functions cannot be called while debugging", "none.Length": "the string is null", "i +": "", "1 / 0": "division by zero", "i.Foo": "`int` has no member `Foo` that can be read"}.items():
        got = s.eval(e)
        assert got.startswith("error: ") and want in got, (e, got)
    s.close()


@test
def sees_this_and_fields_by_name(_):
    s = Session('class A(int start) { private int _n = 2; public int Sum(int k) { return _n + start + k; } } //@ a\nvar a = new A(5);\nConsole.WriteLine(a.Sum(1));\n', functions=["A.Sum"])
    assert s.functions[0]["verified"]
    s.stop()
    equal("A.Sum", s.stack[0]["name"])
    equal("A { _n = 2, start = 5 }", s.values()["this"])
    equal("8", s.eval("_n + start + k"))
    equal("2", s.eval("this._n"))
    s.close()


@test
def shows_captures_and_services(_):
    s = Session('''service Clock { long Now(); }
layer Fake(long t) : Clock { public mut long Now() => t; }
static long Read(int add) needs Clock
{
    return Clock.Now() + add; //@ read
}
int k = 10;
Func<int, int> f = x =>
{
    return x * k; //@ closure
};
Console.WriteLine(f(2));
provide (new Fake(5)) { Console.WriteLine(Read(1)); }
''', ["read", "closure"])
    equal("closure", s.stop())
    equal("closure in program", s.stack[0]["name"])
    equal(("2", "10"), (s.values()["x"], s.values()["k"]))
    equal("20", s.eval("x * k"))
    equal("read", s.go().stop())
    equal({"Clock": "Fake { t = 5 }"}, s.values("Services"))
    equal(0, s.go().end())


@test
def respects_scopes_and_shadowing(_):
    s = Session('for (int i = 0; i < 1; i++)\n{\n    int inner = i + 1;\n    Console.WriteLine(inner); //@ a\n}\nstring later = "z" + 1;\nConsole.WriteLine(later); //@ b\n', ["a", "b"])
    s.stop()
    v = s.values()
    assert "inner" in v and "i" in v and "later" not in v, v
    s.go().stop()
    v = s.values()
    assert "inner" not in v and "i" not in v and v["later"] == '"z1"', v
    s.close()


@test
def conditions_hits_and_log_points(_):
    text = 'for (int i = 0; i < 6; i++)\n{\n    string s = $"n{i}";\n    Console.WriteLine(s); //@ a\n}\n'
    s = Session(text, [{"line": 4, "condition": "i == 3 && s == \"n3\""}])
    s.stop()
    equal("3", s.values()["i"])
    equal(0, s.go().end())
    s = Session(text, [{"line": 4, "hitCondition": ">= 5"}])
    s.stop()
    equal("4", s.values()["i"])
    s.close()
    s = Session(text, [{"line": 4, "logMessage": "i is {i}, s is {s}, twice {i * 2}"}])
    equal(0, s.end())
    assert "i is 5, s is n5, twice 10\n" in s.output, s.output


@test
def stops_at_panics_with_their_message(_):
    s = Session('static int At(List<int> xs, int i)\n{\n    return xs[i]; //@ a\n}\nvar xs = new List<int>(); xs.Add(1);\nConsole.WriteLine(At(xs, 4));\n')
    s.stop()
    equal("exception", s.stopped["reason"])
    equal("index 4 is outside a list of 1 items", s.stopped["text"])
    at = next(f for f in s.stack if f["name"] == "At")
    equal(3, at["line"])
    s.frame = at["id"]
    equal("4", s.eval("i"))
    equal(101, s.go().end())
    s = Session("static int F(int a, int b) => a / b;\nConsole.WriteLine(F(1, 0));\n")
    s.stop()
    equal(("division by zero", "F"), (s.stopped["text"], s.stack[0]["name"]))
    s.close()
    s = Session("static int F(int a, int b) => a / b;\nConsole.WriteLine(F(1, 0));\n", filters=[])
    equal(101, s.end())


@test
def changes_plain_values(_):
    s = Session('enum Color { Red, Green }\nstatic void F(mut int n) { n += 1; Console.WriteLine(n); } //@ f\nint x = 1; bool t = false; double d = 1.5; Color c = Color.Red; string s = "a" + 1;\nConsole.WriteLine($"{x} {t} {d} {c} {s}"); //@ a\nF(mut x);\n', ["a", "f"])
    s.stop()
    scope = s.request("scopes", {"frameId": s.frame})["scopes"][0]["variablesReference"]
    for name, value, want in [("x", "x + 41", "42"), ("t", "true", "true"), ("d", "2", "2.0"), ("c", "Color.Green", "Green")]:
        equal(want, s.request("setVariable", {"variablesReference": scope, "name": name, "value": value})["value"])
    assert "owns memory" in s.raw("setVariable", {"variablesReference": scope, "name": "s", "value": "1"})["message"]
    assert "does not fit" in s.raw("setVariable", {"variablesReference": scope, "name": "x", "value": "5000000000"})["message"]
    s.go().stop()
    equal("42", s.values()["n"])
    s.request("setExpression", {"expression": "n", "value": "7", "frameId": s.frame})
    s.go().end()
    assert "42 true 2 Green a1\n8\n" in s.output, s.output


@test
def debugs_one_test(_):
    s = Session('int Twice(int x) => x * 2;\ntest "other" { Assert.Equal(1, 1); }\ntest "doubles"\n{\n    int r = Twice(4);\n    Assert.Equal(8, r); //@ a\n}\n', ["a"], test="doubles")
    s.stop()
    equal('test "doubles"', s.stack[0]["name"])
    equal("8", s.values()["r"])
    equal(0, s.go().end())
    assert "ok   doubles" in s.output and "other" not in s.output, s.output


@test
def steps_inside_an_iterator(_):
    s = Session("""static Seq<int> Squares(int count)
{
    int total = 0;
    for (int i = 1; i <= count; i++)
    {
        total += i * i; //@ a
        yield return total; //@ b
    }
}
int sum = 0;
foreach (var n in Squares(3)) sum += n;
Console.WriteLine(sum);
""", ["a"])
    equal("a", s.stop())
    equal("Squares", s.stack[0]["name"])
    equal({"count": "3", "total": "0", "i": "1"}, s.values())
    equal("b", s.go("next").stop())
    equal("1", s.eval("total"))
    equal("a", s.go().stop())
    equal(("1", "2"), (s.values()["total"], s.values()["i"]))
    s.request("setBreakpoints", {"source": {"path": s.path}, "breakpoints": []})
    equal(0, s.go().end())
    assert "20\n" in s.output, s.output


PACKAGES = {
    "bsharp.toml": '[workspace]\nmembers = ["app", "geo"]\n',
    "app/bsharp.toml": '[package]\nname = "app"\n\n[dependencies]\ngeo = { path = "../geo" }\n',
    "geo/bsharp.toml": '[package]\nname = "geo"\n',
    "app/src/main.bs": "Console.WriteLine(Area(3));\n",
    "app/src/area.bs": "static int Area(int side) => new Square(side).Area();\n",
    "app/tests/area.bs": 'test "area" { Assert.Equal(9, Area(3)); }\ntest "other" { Assert.Equal(1, 1); }\n',
}
SQUARE = "public class Square(int side)\n{\n    public int Area()\n    {\n        int area = side * side;\n        return area; //@ a\n    }\n}\n"


@test
def debugs_a_package_with_its_dependencies(_):
    for program in ["app/src/area.bs", "app", "."]:
        s = Session(SQUARE, ["a"], name="geo/src/square.bs", others=PACKAGES, program=f"{DIR}/t{Session.count + 1}/{program}")
        assert not s.error, s.error + s.output
        equal("a", s.stop())
        equal(["Square.Area", "Area", "program"], [f["name"] for f in s.stack])
        equal("9", s.values()["area"])
        equal(0, s.go().end())
        assert "9\n" in s.output, s.output


@test
def debugs_a_test_of_a_package(_):
    s = Session(SQUARE, ["a"], name="geo/src/square.bs", others=PACKAGES, program=f"{DIR}/t{Session.count + 1}/app/tests/area.bs", test="area")
    assert not s.error, s.error + s.output
    s.stop()
    equal('test "area"', s.stack[-1]["name"])
    equal(0, s.go().end())
    s = Session(SQUARE, name="geo/src/square.bs", others=PACKAGES)
    assert "no program to debug" in s.error, s.error


@test
def reports_compile_errors(_):
    s = Session("int x = Nope();\n")
    assert "does not compile" in s.error, s.error
    assert "CS0103" in s.output, s.output


@test
def stops_on_entry_and_takes_arguments(_):
    s = Session('foreach (var a in args) Console.WriteLine(a);\n', stopOnEntry=True, args=["one two", "3"])
    s.stop()
    equal("entry", s.stopped["reason"])
    equal('(2) ["one two", "3"]', s.values()["args"])
    equal(0, s.go().end())
    assert "one two\n3\n" in s.output, s.output


@test
def pauses_a_running_program(_):
    s = Session('long n = 0;\nConsole.WriteLine("go");\nwhile (n >= 0) { n = (n + 1) % 1000; }\nConsole.WriteLine(n);\n')
    s.until(lambda m: "go\n" in s.output)
    s.request("pause", {"threadId": s.request("threads")["threads"][0]["id"]})
    s.stop()
    equal(("pause", "program"), (s.stopped["reason"], s.stack[0]["name"]))
    assert 0 <= int(s.eval("n")) < 1000
    s.close()


@test
def shows_tasks_as_threads(_):
    s = Session('static int Work(int n)\n{\n    return n * 2; //@ a\n}\nscope\n{\n    var t = fork Work(21);\n    System.Threading.Tasks.Task.Sleep(1000);\n    Console.WriteLine((move t).Join());\n}\n', ["a"])
    s.stop() # without the sleep, the thread that joins could run the task itself
    equal("21", s.values()["n"])
    names = [t["name"] for t in s.request("threads")["threads"]]
    equal("main", names[0])
    assert any(n.startswith("task ") and "closure in program" in n for n in names), names
    equal(0, s.go().end())


@test
def conditions_hold_for_every_thread(_):
    s = Session('''static int Work(int n)
{
    int r = n;
    for (int i = 0; i < 5; i++)
    {
        r += i; //@ a
    }
    return r;
}
scope
{
    var a = fork Work(100); var b = fork Work(200); var c = fork Work(300);
    Console.WriteLine((move a).Join() + (move b).Join() + (move c).Join());
}
''', [{"line": 6, "condition": "n == 200 && i == 4"}])
    s.stop()
    equal(("200", "4", "206"), (s.eval("n"), s.eval("i"), s.eval("r")))
    equal(0, s.go().end())
    assert "630\n" in s.output, s.output


@test
def unreachable_code_says_so(_):
    s = Session('static void Unused()\n{\n    Console.WriteLine(1); //@ a\n}\nConsole.WriteLine(2);\n', [3])
    if not s.breakpoints[0]["verified"]:
        assert "No code" in s.breakpoints[0]["message"]
    s.stream.process.kill()


@test
def completes_names_in_the_console(_):
    s = Session('class A { public int Alpha = 1; public int Beta => Alpha; }\nvar value = new A();\nConsole.WriteLine(value.Beta); //@ a\n', ["a"])
    s.stop()
    c = lambda t: [x["label"] for x in s.request("completions", {"frameId": s.frame, "text": t, "column": len(t) + 1})["targets"]]
    equal(["value"], c("va"))
    equal(["Alpha", "Beta"], c("value."))
    s.close()


def main():
    failed = run(sys.argv[1:], lambda: None)
    shutil.rmtree(DIR)
    sys.exit(failed > 0)


main()
