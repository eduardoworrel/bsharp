import { spawn } from "node:child_process";
import * as path from "node:path";
import * as vscode from "vscode";
import type { LanguageClient } from "vscode-languageclient/node";

interface Found { name: string; range: { start: vscode.Position; end: vscode.Position } }

/** The `test` blocks of the workspace in the Test Explorer. */
export class TestExplorer implements vscode.Disposable {
  readonly controller = vscode.tests.createTestController("bsharp", "B#");
  private readonly _subscriptions: vscode.Disposable[] = [];
  private readonly _timers = new Map<string, NodeJS.Timeout>();

  constructor(private readonly client: () => LanguageClient | undefined, private readonly executable: () => string, private readonly log: vscode.LogOutputChannel) {
    this.controller.refreshHandler = () => this.refresh();
    this.controller.createRunProfile("Run", vscode.TestRunProfileKind.Run, (r, t) => this.run(r, t), true);
    this.controller.createRunProfile("Debug", vscode.TestRunProfileKind.Debug, (r, t) => this.debug(r, t), true);
    const files = vscode.workspace.createFileSystemWatcher("**/*.bs");
    this._subscriptions.push(
      this.controller, files,
      files.onDidCreate((u) => this.later(u)), files.onDidChange((u) => this.later(u)), files.onDidDelete((u) => this.controller.items.delete(u.toString())),
      vscode.workspace.onDidChangeTextDocument((e) => { if (e.document.languageId === "bsharp" && e.contentChanges.length > 0) this.later(e.document.uri); }),
      vscode.workspace.onDidOpenTextDocument((d) => { if (d.languageId === "bsharp") this.later(d.uri); }),
    );
  }

  dispose(): void { for (const s of this._subscriptions) s.dispose(); for (const t of this._timers.values()) clearTimeout(t); }

  /** Finds every test again. */
  async refresh(): Promise<void> {
    const all = await this.client()?.sendRequest<{ uri: string; tests: Found[] }[]>("bsharp/workspaceTests", {});
    if (!all) return;
    this.controller.items.replace([]);
    for (const f of all) this.update(vscode.Uri.parse(f.uri), f.tests);
  }

  private later(uri: vscode.Uri): void {
    const key = uri.toString();
    clearTimeout(this._timers.get(key));
    this._timers.set(key, setTimeout(async () => {
      this._timers.delete(key);
      try { this.update(uri, (await this.client()?.sendRequest<Found[] | null>("bsharp/tests", { textDocument: { uri: key } })) ?? []); }
      catch (e) { this.log.debug(`tests of ${key}: ${e}`); }
    }, 300));
  }

  private update(uri: vscode.Uri, found: Found[]): void {
    const key = uri.toString();
    if (found.length === 0) { this.controller.items.delete(key); return; }
    let file = this.controller.items.get(key);
    if (!file) this.controller.items.add((file = this.controller.createTestItem(key, vscode.workspace.asRelativePath(uri), uri)));
    const items = found.map((t) => {
      const item = file.children.get(t.name) ?? this.controller.createTestItem(t.name, t.name, uri);
      item.range = new vscode.Range(t.range.start.line, t.range.start.character, t.range.end.line, t.range.end.character);
      return item;
    });
    file.children.replace(items);
  }

  /** The tests a request covers, by file. */
  private selected(request: vscode.TestRunRequest): Map<vscode.TestItem, vscode.TestItem[]> {
    const r = new Map<vscode.TestItem, vscode.TestItem[]>();
    const excluded = new Set(request.exclude ?? []);
    const add = (t: vscode.TestItem): void => {
      if (excluded.has(t)) return;
      if (!t.parent) { t.children.forEach(add); return; }
      const list = r.get(t.parent) ?? [];
      if (!list.includes(t)) list.push(t);
      r.set(t.parent, list);
    };
    if (request.include) request.include.forEach(add);
    else this.controller.items.forEach(add);
    return r;
  }

  private async run(request: vscode.TestRunRequest, cancel: vscode.CancellationToken): Promise<void> {
    const run = this.controller.createTestRun(request);
    try {
      await vscode.workspace.saveAll(false);
      const files = [...this.selected(request)];
      for (const [, tests] of files) for (const t of tests) run.enqueued(t);
      for (const [file, tests] of files) if (!cancel.isCancellationRequested) await this.runFile(run, file, tests, cancel);
    } finally { run.end(); }
  }

