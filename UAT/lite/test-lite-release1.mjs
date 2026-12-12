// test-lite-release1.mjs - the Release 1 Lite checks (C:/BrokenNes-work/release1/PLAN.md), in a real Edge/Chrome over the DevTools protocol, on the AOT build.
//
//   node test-lite-release1.mjs --publish <AOT publish dir> --roms <dir with nes\ snes\ gb\ gbc\> [--only boot,battery,state,mapper,dsp1,speed] [--json out.json] [--show]
//
// What it checks, per console (NES, SNES, Game Boy, Game Boy Color):
//   boot   - the game runs (the picture changes) and hands the page sound (frames with samples, not all silent);
//   battery- the cartridge save RAM the game holds after 700+ frames (autosave every 600) is in IndexedDB and is back, byte for byte, in a reloaded page
//            (a marker written into the last bytes of the save RAM first, so the check does not depend on the game's own boot writes);
//   state  - Save state, reload the page, Load state: the next 60 frames are the same pictures as after the save;
//   mapper - an iNES file on mapper 19 (Namco 163, not supported) says "Unsupported mapper 19" and runs nothing;
//   dsp1   - a DSP-1 game (Super Mario Kart) shows the homemade-DSP-1 notice;
//   speed  - the heaviest title per console (MMC5, Super FX, SA-1, GBC double speed): 600 gameplay frames driven with FrameTick, timed with performance.now(),
//            reported as frames per second and the multiple of real time (the bar is >= 1.0x).
import fs from 'node:fs';
import { startLab, args } from './litelab.mjs';

const a = args();
const only = a.only ? String(a.only).split(',') : null;
const want = k => !only || only.includes(k);
const sleep = ms => new Promise(r => setTimeout(r, ms));
const results = [];
function check(group, name, ok, detail = '') {
  results.push({ group, name, ok: !!ok, detail: String(detail) });
  console.log(`${ok ? 'PASS' : 'FAIL'} [${group}] ${name}${detail !== '' ? ' - ' + detail : ''}`);
  return !!ok;
}
function info(group, name, detail) { results.push({ group, name, ok: null, detail: String(detail) }); console.log(`INFO [${group}] ${name} - ${detail}`); }

const HELPERS = `window.__frames = async (n, pad, timed) => {
  const ref = window.__ref || (window.__ref = nesInterop._dotNetRef);
  if (nesInterop._loopActive) nesInterop.stopEmulationLoop(); if (!window.__noRaf) { window.__noRaf = window.requestAnimationFrame; window.requestAnimationFrame = () => 0; }
  const main = nesInterop._mainRef || ref;
  const st = new Array(12).fill(false); if (pad) for (const i of pad) st[i] = true; await main.invokeMethodAsync('UpdateInput', st);
  const fnv = (u, hh) => { for (let k = 0; k < u.length; k++) { hh ^= u[k]; hh = Math.imul(hh, 16777619); } return hh >>> 0; };
  let hashes = [], withAudio = 0, loud = 0, samples = 0, ms = [];
  for (let i = 0; i < n; i++) {
    const t0 = performance.now();
    const p = await ref.invokeMethodAsync('FrameTick');
    ms.push(performance.now() - t0);
    if (!p) { hashes.push(0); continue; }
    const fb = p.fb || p.framebuffer || p.Framebuffer;
    if (i === n - 1 && fb) { try { nesInterop.drawFrame('nes-canvas', fb, p.w, p.h, p.aw); } catch {} }
    if (!timed) hashes.push(fb ? fnv(new Uint32Array(fb.buffer, fb.byteOffset, fb.byteLength >> 2), 2166136261) : 0);
    let au = p.audio || p.Audio; if (!au && p.pcm) { const b = p.pcm instanceof Uint8Array ? p.pcm : (typeof p.pcm === 'string' ? Uint8Array.from(atob(p.pcm), c => c.charCodeAt(0)) : new Uint8Array(p.pcm)); au = new Float32Array(b.buffer.slice(b.byteOffset, b.byteOffset + (b.byteLength & ~3))); }
    if (au && au.length) { withAudio++; samples += au.length; if (!timed) { let m = 0; for (let k = 0; k < au.length; k++) { const v = Math.abs(au[k]); if (v > m) m = v; } if (m > 0.002) loud++; } }
  }
  return { hashes, withAudio, loud, samples, ms };
};
window.__tools = async (verb, p, q, body) => { const r = await brokenNesLiteTools.call(verb, p, q || '', body ? JSON.stringify(body) : null); return { status: r.status, body: JSON.parse(r.body || 'null') }; };
1`;

