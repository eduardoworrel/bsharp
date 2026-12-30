// Runs a B# app in a page: a small WASI host, the elements the app describes, and the events that go back to it.
const EVENT = { click: 1, input: 2, slide: 3, key: 4, scroll: 5, resize: 6, tick: 7, wait: 8, fetched: 9, focus: 10 };
const KEYS = ['Enter', 'Tab', 'Backspace', 'Delete', 'Insert', 'Escape', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Home', 'End', 'PageUp', 'PageDown', 'F1', 'F2', 'F3', 'F4', 'F5', 'F6', 'F7', 'F8', 'F9', 'F10', 'F11', 'F12'];
class Exit extends Error { constructor(code) { super(`exit ${code}`); this.code = code; } }
class Running extends Error {}

/** Loads `url` and shows the app inside `host`. Resolves once it is running, or with its exit code if it already ended. */
export async function start(url, host) {
  const decoder = new TextDecoder(), encoder = new TextEncoder();
  let wasm, timer, stopped = false;
  const view = () => new DataView(wasm.memory.buffer);
  const text = (p, n) => decoder.decode(new Uint8Array(wasm.memory.buffer, p, n));

  // ---- elements: 0 is nothing, 1 the main content, 2 the layer for dialogs ----
  const main = document.createElement('div'), layer = document.createElement('div');
  main.className = 'bs-main';
  host.replaceChildren(main, layer);
  const elements = new Map([[1, main], [2, layer]]), ids = new WeakMap([[main, 1], [layer, 2]]);
  const idOf = target => { for (let e = target; e && e !== host; e = e.parentElement) if (ids.has(e)) return ids.get(e); return 0; };
  const drawings = new Map();
  const forget = e => { for (const x of [e, ...e.querySelectorAll('*')]) { elements.delete(ids.get(x)); drawings.delete(x); sizes.unobserve(x); } };

  const color = c => c.startsWith('--') ? getComputedStyle(document.documentElement).getPropertyValue(c).trim() : c || getComputedStyle(host).color;
  function draw(canvas) {
    const lines = drawings.get(canvas), box = canvas.getBoundingClientRect(), k = devicePixelRatio || 1;
    if (!lines || !box.width || !box.height) return;
    canvas.width = Math.round(box.width * k); canvas.height = Math.round(box.height * k);
    const [w, h] = lines[0].split(' ').map(Number), g = canvas.getContext('2d'), sx = canvas.width / w, sy = canvas.height / h;
    for (const line of lines.slice(1)) {
      const [op, c, a, b, d, e, f] = line.split(' ');
      g.fillStyle = g.strokeStyle = color(c);
      if (op === 'B') g.fillRect(a * sx, b * sy, d * sx, e * sy);
      else if (op === 'L') { g.lineWidth = f * k; g.lineCap = 'round'; g.beginPath(); g.moveTo(a * sx, b * sy); g.lineTo(d * sx, e * sy); g.stroke(); }
      else if (op === 'C') { g.beginPath(); g.ellipse(a * sx, b * sy, d * sx, d * sy, 0, 0, 2 * Math.PI); g.fill(); }
      else if (op === 'T') { g.font = `${13 * k}px system-ui, sans-serif`; g.textBaseline = 'top'; g.fillText(decodeURIComponent(line.split(' ').slice(4).join(' ')), a * sx, b * sy); }
    }
  }
  const sizes = new ResizeObserver(list => list.forEach(x => draw(x.target)));
  const usable = 'button:not(:disabled), input:not(:disabled), textarea:not(:disabled), a[href]';

  const asks = {
    1: (n, a) => { document.title = a; },
    2: (n, a) => { navigator.clipboard?.writeText(a).catch(() => {}); },
    3: (n, a) => { if (/^(https?|mailto):/i.test(a)) open(a, '_blank', 'noopener'); },
    4: (n, a, b) => { // fetch: a is "METHOD url", b the body
      const [, method, address] = /^(\S+) (.*)$/s.exec(a);
      fetch(address, { method, body: b || undefined, headers: b ? { 'content-type': 'application/json' } : {} })
        .then(async r => send(EVENT.fetched, n, await r.text(), r.status), e => send(EVENT.fetched, n, String(e.message ?? e), 0));
    },
  };

  const bsharp = {
    loop() { throw new Running(); },
    create(id, p, n) {
      const e = document.createElement(text(p, n));
      elements.set(id, e); ids.set(e, id);
      if (e.tagName === 'BUTTON') e.type = 'button';
      if (e.tagName === 'CANVAS') sizes.observe(e);
    },
    insert(parent, id, before) { elements.get(parent).insertBefore(elements.get(id), elements.get(before) ?? null); },
    remove(id) { const e = elements.get(id); if (e) { forget(e); e.remove(); } },
    set(id, p, n, q, m) { elements.get(id).setAttribute(text(p, n), text(q, m)); },
    unset(id, p, n) { elements.get(id).removeAttribute(text(p, n)); },
    text(id, p, n) { elements.get(id).textContent = text(p, n); },
    value(id, p, n) {
      const e = elements.get(id), v = text(p, n);
      if (e.value === v) return;
      const atEnd = e.selectionStart === e.value.length, at = e.selectionStart;
      e.value = v;
      if (e === document.activeElement && e.type !== 'range') { const to = atEnd ? v.length : Math.min(at, v.length); e.setSelectionRange(to, to); }
    },
    draw(id, p, n) { const e = elements.get(id); drawings.set(e, text(p, n).split('\n')); draw(e); },
    focus(id, inside) { const e = elements.get(id); (inside ? e?.querySelector('[autofocus]') ?? e?.querySelector(usable) : e)?.focus(); },
    ask(what, number, p, n, q, m) { asks[what]?.(number, text(p, n), text(q, m)); },
    size(height) { return height ? host.clientHeight || innerHeight : host.clientWidth || innerWidth; },
  };

  // ---- WASI: only what the runtime of a page needs ----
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
    random_get: (p, n) => { for (let i = 0; i < n; i += 65536) crypto.getRandomValues(new Uint8Array(wasm.memory.buffer, p + i, Math.min(65536, n - i))); return 0; },
    fd_write: (fd, iov, n, out) => {
      if (fd !== 1 && fd !== 2) return 8;
      let total = 0, s = '';
      for (let i = 0; i < n; i++) { const p = view().getUint32(iov + 8 * i, true), len = view().getUint32(iov + 8 * i + 4, true); s += text(p, len); total += len; }
      print(fd, s);
      view().setUint32(out, total, true);
      return 0;
    },
    fd_fdstat_get: (fd, out) => { if (fd > 2) return 8; new Uint8Array(wasm.memory.buffer, out, 24).fill(0); view().setUint8(out, 2); return 0; },
    proc_exit: code => { throw new Exit(code); },
  };
  // Files, sockets and waiting do not exist in a page: ENOSYS.
  const wasi = new Proxy(known, { get: (t, name) => t[name] ?? (name === 'fd_prestat_get' ? () => 8 : () => 52) });
  const module = await WebAssembly.compileStreaming(fetch(url)).catch(async () => WebAssembly.compile(await (await fetch(url)).arrayBuffer()));
  const imports = { bsharp, wasi_snapshot_preview1: {} };
  for (const i of WebAssembly.Module.imports(module)) if (i.module === 'wasi_snapshot_preview1') imports.wasi_snapshot_preview1[i.name] = wasi[i.name];

  // ---- events ----
  function fail(error) {
    stopped = true;
    clearTimeout(timer);
    if (error instanceof Exit) { host.dispatchEvent(new CustomEvent('exit', { detail: error.code })); if (error.code === 0) return; }
    const box = document.createElement('pre');
    box.setAttribute('role', 'alert');
    box.textContent = 'The app stopped because of an error. Details are in the console.';
    host.replaceChildren(box);
    if (!(error instanceof Exit)) console.error(error);
  }
  function send(kind, target = 0, s = '', number = 0, mods = 0) {
    if (stopped) return 0;
    try {
      const bytes = encoder.encode(s), p = wasm.bs_web_alloc(bytes.length);
      new Uint8Array(wasm.memory.buffer, p, bytes.length).set(bytes);
      const r = wasm.bs_web_event(kind, target, p, bytes.length, number, mods);
      const wait = kind === EVENT.wait ? r : send(EVENT.wait);
      if (kind !== EVENT.wait) schedule(wait);
      return r;
    } catch (e) { fail(e); return 0; }
  }
  function schedule(wait) {
    clearTimeout(timer);
    if (wait === -2) { stopped = true; host.replaceChildren(); host.dispatchEvent(new CustomEvent('exit', { detail: 0 })); }
    else if (wait >= 0) timer = setTimeout(() => send(EVENT.tick), wait);
  }
  const mods = e => (e.shiftKey ? 1 : 0) | (e.altKey ? 2 : 0) | (e.ctrlKey ? 4 : 0) | (e.metaKey ? 8 : 0);
  host.addEventListener('click', e => { const t = e.target.closest?.('button'); if (t && host.contains(t)) send(EVENT.click, idOf(t)); });
  host.addEventListener('input', e => {
    if (e.isComposing) return;
    if (e.target.type === 'range') send(EVENT.slide, idOf(e.target), '', e.target.valueAsNumber);
    else send(EVENT.input, idOf(e.target), e.target.value);
  });
  host.addEventListener('compositionend', e => send(EVENT.input, idOf(e.target), e.target.value));
  host.addEventListener('scroll', e => { if (e.target.dataset?.watch) send(EVENT.scroll, idOf(e.target), String(e.target.clientHeight), e.target.scrollTop); }, true);
  const onKey = e => {
    if (stopped) return document.removeEventListener('keydown', onKey);
    if (e.isComposing) return;
    const code = KEYS.indexOf(e.key) + 1, char = code ? '' : e.key === ' ' || [...e.key].length === 1 ? e.key : null;
    if (char === null) return;
    if (send(EVENT.key, idOf(document.activeElement), char, code, mods(e))) return e.preventDefault();
    // Up and down walk through the controls of a list, as in the other backends.
    const step = e.key === 'ArrowDown' ? 1 : e.key === 'ArrowUp' ? -1 : 0, now = document.activeElement;
    if (!step || mods(e) || !host.contains(now) || now.tagName !== 'BUTTON') return;
    const all = [...(layer.lastElementChild ?? main).querySelectorAll(usable)], next = all[all.indexOf(now) + step];
    if (next) { next.focus(); e.preventDefault(); }
  };
  document.addEventListener('keydown', onKey);
  new ResizeObserver(() => { if (wasm) send(EVENT.resize); }).observe(host);
  matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => drawings.forEach((_, e) => draw(e)));

  const instance = await WebAssembly.instantiate(module, imports);
  wasm = instance.exports;
  try { wasm._start(); } catch (e) {
    if (e instanceof Running) { schedule(send(EVENT.wait)); return; }
    fail(e);
    return e instanceof Exit ? e.code : 1;
  }
  return 0;
}
