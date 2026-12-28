# The Game Boy's lazy frame (VR mini sprint, 2026-12-28)

Goal: the stock Game Boy trio (CPU_GB, PPU_GB, APU_GB on BOARD_GB) faster in WebAssembly for VRUN64, with exactly the same
picture, sound samples and save states.

## What costs time in a frame
At double speed a frame is 35,112 M-cycles, and `BOARD_GB.Cycle()` advanced the timer, the serial port, OAM DMA, the picture chip and
the sound unit in every one of them. In all but about 2,000 of those nothing happens that the CPU or an interrupt line could notice.

## What changed
- **No garbage.** `PPU_GB.CC` held two lambdas that capture a parameter (Butchering mode's palette bus). C# makes the capture object
  when the method is entered, so every pixel made one: 23,040 objects, 550 KB a frame. They moved to their own method, `BentColor`.
- **Quiet M-cycles** (`BOARD_GB`, "the lazy frame"). After an M-cycle that ran in full, `Arm` computes how many of the next ones are
  certain to be quiet: no picture chip event (`PPU_GB.QuietDots`), no DIV-APU edge, no TIMA overflow, no OAM or HBlank DMA, serial
  transfer, held-back interrupt or half-dot write in progress. The CPU spends these on a counter. `Settle` runs them on the timer
  and the picture chip in one go before anything reads or changes those. A halted CPU skips them all at once.
- **Sound** (`APU_GB.TickMany`). The sound unit falls behind until a register access, a DIV-APU edge or the end of the frame, then
  goes from channel event to channel event. The mix sum keeps the float rounding of the old M-cycle by M-cycle sum (explained there).
- **Whole tiles** (`PPU_GB.DrawTiles`). When a Tick covers 8 dots or more and nothing can disturb the tile (no object due, no
  window start, not the line's end, Butchering mode off), it is drawn at once and the pipeline's state is left as dot by dot.
- **Direct calls.** `CPU_GB` calls the board directly when its bus is a BOARD_GB, and ROM reads use the mapper's two windows
  (`GbCartridge.RomWindow`) instead of a virtual call.

## When it is off
Outside `RunFrame` nothing is ever pending, so every tool that steps, reads or saves the machine sees what it always saw. Inside
`RunFrame` the old path runs when an instruction hook, a debugger hook, a DMA tap or the debugger's bus is armed (also when armed in
mid-frame), when Butchering mode is on, and with a foreign renderer, CPU, sound chip (GBS included) or CPU clock.
`Cycle()` is unchanged and still the one description of the hardware; the lazy frame only decides when it is needed.

## Traps found
- A channel's timer stops at the M-cycle its channel is switched off in. The sweep's overflow does that between register writes, so
  a running sweep calculation is always ticked M-cycle by M-cycle (found by the state comparison: Metroid II, Wario Land).
- A float product `level x 3` rounds, `x 1`, `x 2` and `x 4` do not. At single speed a sample that ends 1 or 3 T-cycles into an
  M-cycle was summed with a product by 3; `AccumulateRun` puts that rounding back.
