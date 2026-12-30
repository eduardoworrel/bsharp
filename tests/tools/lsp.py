#!/usr/bin/env python3
"""Language server tests. A `^` in a source marks the cursor and is removed before the text is sent."""
import os, shutil, sys, tempfile
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from protocol import ROOT, Stream, run, test


class Server:
    def __init__(self):
        self.dir = os.path.realpath(tempfile.mkdtemp(prefix="bsharp-lsp"))
        self.stream = Stream(["lsp"])
        self.id = 0
        self.version = 0
        self.diagnostics = {}
        self.texts = {}
        self.capabilities = self.request("initialize", {"processId": None, "rootUri": "file://" + self.dir, "capabilities": {}})["capabilities"]
        self.notify("initialized", {})
        self.count = 0

    def notify(self, method, params):
        self.stream.send({"jsonrpc": "2.0", "method": method, "params": params})

    def handle(self, m):
        if m.get("method") == "textDocument/publishDiagnostics":
            p = m["params"]
            self.diagnostics[p["uri"]] = p
        elif m.get("method") == "window/logMessage":
            raise AssertionError(m["params"]["message"])

    def raw(self, method, params):
        self.id += 1
        self.stream.send({"jsonrpc": "2.0", "id": self.id, "method": method, "params": params})
        while True:
            m = self.stream.receive()
            if m.get("id") == self.id and "method" not in m:
                return m
            self.handle(m)

    def request(self, method, params):
        m = self.raw(method, params)
        assert "error" not in m, m["error"]["message"]
        return m["result"]

    def open(self, text, name=None):
        """Opens a file in a folder of its own; returns (uri, position of ^)."""
        if name is None:
            self.count += 1
            os.makedirs(f"{self.dir}/t{self.count}")
            name = f"t{self.count}/main.bs"
        at = text.find("^")
        text = text.replace("^", "", 1)
        path = f"{self.dir}/{name}"
        os.makedirs(os.path.dirname(path), exist_ok=True)
        open(path, "w").write(text)
        uri = "file://" + path
        self.version += 1
        self.texts[uri] = text
        self.notify("textDocument/didOpen", {"textDocument": {"uri": uri, "languageId": "bsharp", "version": self.version, "text": text}})
        return uri, position(text, max(at, 0))

    def at(self, method, text, **more):
        uri, pos = self.open(text)
        self.uri = uri
        return self.request("textDocument/" + method, {"textDocument": {"uri": uri}, "position": pos, **more})

    def wait_diagnostics(self, uri, version=None):
        version = version or self.version
        while self.diagnostics.get(uri, {}).get("version", -1) < version:
            self.handle(self.stream.receive())
        return self.diagnostics[uri]["diagnostics"]

    def apply(self, changes):
        for uri, edits in changes.items():
            self.texts[uri] = apply(self.texts[uri], edits)
        return self.texts

    def fix(self, text, title):
        """Opens a text, waits for its diagnostics and applies the quick fix with a title."""
        uri, _ = self.open(text)
        diagnostics = self.wait_diagnostics(uri)
        offered = []
        for d in diagnostics:
            for a in self.request("textDocument/codeAction", {"textDocument": {"uri": uri}, "range": d["range"], "context": {"diagnostics": [d], "only": ["quickfix"]}}):
                offered.append(a["title"])
                if a["title"] == title:
                    self.apply(a["edit"]["changes"])
                    return self.texts[uri]
        raise AssertionError(f"no fix `{title}`: diagnostics {[(d['code'], d['message']) for d in diagnostics]}, fixes {offered}")


def position(text, offset):
    before = text[:offset]
    return {"line": before.count("\n"), "character": offset - (before.rfind("\n") + 1)}


def offset(text, p):
    lines = text.split("\n")
    return sum(len(l) + 1 for l in lines[: p["line"]]) + p["character"]


def apply(text, edits):
    for e in sorted(edits, key=lambda e: offset(text, e["range"]["start"]), reverse=True):
        text = text[: offset(text, e["range"]["start"])] + e["newText"] + text[offset(text, e["range"]["end"]):]
    return text


def pieces(s, uri, locations):
    """The source lines that a list of locations points at."""
    return [s.texts[l["uri"]].split("\n")[l["range"]["start"]["line"]].strip() for l in locations if l["uri"] in s.texts]


def words(s, locations):
    return [s.texts[l["uri"]][offset(s.texts[l["uri"]], l["range"]["start"]):offset(s.texts[l["uri"]], l["range"]["end"])] for l in locations]


def labels(r):
    return [i["label"] for i in sorted(r["items"], key=lambda i: i["sortText"])]


def equal(want, got):
    assert want == got, f"expected {want!r}\n  got {got!r}"


SHAPE = "enum Shape { Circle(double Radius), Rect(double W, double H), Empty }\n"
CLOCK = "service Clock { long Now(); }\n"


