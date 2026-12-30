// Runs test/suite.cjs inside VS Code: a downloaded one, or with BSHARP_CODE_SERVER=<path> inside code-server and a headless browser.
import { cpSync, existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync, mkdirSync } from "node:fs";
import { spawn } from "node:child_process";
import { tmpdir } from "node:os";
import { join } from "node:path";
const here = new URL("..", import.meta.url).pathname;
const temp = mkdtempSync(join(tmpdir(), "bsharp-vscode-"));
const workspace = join(temp, "workspace"), results = join(temp, "results.txt");
cpSync(join(here, "test/workspace"), workspace, { recursive: true });
const settings = { "bsharp.path": process.env.BSHARP ?? join(here, "../../bsharp"), "security.workspace.trust.enabled": false, "workbench.startupEditor": "none", "chat.disableAIFeatures": true, "workbench.secondarySideBar.defaultVisibility": "hidden", ...JSON.parse(process.env.BSHARP_SETTINGS ?? "{}") };
// A server reads the settings of its machine from a folder of their own.
for (const scope of ["User", "Machine"]) {
  mkdirSync(join(temp, "user", scope), { recursive: true });
  writeFileSync(join(temp, "user", scope, "settings.json"), JSON.stringify(settings));
}
process.env.BSHARP_RESULTS = results;
try {
  if (process.env.BSHARP_CODE_SERVER) await browser(process.env.BSHARP_CODE_SERVER);
  else {
    const { runTests } = await import("@vscode/test-electron");
    await runTests({ extensionDevelopmentPath: here, extensionTestsPath: join(here, "test/suite.cjs"), launchArgs: [workspace, "--user-data-dir", join(temp, "user"), "--disable-extensions"] }).catch(() => {});
  }
  if (!existsSync(results)) throw new Error("VS Code did not run the tests");
  const text = readFileSync(results, "utf8");
  process.stdout.write(text);
  process.exitCode = text.trimEnd().endsWith("\n0 failed") ? 0 : 1;
} finally { rmSync(temp, { recursive: true, force: true, maxRetries: 5 }); }

async function browser(command) {
  const { createRequire } = await import("node:module");
  const { chromium } = createRequire(import.meta.url)("playwright");
  const port = 20000 + (process.pid % 20000);
  const server = spawn(command, ["--auth", "none", "--bind-addr", `127.0.0.1:${port}`, "--user-data-dir", join(temp, "user"), "--extensions-dir", join(temp, "extensions"), "--disable-telemetry", "--disable-update-check"], { stdio: process.env.VERBOSE ? "inherit" : "ignore" });
  const page = await (await chromium.launch()).newPage({ viewport: { width: 1280, height: 800 }, deviceScaleFactor: 2 });
  if (process.env.VERBOSE) page.on("console", (m) => console.log(m.text()));
  try {
    const remote = (p) => `vscode-remote://127.0.0.1:${port}${p}`;
    const payload = JSON.stringify([["extensionDevelopmentPath", remote(here.replace(/\/$/, ""))], ["extensionTestsPath", remote(join(here, "test/suite.cjs"))]]);
    for (let i = 0; ; i++) {
      try { await page.goto(`http://127.0.0.1:${port}/?folder=${workspace}&payload=${encodeURIComponent(payload)}`); break; }
      catch (e) { if (i === 50) throw e; await new Promise((r) => setTimeout(r, 200)); }
    }
    const shots = process.env.SCREENSHOTS;
    for (const end = Date.now() + 300000; !existsSync(results) && Date.now() < end; ) {
      await new Promise((r) => setTimeout(r, 500));
      if (shots) await page.screenshot({ path: join(shots, `${Date.now()}.png`) }).catch(() => {});
    }
  } finally { await page.context().browser().close(); server.kill(); }
}