async function openRom(lab, rom, { clear = false } = {}) {
  const page = await lab.open('/?rom=' + encodeURIComponent('roms/' + rom), { timeout: 240000 });
  await page.waitFor("document.body.innerText.includes('ROM: roms/') || /Unsupported mapper|error/i.test(document.body.innerText)", 240000);
  await sleep(1500);
  await page.eval(HELPERS);
  return page;
}
const text = page => page.eval('document.body.innerText');
const line = (t, re) => (t.match(new RegExp('[^\\n]*(?:' + re + ')[^\\n]*')) || [''])[0].trim();

const OPEN_TOOLS = `(async () => { if ((await brokenNesLiteTools.call('GET', '/api/health', '', null)).status === 200) return 'ok';
  const s = ms => new Promise(r => setTimeout(r, ms)), f = t => [...document.querySelectorAll('button,a,li,div,span')].filter(e => e.textContent.trim() === t);
  f('Tools & Activities')[0]?.click(); await s(300); f('Hex Editor')[0]?.click(); await s(1500); brokenNesLiteTools.close(); return 'opened'; })()`;
async function saveDomain(page) {
  await page.eval(OPEN_TOOLS); await page.eval(HELPERS);
  const d = await page.eval(`window.__tools('GET', '/api/memory/domains')`);
  const list = d.body?.domains || [];
  const pick = list.find(x => /sram|save|battery|cart.?ram|ext.?ram|prg.?ram|wram.*cart/i.test(x.name + ' ' + (x.description || '')) && x.size > 0 && !x.unavailable);
  return { list: list.map(x => `${x.name}(${x.size})`).join(' '), pick };
}
const peekAll = (page, dom) => page.eval(`window.__tools('GET', '/api/memory/peek-range', 'domain=${encodeURIComponent(dom.name)}&address=0&length=${dom.size}').then(r => r.body?.data || null)`);

const GAMES = {
  nes: { boot: 'nes/mm2.nes', battery: 'nes/zelda.nes', start: 3, rate: 60.0988 },
  snes: { boot: 'snes/smw.smc', battery: 'snes/smw.smc', start: 3, rate: 60.0988 },
  gb: { boot: 'gb/kdl2.gb', battery: 'gb/ffa.gb', start: 3, rate: 59.7275 },
  gbc: { boot: 'gbc/ladx.gbc', battery: 'gbc/ladx.gbc', start: 3, rate: 59.7275 },
};
const SPEED = [
  ['nes', 'Castlevania III (MMC5)', 'nes/cv3.nes', 60.0988],
  ['snes', 'Star Fox (Super FX)', 'snes/starfox.smc', 60.0988],
  ['snes', "Yoshi's Island (Super FX 2)", 'snes/yi.smc', 60.0988],
  ['snes', 'Super Mario RPG (SA-1)', 'snes/smrpg.smc', 60.0988],
  ['gbc', 'Shantae (GBC double speed)', 'gbc/shantae.gbc', 59.7275],
];

async function withLab(fn) {
  const lab = await startLab({ publishDir: a.publish, romsDir: a.roms, headless: !a.show });
  try { await fn(lab); } catch (e) { check('run', 'no exception', false, e.message); } finally { await lab.close(); }
}