@test
def reports_ownership_errors_with_hints(s):
    uri, _ = s.open('static void Take(move string s) { }\nstatic void F() { string s = "a" + 1; Take(move s); Console.WriteLine(s); }\n')
    d = s.wait_diagnostics(uri)
    equal(["BS1001"], [x["code"] for x in d])
    assert "help: " in d[0]["message"]
    equal(1, d[0]["range"]["start"]["line"])


@test
def clears_diagnostics_after_an_edit(s):
    uri, _ = s.open("int x = Nope();\n")
    equal(["CS0103"], [x["code"] for x in s.wait_diagnostics(uri)])
    s.version += 1
    s.notify("textDocument/didChange", {"textDocument": {"uri": uri, "version": s.version}, "contentChanges": [{"range": {"start": {"line": 0, "character": 8}, "end": {"line": 0, "character": 14}}, "text": "3"}]})
    equal([], s.wait_diagnostics(uri))


@test
def survives_half_written_code(s):
    for text in ["class A { mut void F( ", "static void F() { var x = ", "enum E { A(", 'test "x" { fork ', "static int F() needs { }", "provide (", "x switch {", "type P = int where", "static void G() { foreach (var x in ) }", "@derive(", "static void G() { move }", "service C {"]:
        uri, _ = s.open(text)
        assert s.wait_diagnostics(uri), text
        for m in ["documentSymbol", "foldingRange", "semanticTokens/full", "codeLens", "formatting"]:
            s.request("textDocument/" + m, {"textDocument": {"uri": uri}, "options": {}})
        end = position(text, len(text))
        s.request("textDocument/completion", {"textDocument": {"uri": uri}, "position": end})
        s.request("textDocument/signatureHelp", {"textDocument": {"uri": uri}, "position": end})
        s.request("textDocument/inlayHint", {"textDocument": {"uri": uri}, "range": {"start": {"line": 0, "character": 0}, "end": end}})


@test
def hover_shows_the_signature_as_written(s):
    r = s.at("hover", CLOCK + "class Oops { }\n/// Reads a file.\nstatic string Read(string path, mut int n, move string rest) needs Clock fails Oops => fail new Oops();\nstatic void G() needs Clock fails Oops { int n = 0; Re^ad(\"a\", mut n, \"b\" + 1)?; }\n")
    assert "string Read(string path, mut int n, move string rest) needs Clock fails Oops" in r["contents"]["value"], r
    assert "Reads a file." in r["contents"]["value"], r


@test
def hover_explains_keywords(s):
    r = s.at("hover", "static void Take(mo^ve string s) { }\n")
    assert "transfers ownership" in r["contents"]["value"]
    r = s.at("hover", "class E { }\nstatic int F() fails E => 1;\nstatic int G() fails E => F()^?;\n")
    assert "returns its error" in r["contents"]["value"]


@test
def hover_shows_that_var_borrows(s):
    uri, pos = s.open("class Box { public List<int> Items = new(); }\nstatic void F(Box b) { var i^tems = b.Items; Console.WriteLine(items.Count); }\n")
    s.wait_diagnostics(uri)
    r = s.request("textDocument/hover", {"textDocument": {"uri": uri}, "position": pos})
    assert "view List<int> items" in r["contents"]["value"], r


@test
def definition_of_locals_members_and_cases(s):
    r = s.at("definition", "static int Twice(int value) => value * 2;\nint total = Twice(3);\nConsole.WriteLine(to^tal);\n")
    equal(["int total = Twice(3);"], pieces(s, s.uri, r))
    r = s.at("definition", SHAPE + "static double A(Shape s) => s switch { Cir^cle(var r) => r, _ => 0.0 };\n")
    equal(["Circle"], words(s, r))
    r = s.at("definition", CLOCK + "static long T() needs Clock => Clock.No^w();\n")
    equal(["Now"], words(s, r))
    r = s.at("definition", CLOCK + "static long T() needs Clo^ck => Clock.Now();\n")
    equal(["Clock"], words(s, r))


@test
def definition_reaches_the_library(s):
    r = s.at("definition", "var xs = new List<int>();\nxs.Ad^d(1);\n")
    assert r[0]["uri"].endswith("lib/System/Collections/List.bs"), r
    r = s.request("textDocument/documentSymbol", {"textDocument": {"uri": r[0]["uri"]}})
    assert any(c["name"].startswith("List") for n in r for c in n["children"]), r


@test
def type_definition_and_implementations(s):
    r = s.at("typeDefinition", SHAPE + "Shape s = Shape.Empty;\nConsole.WriteLine(^s);\n")
    equal(["Shape"], words(s, r))
    text = CLOCK.replace("Now", "No^w") + "layer A : Clock { public mut long Now() => 1; }\nlayer B : Clock { public mut long Now() => 2; }\n"
    equal(2, len(s.at("implementation", text)))
    equal(["A", "B"], words(s, s.at("implementation", CLOCK.replace("Clock", "Clo^ck") + "layer A : Clock { public mut long Now() => 1; }\nlayer B : Clock { public mut long Now() => 2; }\n")))