  private async runFile(run: vscode.TestRun, file: vscode.TestItem, tests: vscode.TestItem[], cancel: vscode.CancellationToken): Promise<void> {
    const uri = file.uri!;
    const sources = (await this.client()?.sendRequest<string[] | null>("bsharp/files", { textDocument: { uri: uri.toString() } })) ?? [uri.fsPath];
    for (const t of tests) run.started(t);
    // One test is asked for by name; more than one runs the whole program once.
    const filter = tests.length === 1 ? ["--", tests[0].id] : [];
    const started = Date.now();
    const pending = new Map(tests.map((t) => [t.id, t]));
    let said: string[] = [];
    let time = started;
    await new Promise<void>((resolve) => {
      const p = spawn(this.executable(), ["test", ...sources, "--all", ...filter], { cwd: vscode.workspace.getWorkspaceFolder(uri)?.uri.fsPath ?? path.dirname(uri.fsPath), env: { ...process.env, BSHARP_FLUSH: "1" } });
      const stop = cancel.onCancellationRequested(() => p.kill());
      const line = (text: string): void => {
        run.appendOutput(text + "\r\n");
        const skipped = /^skip (.*?): (.*)$/.exec(text);
        const left = skipped && pending.get(skipped[1]);
        if (left) { pending.delete(left.id); run.skipped(left); said = []; return; }
        const m = /^(ok {3}|FAIL )(.*?)(?: \((?:case \d+|\d+ (?:case|schedule)s?(?:, \d+ (?:discarded|schedules?))*)\))?$/.exec(text);
        const test = m && pending.get(m[2]);
        if (!m || !test) { if (m) said = []; else said.push(text); return; }
        pending.delete(m[2]);
        const now = Date.now();
        if (m[1] === "ok   ") run.passed(test, now - time);
        else run.failed(test, message(said, test), now - time);
        time = now;
        said = [];
      };
      for (const stream of [p.stdout, p.stderr]) {
        let rest = "";
        stream.setEncoding("utf8");
        stream.on("data", (s: string) => { const lines = (rest + s).split(/\r?\n/); rest = lines.pop()!; lines.forEach(line); });
        stream.on("end", () => { if (rest) line(rest); });
      }
      p.on("error", (e) => { said.push(String(e)); });
      p.on("close", () => { stop.dispose(); resolve(); });
    });
    for (const t of pending.values()) {
      if (cancel.isCancellationRequested) run.skipped(t);
      else run.errored(t, message(said.length ? said : ["the test did not run"], t));
    }
  }

  private async debug(request: vscode.TestRunRequest, cancel: vscode.CancellationToken): Promise<void> {
    const run = this.controller.createTestRun(request);
    try {
      for (const [file, tests] of this.selected(request))
        for (const t of tests) {
          if (cancel.isCancellationRequested) return;
          run.started(t);
          const code = await debugTest(file.uri!, t.id, cancel);
          if (code === 0) run.passed(t);
          else if (code === undefined) run.skipped(t);
          else run.failed(t, new vscode.TestMessage("The test failed; see the debug console."));
        }
    } finally { run.end(); }
  }

  /** Runs one test from its lens. */
  async runNamed(uri: string, name: string, debug: boolean): Promise<void> {
    const file = this.controller.items.get(vscode.Uri.parse(uri).toString());
    const test = file?.children.get(name);
    if (!test) { if (debug) await debugTest(vscode.Uri.parse(uri), name); return; }
    const request = new vscode.TestRunRequest([test]);
    const source = new vscode.CancellationTokenSource();
    await (debug ? this.debug(request, source.token) : this.run(request, source.token));
  }
}

/** The text a failed test printed, at the line it names. */
function message(said: string[], test: vscode.TestItem): vscode.TestMessage {
  const m = new vscode.TestMessage(said.join("\n") || "The test failed.");
  if (test.uri && test.range) m.location = new vscode.Location(test.uri, test.range.start);
  const at = said.map((s) => /^(.+?\.bs):(\d+)(?::(\d+))?/.exec(s)).find((x) => x);
  if (at) m.location = new vscode.Location(vscode.Uri.file(path.resolve(at[1])), new vscode.Position(Number(at[2]) - 1, Number(at[3] ?? 1) - 1));
  return m;
}

/** Debugs one test; gives the exit code, or nothing when it was stopped. */
async function debugTest(uri: vscode.Uri, test: string, cancel?: vscode.CancellationToken): Promise<number | undefined> {
  const id = `${Date.now()}`;
  let code: number | undefined;
  const watch = vscode.debug.registerDebugAdapterTrackerFactory("bsharp", {
    createDebugAdapterTracker: (s) => s.configuration.__id !== id ? undefined : { onDidSendMessage: (m) => { if (m.type === "event" && m.event === "exited") code = m.body.exitCode; } },
  });
  const ended = new Promise<void>((resolve) => { const d = vscode.debug.onDidTerminateDebugSession((s) => { if (s.configuration.__id === id) { d.dispose(); resolve(); } }); });
  const stop = cancel?.onCancellationRequested(() => vscode.debug.stopDebugging());
  try {
    if (await vscode.debug.startDebugging(vscode.workspace.getWorkspaceFolder(uri), { type: "bsharp", request: "launch", name: `Debug ${test}`, program: uri.fsPath, test, __id: id })) await ended;
  } finally { watch.dispose(); stop?.dispose(); }
  return code;
}
