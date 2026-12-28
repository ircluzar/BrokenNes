// Builds a source tree's core library for WebAssembly (AOT) and measures it headless in node. See README.md.
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
const here = path.dirname(fileURLToPath(import.meta.url));
const [cmd, ...rest] = process.argv.slice(2);
const opt = {}, pos = [];
for (let i = 0; i < rest.length; i++) {
  if (!rest[i].startsWith('--')) { pos.push(rest[i]); continue; }
  const k = rest[i].slice(2); opt[k] = i + 1 < rest.length && !rest[i + 1].startsWith('--') ? rest[++i] : true;
}
const die = m => { console.error(m); process.exit(2); };

function build() {
  const tree = path.resolve(opt.tree ?? path.join(here, '..', '..')), out = path.resolve(opt.out ?? die('build needs --out <folder>'));
  const mode = opt.mode ?? 'lean';
  if (!fs.existsSync(path.join(tree, 'Core', 'BrokenNes.Core.csproj'))) die(`no Core/BrokenNes.Core.csproj under ${tree}`);
  if (!['lean', 'full', 'slim'].includes(mode)) die('--mode is lean, full or slim');
  const args = ['publish', path.join(here, 'WasmBench.csproj'), '-c', 'Release', '-v', 'm', '-nologo', '--disable-build-servers',
    `-p:CoreTree=${tree}`, `-p:BenchMode=${mode}`, '-p:UseArtifactsOutput=true', `-p:ArtifactsPath=${path.join(out, 'work')}`,
    `-p:CustomAfterMicrosoftCommonTargets=${path.join(here, 'core.targets')}`, '-o', path.join(out, 'pub')];
  if (mode === 'slim') args.push('-p:BrokenNesSlim=true');
  if (opt.cores) args.push(`-p:BrokenNesSlimCores=${opt.cores.replaceAll(';', '%3B').replaceAll(',', '%3B')}`);
  if (opt.interp) args.push('-p:RunAOTCompilation=false');
  fs.rmSync(path.join(out, 'pub'), { recursive: true, force: true });
  const r = spawnSync('dotnet', args, { stdio: 'inherit' });
  if (r.status !== 0) process.exit(r.status ?? 1);
  const fw = path.join(out, 'pub', 'wwwroot', '_framework');
  let total = 0, native = 0;
  for (const f of fs.readdirSync(fw)) { if (/\.(gz|br|map)$/.test(f)) continue; const s = fs.statSync(path.join(fw, f)).size; total += s; if (/^dotnet\.native.*\.wasm$/.test(f)) native = s; }
  console.log(`built ${mode} of ${tree}\n  ${fw}\n  size: ${(total / 1e6).toFixed(2)} MB, of it dotnet.native.wasm ${(native / 1e6).toFixed(2)} MB`);
}

const runs = {
  'vrun-fix': { console: 'nes', cores: 'FIX/FIX/FIX', rom: 'vrun' }, 'vrun-spd': { console: 'nes', cores: 'SPD/SPD/SPD', rom: 'vrun' },
  'vaults': { console: 'gbc', cores: 'stock', rom: 'vaults', taps: 240 },
};
const roms = { vrun: path.join(here, '..', '..', 'WebLite', 'wwwroot', 'vrun.nes'), vaults: 'C:/BrokenNes-work/romstore/homebrew/vrun-vaults-gb/vrun_voc.gbc' };

function jobs() {
  if (opt.rom) return { [path.basename(opt.rom)]: { console: opt.console ?? (/\.nes$/i.test(opt.rom) ? 'nes' : /\.gb$/i.test(opt.rom) ? 'gb' : 'gbc'), cores: opt.cores ?? (/\.nes$/i.test(opt.rom) ? 'FIX/FIX/FIX' : 'stock'), rom: opt.rom } };
  const names = opt.game ? String(opt.game).split(',') : Object.keys(runs);
  return Object.fromEntries(names.map(n => [n, runs[n] ?? die(`unknown --game ${n} (${Object.keys(runs)})`)]));
}
function one(dir, j, hash) {
  const www = path.join(path.resolve(dir), 'pub', 'wwwroot');
  const o = { rom: path.resolve(roms[j.rom] ?? j.rom), console: j.console, cores: j.cores, frames: +(opt.frames ?? 900), skip: +(opt.skip ?? 600), hash, taps: +(opt.taps ?? j.taps ?? 600), pad: opt.pad ? (opt.pad === 'default' ? 'default' : path.resolve(opt.pad)) : 'default',
    stateEvery: +(opt['state-every'] ?? 0), roundtrip: !!opt.roundtrip, shot: opt.shot ? path.resolve(opt.shot) : undefined, state: opt['dump-state'] ? path.resolve(opt['dump-state']) : undefined, perFrame: opt['per-frame'] ? path.resolve(opt['per-frame']) : undefined };
  // the harness is always this folder's, whatever the build carries
  const mine = fs.readFileSync(path.join(here, 'wwwroot', 'run.mjs'), 'utf8'), there = path.join(www, 'run.mjs');
  if (!fs.existsSync(there) || fs.readFileSync(there, 'utf8') !== mine) fs.writeFileSync(there, mine);
  const r = spawnSync(process.execPath, [path.join(www, 'run.mjs'), JSON.stringify(o)], { encoding: 'utf8', maxBuffer: 1 << 28 });
  const line = (r.stdout ?? '').split('\n').find(l => l.startsWith('@@'));
  if (!line) die(`run failed in ${dir}\n${r.stdout}\n${r.stderr}`);
  return JSON.parse(line.slice(2));
}
const med = a => { const s = [...a].sort((x, y) => x - y); return s[s.length >> 1]; };
const row = (n, m) => `  ${n.padEnd(12)} median ${m.median.toFixed(2)}  p95 ${m.p95.toFixed(2)}  max ${m.max.toFixed(2)}  mean ${m.mean.toFixed(2)} ms`;
const show = (n, r) => `${row(n, r.ms)}  | ${Math.round(r.bytesPerFrame)} B/frame, ${r.gcs} GCs`;

