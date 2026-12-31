const LANGUAGES = ['bsharp', 'csharp'];
const $ = id => document.getElementById(id);
const cell = (row, language) => document.querySelector(`[data-row=${row}]`).children[1 + LANGUAGES.indexOf(language)];
const number = new Intl.NumberFormat('en', { maximumFractionDigits: 0 });
const size = bytes => bytes >= 1e6 ? `${(bytes / 1e6).toFixed(1)} MB` : `${Math.max(1, Math.round(bytes / 1e3))} KB`;
const time = ms => ms >= 1000 ? `${(ms / 1000).toFixed(1)} s` : `${ms.toFixed(ms < 10 ? 1 : 0)} ms`;

const sides = {}, answers = new Map();
for (const language of LANGUAGES) {
  const worker = sides[language] = new Worker('side.js', { type: 'module' });
  worker.onmessage = ({ data }) => receive[data.kind](language, data);
  worker.onerror = e => receive.failed(language, { text: e.message });
}
const all = (message) => LANGUAGES.forEach(l => sides[l].postMessage(message));
/** Sends a message and waits for the answer of the given kind. */
const ask = (language, message, kind, moved = []) => new Promise((done, fail) => { answers.set(language, { kind, done, fail }); sides[language].postMessage(message, moved); });
const answer = (language, data) => { const a = answers.get(language); if (a?.kind === data.kind) { answers.delete(language); a.done(data); } };

const receive = {
  speed(language, { fps, ms }) { cell('fps', language).textContent = number.format(fps); cell('ms', language).textContent = time(ms); },
  ready(language, data) {
    const sent = cell('sent', language);
    sent.textContent = size(data.sent);
    sent.title = `${data.files} files, ${size(data.size)} when unpacked`;
    cell('ready', language).textContent = time(data.ms);
    answer(language, data);
  },
  measuring(language, { part }) { cell('best', language).textContent = `${Math.round(part * 100)}%`; },
  measured(language, data) { cell('best', language).textContent = number.format(data.best); answer(language, data); },
  failed(language, { text }) { $('status').textContent = `${language === 'bsharp' ? 'B#' : 'C#'} stopped: ${text}`; answers.get(language)?.fail(new Error(text)); },
};

const wanted = new URLSearchParams(location.search).get('particles');
let seed = 4, paused = false;
const count = () => Math.round(1000 * 60 ** ($('count').value / 100) / 100) * 100;
if (innerWidth < 600) $('count').value = 18; // about 2,000 on a small screen
if (wanted) $('count').value = Math.log(Math.min(60000, Math.max(1000, +wanted || 0)) / 1000) / Math.log(60) * 100;
const showCount = () => { $('count-text').textContent = number.format(count()); };
const restart = () => all({ kind: 'start', count: count(), seed });
showCount();
$('count').addEventListener('input', showCount);
$('count').addEventListener('change', restart);
$('restart').addEventListener('click', restart);
$('rules').addEventListener('click', () => { seed = 1 + Math.floor(Math.random() * 1e6); all({ kind: 'rules', seed }); });
$('pause').addEventListener('click', () => { paused = !paused; $('pause').textContent = paused ? 'Go on' : 'Pause'; all({ kind: 'pause', on: paused }); });

// Both worlds get the same push, wherever the pointer is.
for (const canvas of document.querySelectorAll('canvas')) {
  const send = (e, strength) => { const b = canvas.getBoundingClientRect(); all({ kind: 'pointer', x: (e.clientX - b.x) / b.width, y: (e.clientY - b.y) / b.height, strength }); };
  canvas.addEventListener('pointerdown', e => { canvas.setPointerCapture(e.pointerId); send(e, 40); });
  canvas.addEventListener('pointermove', e => { if (e.buttons) send(e, 40); });
  for (const end of ['pointerup', 'pointercancel']) canvas.addEventListener(end, e => send(e, 0));
}

$('measure').addEventListener('click', async () => {
  const buttons = [...document.querySelectorAll('button, input')];
  buttons.forEach(b => { b.disabled = true; });
  all({ kind: 'pause', on: true });
  try {
    const results = {};
    for (const language of LANGUAGES) {
      $('status').textContent = `Measuring ${language === 'bsharp' ? 'B#' : 'C#'}, with the other stopped`;
      results[language] = await ask(language, { kind: 'measure' }, 'measured');
    }
    $('status').textContent = results.bsharp.print === results.csharp.print
      ? 'After 80 steps from the same start, every position is equal in both, to the last bit.'
      : 'After 80 steps from the same start, the positions are not equal in both.';
    document.documentElement.dataset.results = JSON.stringify(results);
  } catch { /* `failed` already said why */ }
  buttons.forEach(b => { b.disabled = false; });
  all({ kind: 'pause', on: paused });
});

restart();
// One after the other, so that they do not share the network or the processor.
try {
  for (const language of LANGUAGES) {
    const canvas = document.querySelector(`#${language} canvas`), k = Math.min(2, devicePixelRatio || 1);
    canvas.width = Math.round(canvas.clientWidth * k); canvas.height = Math.round(canvas.clientHeight * k);
    const surface = canvas.transferControlToOffscreen();
    const at = new URL(`${language}/`, document.baseURI).href;
    await ask(language, { kind: 'load', language, at, canvas: surface }, 'ready', [surface]);
    if (!paused) sides[language].postMessage({ kind: 'pause', on: false });
  }
  restart(); // together
  $('status').textContent = 'Takes about 15 seconds.';
  $('measure').disabled = false;
} catch (e) { if (!$('status').textContent.includes('stopped')) $('status').textContent = `This browser cannot run the comparison: ${e.message}`; }