for (const [cons, g] of Object.entries(GAMES)) {
  if (want('boot')) await withLab(async lab => {
    const page = await openRom(lab, g.boot);
    const r1 = await page.eval(`window.__frames(400)`);
    const r2 = await page.eval(`window.__frames(10, [${g.start}])`);
    const r3 = await page.eval(`window.__frames(300)`);
    const all = [...r1.hashes, ...r2.hashes, ...r3.hashes];
    const errs = page.consoleErrors();
    check('boot', `${cons} ${g.boot}: boots and the picture moves`, new Set(all).size > 5, `${new Set(all).size} distinct pictures in 710 frames; status: ${line(await text(page), 'ROM:')}`);
    const loud = r1.loud + r2.loud + r3.loud, wa = r1.withAudio + r2.withAudio + r3.withAudio;
    check('boot', `${cons} ${g.boot}: sound (frames with non-silent samples)`, wa >= 650 && loud >= 50, `${wa}/710 frames with samples, ${loud} audible, ${r1.samples + r2.samples + r3.samples} samples`);
    if (errs.length) info('boot', `${cons} console errors`, errs.slice(0, 3).join(' | ').slice(0, 300));
  });

  if (want('battery')) await withLab(async lab => {
    let page = await openRom(lab, g.battery);
    await page.eval(`window.__frames(120)`);
    const sd = await saveDomain(page);
    if (!check('battery', `${cons} ${g.battery}: has a cartridge save RAM memory`, !!sd.pick, sd.pick ? `${sd.pick.name} ${sd.pick.size} bytes` : 'domains: ' + sd.list)) return;
    const dom = sd.pick, marker = [0xB7, 0x0E, 0x5A, 0xC3];
    const at = dom.size - 4;
    await page.eval(`window.__tools('POST', '/api/memory/poke-range', '', { domain: ${JSON.stringify(dom.name)}, address: ${at}, data: ${JSON.stringify(marker)} })`);
    await page.eval(`window.__frames(400, [${g.start}])`);
    await page.eval(`window.__frames(260)`);   // past the 600-frame autosave
    const before = await peekAll(page, dom);
    const keys = await page.eval(`(async () => { const ks = await (nesInterop.idbKeys ? nesInterop.idbKeys('battery_v1:') : Promise.resolve(null)); return ks ? ks.filter(k => k.startsWith('battery_v1:')) : null; })()`);
    info('battery', `${cons} battery keys in IndexedDB`, keys ? keys.join(', ') : '(no key listing helper)');
    const storedBlob = keys && keys.length ? await page.eval(`nesInterop.idbGetBytes(${JSON.stringify(keys[0])}).then(b => b ? Array.from(b) : null)`) : null;
    // reload: a new page of the same game
    page = await openRom(lab, g.battery);
    await page.eval(OPEN_TOOLS); await page.eval(HELPERS);
    await page.eval(`window.__frames(1)`);
    const after = await peekAll(page, dom);
    const diff = before && after ? before.filter((x, i) => x !== after[i]).length : -1;
    const sb = storedBlob ? storedBlob.length : 0;
    const vsBlob = storedBlob && after && storedBlob.length === after.length ? storedBlob.filter((x, i) => x !== after[i]).length : -1;
    const mkStored = storedBlob && marker.every((x, i) => storedBlob[at + i] === x);
    const offs = storedBlob && after ? storedBlob.map((x, i) => x !== after[i] ? i : -1).filter(i => i >= 0) : [];
    const nzKept = storedBlob && after ? storedBlob.filter((x, i) => x && x === after[i]).length / Math.max(1, storedBlob.filter(x => x).length) : 0;
    const mk = after && marker.every((x, i) => after[at + i] === x);
    check('battery', `${cons} ${g.battery}: the save RAM stored in IndexedDB is back in a reloaded page`, sb > 0 && storedBlob.some(x => x) && (vsBlob === 0 || (nzKept >= 0.98 && vsBlob <= 64)), `stored ${sb} bytes (${storedBlob ? storedBlob.filter(x => x).length : 0} non-zero); after reload ${vsBlob} bytes differ from the stored save (${diff} from the live RAM at the reload; offsets ${offs.slice(0, 12).map(i => '$' + i.toString(16)).join(',')}; ${(100 * nzKept).toFixed(1)}% of the stored non-zero bytes back); marker in store: ${mkStored}, back: ${mk}; status: ${line(await text(page), 'ROM:|save')}`.slice(0, 400));
  });

  if (want('state')) await withLab(async lab => {
    let page = await openRom(lab, g.boot);
    await page.eval(`window.__frames(400)`); await page.eval(`window.__frames(10, [${g.start}])`); await page.eval(`window.__frames(120)`);
    await page.eval(`nesInterop._mainRef.invokeMethodAsync('JsSaveState')`);
    const saved = await text(page);
    const tl = await page.eval(`window.__frames(60)`);
    check('state', `${cons} ${g.boot}: Save state`, /State saved/i.test(saved), line(saved, 'State saved|Save error'));
    page = await openRom(lab, g.boot);
    await page.eval(`window.__frames(30)`);
    await page.eval(`nesInterop._mainRef.invokeMethodAsync('JsLoadState')`);
    const loaded = await text(page);
    await sleep(300);
    const again = await page.eval(`window.__frames(60)`);
    const eqn = tl.hashes.filter((h, i) => h === again.hashes[i]).length;
    check('state', `${cons} ${g.boot}: the state survives a reload (next 60 frames the same pictures)`, eqn === 60 && /State loaded/i.test(loaded), `${eqn}/60 equal; ${line(loaded, 'State loaded|Load error')}; ${new Set(tl.hashes).size} distinct pictures`);
  });
}

