import { Exit, Running, prepare } from './wasi.js';

// Runs a B# app in a page: a small WASI host, the elements the app describes, and the events that go back to it.
const EVENT = { click: 1, input: 2, slide: 3, key: 4, scroll: 5, resize: 6, tick: 7, wait: 8, fetched: 9, focus: 10, drag: 11, drop: 12 };
const KEYS = ['Enter', 'Tab', 'Backspace', 'Delete', 'Insert', 'Escape', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Home', 'End', 'PageUp', 'PageDown', 'F1', 'F2', 'F3', 'F4', 'F5', 'F6', 'F7', 'F8', 'F9', 'F10', 'F11', 'F12'];

/** Loads `url` and shows the app inside `host`. Resolves once it is running, or with its exit code if it already ended. */
export async function start(url, host) {
  const decoder = new TextDecoder(), encoder = new TextEncoder();
  let wasm, timer, stopped = false;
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

  const { module, imports } = await prepare(url, () => wasm.memory, { bsharp });

  // ---- events ----
  function fail(error) {
    stopped = true;
    clearTimeout(timer);
    if (error instanceof Exit) { host.dispatchEvent(new CustomEvent('exit', { detail: error.code })); if (error.code === 0) return; }
    const box = document.createElement('pre');
    box.setAttribute('role', 'alert');
    box.textContent = 'The app stopped because of an error. Details are in the console.';
    letGo();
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

  // ---- picking up what has `data-drag` and leaving it on what has `data-drop` ----
  let held = null; // { element, x, y, pointer, copy, over, timer }
  const receiver = (x, y) => document.elementsFromPoint(x, y).find(e => host.contains(e) && !held.element.contains(e))?.closest('[data-drop]') ?? null;
  const mark = over => { if (over !== held.over) { held.over?.classList.remove('bs-over'); over?.classList.add('bs-over'); held.over = over; } };
  const lift = () => {
    getSelection()?.removeAllRanges();
    // A copy follows the pointer, so that what scrolls does not cut it.
    const box = held.element.getBoundingClientRect(), copy = held.element.cloneNode(true);
    copy.removeAttribute('data-key'); copy.setAttribute('aria-hidden', 'true'); copy.inert = true;
    copy.classList.add('bs-carried');
    Object.assign(copy.style, { left: `${box.x}px`, top: `${box.y}px`, width: `${box.width}px`, height: `${box.height}px` });
    host.append(copy);
    held.copy = copy;
    held.element.classList.add('bs-lifted');
    send(EVENT.drag, idOf(held.element));
  };
  const letGo = () => {
    if (!held) return;
    clearTimeout(held.timer);
    held.over?.classList.remove('bs-over');
    held.element.classList.remove('bs-lifted');
    held.copy?.remove();
    held = null;
  };
  host.addEventListener('pointerdown', e => {
    const element = e.target.closest?.('[data-drag]');
    if (held || !element || e.button || e.target.closest('input, textarea, a')) return;
    held = { element, x: e.clientX, y: e.clientY, pointer: e.pointerId, copy: null, over: null, timer: 0 };
    // A finger scrolls; it picks up after resting for a moment.
    if (e.pointerType === 'touch') held.timer = setTimeout(() => { if (held) { held.timer = 0; lift(); } }, 300);
  });
  addEventListener('pointermove', e => {
    if (e.pointerId !== held?.pointer) return;
    const x = e.clientX - held.x, y = e.clientY - held.y;
    if (!held.copy) {
      if (Math.hypot(x, y) < 8) return;
      if (e.pointerType === 'touch') return letGo();
      lift();
    }
    if (!held || stopped) return;
    held.copy.style.translate = `${x}px ${y}px`;
    mark(receiver(e.clientX, e.clientY));
  });
  addEventListener('pointerup', e => {
    if (e.pointerId !== held?.pointer) return;
    const lifted = !!held.copy, over = lifted ? receiver(e.clientX, e.clientY) : null;
    letGo();
    if (!lifted) return;
    addEventListener('click', e => { e.stopPropagation(); e.preventDefault(); }, { capture: true, once: true, signal: AbortSignal.timeout(50) });
    if (over) send(EVENT.drop, idOf(over));
  });
  addEventListener('pointercancel', letGo);
  host.addEventListener('touchmove', e => { if (held?.copy) e.preventDefault(); }, { passive: false });
  host.addEventListener('contextmenu', e => { if (held?.copy) e.preventDefault(); });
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
