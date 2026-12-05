# nesbench / nestwin / nesauthor (NES-LAZY P0 + P1)

Two Workshop verbs for the NES-LAZY workline (model: `C:/BrokenNes-work/cog/NES-LAZY/MODEL.md`).
Both run the FIX cores (CPU_FIX / PPU_FIX / APU_FIX) headless and find ROMs through `RomStore`
(the local ROM store; the NAS is never read; ROMs never enter git).

## Presets

`presets.json` (written by `make_presets.py`, embedded in Workshop as `nesbench.presets.json`):
7 bench ROMs (`smb1 mm2 contra kirby cv3 vrun4 vrun30`), 5 holdout ROMs
(`smb3 smb1r zelda2 toads batman`) and 7 probe ROMs for the twin only, never timed
(`castelian nwc p720 rampart rbi3 acoin nobu2`: the timing-sensitive UAT cases), each with its
sha256 and a scripted player-1 input. Groups for `--preset`: `bench`, `holdout`, `twelve`, `probe`, `all`.

Input script: `frame:Buttons,...` (the `--romtest` format), optionally followed by
`; loop FROM PERIOD: off:Buttons,...` which repeats the steps every PERIOD frames from frame FROM.
Long scripts live in `scripts/KEY.txt`. Frames in a script count from power-on.

`preroll` is the number of frames run from power-on BEFORE the window (not timed, not hashed):
titles, logos, boss presentations. The window is then the model's 600 warm-up frames + 3,000
measured frames, all of it in play. Pre-rolls: smb1 200, mm2 980, contra 600, kirby 1270, cv3 520,
vrun4 150, vrun30 150, smb3 560, smb1r 200, zelda2 560, toads 2290, batman 440.
`--png-at` and the twin's frame numbers count window frames (frame 0 = the first after the pre-roll).

What each script does is in its `note`. smb1, smb1r, smb3 and mm2 were authored by search
(`--nesauthor`, below); toads is the best of 24 random loops by score; the others are hand loops.
Known weak: batman stays in the first tower shaft from window frame ~900 on; vrun4 / vrun30 stay
in the first room (single-screen rooms, enemies and shots, no scrolling); zelda2 has black
scene-change frames between encounters (frame 3000 is one).

## --nesauthor (input scripts by search)

    BrokenNes.Workshop.exe --nesauthor --preset KEY --head SCRIPT --from F0 --to F1
        --progress HEX[,HEX..] --dead COND[,COND..] [--pace 0.9] [--seg 24] [--look 48] [--out FILE]

Builds a script segment by segment from a savestate: for each segment it tries direction x jump
candidates, keeps the first that stays alive through a look-ahead and gains ground at the wanted
pace (`--progress` = the RAM bytes of the player's position, high byte first; `--dead` = RAM
conditions that mean dead), backtracks when none does, and proves the result by a replay from
power-on. In both build flavours.

## --nesbench (P0)

    BrokenNes.Workshop.exe --nesbench --preset KEY [--warm 600] [--frames 3000] [--census]
                           [--json FILE] [--png-at 600,3600 --png-dir DIR] [--ab SWITCH]
    BrokenNes.Workshop.exe --nesbench --rom FILE [--input SCRIPT] ...
    BrokenNes.Workshop.exe --nesbench --list

- Runs the preset's pre-roll (`--preroll N` overrides), then `warm` frames, then `frames` measured frames; the stopwatch is around
  `RunFrame` only. A full GC is forced at the warm-up's end. `hash=` is the leg hash: the rolling hash of every measured frame's
  picture and sound, mixed with the final state hash. `--ram HEX,..` prints those RAM bytes at the `--png-at` frames.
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

    BrokenNes.Workshop.exe --nestwin --preset KEY[,KEY]|bench|holdout|twelve|probe|all | --rom FILE [--input SCRIPT]
        [--frames 3600] [--switches LOOP,PRGPAGES,...] [--plant NAME[:SIZE]] [--json FILE]
        [--state-every 1,0] [--drain-every 1] [--reload-every N]
    BrokenNes.Workshop.exe --nestwin --selftest [--preset bench] [--frames 3600] [--plants a,b,..] [--json FILE]
    BrokenNes.Workshop.exe --nestwin --selftest-from A.json,B.json,...
    BrokenNes.Workshop.exe --nestwin --mmc5fuzz [--preset cv3] [--seed 1] [--ops 200000] [--switches MMC5DEBT | --plant mmc5skip|mmc5frame]
    BrokenNes.Workshop.exe --nestwin --list-plants

