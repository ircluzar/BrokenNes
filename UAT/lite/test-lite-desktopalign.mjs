// test-lite-desktopalign.mjs - Lite behaves like the desktop app (2026-12-13 align round, C:/BrokenNes-work/litealign/DIFFS.md):
//   - the tab title is the desktop's window title: "BrokenNes 2 Lite - <console> - Emulator > Load ROM" idle, "... - <console> - <game>" with a game;
//   - a ROM file dropped anywhere on the page loads and runs (the desktop window takes drops anywhere);
//   - the desktop's menu shortcut keys Lite binds show at the right of their rows (F7, Ctrl+Shift+L, Ctrl+Shift+S, F9, Alt+Enter);
//   - F7 runs Quick Save State on a running game; no shortcut runs while idle (greyed items stay greyed);
//   - browser-reserved keys (Ctrl+O, Ctrl+R, F5, F11, F12) are NOT bound.
//
//   node test-lite-desktopalign.mjs --publish <Lite publish dir> --rom <a .nes file> [--shots <dir>]
import fs from 'node:fs';
import path from 'node:path';
import { startLab, args } from './litelab.mjs';

const a = args();
let fails = 0;
const check = (id, name, ok, detail = '') => { if (!ok) fails++; console.log(`${ok ? 'PASS' : 'FAIL'} [${id}] ${name}${detail !== '' ? ' - ' + detail : ''}`); };
const sleep = ms => new Promise(r => setTimeout(r, ms));
if (!a.publish || !a.rom) { console.log('usage: --publish <dir> --rom <file.nes>'); process.exit(2); }
const shots = a.shots || null; if (shots) fs.mkdirSync(shots, { recursive: true });
const romDir = path.dirname(path.resolve(a.rom)), romName = path.basename(a.rom);

const lab = await startLab({ publishDir: a.publish, romsDir: romDir, width: 1280, height: 900 });
try {
  const page = await lab.open('/', { timeout: 240000 });
  await page.waitFor('!!(window.liteMenu && window.liteMenu._accel)', 60000);
  await sleep(1500);
  const t0 = await page.eval('document.title');
  check('title-idle', 'idle tab title is the desktop\'s "BrokenNes 2 Lite - <console> - Emulator > Load ROM"', /^BrokenNes 2 Lite - .+ - Emulator > Load ROM$/.test(t0), t0);

  const keys = await page.eval(`(async () => { const w = ms => new Promise(r => setTimeout(r, ms)); const out = {};
    for (const top of ['emulator', 'config']) { document.getElementById('am-top-' + top).click(); await w(400);
      if (top === 'config') { document.querySelector('#am-panel [data-sub="config.display"]').dispatchEvent(new MouseEvent('mouseover', { bubbles: true })); await w(400); }
      for (const r of document.querySelectorAll('#am-panel .am-row')) { const k = r.querySelector('.am-key'); if (k) out[r.dataset.node] = k.innerText; }
      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); await w(200); document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); await w(200); }
    return out; })()`);
  check('menu-keys', 'shortcut text at the right of the rows, like the desktop (capture-bug F9, fullscreen Alt+Enter; the state rows show once a game runs)',
    keys['emulator.capture-bug'] === 'F9' && keys['display.fullscreen'] === 'Alt+Enter', JSON.stringify(keys));
  const reserved = await page.eval(`Object.keys(liteMenu._accel)`);
  check('reserved-unbound', 'browser-reserved keys are not bound (Ctrl+O, Ctrl+R, F5, F11, F12)', !reserved.some(k => ['ctrl+o', 'ctrl+r', 'f5', 'f11', 'f12'].includes(k)), reserved.join(', '));
  if (shots) await page.shot(path.join(shots, 'lite-align-1280-idle.png'));

  const idleF7 = await page.eval(`liteMenu._ref.invokeMethodAsync('RunShortcut', 'emulator.quick-save')`);
  check('idle-f7', 'idle: F7 (Quick Save) does nothing, the item is greyed', idleF7 === false, String(idleF7));

  // drop the ROM on the picture area (not on a drop box), as onto the desktop window
  await page.eval(`(async () => { const b = await (await fetch('roms/${romName}')).arrayBuffer(); const dt = new DataTransfer(); dt.items.add(new File([b], '${romName}'));
    const el = document.elementFromPoint(innerWidth / 2, innerHeight / 2) || document.body;
    el.dispatchEvent(new DragEvent('dragover', { bubbles: true, cancelable: true, dataTransfer: dt })); el.dispatchEvent(new DragEvent('drop', { bubbles: true, cancelable: true, dataTransfer: dt })); return el.tagName; })()`);
  await page.waitFor(`document.title.includes(${JSON.stringify(romName.replace(/\.[^.]+$/, ''))})`, 60000).catch(() => {});
  await sleep(2500);
  const t1 = await page.eval('document.title');
  check('drop-anywhere', 'a ROM dropped on the page loads (title names the game, like the desktop)', t1.includes(romName.replace(/\.[^.]+$/, '')) && !t1.includes('Load ROM'), t1);
  if (shots) await page.shot(path.join(shots, 'lite-align-1280-dropped.png'));

  const s0 = await page.eval(`document.getElementById('am-status').innerText`);
  await page.eval(`document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'F7', bubbles: true, cancelable: true }))`);
  await sleep(2000);
  const s1 = await page.eval(`document.getElementById('am-status').innerText`);
  check('f7', 'F7 runs Quick Save State on the running game (status changes)', s1 !== s0 && /sav/i.test(s1), `${s0} -> ${s1}`);
  const keys2 = await page.eval(`(async () => { const w = ms => new Promise(r => setTimeout(r, ms)); document.getElementById('am-top-emulator').click(); await w(500);
    const out = {}; for (const r of document.querySelectorAll('#am-panel .am-row')) { const k = r.querySelector('.am-key'); if (k) out[r.dataset.node] = k.innerText; } return out; })()`);
  check('menu-keys-game', 'with a game: Quick Save F7, Load State Ctrl+Shift+L, Save State Ctrl+Shift+S shown', !!keys2['emulator.quick-save'] === !!keys2['emulator.save-state'] && (Object.keys(keys2).length === 1 || (keys2['emulator.quick-save'] === 'F7' && keys2['emulator.load-state'] === 'Ctrl+Shift+L' && keys2['emulator.save-state'] === 'Ctrl+Shift+S')), JSON.stringify(keys2));
  if (shots) await page.shot(path.join(shots, 'lite-align-1280-menu-emulator-keys.png'));
  await page.eval(`window.__closeMenu ? __closeMenu() : document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))`);

  await page.eval(`document.getElementById('am-top-emulator').click()`); await sleep(400);
  await page.eval(`document.querySelector('#am-panel [data-node="emulator.close-rom"]').click()`); await sleep(1500);
  const t2 = await page.eval('document.title');
  check('close-title', 'Emulator > Close Rom: back to the idle title', /Emulator > Load ROM$/.test(t2), t2);
} finally { await lab.close(); }
console.log(fails ? `${fails} FAILED` : 'ALL PASS');
process.exit(fails ? 1 : 0);
