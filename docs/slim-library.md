# The slim library: BrokenNes in a Web Worker

`Core/BrokenNes.Core.csproj` normally builds everything. With `BrokenNesSlim=true` it builds a small library for WebAssembly hosts: the NES (all mappers) and the Game Boy / Game Boy Color, with only the cores you list. No page, canvas, audio device, timer or thread is needed. The emulation is the same code, so the picture, the sound and the save states are the same as the full library's.

A published host is about 10 MB before compression, against about 40 MB with the full library. The switch is off by default. The desktop app, the plugin and the web apps do not use it.

## Build

`SubProjects/SlimWorker` is a complete, small host. Copy it, or build it as it is (needs the .NET SDK with the `wasm-tools-net10` workload):

    dotnet publish SubProjects/SlimWorker -c Release -o out

To use the library from your own `Microsoft.NET.Sdk.WebAssembly` project:

```xml
<ProjectReference Include="...\Core\BrokenNes.Core.csproj"
                  AdditionalProperties="BrokenNesSlim=true;BrokenNesSlimCores=CPU_SPD,PPU_SPD,APU_SPD" />
```

- Publish with `RunAOTCompilation`, `WasmEnableSIMD`, `PublishTrimmed` and `TrimMode=full`, as SlimWorker does.
- Your `Main` must mention the library once, for example `NesEmulator.Slim.WorkerExports.Error();`. The trimmer drops a library that the program never names.
- Do not remove the library's embedded trimming file and do not define `BROKENNES_LITE` yourself. The switch does both jobs.

### Cores

The FIX cores (the accurate ones) and the stock Game Boy (`GB`) are always in. `BrokenNesSlimCores` names the others, separated by commas (in a `-p:` argument on the command line, write `%3B` between them). The default is `CPU_SPD,PPU_SPD,APU_SPD`, the fast NES set.

It can also take `CPU_LOW`, `PPU_LOW`, `APU_LOW`, `CPU_FMC`, `PPU_FMC`, `APU_FMC`, and the cores in the licence table below. Any other name stops the build with an error.

At run time, asking for a core that is not in the build is refused with a message that names it. Nothing is put in its place. The same holds for a save state made on a missing core.

## Calls from JavaScript

`wwwroot/brokennes.js` in SlimWorker wraps the exports (`NesEmulator.Slim.WorkerExports`) in one object. The wrapper throws an `Error` with the reason. The raw exports return `false` or `null`, and `Error()` gives the reason.

| Wrapper | Raw export | What it does |
|---|---|---|
| `load(console, rom, cpu, ppu, apu)` | `Load` | Starts a game. `console` is `nes`, `gb` or `gbc`. Empty core names mean FIX or GB. If it fails, the game before it keeps running. |
| `setCores(cpu, ppu, apu)` | `SetCores` | Changes cores during the game. All three names are checked first. |
| `cores(console)` | `Cores` | The cores in this build. |
| `setPad(player, buttons)` | `SetPad` | Up 1, Down 2, Left 4, Right 8, A 16, B 32, Start 1024, Select 2048, added together. Held until the next call. |
| `runFrame()` | `RunFrame` | Runs one frame. |
| `picture()` | `PictureAddress`, `PictureLength`, `PictureWidth`, `PictureHeight`, `PictureFormat` | NES 256 x 240 `rgba`, Game Boy 160 x 144 `bgra`. |
| `sound()` | `SoundAddress`, `SoundLength`, `SoundChannels`, `SoundRate` | 32-bit floats. NES mono, Game Boy stereo (left, right, ...). `SoundLength` counts floats. |
| `framesPerSecond()` | `FramesPerSecond` | NES 60.0988, Game Boy 59.7275. |
| `saveState()`, `loadState(bytes)` | `SaveState`, `LoadState` | See Saves. |
| `exportSave()`, `importSave(bytes)` | `ExportSave`, `ImportSave`, `HasBattery` | The cartridge's own save. |
| `reset()` | `Reset` | The reset button. |
| `description()` | `Description` | The console and cores now running. |

`picture()` and `sound()` return views into WebAssembly memory. They are valid only until the next call into the library: ask again after each frame, and copy what you keep or post.

The library has one machine. For two games, start two workers.

## Worker example

`wwwroot/worker.js` in SlimWorker is a working worker. From a page:

```js
const worker = new Worker('worker.js', { type: 'module' });
worker.onmessage = ({ data: m }) => {
  if (m.type === 'ready') worker.postMessage({ type: 'load', console: 'nes', rom, cpu: 'SPD', ppu: 'SPD', apu: 'SPD' });
  if (m.type === 'loaded') worker.postMessage({ type: 'frame' });      // then once per frame, at m.framesPerSecond
  if (m.type === 'frame') show(m.picture, m.width, m.height, m.format); // and play m.sound
  if (m.type === 'error') console.error(m.message);
};
worker.postMessage({ type: 'pad', player: 0, buttons: 8 + 16 });         // Right and A
```

The host does the timing. When the display runs faster than the console, do not run a frame for every display frame.

## Saves

- **Save states** hold the whole machine but not the ROM. Load the same game first. A state from another game, a damaged state, or one made on a missing core is refused.
- A NES state changes the cores back to the ones it was made on. A Game Boy state needs the same cores to be running.
- States pass between the slim and the full library when both hold the cores.
- With the SPD set, a few details are not in the save state, so play after loading can differ slightly from play without loading. The full library does the same.
- **Cartridge saves** (battery memory) are separate. Call `importSave` right after `load`, before the first frame, and store what `exportSave` returns from time to time. It returns `null` when the cartridge keeps no save.

## Licences

This is a summary, not legal advice. `THIRD_PARTY_NOTICES.md` is the full ledger, and BrokenNes itself is under the Digital Lifeform License 1.1 (`LICENSE.txt`).

The default build has no core that is known to be GPL, LGPL or non-commercial. Three things to know:

- **NET-NES is not settled.** The FMC cores are "loosely based" on NET-NES by BotRandomness, whose licence is still unconfirmed in the ledger. FIX, SPD and LOW all come from FMC, so **every default NES core has this open question**. The stock Game Boy cores do not.
- The mapper 5 (with its sound) and mapper 30 code comes from BizHawk, under the MIT licence. Ship its notice (`THIRD_PARTY_NOTICES.md`, section 6).
- The Game Boy Color palettes for old Game Boy games are tables transcribed from ISSOtm's `gb-bootroms` disassembly.

Naming one of these cores adds its licence to your build. The build prints a line for each.

| Core | From | Licence |
|---|---|---|
| `CPU_BAT_NOFR` | nofrendo | LGPL-2. Its source file also holds code from FCEUX (GPL-2+), InfoNES (Apache-2.0) and PocketNES (no licence stated). |
| `PPU_NOFR`, `APU_NOFR` | nofrendo | LGPL-2 |
| `GB_CPU_GNUB` | gnuboy | GPL-2+ |
| `GB_APU_GNUB` | gnuboy | GPL-2 |
| `GB_APU_VBA` | VisualBoyAdvance | GPL-2 |
| `GB_APU_MGB` | minigb_apu | MIT |
| `GB_PPU_SB01` | SameBoy 0.1 | MIT |
| `GB_PPU_PGB` | Peanut-GB | MIT |

A GPL or LGPL core puts conditions on everything it is linked with, and a WebAssembly file links everything together. The Digital Lifeform License forbids adding such restrictions, so read both before you ship one.

The MIT cores need their notice shipped.

## The stable calls

C# hosts can use the library directly. These members keep their names and meaning, and `tools/slim-test` calls each one so that a rename fails here first:

- `NES`: `LoadROM`, `RunFrame`, `GetFrameBuffer`, `ActiveApu.ReadSamples`, `ActiveApu.GetSampleRate`, `SetInput`, `SetCpuCore`, `SetPpuCore`, `SetApuCore`, `SaveState`, `LoadState`, `IsCrashed`, `GetCrashInfo`
- `GbSession` / `IConsoleSession`: `Frame`, `FrameWidth`, `FrameHeight`, `RunFrame`, `ReadSamples`, `SetPad`, `SampleRate`, `FramesPerSecond`, `SaveState`, `LoadState`
- `CoreCatalog.Default`, `ConsoleKind`, `CoreSlot`, `PadButtons`
- the NES core names FIX, SPD, LOW, NOFR and BAT_NOFR

`NES.SetCpuCore(id)`, `SetPpuCore(id)` and `SetApuCore(id)` return `false` for a core that is not there. Check the result.

## Tests

    node tools/slim-test/run.mjs --wasm [ROM ...]

`tools/wasmbench` measures speed and compares two builds frame by frame (`--mode slim` builds this library).