if (cmd === 'build') build();
else if (cmd === 'run') {
  if (!pos[0]) die('run needs a build folder');
  for (const [n, j] of Object.entries(jobs())) {
    const r = one(pos[0], j, !opt.nohash);
    console.log(`${n} (${r.what})\n${show('', r)}`);
    if (r.hash) console.log(`  picture ${r.hash.picture}  sound ${r.hash.sound} (${r.hash.samples} samples)  state ${r.hash.state}`);
    if (r.roundtrip) console.log(`  save state round trip (${r.roundtrip.bytes} bytes): ${r.roundtrip.same ? 'same' : 'DIFFERENT'}`);
    if (r.roundtrip && !r.roundtrip.same) process.exitCode = 1;
  }
} else if (cmd === 'compare') {
  const [a, b] = pos; if (!b) die('compare needs two build folders: A (reference) and B');
  const n = +(opt.runs ?? 5);
  for (const [name, j] of Object.entries(jobs())) {
    if (!opt.timeonly) {
      const ha = one(a, j, true), hb = one(b, j, true);
      const same = JSON.stringify([ha.hash, ha.roundtrip]) === JSON.stringify([hb.hash, hb.roundtrip]);
      console.log(`${name} (${ha.what} / ${hb.what}): ${same ? 'EXACT (picture, sound, state)' : 'DIFFERENT'}`);
      if (same && ha.roundtrip && !ha.roundtrip.same) console.log('  (in both builds alike, two loads of one save state play differently: the reference does not keep everything in its state)');
      if (!same) {
        for (const k of ['picture', 'sound', 'samples', 'state']) if (ha.hash[k] !== hb.hash[k]) console.log(`  ${k}: ${ha.hash[k]} / ${hb.hash[k]}`);
        if (ha.hash.states) { const i = ha.hash.states.findIndex((s, k) => s !== hb.hash.states[k]); if (i >= 0) console.log(`  first different state hash: stretch ${i} of ${opt['state-every']} frames`); }
        if (ha.roundtrip) console.log(`  round trip: ${JSON.stringify(ha.roundtrip)} / ${JSON.stringify(hb.roundtrip)}`);
        process.exitCode = 1;
      }
    }
    if (opt.hashonly) continue;
    const A = [], B = [];
    for (let i = 0; i < n; i++) { if (i % 2) { B.push(one(b, j, false)); A.push(one(a, j, false)); } else { A.push(one(a, j, false)); B.push(one(b, j, false)); } }
    const m = s => ({ median: med(s.map(x => x.ms.median)), p95: med(s.map(x => x.ms.p95)), max: med(s.map(x => x.ms.max)), mean: med(s.map(x => x.ms.mean)) });
    const ma = m(A), mb = m(B), d = k => `${((mb[k] / ma[k] - 1) * 100).toFixed(1)}%`;
    console.log(row('A', ma) + `  | ${Math.round(A[0].bytesPerFrame)} B/frame, ${A[0].gcs} GCs`);
    console.log(row('B', mb) + `  | ${Math.round(B[0].bytesPerFrame)} B/frame, ${B[0].gcs} GCs`);
    console.log(`  B against A: median ${d('median')}, p95 ${d('p95')}, max ${d('max')}, mean ${d('mean')}  (${n} interleaved pairs; medians per run: A ${A.map(x => x.ms.median.toFixed(2)).join(' ')} | B ${B.map(x => x.ms.median.toFixed(2)).join(' ')})`);
  }
} else die('usage: node bench.mjs build --out DIR [--tree TREE] [--mode lean|full|slim] [--interp]\n       node bench.mjs run DIR [--game vrun-fix,vrun-spd,vaults | --rom FILE --console nes|gb|gbc --cores CPU/PPU/APU] [--frames N] [--skip N] [--pad FILE] [--taps N] [--nohash] [--roundtrip] [--state-every N] [--per-frame FILE] [--shot FILE] [--dump-state FILE]\n       node bench.mjs compare A B [--runs N] [--hashonly | --timeonly] [the same game options]');
