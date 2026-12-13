// test-lite-menubar.mjs - Lite's menu bar is the desktop's (one shared tree, Windows/NesEmulator/menu/AppMenuModel.Tree.cs) and the idle
// screen is the desktop's (backgrounds + null providers), in the AOT build in a real Edge/Chrome over the DevTools protocol.
//
//   node test-lite-menubar.mjs --publish <AOT publish dir> [--roms <dir>] [--shots <dir>] [--json out.json] [--show]
//
// What it checks:
//   - every top-level menu of the tree is a button in the bar, in the tree's order (the desktop's order and names);
//   - walking every menu and sub-menu, every tree item is on screen: live, or greyed with its tag ("Desktop app" / "Not yet") - never missing
//     (items Lite hides for the same reason the desktop does - wrong console, locked, savestates off - are listed, not failed);
//   - DesktopOnly items are greyed and tagged "Desktop app";
//   - the idle screen: the #bn-bg background canvas is drawn behind the picture, Config > Backgrounds changes it, Config > Null Providers
//     changes what the idle picture shows;
//   - no cartridge at idle: at start-up the bar names no ROM (no test.nes underneath), and Emulator > Close Rom on a running game goes back
//     to the same idle screen (no ROM, the null provider animating), not to a placeholder ROM;
//   - the phone width (400 px): the hamburger opens a drawer with the same menus, a menu opens as a bottom sheet.
// The desktop side of the same check is GET /api/menu (unmatched and missing must be empty): UAT/entrypoints/menu-model-desktop.ps1.
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { startLab, args } from './litelab.mjs';

const a = args();
const results = [];
function check(id, name, ok, detail = '') {
  results.push({ group: 'menubar', id, name, ok: !!ok, detail: String(detail) });
  console.log(`${ok ? 'PASS' : 'FAIL'} [${id}] ${name}${detail !== '' ? ' - ' + detail : ''}`);
  return !!ok;
}
const sleep = ms => new Promise(r => setTimeout(r, ms));
if (!a.publish || !fs.existsSync(a.publish)) { console.log('missing --publish'); process.exit(2); }
const roms = a.roms || fs.mkdtempSync(path.join(os.tmpdir(), 'menubar-roms-'));
const shots = a.shots || null;
if (shots) fs.mkdirSync(shots, { recursive: true });
const shot = async (page, name) => { if (shots) await page.shot(path.join(shots, name)); };

// walks the open menu panel depth first (clicks sub-menus, then Back), returns { id: {greyed, tag, text} } for every [data-node]
const WALK = `window.__walk = async () => {
  const seen = {}, opened = new Set();
  const wait = ms => new Promise(r => setTimeout(r, ms));
  const settle = async () => { await wait(60); for (let i = 0; i < 20 && !document.getElementById('am-panel'); i++) await wait(50); };
  async function here(depth) {
    await settle();
    const nodes = [...document.querySelectorAll('#am-panel [data-node]')];
    const subs = [];
    const panes = [...document.querySelectorAll('#am-panel .am-dd, #am-panel .am-fly')];   // desktop width: only the newest flyout's sub-menus
    const deepest = panes.length ? panes[panes.length - 1] : document.getElementById('am-panel');
    for (const n of nodes) {
      const id = n.dataset.node;
      seen[id] = { greyed: n.classList.contains('am-unavail'), tag: n.querySelector('.am-tag')?.innerText || '', text: (n.querySelector('.am-text') || n).innerText.trim() };
      if (n.classList.contains('am-sub') && !n.disabled && n.closest('.am-dd, .am-fly, .am-panel') === deepest) subs.push(id);
    }
    if (depth > 6) return;
    for (const id of subs) {
      if (opened.has(id)) continue; opened.add(id);   // desktop width: sub-menus are flyouts, the parents stay on screen
      const b = document.querySelector('#am-panel [data-node="' + id + '"]');
      if (!b) continue;
      b.click(); await settle();
      await here(depth + 1);
      document.getElementById('am-back')?.click(); await settle();
    }
  }
  await here(0);
  return seen;
};
window.__openTop = async id => { const b = document.getElementById('am-top-' + id); if (!b) return false; b.click(); for (let i = 0; i < 40 && !document.getElementById('am-panel'); i++) await new Promise(r => setTimeout(r, 50)); return !!document.getElementById('am-panel'); };
window.__closeMenu = () => { (document.querySelector('.am-close') || document.querySelector('.am-backdrop'))?.click(); return true; };
1`;

