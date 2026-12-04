# nesbench / nestwin (NES-LAZY P0 + P1)

Two Workshop verbs for the NES-LAZY workline (model: `C:/BrokenNes-work/cog/NES-LAZY/MODEL.md`).
Both run the FIX cores (CPU_FIX / PPU_FIX / APU_FIX) headless and find ROMs through `RomStore`
(the local ROM store; the NAS is never read; ROMs never enter git).

## Presets

`presets.json` (written by `make_presets.py`, embedded in Workshop as `nesbench.presets.json`):
7 bench ROMs (`smb1 mm2 contra kirby cv3 vrun4 vrun30`) and 5 holdout ROMs
(`smb3 smb1r zelda2 toads batman`), each with its sha256 and a scripted player-1 input.

Input script: `frame:Buttons,...` (the `--romtest` format), optionally followed by
`; loop FROM PERIOD: off:Buttons,...` which repeats the steps every PERIOD frames from frame FROM.

`play_from` is the frame from which the picture shows the game in play. It is under 600 for
every ROM except `mm2` (about 960: boss presentation and READY cannot be skipped) and `toads`
(about 2200: logos cannot be skipped).

## --nesbench (P0)

    BrokenNes.Workshop.exe --nesbench --preset KEY [--warm 600] [--frames 3000] [--census]
                           [--json FILE] [--png-at 600,3600 --png-dir DIR] [--ab SWITCH]
    BrokenNes.Workshop.exe --nesbench --rom FILE [--input SCRIPT] ...
    BrokenNes.Workshop.exe --nesbench --list

- Runs `warm` frames, then `frames` measured frames; the stopwatch is around `RunFrame` only.
- Prints 10 block lines (ms/frame), a summary, the final hashes (frame, audio, state, cpu cycles)
  and the cogrig runner-contract line:
  `COGRIG v1 key=<preset> ms=<ms/frame> clock=wall units=<frames> hash=<hex> work=<cpu cycles> ...`
- Reads `COGRIG_PRESET`, `COGRIG_WARM_UNITS`, `COGRIG_TIMED_UNITS`, `COGRIG_HEAD_UNITS` when the
  rig sets them. cogrig runner template: `{build}\BrokenNes.Workshop.exe --nesbench --preset {preset}`.
- Timing is withheld on holdout presets (unless `--holdout-timing`) and on census runs.
- `--census` (twin flavour only) counts what the lazy stages need: instructions, PRG reads,
  PPU register reads/writes by register and line/dot phase, catch-up causes and lump sizes,
  APU / mapper events. Text to stdout, JSON with `--json`. The census does not change the run
  (same hashes with and without it).
- `--ab SWITCH` runs the preset twice in child processes, with and without one lazy switch.

## --nestwin (P1)

    BrokenNes.Workshop.exe --nestwin --preset KEY[,KEY...]|bench|holdout [--frames 3600]
                           [--switches LOOP,PRGPAGES,...] [--plant NAME[:SIZE]] [--json FILE]
    BrokenNes.Workshop.exe --nestwin --selftest [--preset ...] [--frames 3600] [--json FILE]
    BrokenNes.Workshop.exe --nestwin --selftest-from A.json,B.json,...

One process, two machines (reference and candidate), same ROM and input, frame by frame.
Six rolling hashes per machine: R (bus reads), W (bus writes at $2000 and up), I (interrupts,
DMC halts, OAM DMA), A (audio samples), V (presented frames), S (save state per frame).
Pass 1 compares hashes only. On a mismatch, pass 2 rebuilds both machines from power-on,
checks the per-frame digests again, logs the differing frame and names the first differing
record, plus the first differing save-state field.

Lazy switches (`NesLazySwitches`): `LOOP MMC5DEBT PRGPAGES APUDEBT CHRPAGES`. No stage uses
them yet; they exist so that a later stage can be turned on for the candidate only.

Planted divergences for the self-proof (candidate only):

| plant | what | default size |
|---|---|---|
| `status` | $2002 reads see the PPU N dots later | 3 |
| `sprite0` | sprite 0 hit N columns late | 4 |
| `length` | APU length counters load N too high | 1 |
| `mmc3` | MMC3 IRQ counter reloads to latch + N (Mapper 4 only) | 1 |
| `dmc` | DMC fetch stall N cycles shorter | 1 |

`--selftest` runs the null twin and the five plants per ROM; `--selftest-from` merges the JSON
of several processes into one verdict.

## Build flavours

- Default Workshop build defines `NES_TWIN`: the tap and census hooks are compiled in.
  With no tap attached each hook is one null test on the slow bus path.
- `dotnet build Workshop/BrokenNes.Workshop.csproj -c Release -p:NesTwin=false` compiles every
  hook out (the timed flavour; `--nestwin` and `--census` then answer rc 2).
- The app, Lite, Core and Web never define `NES_TWIN`.
