// Checks the scopes the grammar gives to B#, with the engine VS Code uses.
import { readFileSync, readdirSync } from "node:fs";
import { createRequire } from "node:module";
import { join } from "node:path";
const require = createRequire(import.meta.url);
const oniguruma = require("vscode-oniguruma");
const { Registry, INITIAL, parseRawGrammar } = require("vscode-textmate");
const here = new URL("..", import.meta.url).pathname, root = join(here, "../..");

await oniguruma.loadWASM(readFileSync(require.resolve("vscode-oniguruma/release/onig.wasm")));
const registry = new Registry({
  onigLib: Promise.resolve({ createOnigScanner: (p) => new oniguruma.OnigScanner(p), createOnigString: (s) => new oniguruma.OnigString(s) }),
  loadGrammar: async (scope) => { const f = { "source.bsharp": "bsharp", "markdown.bsharp.codeblock": "markdown" }[scope]; return f ? parseRawGrammar(readFileSync(join(here, `syntaxes/${f}.tmLanguage.json`), "utf8"), `${f}.json`) : null; },
});
const grammar = await registry.loadGrammar("source.bsharp");

function scopes(text) {
  let stack = INITIAL;
  const out = [];
  for (const line of text.split("\n")) {
    const r = grammar.tokenizeLine(line, stack);
    stack = r.ruleStack;
    for (const t of r.tokens) out.push({ text: line.slice(t.startIndex, t.endIndex), scope: t.scopes.slice(1).join(" ") });
  }
  return { tokens: out, depth: stack.depth };
}

// Each case: code, then the words to look for and part of the scope each must have ("" for none of the keyword scopes).
const cases = [
  ["static string Read(move string p, mut int n) needs Clock fails Oops => fail new Oops();", { static: "storage.modifier", string: "keyword.type", Read: "entity.name.function", move: "ownership", mut: "ownership", needs: "effect", fails: "effect", Clock: "entity.name.type", fail: "keyword.control", new: "keyword", Oops: "entity.name.type" }],
  ["static view string First(view List<string> xs) => xs[0];", { view: "ownership", List: "entity.name.type", First: "entity.name.function" }],
  ["service Clock { long Now(); }", { service: "storage.type", Clock: "entity.name.type", Now: "entity.name.function" }],
  ["layer Fake(long t) : Clock { }", { layer: "storage.type", Fake: "entity.name.type", Clock: "entity.name.type" }],
  ["shareable service Log { }", { shareable: "storage.modifier", service: "storage.type" }],
  ["enum Shape { Circle(double R), Empty }", { enum: "storage.type", Shape: "entity.name.type", double: "keyword.type" }],
  ["type Port = int where value > 0;", { type: "storage.type", Port: "entity.name.type", where: "keyword.other", value: "variable.language" }],
  ["test \"adds\" { }", { test: "keyword.other.test", adds: "string" }],
  ["@derive(Eq, Show)", { "@derive": "decorator" }],
  ["provide (new SystemClock()) { Log(\"x\"); }", { provide: "keyword.control", SystemClock: "entity.name.type", Log: "entity.name.function" }],
  ["defer Close(); errdefer { Undo(); }", { defer: "keyword.control", errdefer: "keyword.control" }],
  ["scope (8) { foreach (var u in urls) fork Fetch(u); }", { scope: "concurrency", fork: "concurrency", var: "storage.type.var", in: "keyword.control" }],
  ["var r = race { F(), G() }; var a = all { F(), G() }; var o = any { F(), G() }?;", { race: "concurrency", all: "concurrency", any: "concurrency" }],
  ["int move = 1; bool any = all > race; scope = view;", { move: "variable", any: "variable", all: "variable", race: "variable", scope: "variable", view: "variable" }],
  ["int p = Port(\"80\")? + 1; var q = Port(s)?;", { Port: "entity.name.function", 80: "string" }],
  ["var s = $\"a {b + 1:N2} {{c}} {(x ? \"y\" : z)}\";", { "a ": "string", b: "variable", 1: "numeric", ":N2": "format", "{{": "escape", y: "string.quoted.double.bsharp", z: "variable" }],
  ["var c = 'x'; var n = 0xFFu + 1_000L + 1.5e3 + .5f;", { x: "string.quoted.single", "0xFFu": "numeric.hex", "1_000L": "numeric", "1.5e3": "numeric", ".5f": "numeric" }],
  ["/// Reads <see cref=\"X\"/>.", { "<see cref=\"X\"/>": "entity.name.tag" }],
  ["var t = \"\"\"\n  if \"quoted\" {x}\n  \"\"\"; if (a) { }", { "  if \"quoted\" {x}": "string.quoted.triple", if: "keyword.control" }],
  ["#if DEBUG", { "#if": "directive" }],
];
let failed = 0;
for (const [code, want] of cases) {
  const { tokens } = scopes(code);
  for (const [word, scope] of Object.entries(want)) {
    const t = tokens.find((t) => t.text === word) ?? tokens.find((t) => t.text.trim() === word);
    if (!t || !t.scope.includes(scope)) { failed++; console.log(`FAIL ${JSON.stringify(word)} in ${code}\n     expected ${scope}, got ${t ? t.scope || "no scope" : "no such token: " + tokens.map((t) => t.text).join("|")}`); }
  }
}
// No file of the repository leaves a string, comment or attribute open.
const files = ["lib", "tests"].flatMap((d) => readdirSync(join(root, d), { recursive: true }).filter((f) => f.endsWith(".bs")).map((f) => join(root, d, f)));
for (const f of files) {
  const { depth } = scopes(readFileSync(f, "utf8").trimEnd() + "\n");
  if (depth !== 1) { failed++; console.log(`FAIL ${f} ends inside a construct`); }
}
console.log(failed ? `${failed} failed` : `ok   grammar: ${cases.length} cases, ${files.length} files`);
process.exit(failed ? 1 : 0);