// the tree's items Lite shows (separators and the inside of dynamic / desktop-only menus are the app's own business)
function expected(model) {
  const out = [];
  const tops = [];
  for (const t of model) {
    tops.push(t.id);
    if (t.kind !== 'Submenu') continue;
    (function walk(n) {
      for (const c of n.children) {
        if (c.kind === 'Separator') continue;
        out.push(c);
        if (c.kind === 'Submenu' && c.avail !== 'DesktopOnly') walk(c);
      }
    })(t);
  }
  return { items: out, tops };
}
// hidden in Lite for the same reasons the desktop hides them (state-dependent), so absence is reported, not failed
const CONDITIONAL = new Set(['emulator.quick-load', 'emulator.quick-save', 'emulator.load-state', 'emulator.save-state', 'console.x86-machine', 'console.widemess',
  'crash.ImagineFix', 'behaviors.clock', 'debugtools.panel']);
// top-level menus Lite shows only in some states (the desktop hides BrokenDev the same way; SHADER needs the shader feature, CPU/PPU/APU a NES core list)
const CONDITIONAL_TOPS = new Set(['brokendev', 'shader', 'cpu', 'ppu', 'apu', 'tools']);

const lab = await startLab({ publishDir: a.publish, romsDir: roms, headless: !a.show, width: 1280, height: 900 });
try {
  const page = await lab.open('/', { timeout: 240000 });
  await page.waitFor('!!(window.liteMenu && window.liteMenu.model)', 60000);
  await page.eval(WALK);
  await sleep(1500);
  const model = await page.eval('window.liteMenu.model');
  const { items, tops } = expected(model);

  // 1. the bar: the tree's top-level menus, in order
  const bar = await page.eval(`[...document.querySelectorAll('#am-tops .am-top')].map(b => ({ id: b.dataset.menu, text: b.innerText.trim() }))`);
  const want = model.filter(t => t.id !== 'volume').map(t => ({ id: t.id, text: t.text }));
  const shown = want.filter(w => bar.some(b => b.id === w.id));
  const order = shown.every((w, i) => bar[i] && bar[i].id === w.id && bar[i].text === w.text);
  check('bar', 'the menu bar has the desktop\'s top-level menus, names and order (BrokenDev only when the dev unlock is on)',
    order && bar.length === shown.length && want.filter(w => !bar.some(b => b.id === w.id)).every(w => CONDITIONAL_TOPS.has(w.id)),
    bar.map(b => b.text).join(' | ') + '; not shown in this state: ' + want.filter(w => !bar.some(b => b.id === w.id)).map(w => w.text).join(', '));
  check('volume', 'Volume is the right-hand button', await page.eval(`!!document.getElementById('am-top-volume')`));
  // 1b. desktop width: ONE bar flush with the top (title strip + status chip folded in), behaving like the Windows menu bar
  const uni = await page.eval(`(() => { const b = document.getElementById('app-menu').getBoundingClientRect(); const vis = s => { const e = document.querySelector(s); return !!e && getComputedStyle(e).display !== 'none'; };
    return { top: Math.round(b.top), left: Math.round(b.left), w: Math.round(b.width), vw: innerWidth, strip: vis('.app-shell > .app-bar'), chip: vis('.app-shell > .status-dock'), brand: vis('#am-brand'), notices: vis('#am-notices'), status: vis('#am-status') }; })()`);
  check('unified', '1280 px: one bar flush with the top edge (app name, menus, status, Notices, Volume); no separate title strip / status chip',
    uni.top === 0 && uni.left === 0 && uni.w >= uni.vw - 20 && !uni.strip && !uni.chip && uni.brand && uni.notices && uni.status, JSON.stringify(uni));
  const beh = await page.eval(`(async () => { const w = ms => new Promise(r => setTimeout(r, ms)); const out = {};
    document.getElementById('am-top-emulator').click(); await w(300);
    document.getElementById('am-top-config').dispatchEvent(new MouseEvent('mouseover', { bubbles: true })); await w(300);
    out.hoverSwitch = document.getElementById('am-panel')?.dataset.menu;
    const sub = document.querySelector('#am-panel [data-sub="config.display"]'); sub.dispatchEvent(new MouseEvent('mouseover', { bubbles: true })); await w(400);
    const f = document.querySelector('#am-panel .am-fly[data-of="config.display"]'), dd = document.querySelector('#am-panel .am-dd');
    out.flyout = !!f && f.getBoundingClientRect().left >= dd.getBoundingClientRect().right - 6; out.noClose = !document.querySelector('#am-panel .am-close, #am-panel .am-back');
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); await w(300); out.escFly = !document.querySelector('#am-panel .am-fly');
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); await w(300); out.escMenu = !document.getElementById('am-panel');
    const k = (key, o) => document.activeElement.dispatchEvent(new KeyboardEvent('keydown', Object.assign({ key, bubbles: true, cancelable: true }, o || {})));
    document.body.focus(); k('F10'); await w(100); out.f10 = document.activeElement.id; k('ArrowRight'); await w(100); out.right = document.activeElement.id;
    k('ArrowDown'); await w(500); out.down = document.getElementById('am-panel')?.dataset.menu + '/' + (document.activeElement.dataset.node || '');
    k('Escape'); await w(300); k('Escape'); await w(100); out.end = !document.getElementById('am-panel');
    return out; })()`);
  check('windows-behaviour', 'click opens, hover switches menus, sub-menus cascade to the side, Esc closes, F10 + arrows drive it',
    beh.hoverSwitch === 'config' && beh.flyout && beh.noClose && beh.escFly && beh.escMenu && beh.f10 === 'am-top-emulator' && beh.right === 'am-top-console' && beh.down.startsWith('console/') && beh.end, JSON.stringify(beh));
  await shot(page, 'lite-1280-idle.png');

  // 2. every item, walked
  const seen = {};
  for (const t of model) {
    if (t.kind !== 'Submenu') continue;
    if (!(await page.eval(`window.__openTop(${JSON.stringify(t.id)})`))) continue;
    Object.assign(seen, await page.eval('window.__walk()'));
    if (t.id === 'emulator') await shot(page, 'lite-1280-menu-emulator.png');
    if (t.id === 'console') await shot(page, 'lite-1280-menu-console.png');
    if (t.id === 'config') await shot(page, 'lite-1280-menu-config.png');
    if (t.id === 'legacy') await shot(page, 'lite-1280-menu-legacy.png');
    if (t.id === 'help') await shot(page, 'lite-1280-menu-help.png');
    await page.eval('window.__closeMenu()');
  }
  const missing = items.filter(n => !seen[n.id] && !CONDITIONAL.has(n.id));
  const hidden = items.filter(n => !seen[n.id] && CONDITIONAL.has(n.id));
  check('items', `every item of the shared tree (${items.length}) is in Lite's menus, live or greyed`, missing.length === 0,
    missing.length ? 'missing: ' + missing.map(n => n.id).join(', ') : `${Object.keys(seen).length} rendered; hidden by state (as on the desktop): ${hidden.map(n => n.id).join(', ') || 'none'}`);
  const desk = items.filter(n => n.avail === 'DesktopOnly' && seen[n.id]);
  const badDesk = desk.filter(n => !seen[n.id].greyed || seen[n.id].tag !== 'Desktop app');
  check('desktop-only', `desktop-only items (${desk.length}) are greyed and tagged "Desktop app", not hidden`, desk.length > 10 && badDesk.length === 0, badDesk.map(n => n.id).join(', '));
  const names = items.filter(n => seen[n.id] && n.kind !== 'Label' && !seen[n.id].text.startsWith(n.text));
  check('names', 'every row shows the desktop\'s text', names.length === 0, names.map(n => `${n.id}: "${seen[n.id].text}" vs "${n.text}"`).join('; '));
  const live = items.filter(n => seen[n.id] && !seen[n.id].greyed).length, notyet = items.filter(n => seen[n.id] && seen[n.id].tag === 'Not yet').map(n => n.id);
  check('counts', 'live / desktop-app / not-yet', true, `${live} live, ${desk.length} desktop app, ${notyet.length} not yet (${notyet.join(', ')})`);

  // 3. the idle screen: the background canvas and the null provider
  const bg0 = await page.eval(`(() => { const c = document.getElementById('bn-bg'); if (!c) return null; const d = c.getContext('2d').getImageData(0, 0, c.width, c.height).data; let s = 0; for (let i = 0; i < d.length; i += 4 * 97) s += d[i] + d[i + 1] + d[i + 2]; return { w: c.width, h: c.height, sum: s, bg: c.dataset.bg, rom: document.querySelector('.am-now')?.innerText || '' }; })()`);
  const now0 = await page.eval(`document.querySelector('.am-now')?.innerText || ''`);
  check('idle-no-rom', 'start-up is idle: no cartridge loaded (the bar names no ROM, no test.nes)', !now0.includes('\u00b7') && !/test\.nes/i.test(now0), now0);
  check('background', 'the default background (Gradient (Default)) is drawn behind the picture', bg0 && bg0.w > 100 && bg0.sum > 0, JSON.stringify(bg0));
  // 3a. Random (the default since 2026-12-12): never TV static; a fresh pick at every start; the picks are measured in WASM
  const dn = m => page.eval(`(async () => { for (let i = 0; i < 200; i++) { try { return await DotNet.invokeMethodAsync('BrokenNesLite', '${m}'); } catch (e) { await new Promise(r => setTimeout(r, 150)); } } return ''; })()`);
  const idleNow = async () => { await sleep(1200); await page.waitFor(`!!document.getElementById('bn-bg')?.dataset.bg`, 20000).catch(() => {}); const [selected, provider] = (await dn('IdleShown')).split('|'); const s = { selected, provider }; const bg = await page.eval(`(() => { const c = document.getElementById('bn-bg'); return { want: c?.dataset.want, shown: c?.dataset.shown, bg: c?.dataset.bg }; })()`); return { ...s, bgWant: bg.want, bgShown: bg.shown || bg.bg }; };
  const r0 = await idleNow();
  check('random-default', 'by default the idle screen is Random: an animated provider, never Static/Void, and a Random background', r0.selected === 'Random' && r0.provider && !/^(Static|Void|TV Static)$/i.test(r0.provider) && r0.bgWant === 'Random' && r0.bgShown && r0.bgShown !== 'Random', JSON.stringify(r0));
  const picks = [r0];
  const idleShots = a['idle-shots'] || null;
  if (idleShots) { fs.mkdirSync(idleShots, { recursive: true }); await page.shot(path.join(idleShots, `lite-1280-random-1-${r0.provider}-${r0.bgShown}.png`.replace(/\s+/g, ''))); }
  for (let i = 0; i < 4; i++) {
    await lab.open('/', { timeout: 240000 }); await page.eval(WALK);
    const r = await idleNow(); picks.push(r);
    if (idleShots && i < 2) await page.shot(path.join(idleShots, `lite-1280-random-${i + 2}-${r.provider}-${r.bgShown}.png`.replace(/\s+/g, '')));
  }
  const provs = new Set(picks.map(p => p.provider)), bgsPicked = new Set(picks.map(p => p.bgShown));
  check('random-restarts', 'Random picks differ across restarts (5 starts)', provs.size >= 2 && bgsPicked.size >= 2 && picks.every(p => !/^(Static|Void)$/i.test(p.provider)), picks.map(p => `${p.provider}/${p.bgShown}`).join(', '));
  {
    await page.eval(`localStorage.setItem('bn_nullprovider', 'Static'); localStorage.removeItem('bn_np_random_mig')`);
    await lab.open('/', { timeout: 240000 }); await page.eval(WALK);
    const m = await idleNow();
    check('static-migrates', 'a stored Static from the old default moves to Random once', m.selected === 'Random' && !/^Static$/i.test(m.provider), JSON.stringify(m));
  }
  if (a.bench) {
    const rows = (await dn('IdleBench')).trim().split('\n').map(l => l.split('\t'));
    const mk = k => rows.filter(r => r[0] === k).map(r => ({ name: r[1], msPerFrame: +r[2], frames: +r[3], inPool: r[4] === '1' }));
    const b = { providers: mk('provider'), backgrounds: mk('background') };
    fs.writeFileSync(a.bench, JSON.stringify(b, null, 2));
    for (const p of b.providers || []) console.log(`  provider ${p.name.padEnd(16)} ${p.msPerFrame.toFixed(3)} ms/frame  ~${Math.min(60, Math.floor(1000 / Math.max(p.msPerFrame, 0.01)))} fps cap  pool=${p.inPool}`);
    for (const p of b.backgrounds || []) console.log(`  background ${p.name.padEnd(24)} ${p.msPerFrame.toFixed(3)} ms/frame  pool=${p.inPool}`);
    check('bench', 'every pooled provider costs under 8 ms a frame in this build (60 fps headroom)', b.providers.length >= 23 && b.providers.filter(p => p.inPool && p.msPerFrame > 8).length === 0, (b.providers || []).filter(p => p.inPool && p.msPerFrame > 8).map(p => `${p.name} ${p.msPerFrame}`).join(', '));
  }
  await page.eval(`window.__openTop('config')`);
  await page.eval(`document.querySelector('#am-panel [data-node="config.backgrounds"]').click()`);
  await sleep(300);
  await shot(page, 'lite-1280-menu-backgrounds.png');
  await page.eval(`document.getElementById('am-bg-StarfieldDrift')?.click()`);
  await sleep(1500);
  const bg1 = await page.eval(`(() => { const c = document.getElementById('bn-bg'); return { bg: c.dataset.bg, want: c.dataset.want }; })()`);
  check('background-pick', 'Config > Backgrounds > StarfieldDrift draws it (the desktop\'s generator, shared code)', bg1.bg === 'StarfieldDrift', JSON.stringify(bg1));
  await page.eval(`document.getElementById('am-back')?.click()`); await sleep(200);
  await page.eval(`document.querySelector('#am-panel [data-node="config.null-providers"]').click()`);
  await sleep(300);
  await shot(page, 'lite-1280-menu-nullproviders.png');
  const npCount = await page.eval(`document.querySelectorAll('#am-panel [id^="am-np-"]').length`);
  check('null-providers', 'Config > Null Providers lists all the desktop\'s providers (25: Random, Static, Void and 22 more)', npCount >= 25, `${npCount} listed`);
  const rect = await page.eval(`(() => { const r = document.getElementById('nes-canvas').getBoundingClientRect(); return { x: Math.round(r.x + 20), y: Math.round(r.y + 40), width: Math.round(r.width - 40), height: Math.round(r.height - 60) }; })()`);
  const picHash = async () => { const b = await page.shot(null, rect); let h = 0; for (let i = 0; i < b.length; i++) h = (Math.imul(h, 31) + b[i]) >>> 0; return `${h}/${b.length}`; };
  await page.eval(`document.getElementById('am-np-Stars')?.click()`);
  await page.eval(`window.__closeMenu()`);
  await sleep(1500);
  const h1 = await picHash(); await sleep(400); const h2 = await picHash();
  check('null-provider-pick', 'Null Providers > Stars animates the idle picture', h1 !== h2, `${h1} -> ${h2}`);
  await shot(page, 'lite-1280-idle-starfield-stars.png');
  {
    await lab.open('/', { timeout: 240000 }); await page.eval(WALK);
    const p = await idleNow();
    check('explicit-persists', 'an explicit pick (Null Providers > Stars, Backgrounds > StarfieldDrift) is remembered across a restart', p.selected === 'Stars' && p.provider === 'Stars' && p.bgWant === 'StarfieldDrift' && p.bgShown === 'StarfieldDrift', JSON.stringify(p));
  }
  await page.eval(`window.__openTop('console')`); await sleep(200);
  await shot(page, 'lite-1280-menu-console.png');
  await page.eval(`window.__closeMenu()`);

  // 3b. Close Rom: a running game goes back to the idle screen, no cartridge
  {
    const gp = await lab.open('/?rom=vrun.nes', { timeout: 240000 });
    await gp.waitFor(`/vrun\\.nes/i.test(document.querySelector('.am-now')?.innerText || '')`, 120000);
    await gp.eval(WALK);
    await sleep(1500);
    const cr = await gp.eval(`(async () => { await window.__openTop('emulator'); const b = document.querySelector('#am-panel [data-node="emulator.close-rom"]'); const was = b ? !b.disabled && !b.classList.contains('am-unavail') : false; b?.click(); await new Promise(r => setTimeout(r, 1500)); return { was, now: document.querySelector('.am-now')?.innerText || '' }; })()`);
    const r2 = await gp.eval(`(() => { const r = document.getElementById('nes-canvas').getBoundingClientRect(); return { x: Math.round(r.x + 20), y: Math.round(r.y + 40), width: Math.round(r.width - 40), height: Math.round(r.height - 60) }; })()`);
    const hh = async () => { const b = await gp.shot(null, r2); let h = 0; for (let i = 0; i < b.length; i++) h = (Math.imul(h, 31) + b[i]) >>> 0; return h; };
    const c1 = await hh(); await sleep(400); const c2 = await hh();
    check('close-rom-idle', 'Emulator > Close Rom on VRUN goes to the idle screen: no ROM named, the null provider animates', cr.was && !cr.now.includes('\u00b7') && c1 !== c2, JSON.stringify({ ...cr, animates: c1 !== c2 }));
    await gp.eval(`window.__openTop('emulator')`); await sleep(300);
    const dis = await gp.eval(`(() => { const b = document.querySelector('#am-panel [data-node="emulator.close-rom"]'); return b ? (b.disabled || b.classList.contains('am-unavail')) : null; })()`);
    check('close-rom-greyed', 'at idle, Close Rom is greyed (nothing to close)', dis === true, String(dis));
    await shot(gp, 'lite-1280-closed-idle.png');
    await gp.close?.();
  }


  // 3c. player layout (2026-12-12): no VRUN promo card, the player controls + status chips sit in the bar, nothing in the bar overflows at
  // 768 / 1024 / 1280 / 1920, the idle background covers the whole window, and VRUN is still found through the Homebrew Library
  {
    const LAYOUT = `(() => {
      const bar = document.getElementById('app-menu'), br = bar.getBoundingClientRect();
      const kids = [...bar.querySelectorAll('.am-brand, .am-top, .am-status, .am-notices, .pb-btn, .pb-info .pb-chip')].filter(e => e.offsetParent !== null && getComputedStyle(e).clip === 'auto');
      const out = kids.filter(e => { const r = e.getBoundingClientRect(); return r.width > 0 && (r.right > innerWidth + 0.5 || r.left < -0.5 || r.bottom > br.bottom + 0.5); }).map(e => e.id || e.className);
      const bg = document.getElementById('bn-bg').getBoundingClientRect();
      return { w: innerWidth, barH: Math.round(br.height), out, scrollW: document.documentElement.scrollWidth,
               banner: !!document.querySelector('.vrun-cta') || /Play VRUN/.test(document.body.innerText),
               inBar: ['pb-play', 'pb-reset', 'pb-ff', 'pb-fs'].every(id => document.getElementById(id)?.closest('#app-menu')),
               oldRow: !!document.querySelector('.quick-controls, .overlay-actions, #screen-shell .badges'),
               bgCover: bg.left <= 0.5 && bg.top <= 0.5 && bg.right >= innerWidth - 0.5 && bg.bottom >= innerHeight - 0.5 };
    })()`;
    const lp = await lab.open('/', { timeout: 240000 });
    await lp.waitFor(`!!document.getElementById('pb-play')`, 60000);
    for (const w of [768, 1024, 1280, 1920]) {
      await lab.cdp.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false });
      await sleep(900);
      const L = await lp.eval(LAYOUT);
      check(`layout-${w}`, `${w} px idle: no promo card, controls in the bar, bar fits (no clipped item, at most two rows), background covers the window`,
        !L.banner && L.inBar && !L.oldRow && L.out.length === 0 && L.barH <= 64 && L.scrollW <= w && L.bgCover, JSON.stringify(L));
      await shot(lp, `layout-idle-${w}.png`);
    }
    await lab.cdp.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    await sleep(600);
    // no game loaded: the idle picture runs, but the bar shows the stopped look and greys play / reset / fast-forward (2026-12-13)
    const idleBar = await lp.eval(`(() => { const b = id => document.getElementById(id); return { idle: b('screen-shell').classList.contains('is-idle'), play: b('pb-play').title,
      dis: ['pb-play', 'pb-reset', 'pb-ff'].map(id => b(id).disabled), fsOk: !b('pb-fs').disabled, running: document.body.innerText.includes('State: Running') }; })()`);
    check('idle-controls', 'no game: play shows Start (not Pause), play / reset / fast-forward are greyed, fullscreen stays usable, state is not Running',
      idleBar.idle && idleBar.play === 'Start' && idleBar.dis.every(Boolean) && idleBar.fsOk && !idleBar.running, JSON.stringify(idleBar));
    // the library is the way to VRUN: Webmodules > Homebrew Library, the VRUN series, the NES build
    await lp.eval(WALK);
    await lp.eval(`(async () => { await window.__openTop('webmodules'); document.getElementById('am-wm-homebrew')?.click(); })()`); await sleep(800);
    const lib = await lp.eval(`(() => { const d = document.getElementById('rom-manager-panel'); return { open: !!d?.open, vrun: !!document.querySelector('[aria-label="Open the VRUN series"], .hb-plat[data-build="vrun-ctw-nes"]') }; })()`);
    check('library-reachable', 'Webmodules > Homebrew Library opens the library, and VRUN is in it', lib.open && lib.vrun, JSON.stringify(lib));
    await lp.eval(`document.querySelector('[aria-label="Open the VRUN series"]')?.click()`); await sleep(400);
    await lp.eval(`document.querySelector('.hb-plat[data-build="vrun-ctw-nes"]')?.click()`);
    await lp.waitFor(`/vrun\\.nes/i.test(document.getElementById('pb-info')?.innerText || '') && document.body.innerText.includes('State: Running')`, 120000).catch(() => {});
    await sleep(2500);
    const g = await lp.eval(`(() => { const s = document.getElementById('screen-shell'); return { idle: s.classList.contains('is-idle'), info: document.getElementById('pb-info').innerText.replace(/\\s+/g, ' '), play: document.getElementById('pb-play').title }; })()`);
    check('library-play', 'VRUN from the library plays: the bar names it, the play button turned to Pause, the page left the idle look', !g.idle && /vrun\.nes/i.test(g.info) && g.play === 'Pause', JSON.stringify(g));
    await lp.eval(`window.scrollTo(0, 0)`); await sleep(300);
    await shot(lp, 'layout-game-1280.png');
    await lp.eval(`document.getElementById('pb-play').click()`); await sleep(600);
    const paused = await lp.eval(`document.getElementById('pb-play').title + '|' + (document.body.innerText.includes('State: Paused'))`);
    check('play-toggle', 'the play button toggles to Pause and back (one button)', paused === 'Start|true', paused);
    await lp.eval(`document.getElementById('pb-play').click()`);
    await lab.cdp.send('Emulation.setDeviceMetricsOverride', { width: 400, height: 860, deviceScaleFactor: 2, mobile: true });
    await sleep(900);
    const ph = await lp.eval(`(() => { const ids = ['pb-play', 'pb-reset', 'pb-ff', 'pb-fs']; const rs = ids.map(id => document.getElementById(id).getBoundingClientRect()); const br = document.getElementById('app-menu').getBoundingClientRect();
      return { visible: rs.every(r => r.width >= 30 && r.right <= innerWidth && r.top >= br.top - 1 && r.bottom <= br.bottom + 1), barH: Math.round(br.height), scrollW: document.documentElement.scrollWidth }; })()`);
    check('phone-controls', '400 px: play / reset / fast-forward / fullscreen sit in the phone top strip, touch sized, no overflow', ph.visible && ph.scrollW <= 400, JSON.stringify(ph));
    await shot(lp, 'layout-phone-400.png');
    await lab.cdp.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    await lp.close?.();
  }

  // 4. phone width: the hamburger drawer and a bottom sheet
  await lab.cdp.send('Emulation.setDeviceMetricsOverride', { width: 400, height: 860, deviceScaleFactor: 2, mobile: true });
  await sleep(800);
  await page.eval(`document.getElementById('am-burger').click()`); await sleep(400);
  const drawer = await page.eval(`(() => { const t = document.getElementById('am-tops'); const s = getComputedStyle(t); return { shown: s.display !== 'none' && t.classList.contains('am-drawer-open'), menus: [...t.querySelectorAll('.am-top')].map(b => b.innerText.trim()) }; })()`);
  check('phone-drawer', '400 px: the hamburger opens a drawer with the same menus', drawer.shown && drawer.menus.length === bar.length, drawer.menus.join(' | '));
  await shot(page, 'lite-400-drawer.png');
  await page.eval(`document.getElementById('am-top-emulator').click()`); await sleep(400);
  const sheet = await page.eval(`(() => { const p = document.getElementById('am-panel'); if (!p) return null; const r = p.getBoundingClientRect(); return { bottom: Math.round(r.bottom), h: innerHeight, w: Math.round(r.width) }; })()`);
  check('phone-sheet', '400 px: a menu opens as a bottom sheet', sheet && Math.abs(sheet.bottom - sheet.h) < 3 && sheet.w >= 390, JSON.stringify(sheet));
  await shot(page, 'lite-400-sheet-emulator.png');
  await page.eval(`document.querySelector('#am-panel [data-node="emulator.debug-windows"]')?.click()`); await sleep(300);
  await shot(page, 'lite-400-sheet-debugwindows.png');
  await page.eval(`window.__closeMenu()`);
  await page.eval(`window.__openTop('config')`); await sleep(300);
  await shot(page, 'lite-400-sheet-config.png');
} finally {
  await lab.close();
}
const fails = results.filter(r => !r.ok).length;
console.log(`\n${results.length - fails} pass, ${fails} fail`);
if (a.json) fs.writeFileSync(a.json, JSON.stringify(results, null, 2));
process.exit(fails ? 1 : 0);
