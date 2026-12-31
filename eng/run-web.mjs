#!/usr/bin/env node
// Runs tests/web/, examples/ui/tasks.bs and demos/board/board.bs in Chromium. Needs Playwright (NODE_PATH or a global install).
import { execFileSync, spawn } from 'node:child_process';
import { createRequire } from 'node:module';
import { cpSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const root = dirname(dirname(fileURLToPath(import.meta.url)));
const require = createRequire(join(execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim(), 'x'));
const { chromium } = require('playwright');
const dir = mkdtempSync(join(tmpdir(), 'bsharp-web-'));
const browser = await chromium.launch();
const servers = [];
let failed = 0;

/** `bsharp run --web`, resolved to its address. */
function serve(file, ...flags) {
  const child = spawn(process.env.BSHARP || join(root, 'bsharp'), ['run', join(root, file), '--web', '-o', join(dir, file.replaceAll('/', '_')), ...flags], { stdio: ['ignore', 'pipe', 'inherit'] });
  servers.push(child);
  return new Promise((done, fail) => {
    let out = '';
    child.stdout.on('data', d => { out += d; const m = /http:\S+/.exec(out); if (m) done(m[0]); });
    child.on('exit', c => fail(new Error(`bsharp exited with ${c}`)));
  });
}
async function check(name, url, body, { errors = 0, ...options } = {}) {
  const page = await browser.newPage(options), seen = [];
  page.setDefaultTimeout(5000);
  page.on('console', m => { if (m.type() === 'error') seen.push(m.text()); });
  page.on('pageerror', e => seen.push(e.message));
  try {
    await page.goto(url);
    await page.waitForSelector('.bs');
    await body(page);
    if (!errors) assert.deepEqual(seen, []); else assert(seen.length > 0);
    console.log('ok  ', name);
  } catch (e) { failed++; console.log('FAIL', name, '\n', e.message, seen); }
  await page.close();
}

try {
  // A page of its own stays as it is.
  cpSync(join(root, 'tests/web/module.html'), join(dir, 'tests_web_module.bs', 'index.html'));
  const [controls, tasks, board, module] = await Promise.all([serve('tests/web/controls.bs'), serve('examples/ui/tasks.bs', '--release'), serve('demos/board/board.bs'), serve('tests/web/module.bs')]);
  writeFileSync(join(dir, 'tests_web_controls.bs', 'data.txt'), 'héllo');
  const status = p => p.locator('.bs-text').first().textContent();
  const has = (p, s) => p.locator('.bs-text').first().filter({ hasText: s }).waitFor();
  const button = (p, name) => p.getByRole('button', { name, exact: true }).click();

  await Promise.all([
    check('input shows what the app keeps, and Enter submits', controls, async p => {
      assert.equal(await p.title(), 'Controls');
      await p.keyboard.type('1a2b3');
      assert.equal(await p.inputValue('[data-key=name]'), '123');
      await p.keyboard.press('ArrowLeft'); await p.keyboard.type('9');
      assert.equal(await p.inputValue('[data-key=name]'), '1293');
      await p.keyboard.press('Enter');
      await has(p, 'sent=1');
      await p.fill('[data-key=note]', 'one\ntwo');
      await p.locator('[data-key=note]').press('Enter');
      await has(p, 'sent=1');
    }),
    check('slider, switch and timers', controls, async p => {
      await p.locator('[data-key=volume]').fill('0.8');
      await has(p, 'volume=0.8');
      await p.getByRole('switch', { name: 'sound' }).click();
      await has(p, /ticks=[5-9]/);
      await p.getByRole('switch', { name: 'sound' }).click();
      const now = await status(p);
      await p.waitForTimeout(100);
      assert.equal(await status(p), now);
      await button(p, 'Later');
      await has(p, 'sent=1');
    }),
    check('requests and background work', controls, async p => {
      await button(p, 'Load'); await has(p, 'got héllo');
      await button(p, 'Work'); await has(p, 'sum 499500');
    }),
    check('tasks outlive the event that starts them, and the page keeps answering', controls, async p => {
      await button(p, 'Long'); await has(p, 'step 1');
      await p.fill('[data-key=name]', '34');
      assert.equal(await p.inputValue('[data-key=name]'), '34');
      await has(p, 'step 1');
      await button(p, 'Release');
      await has(p, 'step 2');
    }),
    check('a request that fails is a value', controls, async p => { await button(p, 'Missing'); await has(p, 'failed 404'); }, { errors: 1 }),
    check('keyed elements keep their identity when they move', controls, async p => {
      const rows = () => p.evaluate(() => [...document.querySelectorAll('[data-key=rows] > *')].map(e => [e.dataset.key.slice(1), e.textContent.slice(1), e.mark ??= e.textContent]));
      for (let i = 0; i < 40; i++) {
        for (const [key, text, mark] of await rows()) { assert.equal(key, text); assert.equal(mark, 'r' + key); }
        await button(p, 'Shuffle');
      }
      assert.equal(new Set((await rows()).map(r => r[0])).size, (await rows()).length);
    }),
    check('long list describes only what is in sight', controls, async p => {
      assert(await p.locator('[data-key=list] .bs-item').count() < 40);
      await p.locator('[data-key=list]').evaluate(e => { e.scrollTop = 50000 * 32; });
      await p.getByRole('button', { name: 'row 50002', exact: true }).click();
      await has(p, 'picked=50002');
      assert(await p.locator('[data-key=list] .bs-item').count() < 20);
    }),
    check('shortcuts, focus and leaving', controls, async p => {
      await p.keyboard.press('Control+k'); await has(p, 'keys=1');
      await button(p, 'Focus');
      assert.equal(await p.evaluate(() => document.activeElement.dataset.key), 'note');
      await button(p, 'Focus');
      await p.keyboard.press('Escape');
      await p.waitForFunction(() => document.querySelector('#app').childElementCount === 0);
    }),
    check('text is never markup and addresses cannot run code', controls, async p => {
      await button(p, 'Extra');
      const panel = p.locator('[data-title=Extra]');
      assert.equal(await panel.locator('p').textContent(), '<b>not markup</b> & é世');
      assert.equal(await panel.locator('a').getAttribute('href'), '#');
      await button(p, 'Extra');
      assert.equal(await panel.count(), 0);
    }),
    check('canvas paints', controls, async p => {
      const at = (x, y) => p.locator('canvas').evaluate((c, [x, y]) => [...c.getContext('2d').getImageData(x * c.width, y * c.height, 1, 1).data], [x, y]);
      assert.deepEqual(await at(0.2, 0.5), [255, 0, 0, 255]);
      assert.deepEqual(await at(0.9, 0.9), [0, 0, 0, 0]);
    }),
    check('a failure stops the app and says so', controls, async p => {
      await button(p, 'Crash');
      await p.getByRole('alert').waitFor();
    }, { errors: 1 }),
    check('the task list, optimised', tasks, async p => {
      await p.keyboard.type('buy milk'); await p.keyboard.press('Enter');
      await p.keyboard.type('write tests'); await button(p, 'Add');
      await p.getByRole('checkbox', { name: 'buy milk' }).click();
      await button(p, 'Clear done');
      assert.equal(await p.evaluate(() => document.activeElement.textContent), 'Remove');
      assert(await p.locator('.bs-main').evaluate(e => e.inert));
      await button(p, 'Remove');
      assert.equal(await p.getByRole('checkbox').count(), 1);
      await p.getByText('0 of 1 done').waitFor();
    }),
    check('a card is dragged with the mouse, and a click is still a click', board, async p => {
      const at = async key => { const b = await p.locator(`[data-key=${key}]`).boundingBox(); return [b.x + b.width / 2, b.y + 20]; };
      const inList = (list, card) => p.locator(`[data-key=list${list}] [data-key=card${card}]`).waitFor();
      const drag = async (from, to) => { await p.mouse.move(...await at(from)); await p.mouse.down(); await p.mouse.move(...await at(to), { steps: 4 }); await p.mouse.up(); };
      await drag('card1', 'card5');
      await inList(1, 1);
      assert.deepEqual(await p.locator('[data-key=list1] [data-drag]').evaluateAll(all => all.map(e => e.dataset.key)), ['card4', 'card1', 'card5']);
      assert.equal(await p.locator('.bs-carried, .bs-lifted, .bs-over').count(), 0);
      await p.mouse.move(...await at('card1')); await p.mouse.down(); await p.mouse.move(5, 5, { steps: 3 }); await p.mouse.up();
      await inList(1, 1);
      await button(p, 'Undo');
      await inList(0, 1);
      await button(p, 'Write a card of your own');
      await button(p, '→');
      await inList(1, 2);
    }),
    check('a finger that rests picks a card up', board, async p => {
      const touch = await p.context().newCDPSession(p);
      const send = (type, x, y) => touch.send('Input.dispatchTouchEvent', { type, touchPoints: type === 'touchEnd' ? [] : [{ x, y }] });
      const from = await p.locator('[data-key=card1]').boundingBox(), to = await p.locator('[data-key=list1]').boundingBox();
      await send('touchStart', from.x + 40, from.y + 20);
      await p.locator('.bs-carried').waitFor();
      for (let i = 1; i <= 4; i++) await send('touchMove', from.x + 40, from.y + 20 + (to.y + 30 - from.y - 20) * i / 4);
      await send('touchEnd');
      await p.locator('[data-key=list1] [data-key=card1]').waitFor();
    }, { hasTouch: true, viewport: { width: 390, height: 900 } }),
    check('a script calls a program and reads its numbers in place', module, async p => {
      assert.deepEqual(await p.evaluate(async () => {
        const program = await (await import('/module.js')).load('app.wasm');
        const first = [...program.numbers()], sum = program.call('sum', 1.5, 2, -1);
        program.call('resize', 100000);
        const after = program.numbers();
        return [first, sum, after.length, after[99999], program.call('calls'), program.call('é')];
      }), [[1, 2], 2.5, 100000, 7, 3, -1]);
    }),
  ]);
} catch (e) { failed++; console.log(e); }
finally {
  await browser.close();
  for (const s of servers) s.kill();
  rmSync(dir, { recursive: true });
}
process.exit(failed ? 1 : 0);