@test
def references_across_files(s):
    s.open("static int Twice(int x) => x * 2;\n", "refs/util.bs")
    uri, pos = s.open("Console.WriteLine(Twi^ce(2) + Twice(3));\n", "refs/main.bs")
    r = s.request("textDocument/references", {"textDocument": {"uri": uri}, "position": pos, "context": {"includeDeclaration": True}})
    equal(3, len(r))
    r = s.request("textDocument/references", {"textDocument": {"uri": uri}, "position": pos, "context": {"includeDeclaration": False}})
    equal(2, len(r))


@test
def rename_a_case_everywhere(s):
    r = s.at("rename", SHAPE + "static double A(Shape s) => s switch { Cir^cle(var r) => r, _ => 0.0 };\nConsole.WriteLine(A(Shape.Circle(1.0)));\n", newName="Disc")
    s.apply(r["changes"])
    equal(SHAPE.replace("Circle", "Disc") + "static double A(Shape s) => s switch { Disc(var r) => r, _ => 0.0 };\nConsole.WriteLine(A(Shape.Disc(1.0)));\n", s.texts[s.uri])


@test
def rename_a_service_method_and_its_layers(s):
    text = CLOCK + "layer Fake : Clock { public mut long No^w() => 1; }\nstatic long T() needs Clock => Clock.Now();\n"
    r = s.at("rename", text, newName="Read")
    s.apply(r["changes"])
    equal(text.replace("^", "").replace("Now", "Read"), s.texts[s.uri])


@test
def rename_a_record_parameter_and_its_property(s):
    text = 'record struct Item(string Na^me, int Count);\nvar i = new Item("a", 1);\nConsole.WriteLine(i.Name);\n'
    r = s.at("rename", text, newName="Label")
    s.apply(r["changes"])
    equal(text.replace("^", "").replace("Name", "Label"), s.texts[s.uri])


@test
def rename_refuses_what_it_cannot_do(s):
    uri, pos = s.open("var xs = new List<int>();\nxs.Ad^d(1);\n")
    m = s.raw("textDocument/rename", {"textDocument": {"uri": uri}, "position": pos, "newName": "Push"})
    assert "base library" in m["error"]["message"], m
    uri, pos = s.open("int co^unt = 1;\nConsole.WriteLine(count);\n")
    for bad in ["1x", "class", "move"]:
        assert "error" in s.raw("textDocument/rename", {"textDocument": {"uri": uri}, "position": pos, "newName": bad}), bad


@test
def highlights_tell_reads_from_writes(s):
    r = s.at("documentHighlight", "int co^unt = 1;\ncount++;\nConsole.WriteLine(count);\n")
    equal([3, 3, 2], [h["kind"] for h in r])


@test
def outline_hides_what_the_compiler_inserts(s):
    uri, _ = s.open(SHAPE + CLOCK + 'type Port = int where value > 0;\nint Double(int x) => x * 2;\nstatic void Go() { }\nclass Box { private int _n; public int N => _n; public Box() { } }\ntest "adds" { Assert.Equal(4, Double(2)); }\n')
    r = s.request("textDocument/documentSymbol", {"textDocument": {"uri": uri}})
    equal(["Shape", "Clock", "Port", "Double(int)", "Go()", "Box", 'test "adds"'], [x["name"] for x in r])
    equal(["Circle(double Radius)", "Rect(double W, double H)", "Empty"], [x["name"] for x in r[0]["children"]])
    equal(["_n", "N", "Box()"], [x["name"] for x in r[5]["children"]])


@test
def workspace_symbols(s):
    s.open("class VeryUnusualName { public void Method() { } }\n")
    r = s.request("workspace/symbol", {"query": "VUnusName"})
    equal(["VeryUnusualName"], [x["name"] for x in r])


@test
def completes_members(s):
    l = labels(s.at("completion", "var xs = new List<int>();\nxs.^\nConsole.WriteLine(1);\n"))
    for x in ["Add", "Count", "RemoveAt", "Sort"]:
        assert x in l, l
    assert "DescribeDotnetType" not in l and "_items" not in l
    l = labels(s.at("completion", "Console.^\n"))
    assert "WriteLine" in l, l
    l = labels(s.at("completion", CLOCK + "static long T() needs Clock { return Clock.^; }\n"))
    assert "Now" in l, l


@test
def completes_cases_in_order(s):
    equal(["Circle", "Rect", "Empty"], labels(s.at("completion", SHAPE + "Shape s = Shape.^;\n"))[:3])


@test
def completes_missing_cases_in_patterns(s):
    r = s.at("completion", SHAPE + "static int F(Shape s) => s switch { Circle(var r) => 1, ^ };\n")
    equal(["Rect", "Empty"], labels(r)[:2])
    rect = next(i for i in r["items"] if i["label"] == "Rect")
    equal("Rect(var ${1:w}, var ${2:h})", rect["insertText"])
    r = s.at("completion", SHAPE + "static void F(Shape s) { switch (s) { case ^ } }\n")
    equal(["Circle", "Rect", "Empty"], labels(r)[:3])


