// One side of the comparison, in a worker of its own: loads a program, moves its world and draws it.
// Everything here is the same for B# and C#; only `load` differs.
const load = {
  async bsharp(at) {
    const { load } = await import(at + 'module.js');
    const program = await load(at + 'app.wasm');
    return {
      start: (count, aspect, seed) => program.call('start', count, aspect, seed),
      rules: seed => program.call('rules', seed),
      advance: (x, y, strength) => program.call('advance', x, y, strength),
      columns: () => program.call('columns'), rows: () => program.call('rows'),
      points: () => program.numbers(),
    };
  },
  async csharp(at) {
    globalThis.dotnetSidecar = true; // tells .NET that this worker is not one of its own threads
    const { dotnet } = await import(at + '_framework/dotnet.js');
    const runtime = await dotnet.create();
    const program = (await runtime.getAssemblyExports(runtime.getConfig().mainAssemblyName)).Particles;
    return {
      start: program.Start, rules: program.Rules, advance: program.Advance, columns: program.Columns, rows: program.Rows,
      points() { const first = program.Address() >>> 2; return runtime.localHeapViewF32().subarray(first, first + program.Count()); },
    };
  },
};

const VERTEX = `#version 300 es
in vec3 point; uniform vec2 world; uniform float size; out vec3 color;
const vec3 colors[6] = vec3[6](vec3(1., .36, .42), vec3(1., .72, .25), vec3(.45, .9, .5), vec3(.3, .82, .95), vec3(.52, .56, 1.), vec3(.95, .5, .95));
void main() { gl_Position = vec4(point.x / world.x * 2. - 1., 1. - point.y / world.y * 2., 0., 1.); gl_PointSize = size; color = colors[int(point.z)]; }`;
const FRAGMENT = `#version 300 es
precision mediump float; in vec3 color; out vec4 pixel;
void main() { float d = length(gl_PointCoord - .5) * 2.; if (d > 1.) discard; pixel = vec4(color, 1.) * (1. - d * d * .6); }`;

function painter(canvas) {
  const gl = canvas.getContext('webgl2', { alpha: false, antialias: false });
  if (!gl) throw new Error('This page needs WebGL 2.');
  const program = gl.createProgram();
  for (const [kind, text] of [[gl.VERTEX_SHADER, VERTEX], [gl.FRAGMENT_SHADER, FRAGMENT]]) {
    const shader = gl.createShader(kind);
    gl.shaderSource(shader, text); gl.compileShader(shader); gl.attachShader(program, shader);
  }
  gl.linkProgram(program); gl.useProgram(program);
  gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
  const point = gl.getAttribLocation(program, 'point');
  gl.enableVertexAttribArray(point); gl.vertexAttribPointer(point, 3, gl.FLOAT, false, 0, 0);
  gl.enable(gl.BLEND); gl.blendFunc(gl.ONE, gl.ONE); gl.clearColor(.03, .035, .06, 1);
  const world = gl.getUniformLocation(program, 'world'), size = gl.getUniformLocation(program, 'size');
  return (points, columns, rows) => {
    gl.viewport(0, 0, canvas.width, canvas.height);
    gl.clear(gl.COLOR_BUFFER_BIT);
    gl.uniform2f(world, columns, rows);
    gl.uniform1f(size, Math.max(2, canvas.width / columns * .13));
    gl.bufferData(gl.ARRAY_BUFFER, points, gl.STREAM_DRAW);
    gl.drawArrays(gl.POINTS, 0, points.length / 3);
  };
}

const ASPECT = 4 / 3, FRAME = 1000 / 60;
let program, draw, columns = 1, rows = 1, paused = true, pointer = { x: 0, y: 0, strength: 0 }, settings, waiting = false;
let frames = 0, computed = 0, since = 0;

function start(count, seed) { program.start(count, ASPECT, seed); columns = program.columns(); rows = program.rows(); }
const median = list => list.sort((a, b) => a - b)[list.length >> 1];
function advance(x = 0, y = 0, strength = 0) { const t = performance.now(); program.advance(x, y, strength); return performance.now() - t; }

function frame(now) {
  waiting = false;
  if (paused) return;
  computed += advance(pointer.x * columns, pointer.y * rows, pointer.strength);
  draw(program.points(), columns, rows);
  frames++;
  if (now - since >= 500) {
    postMessage({ kind: 'speed', fps: frames * 1000 / (now - since), ms: computed / frames });
    frames = 0; computed = 0; since = now;
  }
  next();
}
function next() { if (!waiting && !paused) { waiting = true; requestAnimationFrame(frame); } }
function run() { frames = 0; computed = 0; since = performance.now(); next(); }

/** FNV-1a of the bits of every coordinate. */
function fingerprint() {
  const p = program.points(), words = new Uint32Array(p.buffer, p.byteOffset, p.length);
  let h = 0x811c9dc5;
  for (const w of words) h = Math.imul(h ^ w, 0x01000193) >>> 0;
  return h;
}

/** The most particles whose step takes no more than a frame of 60 a second. The worlds are the same on both sides. */
async function measure() {
  let count = 4000, ms = 0, print = 0, best = 0;
  for (let round = 0; round < 6; round++) {
    start(count, 1);
    for (let i = 0; i < 40; i++) advance();
    const times = [];
    for (let i = 0; i < 40; i++) times.push(advance());
    ms = median(times);
    if (round === 0) print = fingerprint();
    draw(program.points(), columns, rows);
    postMessage({ kind: 'measuring', part: (round + 1) / 6 });
    await new Promise(done => setTimeout(done));
    best = Math.round(count * FRAME / ms / 100) * 100;
    if (round > 1 && Math.abs(best / count - 1) < .02) break;
    count = Math.min(400000, best);
  }
  return { best, print };
}

const handlers = {
  async load({ language, at, canvas }) {
    const from = performance.now();
    draw = painter(canvas);
    program = await load[language](at);
    start(settings.count, settings.seed);
    advance();
    draw(program.points(), columns, rows);
    const ready = performance.now() - from;
    const files = performance.getEntriesByType('resource').filter(e => e.name.startsWith(at));
    postMessage({ kind: 'ready', ms: ready, sent: files.reduce((n, f) => n + f.encodedBodySize, 0), size: files.reduce((n, f) => n + f.decodedBodySize, 0), files: files.length });
  },
  start({ count, seed }) { settings = { count, seed }; if (program) { start(count, seed); draw(program.points(), columns, rows); } },
  rules({ seed }) { program.rules(seed); },
  pointer(m) { pointer = m; },
  pause({ on }) { paused = on; if (!on) run(); },
  async measure() { paused = true; const result = await measure(); start(settings.count, settings.seed); postMessage({ kind: 'measured', ...result }); },
};
onmessage = async ({ data }) => {
  try { await handlers[data.kind](data); } catch (e) { console.error(e); postMessage({ kind: 'failed', text: String(e?.message ?? e) }); }
};
