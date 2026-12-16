# Nintendo 64: supported games (release round 4, final, 2026-12-16)

Requirements: the BrokenNes 2 desktop app on an x64 Windows PC, with a Vulkan GPU for the default parallel-rdp renderer.
Problems and unsupported hardware: KNOWN_ISSUES_N64.md.

## Final sweep (main b064b14e, 2026-12-16)
All 353 archives of the library, catalog `run_one.sh` (per-game nav script when there is one, else smoke2), probe_lock, one
emulator per PC on six leased i3 PCs (EMERALD, DIAMOND, CORAL, OPAL, SAPPHIRE, ZIRCON).
- **350 PASS, 3 FAIL, 0 crash, 0 hang.** The 3 FAILs are the 225 s deadline only (too slow): GameBooster 64 (non-game),
  Kuiki Uhabi Suigou, Star Wars Episode I Racer. The same 3 as the 12-14 sweep and the L5b sweep.
- Screens checked by eye (contact sheets of the last shots, plus full runs for every static or dark ending).

## Library status (337 games, non-game carts excluded)
| status | games |
|---|---|
| reaches gameplay | **315 (93.5 %; release bar 85 %)** |
| stops at a menu, harness (listed in KNOWN_ISSUES) | 9 |
| Japanese text, not graded | 3 |
| other, listed with a reason | Dezaemon 3D (playfield fixed, catalog script stops at its menus), Mario no Photopie (SmartMedia), Pokemon Puzzle League (catalog run stops in the HVQM intro movie: frozen frame; same on the 12-10 build) |
| crash or hang | 0 |
How 315 is made: 247 baseline (smoke catalog v1+v2) + 68 from the L1 regrade + Stunt Racer 64 (now races with nav3)
- Pokemon Puzzle League (baseline INGAME, see above). The other 246 baseline games: no regression found.

## PEARL (held worst-case box: i3-7100T, HD 630) final benchmark, cold boot 3600 frames x3
| game | % real time |
|---|---|
| Super Mario 64 | 181 (178-182) |
| GoldenEye 007 | 148 (133-149) |
| Perfect Dark | 71 (70-71) |
| Star Wars Episode I Racer | 104 (102-105) |
| Mario Tennis | 100 (100-101) |

## Certified (bit-exact gate, saves and save states: UAT/n64/compat/games.tsv)
Standard: Super Mario 64, Mario Kart 64, Star Fox 64, Ocarina of Time, Wave Race 64, Super Smash Bros., Diddy Kong Racing,
Mario Party, Kirby 64, Yoshi's Story, Pokemon Snap, GoldenEye 007, F-Zero X, Mario Tennis, Dr. Mario 64.
Hard: Majora's Mask, Perfect Dark, Donkey Kong 64, Conker's Bad Fur Day, Banjo-Tooie, Jet Force Gemini, Rogue Squadron,
Battle for Naboo, Indiana Jones and the Infernal Machine, World Driver Championship, Resident Evil 2, Pokemon Stadium 2,
Blast Corps, Pilotwings 64, Excitebike 64.
Save-state round trip across an app restart: 30/30 pass (25 exact, 5 equal to an in-process load: see KNOWN_ISSUES).
Battery saves across a restart: EEPROM 4K (SM64), EEPROM 16K (Yoshi's Story), SRAM (OoT), FlashRAM (Majora), Controller Pak
(Mario Kart 64, mechanism level), Dezaemon 96 KB banked SRAM (bus level).
Catalog checks: Rat Attack, Cruis'n USA, Cruis'n World, Hybrid Heaven, Duke Nukem 64, AeroFighters Assault,
Clay Fighter 63 1/3, All-Star Baseball 2000, 1080 Snowboarding, Cruis'n Exotica.

## Top 30
SM64, OoT, Majora, GoldenEye, Perfect Dark, MK64, Mario Party 1-3, Smash Bros, Banjo-Kazooie, Banjo-Tooie, DK64,
Paper Mario, Star Fox 64, F-Zero X, Wave Race, 1080, Pokemon Snap, Pokemon Stadium 1+2, Conker, Kirby 64, Yoshi's Story,
Diddy Kong Racing, Rogue Squadron, SW Racer, Mario Tennis, Mario Golf, Excitebike 64.
All reach gameplay (Pokemon Stadium 1+2 fixed in L1, Paper Mario Q051). Speed: Perfect Dark (68-73 % on the i3 fleet) is
below full speed, SW Racer and Mario Tennis are borderline (about 100 %): listed in KNOWN_ISSUES (user decision 2026-12-16).

## Plays with a notice (hardware not emulated)
Hey You, Pikachu! and Densha de Go! 64 (no voice: VRU), Pokemon Stadium 1/2, Mario Golf, Mario Tennis, Perfect Dark
(no Transfer Pak features), Tetris 64 (no Bio Sensor). 64DD disks do not play.
