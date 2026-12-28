// A module Web Worker that runs a game: new Worker('worker.js', { type: 'module' }).
// In:  { type: 'load', console: 'nes'|'gb'|'gbc', rom: Uint8Array, cpu?, ppu?, apu? }, { type: 'pad', player, buttons }, { type: 'frame', buffer? }, { type: 'save' }, { type: 'restore', state }, { type: 'reset' }
// Out: { type: 'ready' }, { type: 'loaded', description, framesPerSecond }, { type: 'frame', width, height, format, picture, rate, channels, sound }, { type: 'state', state }, { type: 'error', message }
import { openBrokenNes } from './brokennes.js';

const nes = openBrokenNes();
nes.then(() => postMessage({ type: 'ready' }), e => postMessage({ type: 'error', message: String(e) }));

onmessage = async ({ data: m }) => {
  const n = await nes;
  try {
    switch (m.type) {
      case 'load': n.load(m.console, m.rom, m.cpu, m.ppu, m.apu); postMessage({ type: 'loaded', description: n.description(), framesPerSecond: n.framesPerSecond() }); break;
      case 'pad': n.setPad(m.player ?? 0, m.buttons); break;
      case 'reset': n.reset(); break;
      case 'frame': {
        n.runFrame();
        const p = n.picture(), s = n.sound();
        // the page sends the buffer of an older frame back, so no picture is allocated per frame
        const picture = m.buffer?.byteLength === p.bytes.length ? new Uint8Array(m.buffer) : new Uint8Array(p.bytes.length);
        picture.set(p.bytes);
        const sound = s.samples.slice();
        postMessage({ type: 'frame', width: p.width, height: p.height, format: p.format, picture, rate: s.rate, channels: s.channels, sound }, [picture.buffer, sound.buffer]);
        break;
      }
      case 'save': { const state = n.saveState(); postMessage({ type: 'state', state }, [state.buffer]); break; }
      case 'restore': n.loadState(m.state); break;
    }
  } catch (e) { postMessage({ type: 'error', message: e.message }); }
};