@test
def completes_effect_clauses(s):
    l = labels(s.at("completion", CLOCK + "service Disk { }\nclass Oops { }\nstatic void F() needs Clock, ^ { }\n"))
    assert "Disk" in l and "Oops" not in l, l
    l = labels(s.at("completion", CLOCK + "class Oops { }\nstatic void F() fails ^ { }\n"))
    assert "Oops" in l and "Clock" not in l, l


@test
def completes_arguments_with_their_mode(s):
    text = "static void Fill(mut List<int> xs) { }\nstatic void Keep(move List<int> xs) { }\nstatic void F() { var items = new List<int>(); FN(^); }\n"
    equal("mut items", labels(s.at("completion", text.replace("FN", "Fill")))[0])
    equal("move items", labels(s.at("completion", text.replace("FN", "Keep")))[0])


@test
def completes_layers_in_provide(s):
    l = labels(s.at("completion", CLOCK + "layer Fake : Clock { public mut long Now() => 1; }\nclass Other { }\nprovide (new ^) { }\n"))
    assert "Fake" in l and "Other" not in l, l


@test
def completes_nothing_in_text(s):
    equal([], labels(s.at("completion", 'Console.WriteLine("a ^ b");\n')))
    equal([], labels(s.at("completion", "// a ^\n")))


@test
def resolves_completion_details(s):
    r = s.at("completion", "/// Adds.\nstatic int Sum(int a, int b) => a + b;\nint x = S^;\n")
    i = s.request("completionItem/resolve", next(i for i in r["items"] if i["label"] == "Sum"))
    equal("int Sum(int a, int b)", i["detail"])
    assert "Adds." in i["documentation"]["value"]


@test
def signature_help_tracks_the_argument(s):
    r = s.at("signatureHelp", "static int Sum(int a, mut int b, move string c) => 1;\nstatic void F() { int n = 0; Sum(1, ^) }\n")
    equal("int Sum(int a, mut int b, move string c)", r["signatures"][0]["label"])
    equal(1, r["activeParameter"])
    a, b = r["signatures"][0]["parameters"][1]["label"]
    equal("mut int b", r["signatures"][0]["label"][a:b])
    r = s.at("signatureHelp", SHAPE + "var s = Shape.Rect(1.0, ^);\n")
    equal("Shape.Rect(double W, double H)".removeprefix("Shape."), r["signatures"][0]["label"])


@test
def semantic_tokens_classify_keywords_and_cases(s):
    text = SHAPE + CLOCK + "static long T(mut int n, Shape sh) needs Clock { n++; var k = Shape.Circle(1.0); return Clock.Now(); }\n"
    uri, _ = s.open(text)
    data = s.request("textDocument/semanticTokens/full", {"textDocument": {"uri": uri}})["data"]
    legend = s.capabilities["semanticTokensProvider"]["legend"]
    line = col = 0
    seen = {}
    for i in range(0, len(data), 5):
        dl, dc, n, t, m = data[i:i + 5]
        line, col = line + dl, dc if dl else col + dc
        word = text.split("\n")[line][col:col + n]
        seen.setdefault(word, (legend["tokenTypes"][t], [x for b, x in enumerate(legend["tokenModifiers"]) if m >> b & 1]))
    for w in ["service", "mut", "needs"]:
        equal("keyword", seen[w][0])
    equal("enumMember", seen["Circle"][0])
    equal("enum", seen["Shape"][0])
    equal("interface", seen["Clock"][0])
    equal(("parameter", ["declaration", "mutable"]), seen["n"])
    assert "Globals" not in seen


@test
def inlay_hints_show_types_and_borrows(s):
    text = "class Box { public List<int> Items = new(); }\nstatic int Size(Box b) => b.Items.Count;\nstatic void F(Box b) { var n = Size(b); var items = b.Items; Console.WriteLine(items.Count + n); }\n"
    uri, _ = s.open(text)
    s.wait_diagnostics(uri)
    r = s.request("textDocument/inlayHint", {"textDocument": {"uri": uri}, "range": {"start": {"line": 0, "character": 0}, "end": {"line": 9, "character": 0}}})
    equal([": int", ": view List<int>"], [h["label"] for h in r])


@test
def code_lenses_run_tests(s):
    uri, _ = s.open('test "one" { }\ntest "two" { }\n')
    r = s.request("textDocument/codeLens", {"textDocument": {"uri": uri}})
    equal([("Run test", "one"), ("Debug test", "one"), ("Run test", "two"), ("Debug test", "two")], [(x["command"]["title"], x["command"]["arguments"][1]) for x in r])


@test
def fix_missing_service(s):
    t = s.fix(CLOCK + "static long T() => Clock.Now();\n", "Declare `needs Clock` in `T`")
    equal(CLOCK + "static long T() needs Clock => Clock.Now();\n", t)
    base = CLOCK + "class Oops { }\nservice Log { void Write(string s); }\nstatic long T() needs Log fails Oops { Log.Write(\"a\"); return Clock.Now(); }\n"
    equal(base.replace("needs Log", "needs Log, Clock"), s.fix(base, "Add `Clock` to `needs` of `T`"))


