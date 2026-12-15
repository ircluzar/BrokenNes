# Nintendo 64: known issues (DRAFT, release round 4, 2026-12-15)

Draft from lane L6 (n64release/PLAN.md, bar accepted 2026-12-15). The figures come from the 12-14 sweep (n64climb/ROUND2.md)
and the smoke catalog (UAT/n64/catalog). The L1-L5 lanes will change them; update this file when they merge.

## Where the N64 runs
- **x64 Windows PCs only**, in the BrokenNes 2 desktop app (decided 2026-12-10). On other PCs (ARM) the app still recognises
  an N64 ROM and says "N64 needs an x64 PC". It does not fall back to the slow IL engine.
- **Lite (browser)**: no N64. Opening an N64 ROM says "Could not start Nintendo 64: N64 needs an x64 PC: open this game in the
  BrokenNes 2 desktop app on an x64 Windows PC." (WebLite/Program.cs, since lane L6.)
- The IL engine stays the exact reference, reachable only through the developer switch `COR64_X64=0`.

## Hardware that is not emulated (said on screen, never silent)
| hardware | games | what you see |
|---|---|---|
| 64DD disk drive | Mario Artist series, SimCity 64, F-Zero X Expansion Kit, other disks | A `.ndd` file (or a file of a 64DD disk image size) is refused: "Unsupported: this is a Nintendo 64DD disk ...". Cartridges that only probe for the drive (F-Zero X, DK64, MK64) play normally: the probe reads open bus (Q091). |
| N64 Mouse | Mario Artist (64DD only) | Covered by the 64DD message. No cartridge needs the mouse. |
| Voice Recognition Unit (VRU) | Hey You, Pikachu! (NPGx), Densha de Go! 64 (ND6J) | Load notice: voice commands do nothing. The VRU answers as connected, so Pikachu reaches the field and its "Press the Z button" voice prompt. |
| Transfer Pak | Pokemon Stadium 1/2 (all regions, CPSJ/CP2J too), Mario Golf, Mario Tennis, Perfect Dark | Load notice: the Game Boy cartridge features are not available; the rest plays. No notice when the developer switch `COR64_PIF_PAK=transfer` (or `tpak`) asks for the experimental Transfer Pak. |
| Bio Sensor | Tetris 64 | Load notice: plays without the heart-rate clip. |
| Link cables | none | No N64 cartridge uses one. The Pokemon Game Boy link goes through the Transfer Pak (above). |

The notices come from `cor64.PIF.UnsupportedPeripherals` (game id lookup at load, no effect on emulation) and reach the app
through `IConsoleSession.LoadNotice` (desktop: window title note + console log; Lite never runs the N64).

## Games that do not reach gameplay yet (smoke catalog, by eye)
- 32 stop at a title or menu: 15 select/menu loops, 6 name entry, 4 Controller Pak prompt loops, 3 long intros, 2 freezes
  (FIFA 64 Q077 and Robotech Q096, both fixed since and waiting for a regrade), 1 pause menu, 1 too slow.
  Pokemon Stadium (U) and Pocket Monsters Stadium (J) are in this group (rental team / entry select loop).
- 35 were only checked to boot and 20 "no-boot" titles all pass the crash/hang sweep: they were never driven by a game-aware
  script. Lane L1 regrades them.
- Japanese text-heavy games the generic script cannot drive are listed, not graded.

## Picture and sound
- Black playfield or black screen: Dezaemon 3D (unknown microcode DC3C65D7C985B290, Q017), Transformers Beast Wars (black
  after select), Robot Ponkottsu 64. Stunt Racer 64 draws a black rectangle (Q036). Lane L2.
- Robotech: Crystal Dreams: sound dies around frames 6300-7100 (Q096 open part). Lane L3. Its IPC timing is not cycle exact
  and will not be made so.
- The software RDP garbles some textures. parallel-rdp (Vulkan) is the default renderer and is not affected.
- PCs without Vulkan (AMBER, QUARTZ in the fleet) cannot use parallel-rdp.

## Speed
- 31 titles run under 100 % real time on the i3 fleet (exclusive leases, n64climb/ROUND2.md), among them GoldenEye,
  Perfect Dark, Mario Tennis, Gauntlet Legends, Monaco GP. Star Wars Episode I Racer reads 97-108 %. Lane L5.
- Kuiki Uhabi Suigou and SW Racer missed the 225 s sweep deadline (too slow, no crash, no hang).

## Not planned
GPL code ports, IL engine speed, hard cycle accuracy for the Robotech IPC timing, GameBooster 64 and other non-game carts.
