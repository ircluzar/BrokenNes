# Briefing: Kung Fu (NES, U) [!]

*Generated from the catalog record by script, with no model. Sources: the catalog record, playbook-nes.md, the T2 movie marks, the screenshots.*

## The game
| | |
|---|---|
| sha1 | `24a25f9dc3227687239fca9e7bbb1f1b7664d6dd` |
| ROM | `X:\EMULATION\Nintendo Entertainment System\Kung Fu (U) [!].nes` (40,976 bytes, verified) |
| Mapper | 0 (NROM), PRG 32 KiB, CHR 8 KiB |
| Cores to use | CPU_FIX / PPU_FIX / APU_FIX (BrokenNes 0f3b981e) |
| Current grade | **OK** (tier 2) |
| Reference | Mesen 2.1.1, offset 0, 13 checkpoints |

## Emulation trust
- **Lockstep against Mesen is clean** (nes-fix-r1, 2026-11-16): nametables, palette and OAM are identical over all 1,313 frames of the T2 movie.
- **Ignore the earlier "picture diverges from frame 1073":** it came from the old harness feeding Mesen its input a frame off, not from BrokenNes.
- **Anything odd you see is the game, not the emulator.**

## Known route (from the T2 movie)
| Frame | Event |
|---|---|
| 60 | Start of play input |
| 427 | Title: press **Start** |
| ~840 | The intro card ("READY") advances by itself. Inputs before this are ignored, so don't spend steps on it |
| ~1040 | Floor 1 gameplay: walk, attack first enemies |
| 1253 | Furthest point reached (first floor fight) |

- **Movie to replay to the furthest point:** `T:\BrokenDev\Catalog\tas\nes\24a25f9dc3227687239fca9e7bbb1f1b7664d6dd.bnm`
- **T1 run:** `...\screenshots\nes\24a25f…\t1\t1.bnm`, 11,340 frames, blind generic input (`generic-v1 start@60`)

## What to expect (from the players' notes)
- **The intro card ignores input** for about 110 frames after Start. Wait it out.
- **The HUD timer** runs from 1910 down. Earlier "timer 1 second apart" notes were the harness, not the game.
- **Controls verified:** walk, attack, stage intro.
- **Not reached yet:** the end of floor 1 (boss), floors 2-5.

## Playbook (NES, generic)
- **Presses:** use 10-frame presses with a retry. A press during a fade is often dropped.
- **When the picture is static:** try a 240-300-frame idle wait before assuming a freeze.

## RAM variables
*None yet. No dossier for this game. Research public RAM maps (Data Crystal, TASVideos) before playing, and save them as a dossier.*

## Evidence
- **Screenshots:** `T:\BrokenDev\Catalog\screenshots\nes\24a25f9dc3227687239fca9e7bbb1f1b7664d6dd\t1\`
- **Grade history:**
  - T2 Jank (harness)
  - lockstep clean, re-graded OK (2026-11-16 06:27)
  - T1 OK (2026-11-16 19:01; blind play leaves the reference at frame 4140 because the input isn't frame-locked, which is expected)