@test
def fix_undeclared_error(s):
    text = "class Oops { }\nstatic int F(int n) { if (n > 1) fail new Oops(); return n; }\n"
    equal(text.replace("F(int n)", "F(int n) fails Oops"), s.fix(text, "Declare `fails Oops` in `F`"))


@test
def fix_ignored_error(s):
    text = "class Oops { }\nstatic int F(int n) fails Oops => n;\nstatic void G() fails Oops { F(1); }\n"
    equal(text.replace("F(1);", "F(1)?;"), s.fix(text, "Propagate the error with `?`"))


@test
def fix_missing_ownership(s):
    text = "static void Take(move string s) { }\nstatic void F() { string s = \"a\" + 1; Take(s); }\n"
    equal(text.replace("Take(s)", "Take(move s)"), s.fix(text, "Transfer with `move s`"))
    equal(text.replace("Take(s)", "Take(s.Clone())"), s.fix(text, "Duplicate with `s.Clone()`"))


@test
def fix_use_after_move(s):
    text = "static void Take(move string s) { }\nstatic void F() { string s = \"a\" + 1; Take(move s); Console.WriteLine(s); }\n"
    equal(text.replace("Take(move s)", "Take(s.Clone())"), s.fix(text, "Clone `s` instead of moving it"))


@test
def fix_read_only_borrow_and_its_callers(s):
    text = "static void Fill(List<int> xs) { xs.Add(1); }\nstatic void F() { var l = new List<int>(); Fill(l); }\n"
    equal(text.replace("(List<int> xs)", "(mut List<int> xs)").replace("Fill(l)", "Fill(mut l)"), s.fix(text, "Borrow `xs` with `mut`"))
    text = "class A { private int _n; public void Up() { _n++; } }\n"
    equal(text.replace("void Up", "mut void Up"), s.fix(text, "Mark `Up` as `mut`"))


@test
def fix_missing_cases(s):
    text = SHAPE + "static int F(Shape s) => s switch { Circle(var r) => 1 };\n"
    equal(text.replace("=> 1 }", "=> 1, Rect(var w, var h) => default!, Empty => default! }"), s.fix(text, "Add the missing cases"))
    text = SHAPE + "static void F(Shape s)\n{\n    switch (s)\n    {\n        case Circle(var r):\n            break;\n    }\n}\n"
    equal(text.replace("            break;\n", "            break;\n        case Rect(var w, var h):\n            break;\n        case Empty:\n            break;\n"), s.fix(text, "Add the missing cases"))


@test
def fix_missing_members_compiles(s):
    text = "service Disk { string Read(string path); bool Exists(string path); void Sync(); }\nlayer Fake : Disk { }\n"
    t = s.fix(text, "Implement the service")
    uri, _ = s.open(t)
    equal([], s.wait_diagnostics(uri))


@test
def fix_missing_using(s):
    text = "static void F() { var b = new Special(); }\n"
    s.open("namespace Deep.Inside;\npublic class Special { }\n", "using/lib.bs")
    uri, _ = s.open(text, "using/use.bs")
    d = s.wait_diagnostics(uri)
    a = s.request("textDocument/codeAction", {"textDocument": {"uri": uri}, "range": d[0]["range"], "context": {"diagnostics": d}})
    equal(["Add `using Deep.Inside;`"], [x["title"] for x in a])


@test
def call_hierarchy(s):
    uri, pos = s.open("static int A() => 1;\nstatic int B() => A() + A();\nstatic int C() => B();\n".replace("int B", "int ^B"))
    item = s.request("textDocument/prepareCallHierarchy", {"textDocument": {"uri": uri}, "position": pos})[0]
    equal(["C"], [x["from"]["name"] for x in s.request("callHierarchy/incomingCalls", {"item": item})])
    out = s.request("callHierarchy/outgoingCalls", {"item": item})
    equal([("A", 2)], [(x["to"]["name"], len(x["fromRanges"])) for x in out])


@test
def type_hierarchy(s):
    uri, pos = s.open("class A { }\nclass ^B : A { }\nclass C : B { }\n")
    item = s.request("textDocument/prepareTypeHierarchy", {"textDocument": {"uri": uri}, "position": pos})[0]
    equal(["A"], [x["name"] for x in s.request("typeHierarchy/supertypes", {"item": item})])
    equal(["C"], [x["name"] for x in s.request("typeHierarchy/subtypes", {"item": item})])


@test
def folding_and_selection(s):
    uri, pos = s.open("class A\n{\n    void F()\n    {\n        int x^ = 1;\n    }\n}\n")
    r = s.request("textDocument/foldingRange", {"textDocument": {"uri": uri}})
    equal([(1, 5), (3, 4)], sorted((x["startLine"], x["endLine"]) for x in r))
    r = s.request("textDocument/selectionRange", {"textDocument": {"uri": uri}, "positions": [pos]})[0]
    depth = 0
    while r:
        r = r.get("parent")
        depth += 1
    assert depth > 4, depth


