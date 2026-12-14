# Known issues

Games that do not run correctly in BrokenNes, and why. Grades come from the automatic
compatibility sweep, which compares every game against a reference emulator (Mesen 2.1.1).

- **OK**: matches the reference.
- **Jank**: runs, with small differences. These are for information only and are not listed here.
- **Broken**: clearly different from the reference.
- **Nothing**: no picture, or the game does not start.

How to report a problem: on desktop, Help > Report a Problem makes a local folder (version,
system, game name and checksum, recent logs, a save state and a screenshot) and opens it.
Nothing is sent. Zip the folder and post it on the RTC Discord. On Lite, report on the RTC Discord.

## Release 1: NES, SNES, Game Boy / Game Boy Color

Sweep of 2026-12-12 (main faf51151), with the SNES re-checked on bfdf0427.

| console | titles | OK | Jank | Broken | Nothing |
|---|---|---|---|---|---|
| NES | 752 | 737 | 13 | 2 | 0 |
| SNES | 760 | 520 | 226 | 8 | 4 |
| GB | 682 | 541 | 135 | 3 | 2 |
| GBC | 273 | 184 | 83 | 4 | 0 |

### NES
- **Caltron 6-in-1**, **R.B.I. Baseball 3** (Broken): only the title checkpoint differs (raster
  stripes, fade timing). Every later checkpoint matches. A test-harness grade, not a bug.

### SNES
- **Street Fighter Alpha 2**, **Star Ocean** (Nothing): use the S-DD1 chip, which is not emulated yet.
  Black screen.
- **Tales of Phantasia** (DeJap translation, Nothing): a fan-translation hack with a copier header
  (48 Mbit ExHiROM), not a retail dump. Black screen.
- **M.A.C.S. Basic Rifle Simulator** (Broken): needs a Super Scope. It waits on the title screen for a
  trigger pull. The Super Scope is not supported.
- **The Blues Brothers** (Jank, accepted 2026-12-14): interlaced text is drawn from one field, so
  letters are half height. Interlace rendering is not supported; the game is playable.
- **True Lies**, **Ranma 1/2 Hard Battle** (Jank, accepted 2026-12-14): both emulators run the game;
  the remaining difference is a fade or blind-play drift (test-harness timing).
- **Michael Andretti's Indy Car Challenge**, **2020 Super Baseball**, **Ballz 3D**, **Battle Grand Prix** (Broken): both emulators run the game.
  The grade comes from a fade or a one-frame title offset, or from blind play drifting apart
  (test-harness timing). Not believed to be defects.
- **Kirby's Dream Land 3**: fixed 2026-12-12 (SA-1 BW-RAM write protection).

Peripherals not supported: multitap, mouse, Super Scope.

### Game Boy / Game Boy Color
- **Gameboy Camera** (GB, Nothing): the camera cartridge is not supported.
- **Sonic 3D Blast 5** (GB, Nothing): pirate cartridge, not supported.
- **Atomic Punk**, **Spiritual Warfare**, **Tetris Plus** (GB, Broken): not yet diagnosed.
- **Donkey Kong Country**, **Tony Hawk's Pro Skater**, **Looney Tunes Collector: Alert!**,
  **Marvin Strikes Back!** (GBC, Broken): the intro scenes are a whole scene ahead of or behind the
  reference. Likely a boot-time offset in the test harness. Donkey Kong Country passes its play,
  battery and save-state checks.

## Release 2: Master System / Game Gear

### Reference emulator (Mesen) Z80 timing difference, not a BrokenNes bug
BrokenNes uses the Zilog Z80 instruction timings. Mesen 2.1.1 uses slightly different lengths for some
instructions, so animations and random numbers can run at a different phase and the game looks
different at a checkpoint.

- **Dr. Robotnik's Mean Bean Machine** (SMS, Jank): confirmed. With Mesen's timings switched on in
  BrokenNes, the frames are pixel-identical to Mesen.
- **Impossible Mission**, **Pit Fighter**, **Rampage**, **Xenon 2** (SMS): suspected, not confirmed.
  They differ right after Start, the same pattern.

### Football games
- **American Pro Football**, **Walter Payton Football** (SMS, Broken): differ from the reference early
  (American Pro Football is already on the field while Mesen still shows a blue screen). The title
  boot-offset fix did not change them. Not yet diagnosed.
