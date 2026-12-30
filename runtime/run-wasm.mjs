// Runs a WASI program: node run-wasm.mjs program.wasm [args...]
// Tests run in instances of their own (test.c), because a panic ends the instance.
import { openSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import { setFlagsFromString } from 'node:v8';
import { WASI } from 'node:wasi';

// Node 22 crashes when WASI allocates inside one of V8's fast calls, as poll_oneoff does.
setFlagsFromString('--no-turbo-fast-api-calls');
const [file, ...args] = process.argv.slice(2);
const module = await WebAssembly.compile(await readFile(file));
let nothing;

/** Starts an instance; `shared` is the test state its parent passes in, updated when the instance ends. */
function run(args, shared, quiet) {
  if (quiet) nothing ??= openSync('/dev/null', 'w');
  const wasi = new WASI({
    version: 'preview1', args: [file, ...args], env: { ...process.env, PWD: process.cwd() }, preopens: { '/': '/' }, returnOnExit: true,
    ...(quiet ? { stdout: nothing, stderr: nothing } : {}),
  });
  let instance, at = -1;
  const bytes = (p, n) => new Uint8Array(instance.exports.memory.buffer, p, n);
  const bsharp = {
    run_child(test, p, size, quiet) {
      const state = bytes(p, size).slice();
      const code = run(['--child', String(test)], state, quiet);
      bytes(p, size).set(state);
      return code;
    },
    enter_child(p, size) { at = p; bytes(p, size).set(shared); },
  };
  instance = new WebAssembly.Instance(module, { ...wasi.getImportObject(), bsharp });
  let code;
  try { code = wasi.start(instance); }
  catch (e) { if (!(e instanceof WebAssembly.RuntimeError)) throw e; if (!quiet) console.error(`  ${e.message}`); code = 134; }
  if (at >= 0) shared.set(bytes(at, shared.length));
  return code;
}
process.exitCode = run(args);