@test
def formats_without_touching_tokens(s):
    ugly = "class A{\nint _n=1;\n  mut void F( int a,int b ){\n if(a>b){ _n=a ; }\n      else\n_n=b;\n\n\n\n switch(a){\ncase 1:\n_n=2;\nbreak;\n}\n}   \n}"
    uri, _ = s.open(ugly)
    text = apply(ugly, s.request("textDocument/formatting", {"textDocument": {"uri": uri}, "options": {"tabSize": 4, "insertSpaces": True}}))
    equal("class A {\n    int _n = 1;\n    mut void F(int a, int b) {\n        if (a > b) { _n = a; }\n        else\n            _n = b;\n\n        switch (a) {\n            case 1:\n                _n = 2;\n                break;\n        }\n    }\n}\n", text)


@test
def formatting_is_stable(s):
    """Formatting twice is formatting once, and the code of the repository is mostly formatted already."""
    changed, unstable, count = [], [], 0
    for base in ["lib", "tests/run", "tests/errors", "tests/lib"]:
        for d, _, files in os.walk(os.path.join(ROOT, base)):
            for f in files:
                if not f.endswith(".bs"):
                    continue
                count += 1
                text = open(os.path.join(d, f)).read()
                uri, _ = s.open("^" + text)
                ask = lambda: s.request("textDocument/formatting", {"textDocument": {"uri": uri}, "options": {}})
                once = apply(text, ask())
                if once != text:
                    a, b = text.split("\n"), once.split("\n")
                    i = next((i for i, (x, y) in enumerate(zip(a, b)) if x != y), len(b))
                    changed.append(f"{f}:{i + 1}: {a[i:i + 1]} -> {b[i:i + 1]}")
                    s.version += 1
                    s.notify("textDocument/didChange", {"textDocument": {"uri": uri, "version": s.version}, "contentChanges": [{"text": once}]})
                    if apply(once, ask()) != once:
                        unstable.append(f)
                s.notify("textDocument/didClose", {"textDocument": {"uri": uri}})
    assert not unstable, unstable
    assert len(changed) <= count // 20, "\n".join(changed)


@test
def formats_nested_bodies_and_sections(s):
    header = "static void F()\n{\n    foreach (var x in new[] {\n        1, 2,\n        3 })\n        Console.WriteLine(x);\n    return;\n}\n"
    uri, _ = s.open(header)
    assert s.request("textDocument/formatting", {"textDocument": {"uri": uri}, "options": {}}) == []
    text = "static int F(int n)\n{\n  for (int i = 0; i < n; i++)\n    for (int j = 0; j < n; j++)\n    {\n      if (i == j) return i;\n    }\n  switch (n)\n  {\n    case 1:\n    {\n      return 2;\n    }\n    default: return 3;\n  }\n}\nscope(2) { fork F(1); }\n"
    uri, _ = s.open(text)
    want = "static int F(int n)\n{\n    for (int i = 0; i < n; i++)\n        for (int j = 0; j < n; j++)\n        {\n            if (i == j) return i;\n        }\n    switch (n)\n    {\n        case 1:\n        {\n            return 2;\n        }\n        default: return 3;\n    }\n}\nscope (2) { fork F(1); }\n"
    got = apply(text, s.request("textDocument/formatting", {"textDocument": {"uri": uri}, "options": {"tabSize": 4, "insertSpaces": True}}))
    assert got == want, got


@test
def explains_the_words_of_tasks(s):
    text = "static int F() => 1;\nshareable service S { }\nvar r = race { F(), F() };\nvar a = all { F(), F() };\nscope { fork { Console.WriteLine(1); }; }\n"
    for word in ["shareable", "race", "all", "scope", "fork"]:
        r = s.at("hover", text.replace(word, word[0] + "^" + word[1:], 1) if word != "all" else text.replace("= all", "= a^ll"))
        assert r and r["contents"]["value"].startswith("`" + word), (word, r)


@test
def unsaved_files_and_the_files_of_a_program(s):
    uri = "untitled:Untitled-1"
    text = "static int F( ) => 1 ;\nint x = F();\nstring y = x;\n"
    s.version += 1
    s.texts[uri] = text
    s.notify("textDocument/didOpen", {"textDocument": {"uri": uri, "languageId": "bsharp", "version": s.version, "text": text}})
    assert [d["code"] for d in s.wait_diagnostics(uri)] == ["CS0029"]
    assert s.request("textDocument/formatting", {"textDocument": {"uri": uri}, "options": {}})
    d = s.request("textDocument/definition", {"textDocument": {"uri": uri}, "position": position(text, text.index("F();"))})
    assert (d[0] if isinstance(d, list) else d)["uri"] == uri, d
    s.open("static int Two() => 2;\n", "both/two.bs")
    main, _ = s.open("Console.WriteLine(Two());\n", "both/main.bs")
    files = s.request("bsharp/files", {"textDocument": {"uri": main}})
    assert [os.path.basename(f) for f in files] == ["main.bs", "two.bs"], files


