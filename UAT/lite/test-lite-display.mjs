// test-lite-display.mjs - Lite's Config > Display and Config > Background Effects switches behave like the desktop's
// (Windows/MainForm/MainForm.Display.cs + Windows/Rendering/NesDirectXRenderer.cs), in a real headless Edge/Chrome over the DevTools protocol.
//
//   node test-lite-display.mjs --publish <Lite publish dir> --roms <dir with an .nes and a .gb> [--nes name.nes] [--gb name.gb] [--shots <dir>] [--json out.json]
//
// Checks: the five rows (Force Pixel Perfect, Force Native Aspect Ratio, Hide Menu Bar in Full Screen, Render Scanlines, Render Viewport Shadow) are live,
// not "Not yet"; they start at the desktop's defaults (off, off, on, on, on); each click flips the tick, the stored setting and what is drawn:
// pixel perfect = the canvas is a whole-number multiple of the picture; native aspect = 8:7 for a 256x240 NES picture and the Game Boy's own 10:9 kept;
// scanlines / shadow = the overlay and the box shadow; the settings survive a reload. Exit 0 only if every check passed.
import fs from 'node:fs';
import path from 'node:path';
import { startLab, args } from './litelab.mjs';

const a = args();
const results = [];
function check(id, name, ok, detail = '') {
  results.push({ id, name, ok: !!ok, detail: String(detail) });
  console.log(`${ok ? 'PASS' : 'FAIL'} [${id}] ${name}${detail !== '' ? ' - ' + detail : ''}`);
  return !!ok;
}
const sleep = ms => new Promise(r => setTimeout(r, ms));
if (!a.publish || !fs.existsSync(a.publish) || !a.roms) { console.log('missing --publish / --roms'); process.exit(2); }
const shots = a.shots || null;
if (shots) fs.mkdirSync(shots, { recursive: true });
const pick = ext => (a[ext.slice(1)] && a[ext.slice(1)] !== true) ? a[ext.slice(1)] : fs.readdirSync(a.roms).find(f => f.toLowerCase().endsWith(ext));
const nes = pick('.nes'), gb = pick('.gb');

const ROWS = { 'display.pixel-perfect': 'pixelPerfect', 'display.native-aspect': 'nativeAspect', 'display.hide-menu-fs': 'hideMenuFs', 'bgfx.scanlines': 'scanlines', 'bgfx.shadow': 'shadow' };
const PARENT = { 'display.pixel-perfect': 'config.display', 'display.native-aspect': 'config.display', 'display.hide-menu-fs': 'config.display', 'bgfx.scanlines': 'config.bg-effects', 'bgfx.shadow': 'config.bg-effects' };
const DEFAULTS = { pixelPerfect: false, nativeAspect: false, hideMenuFs: true, scanlines: true, shadow: true };

const HELP = `window.__w = ms => new Promise(r => setTimeout(r, ms));
window.__row = async (node) => {
  const parent = ${JSON.stringify(PARENT)}[node];
  if (!document.getElementById('am-panel')) { document.getElementById('am-top-config').click(); for (let i = 0; i < 40 && !document.getElementById('am-panel'); i++) await __w(50); }
  let r = document.querySelector('#am-panel [data-node="' + node + '"]');
  if (!r) { const s = document.querySelector('#am-panel [data-sub="' + parent + '"]'); if (s) { s.click(); for (let i = 0; i < 40 && !document.querySelector('#am-panel [data-node="' + node + '"]'); i++) await __w(50); } r = document.querySelector('#am-panel [data-node="' + node + '"]'); }
  return r;
};
window.__info = async (node) => { const r = await __row(node); if (!r) return null; return { live: !r.classList.contains('am-unavail') && !r.disabled, tag: r.querySelector('.am-tag')?.innerText || '', checked: r.getAttribute('aria-checked') }; };
window.__click = async (node) => { const r = await __row(node); if (!r) return false; r.click(); await __w(250); return true; };
window.__close = async () => { if (document.getElementById('am-panel')) { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); await __w(150); } if (document.getElementById('am-panel')) document.getElementById('am-top-config').click(); await __w(150); return !document.getElementById('am-panel'); };
window.__canvas = () => { const c = document.getElementById('nes-canvas'); const b = c.getBoundingClientRect(); const cs = getComputedStyle(c); return { w: b.width, h: b.height, fit: cs.objectFit, shadow: cs.boxShadow, aw: window.nesInterop._frameAW, fh: window.nesInterop._frameH, cls: document.documentElement.className, scan: getComputedStyle(document.querySelector('.bn-bg-scan')).display }; };
1`;

