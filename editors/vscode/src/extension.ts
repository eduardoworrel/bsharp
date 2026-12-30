import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import { spawn } from "node:child_process";
import * as vscode from "vscode";
import { LanguageClient, LanguageClientOptions, ServerOptions, State } from "vscode-languageclient/node";
import { TestExplorer } from "./tests";

let client: LanguageClient | undefined;
let output: vscode.LogOutputChannel;

/** What other extensions, and the tests of this one, can use. */
export interface Api { readonly client: LanguageClient | undefined; readonly tests: TestExplorer }

export async function activate(context: vscode.ExtensionContext): Promise<Api> {
  output = vscode.window.createOutputChannel("B#", { log: true });
  const tests = new TestExplorer(() => client, executable, output);
  context.subscriptions.push(
    output,
    tests,
    vscode.commands.registerCommand("bsharp.run", (uri?: string | vscode.Uri) => run(uri)),
    vscode.commands.registerCommand("bsharp.debug", (uri?: string | vscode.Uri) => debug(uri)),
    vscode.commands.registerCommand("bsharp.runTest", (uri: string, name: string) => tests.runNamed(uri, name, false)),
    vscode.commands.registerCommand("bsharp.debugTest", (uri: string, name: string) => tests.runNamed(uri, name, true)),
    vscode.commands.registerCommand("bsharp.restartServer", async () => { await stop(); await start(); await tests.refresh(); }),
    vscode.commands.registerCommand("bsharp.showOutput", () => output.show()),
    vscode.debug.registerDebugAdapterDescriptorFactory("bsharp", {
      createDebugAdapterDescriptor: () => new vscode.DebugAdapterExecutable(executable(), ["dap"]),
    }),
    vscode.debug.registerDebugConfigurationProvider("bsharp", { resolveDebugConfiguration, resolveDebugConfigurationWithSubstitutedVariables }),
    vscode.tasks.registerTaskProvider("bsharp", { provideTasks, resolveTask }),
    vscode.workspace.onDidChangeConfiguration((e) => { if (e.affectsConfiguration("bsharp.path")) void vscode.commands.executeCommand("bsharp.restartServer"); }),
  );
  await start();
  await tests.refresh();
  return { get client() { return client; }, tests };
}

export async function deactivate(): Promise<void> { await stop(); }

/** The `bsharp` program: the setting, the one of the workspace, the installed one, or whatever PATH has. */
function executable(): string {
  const set = vscode.workspace.getConfiguration("bsharp").get<string>("path");
  if (set) return set.replace(/^~(?=[/\\])/, os.homedir());
  const name = process.platform === "win32" ? "bsharp.exe" : "bsharp";
  // A program found in the workspace runs only once the user trusts it.
  const folders = vscode.workspace.isTrusted ? (vscode.workspace.workspaceFolders ?? []).map((f) => f.uri.fsPath) : [];
  const places = [...folders, path.join(os.homedir(), ".bsharp", "bin")];
  return places.map((p) => path.join(p, name)).find((p) => { try { return fs.statSync(p).isFile(); } catch { return false; } }) ?? name;
}

async function start(): Promise<void> {
  const command = executable();
  if (!(await works(command))) {
    void vscode.window.showErrorMessage(`B#: \`${command}\` was not found. Install B# or set \`bsharp.path\`.`, "Open Settings").then((choice) => {
      if (choice) void vscode.commands.executeCommand("workbench.action.openSettings", "bsharp.path");
    });
    output.error(`${command} was not found`);
    return;
  }
  const server: ServerOptions = { command, args: ["lsp"] };
  const options: LanguageClientOptions = {
    documentSelector: [{ language: "bsharp", scheme: "file" }, { language: "bsharp", scheme: "untitled" }],
    outputChannel: output,
    markdown: { isTrusted: false },
  };
  client = new LanguageClient("bsharp", "B#", server, options);
  try { await client.start(); }
  catch (e) { output.error(`the language server did not start: ${e}`); client = undefined; }
}

