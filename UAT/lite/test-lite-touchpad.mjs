// test-lite-touchpad.mjs - the Lite phone fullscreen (the picture with the touch pad), upright and held sideways, on every console.
//
//   node test-lite-touchpad.mjs --publish <Lite publish dir> --roms <dir with nes/ snes/ wms/ gb/ gbc/ sms/ gg/ md/ sub-folders> [--only nes,snes] [--shots <dir>] [--json out.json]
//
// For every console a ROM (the first file of <roms>/<console>) is opened in a fresh browser page per orientation (390 x 844 and 844 x 390, mobile emulation, touch on),
// fullscreen is entered (nesInterop.toggleFullscreen, the page's own button) and the layout is checked:
//   both      the app menu bar / player bar are not drawn; the whole picture is inside the screen and nothing covers it (hit-tests at its corners and middle reach the canvas)
//   portrait  the idle-background animation is not drawn behind the pad (a calm solid backdrop)
//   landscape Exit Fullscreen, Load State and Save State are on the screen and can be touched (every console); SNES and WideMess have L and R shoulders that can be touched;
//             no pad button lies over the picture
// Every check prints PASS or FAIL. Exit 0 only if all passed. Nothing is written into the repository.
import fs from 'node:fs';
import path from 'node:path';
import { startLab, args } from './litelab.mjs';

const a = args();
if (!a.publish || !a.roms) { console.error('usage: --publish <dir> --roms <dir>'); process.exit(2); }
const CONSOLES = (a.only && a.only !== true ? String(a.only).split(',') : ['nes', 'snes', 'wms', 'gb', 'gbc', 'sms', 'gg', 'md']);
const results = [];
const check = (group, name, ok, detail = '') => { results.push({ group, name, ok: !!ok, detail: String(detail) }); console.log(`${ok ? 'PASS' : 'FAIL'} [${group}] ${name}${detail !== '' ? ' - ' + detail : ''}`); };
const sleep = ms => new Promise(r => setTimeout(r, ms));

// what the page shows in fullscreen, measured in the page
const PROBE = `(() => {
  const vis = el => { if (!el) return null; const cs = getComputedStyle(el); const r = el.getBoundingClientRect();
    if (cs.display === 'none' || cs.visibility === 'hidden' || r.width < 2 || r.height < 2) return null; return { x: r.left, y: r.top, w: r.width, h: r.height }; };
  const W = innerWidth, H = innerHeight;
  const hits = (el, r) => { if (!r) return false; const pts = [[r.x + r.w / 2, r.y + r.h / 2]];
    return pts.every(([x, y]) => x >= 0 && y >= 0 && x < W && y < H && (document.elementFromPoint(x, y) === el || el.contains(document.elementFromPoint(x, y)))); };
  const cv = document.getElementById('nes-canvas'); const c = vis(cv);
  const inside = c && c.x >= -0.5 && c.y >= -0.5 && c.x + c.w <= W + 0.5 && c.y + c.h <= H + 0.5;
  const pts = c ? [[c.x + 3, c.y + 3], [c.x + c.w - 3, c.y + 3], [c.x + 3, c.y + c.h - 3], [c.x + c.w - 3, c.y + c.h - 3], [c.x + c.w / 2, c.y + c.h / 2], [c.x + c.w / 2, c.y + 3]] : [];
  const covered = pts.map(([x, y]) => { const e = document.elementFromPoint(x, y); return e === cv ? null : (e ? e.tagName + '.' + [...e.classList].join('.') + '@' + Math.round(x) + ',' + Math.round(y) : 'none'); }).filter(Boolean);
  const btn = sel => { const el = document.querySelector('#touch-controller ' + sel); const r = vis(el); return { shown: !!r, touchable: hits(el, r), r }; };
  const bar = document.querySelector('.am-bar');
  const bg = document.querySelector('#screen-shell .bn-bg-canvas');
  const padOverPicture = c ? [...document.querySelectorAll('#touch-controller [data-btn], #touch-controller [data-act]')].map(e => [e, vis(e)]).filter(([, r]) => r &&
      r.x < c.x + c.w - 1 && r.x + r.w > c.x + 1 && r.y < c.y + c.h - 1 && r.y + r.h > c.y + 1).map(([e]) => e.dataset.btn || e.dataset.act) : [];
  return { W, H, shell: document.getElementById('screen-shell').className, layout: document.getElementById('touch-controller')?.dataset.layout || '', canvas: c, inside, covered,
    barShown: !!vis(bar), bgShown: !!vis(bg), shellBg: getComputedStyle(document.getElementById('screen-shell')).backgroundColor,
    l: btn('[data-btn=l].shoulder-btn'), r: btn('[data-btn=r].shoulder-btn'), exit: btn('[data-act=exit]'), load: btn('[data-act=load]'), save: btn('[data-act=save]'), padOverPicture };
})()`;

