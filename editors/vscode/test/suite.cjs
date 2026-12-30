// Runs inside VS Code with the extension loaded, on a copy of test/workspace.
const assert = require("node:assert");
const fs = require("node:fs");
const path = require("node:path");
const vscode = require("vscode");

const cases = [];
const test = (name, f) => cases.push([name, f]);
const root = () => vscode.workspace.workspaceFolders[0].uri.fsPath;
const file = (name) => vscode.Uri.file(path.join(root(), name));
const open = async (name) => (await vscode.window.showTextDocument(await vscode.workspace.openTextDocument(file(name)))).document;
const at = (d, word, skip = 0) => d.positionAt(d.getText().indexOf(word) + skip);

async function until(what, f, ms = 20000) {
  for (const end = Date.now() + ms; Date.now() < end; await new Promise((r) => setTimeout(r, 50))) { const v = await f(); if (v) return v; }
  throw new Error(`timed out waiting for ${what}`);
}

let api;

test("files are B#, and errors are shown", async () => {
  const d = await open("broken/broken.bs");
  assert.equal(d.languageId, "bsharp");
  const [e] = await until("diagnostics", () => { const x = vscode.languages.getDiagnostics(d.uri); return x.length > 0 && x; });
  assert.match(e.message, /after move/);
  assert.equal(e.severity, vscode.DiagnosticSeverity.Error);
});

test("hover, definition, completion, symbols and lenses", async () => {
  const d = await open("main.bs");
  const [hover] = await vscode.commands.executeCommand("vscode.executeHoverProvider", d.uri, at(d, "Twice(n)", 1));
  assert.match(hover.contents.map((c) => c.value).join("\n"), /int Twice\(int x\)/);
  const [definition] = await vscode.commands.executeCommand("vscode.executeDefinitionProvider", d.uri, at(d, "Twice(n)", 1));
  assert.equal(path.basename((definition.uri ?? definition.targetUri).fsPath), "math.bs");
  const list = await vscode.commands.executeCommand("vscode.executeCompletionItemProvider", d.uri, at(d, "Twice(n)"));
  assert(list.items.some((i) => (i.label.label ?? i.label) === "Twice"));
  const symbols = await vscode.commands.executeCommand("vscode.executeDocumentSymbolProvider", (await open("math.bs")).uri);
  assert(symbols.some((s) => s.name.startsWith("Twice")));
  const lenses = await vscode.commands.executeCommand("vscode.executeCodeLensProvider", d.uri, 10);
  assert.deepEqual(lenses.map((l) => l.command.command), ["bsharp.run", "bsharp.debug"]);
});

test("formatting", async () => {
  const d = await vscode.workspace.openTextDocument({ language: "bsharp", content: "static int F( ) {\nreturn 1 ;\n}\n" });
  const edits = await vscode.commands.executeCommand("vscode.executeFormatDocumentProvider", d.uri, { tabSize: 4, insertSpaces: true });
  assert(edits.length > 0);
});

test("the test explorer finds and runs tests", async () => {
  const { controller } = api.tests;
  const item = await until("tests", () => controller.items.get(file("math.bs").toString()));
  assert.deepEqual([...item.children].map(([id]) => id), ["doubles", "is wrong", "panics"]);
  const seen = {};
  const create = controller.createTestRun;
  controller.createTestRun = (...a) => {
    const run = create.apply(controller, a);
    return new Proxy(run, { get: (t, k) => (...x) => { if (["passed", "failed", "errored", "skipped"].includes(k)) seen[x[0].id] = [k, x[1]]; return t[k](...x); } });
  };
  try {
    await api.tests.runNamed(file("math.bs").toString(), "doubles", false);
    assert.deepEqual(Object.keys(seen), ["doubles"]);
    assert.equal(seen.doubles[0], "passed");
    await api.tests.run(new vscode.TestRunRequest([item]), new vscode.CancellationTokenSource().token);
    assert.deepEqual(Object.entries(seen).map(([k, [v]]) => `${k}: ${v}`), ["doubles: passed", "is wrong: failed", "panics: failed"]);
    assert.match(seen.panics[1].message, /division by zero/);
  } finally { controller.createTestRun = create; }
});

test("debugging stops, shows values and ends", async () => {
  const d = await open("main.bs");
  const line = at(d, "Console.WriteLine(text)").line;
  vscode.debug.addBreakpoints([new vscode.SourceBreakpoint(new vscode.Location(d.uri, new vscode.Position(line, 0)))]);
  const ended = new Promise((r) => vscode.debug.onDidTerminateDebugSession(r));
  await vscode.commands.executeCommand("bsharp.debug", d.uri.toString());
  const frame = await until("a stop", () => vscode.debug.activeStackItem?.frameId !== undefined && vscode.debug.activeStackItem, 40000);
  const evaluate = async (expression) => (await vscode.debug.activeDebugSession.customRequest("evaluate", { expression, frameId: frame.frameId, context: "watch" })).result;
  assert.equal(await evaluate("n * 2"), "42");
  assert.equal(await evaluate("text"), '"42"');
  assert.equal(vscode.window.activeTextEditor.selection.active.line, line);
  await vscode.commands.executeCommand("workbench.action.debug.continue");
  await ended;
  vscode.debug.removeBreakpoints(vscode.debug.breakpoints);
});

test("tasks run the program", async () => {
  const code = new Promise((r) => vscode.tasks.onDidEndTaskProcess((e) => r(e.exitCode)));
  await vscode.commands.executeCommand("bsharp.run", file("main.bs").toString());
  assert.equal(await code, 3);
  await open("main.bs");
  assert.deepEqual((await vscode.tasks.fetchTasks({ type: "bsharp" })).map((t) => t.name), ["check current file", "build current file", "test current file"]);
});

test("the server can be restarted", async () => {
  await vscode.commands.executeCommand("bsharp.restartServer");
  const d = await open("main.bs");
  assert((await vscode.commands.executeCommand("vscode.executeHoverProvider", d.uri, at(d, "Twice(n)", 1))).length > 0);
});

exports.run = async () => {
  const lines = [];
  let failed = 0;
  api = await vscode.extensions.getExtension("bsharp.bsharp").activate();
  for (const [name, f] of cases) {
    try { await f(); lines.push(`ok   ${name}`); }
    catch (e) { failed++; lines.push(`FAIL ${name}\n     ${String(e.stack).split("\n").slice(0, 12).join("\n     ")}`); }
  }
  fs.writeFileSync(process.env.BSHARP_RESULTS, lines.join("\n") + `\n${failed} failed\n`);
  if (failed) throw new Error(`${failed} failed`);
};
