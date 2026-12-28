// The slim library as one JavaScript object, for a Web Worker (or node). No page needed. docs/slim-library.md
import { dotnet } from './_framework/dotnet.js';

export async function openBrokenNes() {
  const runtime = await dotnet.create();
  const core = (await runtime.getAssemblyExports('BrokenNes.Core')).NesEmulator.Slim.WorkerExports;
  const must = ok => { if (!ok) throw new Error(core.Error()); return ok; };
  return {
    core, // every call as it is, for what the object below does not cover
    cores: console => JSON.parse(must(core.Cores(console))),
    load: (console, rom, cpu = '', ppu = '', apu = '') => { must(core.Load(console, rom, cpu, ppu, apu)); },
    setCores: (cpu, ppu, apu) => { must(core.SetCores(cpu, ppu, apu)); },
    setPad: (player, buttons) => core.SetPad(player, buttons),
    runFrame: () => { must(core.RunFrame()); },
    reset: () => { must(core.Reset()); },
    // Views straight into WebAssembly memory: valid until the next call into the library. Copy them (slice) before posting them anywhere.
    picture: () => ({ width: core.PictureWidth(), height: core.PictureHeight(), format: core.PictureFormat(), bytes: view(core.PictureAddress(), core.PictureLength()) }),
    sound: () => { const at = core.SoundAddress(), n = core.SoundLength(), h = runtime.localHeapViewF32(); return { rate: core.SoundRate(), channels: core.SoundChannels(), samples: h.subarray(at >> 2, (at >> 2) + n) }; },
    saveState: () => must(core.SaveState()),
    loadState: state => { must(core.LoadState(state)); },
    exportSave: () => core.ExportSave(), // null: the cartridge keeps no save
    importSave: data => { must(core.ImportSave(data)); },
    framesPerSecond: () => core.FramesPerSecond(),
    description: () => core.Description(),
  };
  function view(at, n) { return runtime.localHeapViewU8().subarray(at, at + n); }
}

export const Pad = { Up: 1, Down: 2, Left: 4, Right: 8, A: 16, B: 32, Start: 1024, Select: 2048 };