for (const con of CONSOLES) {
  const dir = path.join(a.roms, con);
  const file = fs.existsSync(dir) ? fs.readdirSync(dir).filter(f => !f.startsWith('.') && fs.statSync(path.join(dir, f)).isFile()).sort()[0] : null;
  if (!file) { check(con, 'a ROM for the console', false, 'none in ' + dir); continue; }
  for (const [orient, w, h] of [['portrait', 390, 844], ['landscape', 844, 390]]) {
    const g = `${con} ${orient}`;
    const lab = await startLab({ publishDir: a.publish, romsDir: a.roms, mobile: true });
    try {
      await lab.cdp.send('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: 2, mobile: true });
      const page = await lab.open('/?rom=' + encodeURIComponent(`roms/${con}/${file}`).replace(/%2F/g, '/'));
      await page.waitFor("document.body.innerText.includes('Running')", 180000).catch(() => {});
      await sleep(1500);
      await page.eval('window.nesInterop.toggleFullscreen()');
      await page.waitFor("document.getElementById('screen-shell').classList.contains('mobile-fs-active') && !!document.querySelector('#touch-controller')", 20000).catch(() => {});
      await sleep(1200);
      const p = await page.eval(PROBE);
      if (a.shots && a.shots !== true) { fs.mkdirSync(a.shots, { recursive: true }); await page.shot(path.join(a.shots, `${con}${orient === 'landscape' ? '-land' : ''}.png`)); }
      check(g, 'phone fullscreen is on with the touch pad', /mobile-fs-active/.test(p.shell) && p.layout === con, `${p.shell} layout=${p.layout} (${file})`);
      check(g, 'the menu bar / player bar is not drawn', !p.barShown);
      check(g, 'the whole picture is on the screen', p.inside, JSON.stringify(p.canvas) + ` in ${p.W}x${p.H}`);
      check(g, 'nothing covers the picture (corners, top middle, centre)', p.covered.length === 0, p.covered.join(' '));
      if (orient === 'portrait') {
        check(g, 'calm solid backdrop: the idle animation is not drawn', !p.bgShown, 'shell background ' + p.shellBg);
      } else {
        for (const k of ['exit', 'load', 'save']) check(g, `${k} button shown and touchable`, p[k].shown && p[k].touchable, JSON.stringify(p[k].r));
        if (con === 'snes' || con === 'wms') for (const k of ['l', 'r']) check(g, `${k.toUpperCase()} shoulder shown and touchable`, p[k].shown && p[k].touchable, JSON.stringify(p[k].r));
        check(g, 'no pad button over the picture', p.padOverPicture.length === 0, p.padOverPicture.join(','));
      }
      const errs = page.consoleErrors(); check(g, 'no script errors', errs.length === 0, errs.slice(0, 2).join(' | '));
    } catch (e) { check(g, 'the run', false, e.message); }
    finally { await lab.close(); }
  }
}
const failed = results.filter(r => !r.ok).length;
console.log(`\n${results.length - failed}/${results.length} passed`);
if (a.json && a.json !== true) fs.writeFileSync(a.json, JSON.stringify(results, null, 2));
process.exit(failed ? 1 : 0);