def package(s, name, files):
    """Writes a workspace; returns a function that opens one of its files."""
    for file, text in files.items():
        os.makedirs(os.path.dirname(f"{s.dir}/{name}/{file}"), exist_ok=True)
        open(f"{s.dir}/{name}/{file}", "w").write(text)
    return lambda file, text=None: s.open(text or files[file], f"{name}/{file}")


PACKAGES = {
    "bsharp.toml": '[workspace]\nmembers = ["app", "geo"]\n',
    "app/bsharp.toml": '[package]\nname = "app"\n\n[dependencies]\ngeo = { path = "../geo" }\n',
    "geo/bsharp.toml": '[package]\nname = "geo"\n',
    "geo/src/square.bs": "/// <summary>Four equal sides.</summary>\npublic class Square(int side)\n{\n    public int Area() => side * side + Zero();\n    internal static int Zero() => 0;\n}\n",
    "geo/tests/square.bs": 'test "square" { Assert.Equal(4, new Square(2).Area()); }\n',
    "app/src/main.bs": "Console.WriteLine(Double(new Square(3)));\n",
    "app/src/deep/double.bs": "static int Double(view Square s) => s.Area() * 2;\n",
    "app/tests/double.bs": 'test "double" { Assert.Equal(8, Double(new Square(2))); }\n',
    "app/scratch.bs": "Console.WriteLine(1);\n",
}


@test
def packages_compile_as_a_whole(s):
    open_ = package(s, "whole", PACKAGES)
    for file in ["app/src/main.bs", "app/src/deep/double.bs", "app/tests/double.bs", "geo/src/square.bs", "geo/tests/square.bs"]:
        uri, _ = open_(file)
        equal([], s.wait_diagnostics(uri))
    files = lambda uri: [f[len(s.dir) + 7:] for f in s.request("bsharp/files", {"textDocument": {"uri": uri}})]
    equal(["app/src/deep/double.bs", "app/src/main.bs", "app/tests/double.bs"], files(f"file://{s.dir}/whole/app/src/main.bs"))
    equal(["app/scratch.bs"], files(open_("app/scratch.bs")[0]))


@test
def navigation_crosses_packages(s):
    open_ = package(s, "cross", PACKAGES)
    uri, pos = open_("app/src/deep/double.bs", "static int Double(view Square s) => s.Ar^ea() * 2;\n")
    here = {"textDocument": {"uri": uri}, "position": pos}
    short = lambda uri: uri.split("/cross/")[1]
    d = s.request("textDocument/definition", here)
    equal([("geo/src/square.bs", 3)], [(short(x["uri"]), x["range"]["start"]["line"]) for x in d])
    r = s.request("textDocument/references", {**here, "context": {"includeDeclaration": True}})
    equal(["app/src/deep/double.bs", "geo/src/square.bs", "geo/tests/square.bs"], sorted(short(x["uri"]) for x in r))
    e = s.request("textDocument/rename", {**here, "newName": "Surface"})["changes"]
    equal(["app/src/deep/double.bs", "geo/src/square.bs", "geo/tests/square.bs"], sorted(map(short, e)))
    # From the other side, users of the package are found too.
    uri, pos = open_("geo/src/square.bs", PACKAGES["geo/src/square.bs"].replace("class Square", "class Squ^are"))
    r = s.request("textDocument/references", {"textDocument": {"uri": uri}, "position": pos, "context": {"includeDeclaration": False}})
    equal(["app/src/deep/double.bs", "app/src/main.bs", "app/tests/double.bs", "geo/tests/square.bs"], sorted(short(x["uri"]) for x in r))
    uri, pos = open_("app/src/main.bs", "var q = new Square(3);\nConsole.WriteLine(q.^);\n")
    labels = [i["label"] for i in s.request("textDocument/completion", {"textDocument": {"uri": uri}, "position": pos})["items"]]
    assert "Area" in labels and "Zero" not in labels, labels


@test
def dependencies_are_seen_with_unsaved_text(s):
    open_ = package(s, "unsaved", PACKAGES)
    main, _ = open_("app/src/main.bs")
    equal([], s.wait_diagnostics(main))
    square = f"file://{s.dir}/unsaved/geo/src/square.bs"
    s.notify("textDocument/didOpen", {"textDocument": {"uri": square, "languageId": "bsharp", "version": 1, "text": "public class Square { public int Area() => 1; }\n"}})
    while not s.diagnostics[main]["diagnostics"]:
        s.handle(s.stream.receive())
    assert "Square" in s.diagnostics[main]["diagnostics"][0]["message"], s.diagnostics[main]


