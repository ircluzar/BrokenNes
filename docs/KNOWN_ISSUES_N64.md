# Nintendo 64: known issues (release round 4, final, 2026-12-16)

Final list for the N64 release (n64release/PLAN.md, bar accepted 2026-12-15; user decision 2026-12-16: "Settle the N64
release", the borderline-speed games are listed here instead of climbed further). Figures: lanes L1-L6 and the speed lanes
(2026-12-15/16), the final 353-game sweep and the PEARL benchmark on main b064b14e (see SUPPORTED_GAMES_N64.md).

## Where the N64 runs
- **x64 Windows PCs only**, in the BrokenNes 2 desktop app (decided 2026-12-10). On other PCs (ARM) the app still recognises
  an N64 ROM and says "N64 needs an x64 PC". It does not fall back to the slow IL engine.
- **Lite (browser)**: no N64. Opening an N64 ROM says "Could not start Nintendo 64: N64 needs an x64 PC: open this game in the
  BrokenNes 2 desktop app on an x64 Windows PC."
- The default renderer is parallel-rdp and needs a Vulkan GPU. Without Vulkan the software RDP is used (see Picture below).
- The IL engine stays the exact reference, reachable only through the developer switch `COR64_X64=0`.

## Speed: games below full speed on a low-end PC (known issue, not climbed further)
Measured on the i3-7100T fleet (2 cores / 4 threads, HD 630), cold boot 3600 frames, interleaved A/B on exclusive leases,
main with DPSPIN4 + LWLR + LAZYAI default on (n64release speed_rsp.md, speed_pd.md, speed_lazyai.md). 100 % = real time.
| game | i3 fleet | notes |
|---|---|---|
| Perfect Dark | 68-73 % | heaviest top-30 game; DPSPIN4 (+4 %) and native lwl/lwr (+3 %) are in |
| Kuiki Uhabi Suigou | 48-50 % | per-command RDP kicks; misses the 225 s sweep deadline (too slow, not a hang) |
| Bass Hunter 64 | 80 % | |
| FIFA 99 | 87-88 % | one RDP command per kick (4.4 M kicks per 1800 frames) |
| Star Wars Episode I: Racer | 97-101 % (borderline) | can miss the 225 s catalog deadline; playable, occasional slowdown |
| Mario Tennis | 101-102 % (borderline) | |
PEARL numbers (the held worst-case i3 box) for SM64, GoldenEye, Perfect Dark, Racer and Mario Tennis are in
SUPPORTED_GAMES_N64.md. Further gains need structural work (a register allocator with free scratch registers, a leaner
single-command RDP path); none of it is in this release.

## Hardware that is not emulated (said on screen, never silent)
| hardware | games | what you see |
|---|---|---|
| 64DD disk drive | Mario Artist series, SimCity 64, F-Zero X Expansion Kit, other disks | A `.ndd` file (or a file of a 64DD disk image size) is refused: "Unsupported: this is a Nintendo 64DD disk ...". Cartridges that only probe for the drive (F-Zero X, DK64, MK64) play normally: the probe reads open bus (Q091). |
| N64 Mouse | Mario Artist (64DD only) | Covered by the 64DD message. No cartridge needs the mouse. |
| Voice Recognition Unit (VRU) | Hey You, Pikachu! (NPGx), Densha de Go! 64 (ND6J) | Load notice: voice commands do nothing. The VRU answers as connected, so Pikachu reaches the field. |
| Transfer Pak | Pokemon Stadium 1/2 (all regions, CPSJ/CP2J too), Mario Golf, Mario Tennis, Perfect Dark | Load notice: the Game Boy cartridge features are not available; the rest plays. No notice when the developer switch `COR64_PIF_PAK=transfer` (or `tpak`) asks for the experimental Transfer Pak. |
| Bio Sensor | Tetris 64 | Load notice: plays without the heart-rate clip (no Bio Sensor game in the test library: header match untested). |
| SmartMedia card slot | Mario no Photopie | The game itself says the card is not inserted; the slot is not emulated. |
| Link cables | none | No N64 cartridge uses one. The Pokemon Game Boy link goes through the Transfer Pak (above). |

The notices come from `cor64.PIF.UnsupportedPeripherals` (game id lookup at load, no effect on emulation) and reach the app
through `IConsoleSession.LoadNotice` (desktop: window title note + console log).

## Picture
- **Stunt Racer 64 road (software RDP only).** On the default parallel-rdp renderer the race draws correctly (track, car, HUD;
  Q036 closed as not a bug). With the software RDP (`COR64_RDP=software`, or a PC without Vulkan) the road texture is black
  with a red band, later white. This is the general software-RDP texture defect below, not a Stunt Racer bug.
- The software RDP garbles some textures. parallel-rdp (Vulkan) is the default and is not affected. Not planned.
- Dezaemon 3D's black playfield is FIXED (RSP CFC2 sign extension, L2b). The catalog script still stops at its menus.
- **Pokemon Puzzle League**: in the final sweep the catalog run stops in the HVQM intro movie (one frozen frame, START does
  not skip). The 12-10 build (n64speed) does the same, so it is not a change of this release; the older v2 catalog grade
  said INGAME (script smoke2_start, not kept). Open, counted as not playing.

## Robotech: Crystal Dreams (VI floor)
- At a VI speed-up of 3 the game's script interpreter reads through a NULL pointer when PAUSE > PLAY A MISSION is chosen; the
  TLB refill never returns, graphics stop and the sound goes silent (the old "audio dies ~f6300-7100", Q096). This is IPC
  timing; hard cycle accuracy for it is not planned.
- Work-around in the core: the per-cart VI floor for Robotech (CRC1 75A0B893) is 4 (`Telemetry.ViSpeedupFor`, behind
  `COR64_INGFIX2_ROBOTECH`, =0 off). The app default of 11 is unaffected. With floor 4 the mission is reached.
- In the mission the engine hum is silent while the ship idles: that is the game's own logic (volume follows the throttle).

## Save states: 5 games continue "like a load", not like a continuous run
Save-state round trips across an app restart pass on all 30 certified games (exceptions 0; L4b). 25 are exact (loading after a
restart gives the same machine as never saving). In 5 games the restart run equals an in-process load of the same state, but
a load does not reproduce the continuous run bit for bit: **Mario Party, GoldenEye 007, Mario Tennis, Conker's Bad Fur Day,
Indiana Jones and the Infernal Machine**. The picture is the same; something a continuous run carries (poll-loop / quiet
caches, RDP guard state are the candidates) is not in the state. Not a save-file problem; no visible effect found.
- Paks and battery saves are not inside save states: the app loads the newest battery/pak file when the game opens.
- States made before f03ef625 load with the CP0 timer arm and the interlace field set to 0 (deterministic, but not the saving
  session's values).
- Hey You, Pikachu!: a state round trip differs 120 frames after a load (VRU state is not saved).

## Japanese text-heavy games (listed, not graded)
The generic catalog script cannot read Japanese menus, so these stop at story or name entry and are not graded:
64 Oozumou 2, PD Ultraman Battle Collection 64, Zool: Majou Tsukai Densetsu. They boot and run without crash or hang.
Dezaemon 3D's in-game save (Japanese menus) is checked at the bus level only (96 KB banked SRAM, all three banks).

## Harness stalls (not core bugs; listed with the reason)
These boot and run without crash or hang, but the catalog script does not reach gameplay: Pocket Monsters Stadium (J)
(entry select; the Stadium nav recipe is not ported yet), Choro Q 64 II (player select), Deadly Arts (pak menu), LEGO Racers
(build driver), Lode Runner 3-D (stage select), Midway Arcade Hits (attract mode), Milo's Astro Lanes (lobby),
Rainbow Six ("campaign not found", pak), Toukon Road 2 (wrestler select).

## Not planned
GPL code ports, IL engine speed, software RDP texture fixes, hard cycle accuracy for the Robotech IPC timing, GameBooster 64
and other non-game carts (Action Replay Pro, CD64 BIOS, GameShark Pro, public-domain demos).
