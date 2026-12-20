// bench-lowpower.mjs - lane lite-lowpower (2026-12-20): picks a core preset through the menu sheet's Preset rows, then times the classic frame loop
// (invokeMethodAsync('FrameTick') + presentFrame) against the fast loop (one sync [JSExport] call, picture/sound read in place) per throttle.
//   node bench-lowpower.mjs --publish <dir> --roms <dir> --rom nes/x.nes [--preset Low-power] [--frames 600] [--rounds 3] [--throttles 1,4] --json out.json
import fs from 'fs';
import { startLab, args } from './litelab.mjs';
const OPEN = slot => `async function open() { const sleep = ms => new Promise(r => setTimeout(r, ms));
    let b = document.getElementById('${slot}CoreSelect') || document.getElementById('am-top-${slot}');
    if (!b && document.getElementById('am-burger')) { document.getElementById('am-burger').click(); await sleep(300); b = document.getElementById('am-top-${slot}'); }
    if (!b) return null; b.click(); for (let i = 0; i < 60 && !document.getElementById('core-menu-sheet'); i++) await sleep(50); return document.getElementById('core-menu-sheet'); }`;
const currentCore = (page, slot) => page.eval(`(async()=>{ ${OPEN(slot)} const sh=await open(); if(!sh) return null; const c=sh.querySelector('#cm-current').textContent; const pr=[...sh.querySelectorAll('[data-preset].cm-on')].map(x=>x.dataset.preset).join(','); sh.querySelector('.cm-close').click(); await new Promise(r=>setTimeout(r,300)); return c+' [preset '+pr+']'; })()`);
const a = args();
const lab = await startLab({ publishDir: a.publish, romsDir: a.roms, headless: !a.show });
const out = { rom: a.rom, preset: a.preset || null, rounds: [] };
try {
  const page = await lab.open('/?rom=' + encodeURIComponent('roms/' + a.rom), { timeout: 240000 });
  await page.waitFor("document.body.innerText.includes('ROM: roms/')", 240000);
  await new Promise(r => setTimeout(r, 2000));
  if (a.preset) {
    const r = await page.eval(`(async()=>{ ${OPEN('cpu')} if(!await open()) return 'no menu';
      const b=[...document.querySelectorAll('#core-menu-sheet [data-preset]')].find(x=>x.dataset.preset===${JSON.stringify(a.preset)}); if(!b) return 'no preset row'; b.click(); await new Promise(r=>setTimeout(r,2500)); return 'ok'; })()`);
    if (r !== 'ok') throw new Error(r);
  }
  out.cores = [await currentCore(page, 'cpu'), await currentCore(page, 'ppu'), await currentCore(page, 'apu')];
  console.log('cores', out.cores.join('/'));
  await page.eval(`(async()=>{ window.__r = nesInterop._dotNetRef; nesInterop.stopEmulationLoop(); await nesInterop._armFastLoop(window.__r, nesInterop._loopToken); return !!nesInterop._fast; })()`).then(ok => { if (!ok) throw new Error('fast loop did not arm'); });
  const N = parseInt(a.frames || '600', 10), W = parseInt(a.warm || '300', 10);
  const run = kind => page.eval(`(async()=>{
    const r=window.__r, ts=[];
    const classic = async()=>{ const p=await r.invokeMethodAsync('FrameTick'); let au=p.audio; if(!au&&p.pcm&&p.pcm.byteLength>=4){const u=p.pcm,n=u.byteLength>>2; au=(u.byteOffset&3)===0?new Float32Array(u.buffer,u.byteOffset,n):new Float32Array(u.buffer.slice(u.byteOffset,u.byteOffset+(n<<2)));} if(p.fb||au) nesInterop.presentFrame('nes-canvas',p.fb,au,p.sr||44100,p.w,p.h,p.aw); };
    const fast = async()=>{ nesInterop._fastStep(false); await null; };
    const f = ${JSON.stringify(kind)}==='fast'?fast:classic;
    for(let i=0;i<${N};i++){ const t=performance.now(); await f(); ts.push(performance.now()-t); }
    ts.sort((x,y)=>x-y); const mean=ts.reduce((s,x)=>s+x,0)/ts.length;
    return { mean:+mean.toFixed(3), p50:+ts[ts.length>>1].toFixed(3), p99:+ts[Math.floor(ts.length*0.99)].toFixed(3), pct:+(100*16.667/mean).toFixed(1) };
  })()`, { timeout: 900000 });
  await page.eval(`(async()=>{ for(let i=0;i<${W};i++) await window.__r.invokeMethodAsync('FrameTick'); return 1; })()`, { timeout: 600000 });
  const thr = String(a.throttles || '1,4').split(',').map(Number);
  for (let k = 0; k < parseInt(a.rounds || '3', 10); k++) for (const t of thr) {
    await lab.cdp.send('Emulation.setCPUThrottlingRate', { rate: t });
    const order = k % 2 ? ['fast', 'classic'] : ['classic', 'fast'];
    for (const kind of order) { const r = await run(kind); out.rounds.push({ round: k, throttle: t, loop: kind, ...r }); console.log(k, t, kind, JSON.stringify(r)); }
  }
  await lab.cdp.send('Emulation.setCPUThrottlingRate', { rate: 1 });
  out.errors = lab.page.consoleErrors ? lab.page.consoleErrors() : [];
} finally { if (a.json) fs.writeFileSync(a.json, JSON.stringify(out, null, 1)); await lab.close(); }
