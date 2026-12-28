# NES FIX cores: owed dots and tile runs (VR sprint, 2026-12)

Three more switches of the NES-LAZY family (`NesLazySwitches` in `Windows/NesEmulator/board/Bus.cs`), on by default. All three give exactly the
picture, samples, save states and bus timing of the per-cycle code, which stays in place as the reference and for every machine they do not cover.

| switch | where | what |
|---|---|---|
| `PPUDEBT` | `Bus`, `NES.RunLazyInstructions` | the PPU's dots are owed and run in one call |
| `PPURUN` | `PPU_FIX.StepLump` / `RunGroup` / `RunTiles` | inside such a call: 8 dots (a tile) at a time |
| `APURUN` | `APU_FIX.StepRuns` | APU cycles in runs between two samples / timer events |

`NESLAZY_PPUDEBT=0` (and so on) turns one off, `NESLAZY=NONE` all of them.

## PPUDEBT

A CPU cycle is a few additions and one compare with `lzStop`, the first cycle at which something is due:

- the PPU's next event, `PPU_FIX.NextEventAt()`: lines 240, 241 and 0 beginning, the vblank NMI at 241:1, an MMC3 clock (dot 261 of a rendered line);
- the APU's horizon (`APUDEBT`), or a DMC DMA waiting for a read.

The access that reaches it goes through `LazySlowTick`, which does what `PreciseTick` does, in the same order. So an NMI or IRQ is still raised inside the same
bus access, at the same dot. `NextEventAt` may be early, never late.

The PPU is levelled (`SyncPpu`) before anything looks at it or changes what it draws: $2000-$3FFF, cartridge writes (not the plain RAM at $6000), OAM DMA puts
outside the vertical blank, the debugger's tap. The whole mode is left (`EndLazyPpu`) before every callback and at every way out of the loop, crash included.

Not used, so the per-cycle loop runs: other CPU / PPU / APU cores (subclasses included), MMC5, boards with a CPU-clocked IRQ, Butchering mode, a debugger hook
or tap, the instruction tracer, register observers, ImagineFix.

**New PPU behaviour that the CPU can see by itself (not by reading a register) must be added to `NextEventAt`.**

## PPURUN

`Step()`'s dot-by-dot code is still the only place that does lines 240-261, dots 257 and 338-340, an MMC3 line before its clock, a $2006 copy in flight, and any
tile cut by a register access. `RunTiles` leaves every latch (shifters, `bgPatternAddr`, `fetchAddr`, v) as the eight single dots do.

## Checking a change

    Workshop --nestwin --preset all --switches LOOP,MMC5DEBT,PRGPAGES,APUDEBT,CHRPAGES,PPUDEBT,PPURUN,APURUN

Reference = all switches off, compared every frame. Two planted errors prove it looks: `--plant ppuhorizon` (events one dot late) and `--plant pixel` (one pixel).