const lab = await startLab({ publishDir: a.publish, romsDir: a.roms, width: 1280, height: 900 });
let page;
try {
  page = await lab.open('/');
  await page.eval(HELP);
  await sleep(1500);
  // ---- rows live, defaults
  for (const [node, key] of Object.entries(ROWS)) {
    const i = await page.eval(`__info(${JSON.stringify(node)})`);
    check('live', `${node} is a live row (no "Not yet")`, i && i.live && i.tag === '', JSON.stringify(i));
    check('default', `${node} starts ${DEFAULTS[key] ? 'ticked' : 'unticked'} (desktop default)`, i && i.checked === String(DEFAULTS[key]), i && i.checked);
    await page.eval('__close()');
  }
  const idle = await page.eval('__canvas()');
  check('default', 'scanlines overlay and viewport shadow on at start (desktop defaults)', idle.scan === 'block' && /rgba\(0, 0, 0/.test(idle.shadow), `scan ${idle.scan}, shadow ${idle.shadow}`);
  if (shots) await page.shot(path.join(shots, '01-idle-defaults.png'));

  // ---- a NES game
  if (nes) {
    await page.eval(`(async()=>{ location.href='/?rom=roms/' + encodeURIComponent(${JSON.stringify(nes)}); })()`);
    await sleep(500);
    await page.waitFor("!!window.nesInterop && !!window.nesInterop._dotNetRef && window.nesInterop._frameAW > 0", 180000);
    await page.eval(HELP); await sleep(2500);
    let c = await page.eval('__canvas()');
    check('nes', `${nes} draws at ${c.aw}x${c.fh}`, c.aw === 256 && c.fh === 240, JSON.stringify({ w: c.w, h: c.h }));
    if (shots) await page.shot(path.join(shots, '02-nes-defaults.png'));

    await page.eval('__click("display.native-aspect")'); await page.eval('__close()'); await sleep(300);
    c = await page.eval('__canvas()');
    check('aspect', 'Force Native Aspect Ratio: the NES picture is 8:7', Math.abs(c.w / c.h - 8 / 7) < 0.01 && c.fit === 'fill', `${c.w.toFixed(1)}x${c.h.toFixed(1)} = ${(c.w / c.h).toFixed(4)}, fit ${c.fit}`);
    check('aspect', 'stored on', (await page.eval('liteMenu.display().nativeAspect')) === true);
    if (shots) await page.shot(path.join(shots, '03-nes-native-aspect.png'));
    await page.eval('__click("display.native-aspect")'); await page.eval('__close()'); await sleep(300);
    c = await page.eval('__canvas()');
    check('aspect', 'off again: back to 256:240', Math.abs(c.w / c.h - 256 / 240) < 0.01, (c.w / c.h).toFixed(4));

    await page.eval('__click("display.pixel-perfect")'); await page.eval('__close()'); await sleep(300);
    c = await page.eval('__canvas()');
    const sx = c.w / 256, sy = c.h / 240;
    check('pixel', 'Force Pixel Perfect: the canvas is a whole-number multiple of 256x240', Number.isInteger(Math.round(sx * 1000) / 1000) && Math.abs(sx - sy) < 1e-6 && sx >= 1, `${c.w}x${c.h} (${sx}x)`);
    if (shots) await page.shot(path.join(shots, '04-nes-pixel-perfect.png'));
    await page.eval('window.resizeBy && 0');
    await page.eval('__click("display.pixel-perfect")'); await page.eval('__close()'); await sleep(300);

    await page.eval('__click("bgfx.scanlines")'); await page.eval('__close()');
    await page.eval('__click("bgfx.shadow")'); await page.eval('__close()'); await sleep(300);
    c = await page.eval('__canvas()');
    check('bgfx', 'Render Scanlines off: no overlay', c.scan === 'none', c.scan);
    check('bgfx', 'Render Viewport Shadow off: no shadow', c.shadow === 'none', c.shadow);
    if (shots) await page.shot(path.join(shots, '05-nes-no-scanlines-no-shadow.png'));

    await page.eval('__click("display.hide-menu-fs")'); await page.eval('__close()');
    check('fsmenu', 'Hide Menu Bar in Full Screen off: stored', (await page.eval('liteMenu.display().hideMenuFs')) === false);
    // the full-screen layout with the menu kept (the Fullscreen API itself needs a user gesture; the layout classes are what Lite applies)
    await page.eval(`(async()=>{ window.nesInterop.toggleFullscreen(); await __w(400); return 1; })()`);
    const fs1 = await page.eval(`(()=>{ const bar = document.getElementById('app-menu').getBoundingClientRect(); const sh = document.getElementById('screen-shell').getBoundingClientRect(); return { cls: document.documentElement.classList.contains('lite-fs-menu'), barH: bar.height, barTop: bar.top, shellTop: sh.top, barVis: getComputedStyle(document.getElementById('app-menu')).display }; })()`);
    check('fsmenu', 'full screen with the menu kept: the bar is at the top, the picture starts below it', fs1.cls && fs1.barTop === 0 && Math.abs(fs1.shellTop - fs1.barH) < 2 && fs1.barVis !== 'none', JSON.stringify(fs1));
    if (shots) await page.shot(path.join(shots, '06-fullscreen-menu-kept.png'));
    await page.eval(`(async()=>{ window.nesInterop.toggleFullscreen(); await __w(300); return 1; })()`);
    await page.eval('__click("display.hide-menu-fs")'); await page.eval('__close()');
    await page.eval(`(async()=>{ window.nesInterop.toggleFullscreen(); await __w(400); return 1; })()`);
    const fs2 = await page.eval(`(()=>({ cls: document.documentElement.classList.contains('lite-fs-menu'), shellTop: document.getElementById('screen-shell').getBoundingClientRect().top }))()`);
    check('fsmenu', 'Hide Menu Bar on (default): full screen covers the bar (shell at the top)', !fs2.cls && fs2.shellTop === 0, JSON.stringify(fs2));
    if (shots) await page.shot(path.join(shots, '07-fullscreen-menu-hidden.png'));
    await page.eval(`(async()=>{ window.nesInterop.toggleFullscreen(); await __w(300); return 1; })()`);

    // persistence: pixel perfect on, scanlines still off after a reload
    await page.eval('__click("display.pixel-perfect")'); await page.eval('__close()');
    page = await lab.open('/'); await page.eval(HELP); await sleep(1500);
    const pp = await page.eval('__info("display.pixel-perfect")'); await page.eval('__close()');
    const sc = await page.eval('__info("bgfx.scanlines")'); await page.eval('__close()');
    check('persist', 'after a reload: pixel perfect still ticked, scanlines still unticked', pp.checked === 'true' && sc.checked === 'false', `${pp.checked} ${sc.checked}`);
    await page.eval('__click("display.pixel-perfect")'); await page.eval('__close()');
    await page.eval('__click("bgfx.scanlines")'); await page.eval('__close()');
    await page.eval('__click("bgfx.shadow")'); await page.eval('__close()');
  } else check('nes', 'an .nes in --roms', false, 'none found');

  // ---- a Game Boy game keeps 10:9 with native aspect on
  if (gb) {
    await page.eval(`(async()=>{ location.href='/?rom=roms/' + encodeURIComponent(${JSON.stringify(gb)}); })()`);
    await sleep(500);
    await page.waitFor("!!window.nesInterop && !!window.nesInterop._dotNetRef && window.nesInterop._frameAW === 160", 180000);
    await page.eval(HELP); await sleep(2000);
    await page.eval('__click("display.native-aspect")'); await page.eval('__close()'); await sleep(300);
    const c = await page.eval('__canvas()');
    check('aspect', 'Game Boy with native aspect on keeps its own 10:9', Math.abs(c.w / c.h - 160 / 144) < 0.01, (c.w / c.h).toFixed(4));
    if (shots) await page.shot(path.join(shots, '08-gb-native-aspect-kept.png'));
    await page.eval('__click("display.native-aspect")'); await page.eval('__close()');
  }
} catch (e) {
  check('run', 'the run finished', false, e && e.stack || e);
} finally {
  await lab.close();
}
if (a.json) fs.writeFileSync(a.json, JSON.stringify(results, null, 2));
const bad = results.filter(r => !r.ok).length;
console.log(`${results.length - bad}/${results.length} passed`);
process.exit(bad ? 1 : 0);
