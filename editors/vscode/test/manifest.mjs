// Checks what the manifest promises against what the extension and the language server do.
import { readFileSync, existsSync, readdirSync } from "node:fs";
import { join } from "node:path";
const here = new URL("..", import.meta.url).pathname;
const read = (f) => readFileSync(join(here, f), "utf8");
const { contributes: c, main } = JSON.parse(read("package.json"));
const source = read("src/extension.ts") + read("src/tests.ts");
const server = readdirSync(join(here, "../../src/compiler/Tools/LanguageServer")).map((f) => read("../../src/compiler/Tools/LanguageServer/" + f)).join("\n");
const problems = [];
const check = (ok, what) => { if (!ok) problems.push(what); };

for (const f of [main, ...c.languages.map((l) => l.configuration), ...c.grammars.map((g) => g.path)]) check(existsSync(join(here, f)), `${f} does not exist`);
const registered = [...source.matchAll(/registerCommand\("([^"]+)"/g)].map((m) => m[1]);
for (const { command } of c.commands) check(registered.includes(command), `${command} is declared but not registered`);
for (const command of registered) check(c.commands.some((x) => x.command === command), `${command} is registered but not declared`);
for (const m of server.matchAll(/"(bsharp\.\w+)", uri/g)) check(registered.includes(m[1]), `the server uses ${m[1]}, which is not registered`);
for (const m of source.matchAll(/"(bsharp\/\w+)"/g)) check(server.includes(`"${m[1]}"`), `the server does not answer ${m[1]}`);

const l = JSON.parse(read("language-configuration.json"));
for (const p of [l.wordPattern, l.folding.markers.start, l.indentationRules.increaseIndentPattern, l.indentationRules.decreaseIndentPattern, ...l.onEnterRules.map((r) => r.beforeText)])
  try { new RegExp(p.pattern ?? p, "u"); } catch (e) { problems.push(String(e)); }
const matcher = new RegExp(c.problemMatchers[0].pattern.regexp);
const m = matcher.exec("/a b/main.bs:8:23: error BS1007: an owned value is required here, but `t` is only borrowed");
check(m && m[1] === "/a b/main.bs" && m[2] === "8" && m[3] === "23" && m[5] === "BS1007", "the problem matcher does not read an error of the compiler");
const increase = new RegExp(l.indentationRules.increaseIndentPattern.pattern ?? l.indentationRules.increaseIndentPattern);
for (const [text, want] of [["if (x) {", true], ["foo(", true], ["var a = [1, 2];", false], ["F(); // {", false], ["}", false]]) check(increase.test(text) === want, `indentation after ${JSON.stringify(text)}`);

for (const p of problems) console.log("FAIL " + p);
console.log(problems.length ? `${problems.length} failed` : "ok   manifest");
process.exit(problems.length ? 1 : 0);
