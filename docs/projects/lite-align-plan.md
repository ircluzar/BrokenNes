# BrokenNes Lite alignment pass (plan)

> **Decided 2026-12-10 (user):** "align lite better with desktop so that we don't have to duplicate the tools across both versions. that way if we update the corruptor, butchering, slop, and other html modes, they would follow in lite."
> So every tool page (Glitch Harvester/RTC, Butchering, Corruption Slop, hex editor, the other html modes) is the ONE copy in Windows/Webmodules, linked into Lite's wwwroot at build time, never copied by hand. shared/webapi.js gains an in-browser transport, and the WebApiServer endpoint handlers move into transport-neutral shared C# that both the desktop HTTP server and Lite's JS-interop host call. L4 therefore hosts the desktop GlitchHarvester module through the shim instead of a new Razor CorruptorPanel. Open decision 2 below is answered: the shim.
> x86 turbo follows the real button (the model's slow and fast clocks, e.g. XT 4.77/8), being built in lane x86old.

## Goal
Make BrokenNes Lite work the same way as the BrokenNes desktop app:
- the same top-level menus, in the same order, with the same item names, adapted for touch and narrow screens;
- one modern corruptor panel built on the controller-standard style (knobs, sliders, displays, faceplates), using the shared corruption engine Lite already compiles;
- old DOS games at real-time speed on both desktop and Lite: 8088 and 286 models, a MHz picker and a turbo switch.

Each milestone can ship on its own. Each is proven by a Lite AOT build plus a browser check at desktop width and phone width.

## Desktop -> Lite menu mapping
Lite gets an app menu bar: a horizontal bar from 900 px wide, and a hamburger drawer below that. Each submenu opens as a bottom sheet on a phone. These sheets reuse the CoreMenuSheet pattern (44 px rows, close with ×, or tap outside the sheet).

| Desktop item | Lite today | Lite plan |
|---|---|---|
| **Emulator** > Load Rom | ROM Manager panel, Import | Emulator > Load ROM… (file input). ROM Manager becomes a sheet |
| Open .n98 / Install Windows game / Win98 games | missing | Open .n98 package… only. The install wizard is desktop-only, so leave it out (adapt) |
| Close Rom | missing | add |
| Recent Roms / Clear | ROM table (no recents) | Recent sub-sheet (stored in IndexedDB) |
| Pause/Resume, Reset | transport buttons | move into the menu. Keep the transport buttons, and the touch system row on a phone |
| Quick Load/Save, Load/Save State… | Load/Save buttons | Quick state = slot 0; State… = download/upload a file. WideMess greying stays as on desktop |
| Take Screenshot | missing | add (canvas toBlob, download) |
| Capture Bug (30 s) / Keep last 30 s / Bugs folder | Bug button | Capture Bug + keep toggle. Bugs folder → "Download last bug" |
| Debug Port | missing | defer (show the output in the Debug panel later) |
| Debug Windows > | Debug button (viewers.html new tab) | Debug Windows > list of the viewers. Each opens viewers.html#<viewer>. Timeflow and LAN share: missing, desktop-only |
| Capture Instrument | missing | desktop-only (no plugin) |
| Open Emulator Folder, Exit | n/a | leave out |
| **Console** > console list | console select | Console sheet with check marks |
| Game Boy look > | GB look select + invert checkboxes | move into Console > Game Boy look |
| Sega machine > | missing (only the FM patch select) | add (video standard, boards) |
| x86 machine > | missing (always Classic) | add, grouped as DOS / Win98 (see x86) |
| WideMess enhancements / test cartridge | WideMess block below the screen | move into Console menu |
| **CPU / PPU / APU** | CoreMenuButton + CoreMenuSheet (already the pick D layout) | top-level menu entries open the same sheet. Remove the strip buttons. Add the NES overlay card on long-press |
| **SHADER** + strength | Shader button + picker modal | SHADER menu sheet; add the Strength sub-list |
| **Config** > Display | 50/100 % scale + fullscreen overlay | Display: pixel perfect, aspect, nearest, zoom (desktop width only), Full Screen |
| Sound > channels / quality / buffer | missing | channels + buffer. Quality fixed by WebAudio (adapt) |
| Controllers > P1/P2, background input | Controls panel + Input page (twice) | single Controllers sheet. Remove the Input page or turn it into a redirect |
| Backgrounds / Background Effects | animated bg (fixed) | Backgrounds + scanlines/shadow toggles |
| Null Providers | missing | Debug Tools only |
| Emulation Speed (no limit, speed control, NTSC timing) | FF 3x + Performance panel | Emulation Speed: No limit, speed slider (controller standard), NTSC timing (+ restart hint) |
| Emulator Behaviors (crash behaviour, FPS/input) | crash select inside RTC | move here; FPS toggle |
| Synthesizer Mode | n/a | desktop-only |
| Debug Tools > | Debug panel (DebugUnlocked) | Debug Tools: benchmarks, compare, dump, SF tools, show locked items |
| **Tools & Activities** | RTC/GH/Imagine panels + mobile tabs | menu: AutoTAS (if a package exists, later), Activities (Butchering, Corruption Slop, ImagineBug, TimeJump later), Tools (Glitch Harvester, ROM Manager, Hex editor later). "Exit <tool>" while one runs. Same [Locked] gating |
| Webmodules | n/a | leave out (no WebView2) |
| **Legacy** | none | Deck Builder later. The two toggles map to the progression flags |
| BrokenDev | n/a | desktop-only |
| **Help** > About | Notices link | Help > About + Notices |
| **Volume** | missing | right-hand volume button: slider + mute, Genesis/SMS FM patch moved here |

## Corruptor modernization
1. **One component, two layouts.** Add Shared/CorruptorPanel.razor with tabs RTC / States / Stash / Stockpile / Imagine, matching the desktop GlitchHarvester tabs. Delete both duplicates: the mobile rtc-view/gh-view and the <details> panels. On a phone it fills the fullscreen panel slot. On desktop width it is a docked side panel opened from Tools.
2. **Controller standard in Blazor.**
   - Copy Windows/Webmodules/shared/controls/{controls.js,controls.css} into WebLite/wwwroot/controls/. A build step links them so there is one source of truth.
   - Add a thin Blazor wrapper, `<BnPanel Layout=… Params=… OnChange=…>`, that calls BNControls.createPanel through JS interop.
   - Params stay data (C# records serialised to the same {id,min,max,taper,steps} shape).
   - The knobs only move params. C# applies them to the engine, the same rule as desktop.
3. **In-process shim in place of HTTP.** Write `webapi-lite.js`, which uses the same function names as shared/webapi.js. It routes /api/rtc/*, /api/gh/* and /api/butcher/* to [JSInvokable] C# methods on a LiteCorruptionHost. That host wraps the code Lite already compiles: Corruptor, GlitchHarvesterEngine and Butcher/ButcherCatalog. This lets the desktop **ButcheringMode** and **CorruptionSlop** JS (effect-controllers.js, builtins/*.json, the full Slop with intermission) run nearly unchanged inside a Lite overlay div. They do not have to be rewritten in Razor.
4. **Faceplates.**
   - RTC: Intensity (log knob, 1-4096), Blast Type (stepped knob), a Domains LED grid, BLAST (big button), Auto (toggle), Let it rip, and a "Last" LCD.
   - Slop: the desktop faceplate as is.
   - Butchering: Strip view first. The Build view (drag grid) comes on desktop width only at first, because dragging on touch needs work.
5. **Parity extras:** Crash Behavior moves to Config. Add domain stats, Rename/Confirm modals, the same stash caps, and presets in localStorage under the desktop keys (`butcher.board.v1.<console>`).
6. **Undo safety:** a snapshot when a tool starts. "Exit & undo" reloads it, as on desktop.

## x86 items (desktop + Lite)
- **CPU models.** Add 8088 (4.77 MHz, Gen 0) and 286 (6-16 MHz, Gen 2) entries in I386.Model.cs.
  - 8088 is real mode only, with no 32-bit operations.
  - 286 adds 16-bit protected mode.
  - FlagsMask behaviour for bits 12-15 is set per Gen.
  - Update Ids, Parse aliases (8088, 8086, 286) and the CPI values.
- **Presets.** Add dos-8088 (XT, CGA/PC speaker), dos-286 (AT, EGA/VGA) and dos-386sx to PcConfig.All. Group the menu as "DOS machines" and "Windows machines".
- **MHz picker.** Each preset gets a stepped list: 4.77/8/10 for 8088; 6/8/10/12/16 for 286; 16/25/33/40 for 386; 33/66/100 for 486.
  - Store PcMachine + PcMhz. Pass preset.Cpu.WithClock(mhz) to PcSession, and stop non-classic presets overwriting it (PcSession.cs:47).
  - A change restarts the game. States from another clock are refused with a clear message.
- **Turbo.** A runtime toggle sets PcMachine.InstructionsPerSecond to model Ips or to unlimited/fast.
  - Keep it out of the save state (or restore the model Ips on load) so states stay compatible.
  - Desktop: Console > x86 machine > Turbo. Lite: the same item, plus a TURBO button on the PC touch system row.
- **Lite plumbing.** Emulator.Consoles.cs:198 passes pcMachine and the MHz from Lite settings (IndexedDB).

## Milestones (each one ships alone)
- **L1 Menu shell.** Menu bar plus drawer. Emulator, Console and Help menus wired to the existing actions. Old buttons stay hidden behind a flag.
  *Proof:* Lite AOT build. In the browser at 1280 px and 390 px, load a ROM, pause, reset, quick save/load and switch console using menus only.
- **L2 Core/Shader/Config menus.** CPU/PPU/APU/SHADER menu entries open the sheets. Config sheets: Display, Sound, Controllers (merged; Input page removed), Speed, Behaviors, Volume.
  *Proof:* change a core from the menu on NES and SNES, remap a key, set the volume, all at both widths.
- **L3 Controller standard in Lite.** controls.js/css linked, BnPanel wrapper, speed and volume moved to knobs.
  *Proof:* a knob drag changes speed. Wheel and keys work. Touch drag works at 390 px.
- **L4 Corruptor panel.** CorruptorPanel (RTC/States/Stash/Stockpile tabs) on faceplates, duplicates deleted, Tools menu entries.
  *Proof:* blast, corrupt & stash, keep, export/import a stockpile, and the output matches the old panel on the same seed.
- **L5 Shim + Corruption Slop.** webapi-lite.js, then the desktop CorruptionSlop module running in Lite with intermission.
  *Proof:* a Slop run of 3+ cycles, then Stop restores the game.
- **L6 Butchering Mode in Lite.** /api/butcher shim (reach, settings, stats, off, catalog, presets), Strip view, built-in presets, Exit & undo.
  *Proof:* the NES built-in preset makes the same frame hash as desktop for the same seed and frame. Exit restores the entry state.
- **L7 Butchering Build view + Imagine tab.** Drag grid on desktop width; tap-to-place on phone.
  *Proof:* build a board, reload, and the board persists.
- **X1 x86 models + presets (desktop).** 8088/286/386SX, grouped menu, MHz picker, turbo.
  *Proof:* a desktop build plus a timing check of an old DOS game at 4.77/8/12 MHz against reference speed (golden suite unchanged for existing presets).
- **X2 x86 in Lite.** Machine/MHz/turbo in the Lite Console menu, plus the TURBO touch key. DONE (branch lite-x86): Console > x86 machine lists PcMachinePreset.All as DOS / Windows groups (Windows = PCI board, greyed: desktop only), CPU clock (model ClockSteps), Turbo; prefs pcMachine / pcCpuClock; clock applied between frames.
  *Proof:* Lite AOT boots a DOS game on dos-286@12 and turbo switches speed live.

## Risks
- **WASM performance.** JS interop on every knob move and the Butcher per-bus hooks could cost frames on phones.
  - Batch param changes once per frame.
  - Measure FPS before and after each milestone on the brokennes-lite-maxspeed AOT build. Butcher hooks must cost nothing when off.
- **AOT build.** Trimming can strip the [JSInvokable] host methods and the reflection-built menus (Backgrounds, catalog).
  - Add DynamicDependency / trimmer roots.
  - Run a full AOT build at every milestone, not only a debug build.
- **Mobile width.** A 13-item bar does not fit.
  - Use a drawer below 900 px. Faceplates must reflow (U = 56 px cells → scale or wrap sections).
  - The Build-view drag is unproven on touch.
- **Shared-code drift.** Copied JS modules will drift unless they are linked from Windows/Webmodules.
- **x86 state compatibility.** New Gen handling must not change 386+ behaviour. Turbo must not leak into saves.
- **Progression gates.** Keep RtcUnlocked/GhUnlocked/ImagineUnlocked behaviour identical, along with the stage/displayOnly modes.

## Open decisions for the user (ranked)
1. **Menu form on a phone.** Choices: a hamburger drawer with sheets, or a scrolling top bar of tabs. *Recommended: a drawer below 900 px and a real menu bar above it, with the same names and order as desktop.*
2. **Corruptor UI build.** Choices: run the desktop webmodule JS in Lite through a shim, or rewrite it in Razor. *Recommended: the shim. One codebase, and Butchering and Slop come almost free.*
3. **Old Lite panels.** Choices: delete the <details> panels and the Input page when the menus land, or keep them behind a "classic layout" toggle for a while. *Recommended: delete them at L4 (corruptor) and L2 (input). No long-lived duplicate.*
4. **Turbo semantics.** Choices: "unlimited", or a fixed fast model such as 486DX2-66 IPS. *Recommended: a fixed fast model, so games stay playable and sound does not race.*