@test
def manifests_show_what_is_wrong(s):
    open_ = package(s, "manifest", {**PACKAGES, "geo/src/clock.bs": "public static class Stamp { public static long Hour() { provide (new HostClock()) { return Clock.Now().Hour; } } }\n"})
    manifest = f"{s.dir}/manifest/app/bsharp.toml"
    main, _ = open_("app/src/main.bs")
    def after(text):
        open(manifest, "w").write(text)
        s.diagnostics.pop("file://" + manifest, None)
        s.notify("workspace/didChangeWatchedFiles", {"changes": [{"uri": "file://" + manifest, "type": 2}]})
        while "file://" + manifest not in s.diagnostics:
            s.handle(s.stream.receive())
        return [(d["range"]["start"]["line"], d["message"]) for d in s.diagnostics["file://" + manifest]["diagnostics"]]
    good = PACKAGES["app/bsharp.toml"]
    [(line, message)] = after(good.replace("../geo", "../gone"))
    assert "gone" in message, message
    [(line, message)] = after(good + "wrong wrong\n")
    equal(5, line)
    [(line, message)] = after(good.replace('geo" }', 'geo", services = [] }'))
    equal(4, line)
    assert "does not grant" in message, message
    equal([], after(good + "\n"))
    equal([], s.diagnostics[main]["diagnostics"])


@test
def dotnet_libraries(s):
    head = "using Dotnet.System.IO;\nusing Dotnet.System.Linq;\nusing Net = Dotnet.System.Collections.Generic;\nstatic void F() needs DotnetRuntime fails DotnetException\n{\n    var xs = Net.List<int>.New()?;\n    "
    labels = lambda text: {i["label"]: i for i in s.at("completion", head + text + "\n}\n")["items"]}
    names = labels("Dotnet.System.^")
    assert "IO" in names and "Uri" in names and "Text" in names, list(names)[:20]
    names = labels("File.^")
    assert names["ReadAllText"]["insertText"] == "ReadAllText($0)?" and "string path" in names["ReadAllText"]["detail"], names["ReadAllText"]
    names = labels("Net.List<int>.^")
    assert names["New"]["insertText"] == "New($0)?", names
    names = labels("xs.^")
    for want in ["Add", "Count", "Item", "SetItem", "Where", "Share"]:
        assert want in names, (want, sorted(names))
    assert "New" not in names and "DescribeDotnetType" not in names
    assert names["Count"]["insertText"] == "Count()?"
    assert "DirectoryInfo" in labels("Dir^")
    uri, _ = s.open(head + "xs.Add(1)?;\n    xs.Cleer()?;\n}\n")
    assert [(d["code"], d["range"]["start"]["line"]) for d in s.wait_diagnostics(uri)] == [("CS1061", 7)], s.diagnostics[uri]
    # A member named for the first time is there as soon as the analysis has run.
    text = head + "xs.Add(1)?;\n    xs.Clear()?;\n}\n"
    s.version += 1
    s.texts[uri] = text
    s.notify("textDocument/didChange", {"textDocument": {"uri": uri, "version": s.version}, "contentChanges": [{"text": text}]})
    assert s.wait_diagnostics(uri) == []
    r = s.request("textDocument/hover", {"textDocument": {"uri": uri}, "position": position(text, text.index("Clear") + 1)})
    assert "Clear()" in r["contents"]["value"], r
    uri, _ = s.open("#:nope x\nusing Dotnet.System;\n")
    [d] = s.wait_diagnostics(uri)
    assert d["code"] == "BS7001" and d["range"]["start"]["line"] == 0, d


@test
def dotnet_objects_cross_packages(s):
    open_ = package(s, "net", {**PACKAGES,
        "geo/src/square.bs": "using Dotnet.System.IO;\npublic static class Lines\n{\n    public static DirectoryInfo Start() needs DotnetRuntime fails DotnetException => DirectoryInfo.New(\"a\")?;\n}\n",
        "geo/tests/square.bs": "",
        "app/src/main.bs": "using Dotnet.System.IO;\nprovide (DotnetHost.Start()?)\n{\n    DirectoryInfo b = Lines.Start()?;\n    Console.WriteLine(b.Name()?);\n}\n",
        "app/src/deep/double.bs": "", "app/tests/double.bs": ""})
    uri, _ = open_("app/src/main.bs")
    equal([], s.wait_diagnostics(uri))
    uri, pos = open_("app/src/main.bs", "provide (DotnetHost.Start()?)\n{\n    var b = Lines.St^art()?;\n}\n")
    here = {"textDocument": {"uri": uri}, "position": pos}
    assert "DirectoryInfo" in s.request("textDocument/hover", here)["contents"]["value"]
    d = s.request("textDocument/definition", here)
    assert d[0]["uri"].endswith("/net/geo/src/square.bs"), d


@test
def completes_traits(s):
    names = [i["label"] for i in s.at("completion", "@derive(Eq, ^)\nclass A { public int X; }\n")["items"]]
    assert {"Ord", "Show", "Json", "Args"} <= set(names), names


@test
def unknown_methods_are_errors(s):
    equal(-32601, s.raw("textDocument/nothing", {"textDocument": {"uri": s.open("int x = 1;\n")[0]}, "position": {"line": 0, "character": 0}})["error"]["code"])


def main():
    server = Server()
    failed = run(sys.argv[1:], lambda: server)
    server.request("shutdown", None)
    server.notify("exit", None)
    code = server.stream.process.wait(20)
    shutil.rmtree(server.dir)
    if code != 0:
        print(f"FAIL the server exited with {code}")
        failed += 1
    sys.exit(failed > 0)


main()
