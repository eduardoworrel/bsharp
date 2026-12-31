// Runs a program that called `PageModule.Run`, in a page or in a worker, for scripts that draw by themselves.
import { Running, prepare } from './wasi.js';

/** Loads `url`. `call(name, ...numbers)` runs `Call` of the program; `numbers()` is what its `Numbers` holds, in place. */
export async function load(url) {
  let wasm, at = 0, length = 0;
  const encoder = new TextEncoder();
  const bsharp = { module_wait() { throw new Running(); }, module_numbers(p, n) { at = p; length = n; } };
  const { module, imports } = await prepare(url, () => wasm.memory, { bsharp });
  wasm = (await WebAssembly.instantiate(module, imports)).exports;
  try { wasm._start(); } catch (e) { if (!(e instanceof Running)) throw e; }
  if (!wasm.bsmodule_call) throw new Error(`${url} does not call PageModule.Run`);
  return {
    call(name, ...numbers) {
      const bytes = encoder.encode(name), p = wasm.bsmodule_alloc(numbers.length * 8 + bytes.length);
      new Float64Array(wasm.memory.buffer, p, numbers.length).set(numbers);
      new Uint8Array(wasm.memory.buffer, p + numbers.length * 8, bytes.length).set(bytes);
      return wasm.bsmodule_call(p, numbers.length, bytes.length);
    },
    /** Valid until the next call. */
    numbers: () => new Float32Array(wasm.memory.buffer, at, length),
  };
}