One process, two machines (reference and candidate), same ROM and input, in lock step; the
pre-roll is run and compared too. Eight streams per machine, compared after every frame, in
three classes:

- bus: R (every CPU read at $2000 and up, page-table hits included), W (every write at $2000 and
  up), I (interrupts, DMC halts, OAM DMA, the cycle the machine saw vblank / the frame start),
  A (audio samples), V (presented frames);
- event stamps: P (the dot of the vblank flag, each NMI edge, each MMC3 clock, the sprite-0 hit),
  U (the APU cycle of the frame IRQ, the DMC IRQ, each length counter's end). Seen whether or
  not the game looks at that moment;
- state: S = the savestate plus what it does not hold (MMC5 sound, the PPU's unserialised
  latches), compared frame by frame, first differing field named.

Both machines log every record of the frame they are in, so the first differing record (stream,
CPU cycle, address, both values, PC, line, dot) comes from the run itself: nothing is replayed
from power-on and no savestate is loaded to find it.

Taking the state and draining the audio every frame makes every frame end a sync point, which
can hide a debt a lazy core carries over a frame end. So a real check runs twice by default,
`--state-every 1` and `--state-every 0` (no state save at all in the run), and
`--reload-every N` makes both machines save and load every N frames. The result prints the sync
counters (dots, APU cycles, CPU cycles the drain and the state save advanced: 0 on today's core).

For a lazy stage: `Bus.TwinExtraState()` and the P / U event calls must see a caught-up machine
(a stage that defers the PPU or APU has to catch up before them, exactly as before a savestate).

Lazy switches (`NesLazySwitches`): `LOOP MMC5DEBT PRGPAGES APUDEBT CHRPAGES`. No stage uses
them yet; they exist so that a later stage can be turned on for the candidate only.

Planted divergences (candidate only; `--list-plants`). `fired` in the result = how many times the
plant changed what the machine did (0 = the ROM does not use that hardware):

| plant | from | what | default size |
|---|---|---|---|
| `status` | builder | $2002 reads see the PPU N dots later | 3 |
| `sprite0` | builder | sprite 0's leftmost N columns do not hit | 4 |
| `length` | builder | APU length counters load N too high | 1 |
| `mmc3` | builder | MMC3 IRQ counter reloads N too high | 1 |
| `dmc` | builder | DMC halts last N cycles longer | 1 |
| `preread` | model | every read sees the PPU N dots later | 1 |
| `nmi` | model | the vblank flag and its NMI come N dots late | 1 |
| `irqlate` | model | the APU frame IRQ flag is set one cycle late | 1 |
| `flip` | model | the low bit of audio sample number N is flipped | 100000 |
| `m3dot` | model | MMC3 is clocked N dots early | 1 |
| `openbus` | skeptic | PRG reads do not refresh the open-bus latch | 1 |
| `ppuwrite` | skeptic | PPU register writes land N dots early | 1 |
| `muted` | skeptic | pulse timers stand still while their channel is silent | 1 |
| `mmc5skip` | skeptic | the MMC5's sound is never stepped | 1 |
| `mmc5frame` | fuzz | MMC5 sound frame counter reloads N cycles late (`--mmc5fuzz` only) | 1 |

`--selftest` per ROM: three null runs (state every frame; no state; reload every 300) and every
plant. Pass = the null runs find nothing, and every plant is found, with no wrong record named,
on every ROM where it fired. The table also says where the BUS alone shows it (the model's bar:
at least 5 of 7 bench ROMs). `--selftest-from` merges the JSON of several processes.

`--mmc5fuzz` is the differential test for ticket t002: no game ROM in the set plays the MMC5's
sound, so it drives two MMC5 machines with the same random register writes, reads and clock
steps and compares registers, status reads, samples and state after every operation.

## Build flavours

- Default Workshop build defines `NES_TWIN`: the tap and census hooks are compiled in.
  With no tap attached each hook is one null test on the slow bus path.
- `dotnet build Workshop/BrokenNes.Workshop.csproj -c Release -p:NesTwin=false` compiles every
  hook out (the timed flavour; `--nestwin` and `--census` then answer rc 2).
- The app, Lite, Core and Web never define `NES_TWIN`.
