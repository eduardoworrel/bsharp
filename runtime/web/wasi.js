// What a program built with --web needs from its host, in a page or in a worker.
export class Exit extends Error { constructor(code) { super(`exit ${code}`); this.code = code; } }
/** Thrown to leave `main` while the program stays alive. */
export class Running extends Error {}

/** Compiles `url` and makes the functions it imports. `memory` gives the program's memory once it runs. */
export async function prepare(url, memory, own) {
  const decoder = new TextDecoder();
  const view = () => new DataView(memory().buffer);
  const text = (p, n) => decoder.decode(new Uint8Array(memory().buffer, p, n));
  const pending = ['', '', ''];
  const print = (fd, s) => {
    const lines = (pending[fd] + s).split('\n');
    pending[fd] = lines.pop();
    for (const l of lines) (fd === 2 ? console.error : console.log)(l);
  };
  const known = {
    args_get: () => 0, environ_get: () => 0,
    args_sizes_get: (c, b) => { view().setUint32(c, 0, true); view().setUint32(b, 0, true); return 0; },
    environ_sizes_get: (c, b) => { view().setUint32(c, 0, true); view().setUint32(b, 0, true); return 0; },
    clock_time_get: (id, _, out) => { view().setBigUint64(out, BigInt(Math.round((id === 0 ? Date.now() : performance.now()) * 1e6)), true); return 0; },
    clock_res_get: (_, out) => { view().setBigUint64(out, 1000n, true); return 0; },
    random_get: (p, n) => { for (let i = 0; i < n; i += 65536) crypto.getRandomValues(new Uint8Array(memory().buffer, p + i, Math.min(65536, n - i))); return 0; },
    fd_write: (fd, iov, n, out) => {
      if (fd !== 1 && fd !== 2) return 8;
      let total = 0, s = '';
      for (let i = 0; i < n; i++) { const p = view().getUint32(iov + 8 * i, true), len = view().getUint32(iov + 8 * i + 4, true); s += text(p, len); total += len; }
      print(fd, s);
      view().setUint32(out, total, true);
      return 0;
    },
    fd_fdstat_get: (fd, out) => { if (fd > 2) return 8; new Uint8Array(memory().buffer, out, 24).fill(0); view().setUint8(out, 2); return 0; },
    proc_exit: code => { throw new Exit(code); },
  };
  // Files, sockets and waiting do not exist in a page: ENOSYS.
  const wasi = name => known[name] ?? (name === 'fd_prestat_get' ? () => 8 : () => 52);
  const module = await WebAssembly.compileStreaming(fetch(url)).catch(async () => WebAssembly.compile(await (await fetch(url)).arrayBuffer()));
  const imports = { ...own, wasi_snapshot_preview1: {} };
  for (const i of WebAssembly.Module.imports(module)) if (i.module === 'wasi_snapshot_preview1') imports.wasi_snapshot_preview1[i.name] = wasi(i.name);
  return { module, imports };
}
