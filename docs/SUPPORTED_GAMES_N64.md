# Nintendo 64: supported games (DRAFT, release round 4, 2026-12-15)

Draft from lane L6 (n64release/PLAN.md). Requirements: the BrokenNes 2 desktop app on an x64 Windows PC, with a Vulkan GPU
for the default parallel-rdp renderer. Problems and unsupported hardware: KNOWN_ISSUES_N64.md.

## Library status (337 games in the user's library, non-game carts excluded)
| status | games | source |
|---|---|---|
| reaches gameplay | 247 (73 %, a floor) | smoke catalog v1 + v2 (UAT/n64/catalog), Paper Mario fixed (Q051) |
| boots, stops at a title/menu | 32 | same |
| boots, never driven past boot | 55 (35 boot-only + 20 never regraded) | same |
| crash or hang | 0 | 12-14 sweep: 350/353 archives PASS, 3 too slow only |

Release bar (accepted): at least 85 % reach gameplay, no regression of today's 247, every non-playing game fixed or listed
with a reason.

## Certified (bit-exact gate, saves and save states: UAT/n64/compat/games.tsv)
Standard: Super Mario 64, Mario Kart 64, Star Fox 64, Ocarina of Time, Wave Race 64, Super Smash Bros., Diddy Kong Racing,
Mario Party, Kirby 64, Yoshi's Story, Pokemon Snap, GoldenEye 007, F-Zero X, Mario Tennis, Dr. Mario 64.
Hard: Majora's Mask, Perfect Dark, Donkey Kong 64, Conker's Bad Fur Day, Banjo-Tooie, Jet Force Gemini, Rogue Squadron,
Battle for Naboo, Indiana Jones and the Infernal Machine, World Driver Championship, Resident Evil 2, Pokemon Stadium 2,
Blast Corps, Pilotwings 64, Excitebike 64.
Catalog checks: Rat Attack, Cruis'n USA, Cruis'n World, Hybrid Heaven, Duke Nukem 64, AeroFighters Assault,
Clay Fighter 63 1/3, All-Star Baseball 2000, 1080 Snowboarding, Cruis'n Exotica.

## Top 30 (release bar: Playable)
SM64, OoT, Majora, GoldenEye, Perfect Dark, MK64, Mario Party 1-3, Smash Bros, Banjo-Kazooie, Banjo-Tooie, DK64,
Paper Mario, Star Fox 64, F-Zero X, Wave Race, 1080, Pokemon Snap, Pokemon Stadium 1+2, Conker, Kirby 64, Yoshi's Story,
Diddy Kong Racing, Rogue Squadron, SW Racer, Mario Tennis, Mario Golf, Excitebike 64.
Open against the bar today: Pokemon Stadium (menu loop, lane L1); speed under 100 % on the i3 fleet for GoldenEye,
Perfect Dark, Mario Tennis, and SW Racer at 97-108 % (lane L5).

## Plays with a notice (hardware not emulated)
Hey You, Pikachu! and Densha de Go! 64 (no voice: VRU), Pokemon Stadium 1/2, Mario Golf, Mario Tennis, Perfect Dark
(no Transfer Pak features), Tetris 64 (no Bio Sensor). 64DD disks do not play.

Per-game grades will be filled in from the L1 regrade.