async function stop(): Promise<void> {
  const old = client;
  client = undefined;
  if (old && old.state !== State.Stopped) await old.stop();
}

function works(command: string): Promise<boolean> {
  if (path.isAbsolute(command)) return Promise.resolve(fs.existsSync(command));
  return new Promise((resolve) => {
    const p = spawn(process.platform === "win32" ? "where" : "which", [command]);
    p.on("error", () => resolve(true));
    p.on("exit", (code) => resolve(code === 0));
  });
}

// ---- run and debug ----

function target(uri?: string | vscode.Uri): vscode.Uri | undefined {
  if (typeof uri === "string") return vscode.Uri.parse(uri);
  return uri ?? vscode.window.activeTextEditor?.document.uri;
}

async function run(at?: string | vscode.Uri): Promise<void> {
  const uri = target(at);
  if (!uri) return;
  await vscode.workspace.saveAll(false);
  await vscode.tasks.executeTask(task("run", { type: "bsharp", command: "run", files: await filesOf(uri) }, folderOf(uri)));
}

async function debug(at?: string | vscode.Uri): Promise<void> {
  const uri = target(at);
  if (uri) await vscode.debug.startDebugging(folderOf(uri), { type: "bsharp", request: "launch", name: `Debug ${path.basename(uri.fsPath)}`, program: uri.fsPath });
}

const folderOf = (uri: vscode.Uri) => vscode.workspace.getWorkspaceFolder(uri);

/** The files compiled together with one. */
async function filesOf(uri: vscode.Uri): Promise<string[]> {
  return (await client?.sendRequest<string[] | null>("bsharp/files", { textDocument: { uri: uri.toString() } })) ?? [uri.fsPath];
}

function resolveDebugConfiguration(folder: vscode.WorkspaceFolder | undefined, c: vscode.DebugConfiguration): vscode.DebugConfiguration | undefined {
  if (!c.type && !c.request && !c.name) {
    // F5 without a launch.json debugs the open file.
    const document = vscode.window.activeTextEditor?.document;
    if (document?.languageId !== "bsharp") return undefined;
    Object.assign(c, { type: "bsharp", request: "launch", name: "Debug B#", program: document.uri.fsPath });
  }
  if (c.request === "launch") c.cwd ??= folder ? folder.uri.fsPath : path.dirname(c.program ?? ".");
  return c;
}

function resolveDebugConfigurationWithSubstitutedVariables(_: vscode.WorkspaceFolder | undefined, c: vscode.DebugConfiguration): vscode.DebugConfiguration {
  if (typeof c.pid === "string") c.pid = Number(c.pid);
  return c;
}

// ---- tasks ----

interface Definition extends vscode.TaskDefinition { command: string; files?: string[]; args?: string[] }

function task(name: string, d: Definition, folder: vscode.WorkspaceFolder | undefined): vscode.Task {
  const flags = d.args ?? [];
  const args = [d.command, ...(d.files ?? ["${file}"]), ...flags];
  const t = new vscode.Task(d, folder ?? vscode.TaskScope.Workspace, name, "bsharp", new vscode.ProcessExecution(executable(), args, folder ? { cwd: folder.uri.fsPath } : {}), "$bsharp");
  if (d.command === "build" || d.command === "check") t.group = vscode.TaskGroup.Build;
  if (d.command === "test") t.group = vscode.TaskGroup.Test;
  return t;
}

function provideTasks(): vscode.Task[] {
  const document = vscode.window.activeTextEditor?.document;
  if (document?.languageId !== "bsharp") return [];
  return ["check", "build", "test"].map((c) => task(`${c} current file`, { type: "bsharp", command: c }, folderOf(document.uri)));
}

function resolveTask(t: vscode.Task): vscode.Task {
  const folder = typeof t.scope === "object" ? t.scope : undefined;
  return task(t.name, t.definition as Definition, folder);
}
