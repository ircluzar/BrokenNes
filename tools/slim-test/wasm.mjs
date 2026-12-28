// The published SlimWorker in node: every call of WorkerExports, in the trimmed build. node wasm.mjs <published wwwroot> <folder with tiny.nes, tiny.gb> [more ROMs]
import fs from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { createHash } from 'node:crypto';
const [www, tiny, ...more] = process.argv.slice(2);
let finished = false;
process.on('exit', c => { if (!finished) { console.log('FAILED: the run stopped before its end (exit code ' + c + ')'); process.exitCode = 1; } });
const { openBrokenNes, Pad } = await import(pathToFileURL(path.resolve(www, 'brokennes.js')));
const n = await openBrokenNes().catch(e => { console.log('FAILED: the library did not start: ' + e); throw e; });
let checks = 0, failed = 0;
const check = (ok, what) => { checks++; if (!ok) { failed++; console.log('FAIL ' + what); } };
const refuses = (f, says, what) => { try { f(); check(false, what + ': not refused'); } catch (e) { check(e.message.includes(says), `${what}: refused with '${e.message}'`); } };
const sha = b => createHash('sha256').update(b).digest('hex').slice(0, 16);
function play(frames, buttons) {
  const h = createHash('sha256'); let loud = 0;
  for (let f = 0; f < frames; f++) {
    n.setPad(0, buttons); n.runFrame();
    const p = n.picture(); h.update(p.bytes);
    const s = n.sound(); for (const v of s.samples) loud += Math.abs(v); h.update(new Uint8Array(s.samples.buffer, s.samples.byteOffset, s.samples.byteLength));
  }
  return { hash: h.digest('hex').slice(0, 16), loud };
}

refuses(() => n.runFrame(), 'no game', 'a frame with no game'); refuses(() => n.saveState(), 'no game', 'a state with no game'); refuses(() => n.reset(), 'no game', 'reset with no game');
refuses(() => n.cores('snes'), 'unknown console', 'another console');
const nesCores = n.cores('nes'), gbCores = n.cores('gbc');
check(nesCores.cpu.includes('FIX') && nesCores.ppu.includes('FIX') && nesCores.apu.includes('FIX') && gbCores.apu.includes('GB'), 'cores: ' + JSON.stringify([nesCores, gbCores]));

const states = {};
for (const [file, console_, w, h] of [['tiny.nes', 'nes', 256, 240], ['tiny.gb', 'gb', 160, 144], ['tiny.gb', 'gbc', 160, 144]]) {
  const rom = new Uint8Array(fs.readFileSync(path.join(tiny, file)));
  for (const c of console_ === 'nes' ? nesCores.cpu.filter(c => nesCores.ppu.includes(c) && nesCores.apu.includes(c)) : ['']) {
    const what = `${console_} ${c}`;
    n.load(console_, rom, c, c, c);
    const p = n.picture(); check(p.width === w && p.height === h && p.bytes.length === w * h * 4 && ['rgba', 'bgra'].includes(p.format), `${what}: picture ${p.width}x${p.height}`);
    play(20, 0); const quiet = play(15, 0), held = play(15, Pad.A);
    check(quiet.hash !== held.hash, `${what}: button A`); check(quiet.loud + held.loud > 0, `${what}: sound`);
    const s = n.sound(); check(s.rate >= 8000 && s.channels === (console_ === 'nes' ? 1 : 2) && n.framesPerSecond() > 59 && n.framesPerSecond() < 61, `${what}: rate ${s.rate}, ${n.framesPerSecond()} fps`);
    const state = n.saveState(); states[console_] ??= state;
    n.loadState(state); const one = play(30, Pad.A), end = sha(n.saveState());
    n.loadState(state); const two = play(30, Pad.A), end2 = sha(n.saveState());
    check(one.hash === two.hash && end === end2, `${what}: save state round trip`);
    refuses(() => n.loadState(new Uint8Array([1, 2, 3])), '', `${what}: a damaged state`);
    const after = play(5, 0); check(after.loud >= 0, `${what}: plays on after a refused state`);
    const save = n.exportSave(); check(save?.length === 8192, `${what}: cartridge save of ${save?.length}`);
    if (console_ !== 'nes') check(save[0] === 0x5A, `${what}: the save holds what the game wrote`);
    save[100] = 0x77; n.importSave(save); check(n.exportSave()[100] === 0x77, `${what}: importSave`);
    n.reset(); play(5, 0);
    check(n.description().length > 0, what + ': description');
  }
}
{
  const rom = new Uint8Array(fs.readFileSync(path.join(tiny, 'tiny.nes'))), text = new TextDecoder().decode(states.nes);
  n.load('nes', rom);
  refuses(() => n.load('nes', rom, 'FIX', 'FIX', 'WF'), "'WF' is not in this build", 'a core left out'); check(n.description().includes('APU_FIX'), 'the game before a refused load is still there');
  refuses(() => n.setCores('FIX', 'FIX', 'NOPE'), "'NOPE' is not in this build", 'setCores to an unknown core');
  if (nesCores.cpu.includes('SPD')) { n.setCores('SPD', 'SPD', 'SPD'); check(n.description() === 'NES | CPU_SPD | PPU_SPD | APU_SPD', 'setCores: ' + n.description()); play(5, 0); }
  refuses(() => n.loadState(new TextEncoder().encode(text.replace('PPU_FIX', 'PPU_CUBEX'))), "'CUBEX' is not in this build", 'a state made on a core left out');
  n.loadState(states.nes); check(n.description() === 'NES | CPU_FIX | PPU_FIX | APU_FIX', 'a state brings its cores back');
  const other = rom.slice(); other[0x3000] ^= 1; n.load('nes', other); refuses(() => n.loadState(states.nes), 'another game', "another NES game's state");
  n.load('gbc', new Uint8Array(fs.readFileSync(path.join(tiny, 'tiny.gb')))); refuses(() => n.loadState(states.nes), '', 'a NES state on the Game Boy');
  refuses(() => n.load('nes', new Uint8Array(100)), 'not a NES ROM', 'not a ROM');
  const bad = rom.slice(); bad[6] = 0xF0; bad[7] = 0xE0; refuses(() => n.load('nes', bad), 'apper', 'an unsupported mapper');
}
for (const f of more) {
  const nes = /\.nes$/i.test(f), rom = new Uint8Array(fs.readFileSync(f));
  n.load(nes ? 'nes' : /\.gbc$/i.test(f) ? 'gbc' : 'gb', rom); const first = play(300, 0);
  const state = n.saveState(), a = play(120, Pad.Right); n.loadState(state); const b = play(120, Pad.Right); n.loadState(state); const c = play(120, Pad.Right);
  check(b.hash === c.hash, `${path.basename(f)}: round trip`); console.log(`${path.basename(f)}: ${first.hash}, state ${state.length} bytes, played on ${a.hash}, loaded ${b.hash}`);
}
console.log(`${failed ? 'FAILED' : 'PASS'}: ${checks} checks, ${failed} failed (WorkerExports in WebAssembly)`);
finished = true;
process.exit(failed ? 1 : 0);
