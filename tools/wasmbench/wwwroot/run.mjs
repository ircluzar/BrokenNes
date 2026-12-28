// One measurement in one fresh node process (started by bench.mjs). Prints one JSON line.
import fs from 'node:fs';
import { dotnet } from './_framework/dotnet.js';
const o = JSON.parse(process.argv[2]);
const { getAssemblyExports, getConfig } = await dotnet.create();
const B = (await getAssemblyExports(getConfig().mainAssemblyName)).Bench;

// The pad script: "default", or a file of lines "<frames> <buttons>" (buttons joined with +, or - for none), repeated when it runs out.
const bit = { A: 1, B: 2, Select: 4, Start: 8, Up: 16, Down: 32, Left: 64, Right: 128 };
function script(n) {
  const p = new Array(n).fill(0);
  if (o.pad && o.pad !== 'default') {
    const steps = fs.readFileSync(o.pad, 'utf8').split(/\r?\n/).map(l => l.replace(/#.*/, '').trim()).filter(Boolean).map(l => l.split(/\s+/));
    let f = 0;
    while (f < n) for (const [len, b] of steps) { const v = b === '-' ? 0 : b.split('+').reduce((a, k) => { if (!(k in bit)) throw new Error('unknown button ' + k); return a | bit[k]; }, 0); for (let i = 0; i < +len && f < n; i++) p[f++] = v; }
    return p;
  }
  // default: Start and A taps in turn for the first o.taps frames (600; a game whose Start pauses gets fewer), then a fixed pseudo-random walk (no Start / Select, so nothing pauses)
  let s = 0x1234567;
  let held = 0;
  for (let f = 0; f < n; f++) {
    if (f < o.taps) { const k = f % 60; p[f] = k >= 30 && k < 36 ? ((f / 60 | 0) % 2 ? 1 : 8) : 0; continue; }
    if (f % 16 === 0) { s ^= s << 13; s ^= s >>> 17; s ^= s << 5; s >>>= 0; held = [128, 64, 16, 32, 128 + 1, 64 + 1, 1, 2][s & 7]; }
    p[f] = held;
  }
  return p;
}
const pads = script(o.skip + o.frames);
const rom = new Uint8Array(fs.readFileSync(o.rom));
const what = B.Load(rom, o.console, o.cores);
const out = { what };
if (o.skip) B.Run(pads.slice(0, o.skip), o.hash);
const states = [];
const ms = [], bytes = []; let gcs = 0;
// with state hashes: in stretches of o.stateEvery frames, the state hashed between them
const step = o.hash && o.stateEvery ? o.stateEvery : o.frames;
for (let f = 0; f < o.frames; f += step) {
  const part = pads.slice(o.skip + f, o.skip + Math.min(f + step, o.frames));
  const r = B.Run(part, o.hash);
  for (let i = 0; i < part.length; i++) { ms.push(r[i]); bytes.push(r[part.length + i]); }
  gcs += r[2 * part.length];
  if (o.hash && o.stateEvery) states.push(B.StateHash());
}
const sorted = [...ms].sort((a, b) => a - b), q = x => sorted[Math.min(sorted.length - 1, Math.floor(sorted.length * x))];
out.ms = { median: q(0.5), p95: q(0.95), max: q(1), mean: ms.reduce((a, b) => a + b, 0) / ms.length };
out.bytesPerFrame = bytes.reduce((a, b) => a + b, 0) / bytes.length;
out.gcs = gcs;
if (o.perFrame) fs.writeFileSync(o.perFrame, ms.map((m, i) => `${o.skip + i}\t${m.toFixed(4)}\t${bytes[i]}`).join('\n'));
if (o.shot) fs.writeFileSync(o.shot, B.Picture());
if (o.state) fs.writeFileSync(o.state, B.StateBytes());
if (o.hash) {
  const [picture, sound, samples] = B.Hashes().split(' ');
  out.hash = { picture, sound, samples: +samples, state: B.StateHash(), states: states.length ? states : undefined };
}
if (o.roundtrip) {
  // save, play on, load, play the same frames again: both plays must be the same picture, sound and final state
  const len = B.KeepState();
  const again = pads.slice(0, 120);
  B.LoadKept(); B.Run(again, true); const a = B.Hashes() + ' ' + B.StateHash();
  B.LoadKept(); B.Run(again, true); const b = B.Hashes() + ' ' + B.StateHash();
  out.roundtrip = { bytes: len, same: a === b, hash: a };
}
console.log('@@' + JSON.stringify(out));
process.exit(0);