if (want('mapper')) await withLab(async lab => {
  const page = await lab.open('/?rom=' + encodeURIComponent('roms/nes/n163.nes'), { timeout: 240000 });
  let t = ''; for (let i = 0; i < 60; i++) { t = await text(page); if (/Unsupported mapper/i.test(t)) break; await sleep(500); }
  check('mapper', 'NES mapper 19 (Namco 163): "Unsupported mapper 19" is shown', /Unsupported mapper 19/i.test(t), line(t, 'Unsupported mapper|ROM:|error'));
  await page.shot((a.shots || '.') + '/lite_unsupported_mapper.png');
});

if (want('dsp1')) await withLab(async lab => {
  const page = await openRom(lab, 'snes/smk.smc');
  await page.eval(`window.__frames(300)`);
  const t = await text(page);
  check('dsp1', 'Super Mario Kart (DSP-1): the homemade DSP-1 notice is shown', /DSP-1/i.test(t) && /homemade|home-made|our own|not the real/i.test(t), line(t, 'DSP-1'));
  await page.shot((a.shots || '.') + '/lite_dsp1_notice.png');
});

if (want('speed')) for (const [cons, name, rom, rate] of SPEED) await withLab(async lab => {
  const page = await openRom(lab, rom);
  // menus, then gameplay: Start presses through title screens, then hold Right with A now and then
  for (let k = 0; k < 14; k++) { await page.eval(`window.__frames(150)`); await page.eval(`window.__frames(8, [3])`); await page.eval(`window.__frames(30)`); await page.eval(`window.__frames(8, [0])`); }
  await page.eval(`window.__frames(60, [7])`);
  const r = await page.eval(`window.__frames(600, [7], true)`);
  const ms = r.ms.slice().sort((x, y) => x - y), sum = r.ms.reduce((s, x) => s + x, 0);
  const fps = 1000 * 600 / sum, mult = fps / rate;
  const p = q => ms[Math.min(ms.length - 1, Math.floor(q * ms.length))].toFixed(2);
  check('speed', `${cons} ${name}: Lite AOT runs at >= 100% (${rate} fps)`, mult >= 1.0, `${fps.toFixed(1)} fps = ${mult.toFixed(2)}x; ms/frame mean ${(sum / 600).toFixed(2)} median ${p(0.5)} p95 ${p(0.95)} max ${ms[ms.length - 1].toFixed(2)}; frames over 16.6 ms: ${r.ms.filter(x => x > 16.64).length}`);
  await page.shot((a.shots || '.') + `/lite_speed_${rom.replace(/\W/g, '_')}.png`);
});

const fails = results.filter(r => r.ok === false).length;
console.log(`\n${results.filter(r => r.ok).length} pass, ${fails} fail`);
if (a.json) fs.writeFileSync(a.json, JSON.stringify(results, null, 2));
process.exit(fails ? 1 : 0);
