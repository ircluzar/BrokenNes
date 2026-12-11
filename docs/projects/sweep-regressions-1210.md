# Sweep regressions 2026-12-10 (open)

Bisect kit: C:/BrokenNes-work/bisect5 (probe.py, step.sh, isbad.sh, bisect_<game>.log). No fix shipped yet.

## (b) GB Batman - f97425b76 (OAM DMA bus conflicts)
Root-cause trail (debug build with conflict logging, Workshop --console-run, 300 frames):
- The game's OAM DMA routine is the usual HRAM one at $FFF0 (source $C0 = work RAM, wait loop LD A,$28 / DEC / JR NZ, RET).
  Stack is in work RAM ($CBxx), IME stays on during the wait.
- First conflict: `W CBE4=FF pc=FFF6 pos=10 reg=C0 ly=146 dot=16 ie=07 if=02`: a STAT interrupt is taken inside the
  wait loop, its PC push lands in OAM, the vector fetch $0048.. from ROM (same DMG bus) reads OAM bytes -> crash loop at RST $38.
- Before f97425b76 the same interrupt is harmless (no conflict model), so the game boots. On hardware the push would
  also be lost, so the real divergence is EARLIER: on hardware the DMA must not be running at line 146 when the STAT
  interrupt fires (normal frames DMA at line 144-145; in the failing frame it runs late), or the STAT interrupt is not
  raised there. Next step: lock-step Mesen (installed) on batman.gb around the first failing frame and compare the
  line the $FF46 write happens on and the STAT/LYC state ($FF45 is reprogrammed by the handler at $0E0D/$0D94).
- Do NOT narrow the conflict model to fix this: it is backed by gambatte oamdma tests (+145 gbtests).
- FIXED (lane batman, 2026-12-10): the real divergence was the CPU's EI. The timer handler ($0050 -> $2FF8) ends EI;EI.
  Our EI always armed a delayed enable, so the second EI's enable survived the VBlank dispatch taken right after it: the
  VBlank handler ran with IME on, the pending LYC STAT (LYC=144) nested at $0040, the handler chain pushed the VBlank's
  OAM DMA to line 145 dot 396, and the next LYC STAT (LYC=146) landed inside the DMA. Fix: EI does nothing when IME is
  already on or an EI is already pending (SameBoy ime_toggle). Proof: frame 41 in `--gbrun --io-log` (new switch);
  batman probe hashes = pre-f97425b76 build 95fa43b6c (b96e4fa1/51c21c02/665ce92f/1a0112dc/735a3cc1);
  gbtests full sweep 0 verdict changes vs main (C:/BrokenNes-work/wt/gbt_main, gbt_fix); golden 222 pass 0 fail
  (C:/BrokenNes-work/wt/gold_batman.log). Not cross-checked in Mesen lock-step (root cause found from our own trace).

## (a) GBC LEGO Racers - lane lego, 2026-12-10: root-caused, NOT shipped (gbtests twin trade)
- What the game does: switches to double speed with the LCD off, writes LCDC=$81 in double speed, then polls LY every
  5 M-cycles (10 dots) for LY=153. Line 153 reads 153 for only 4 dots, so the poll phase decides whether it is ever seen.
  Since c66fadac2 (t016) the LCD-on write's half-dot pre-tick is swallowed by the still-off LCD and the next M-cycle runs
  one dot less: the LCD starts one dot late, every later read sees it one dot behind, the poll never hits 153.
- Two models fix LEGO (probe = 44679121 / 0d4cf78e / 0d4cf78e / 0d4cf78e / 9e5339ea, same as the good build at 300-2400):
  v1 "LCD-on not swallowed" (pre-tick after the write): gbtests 5295 -> 5293 cases (+12 / -14);
  v2 "half-dot phase as state, LCD-on in double speed puts the CPU back on the dot grid" (gambatte-style, state v11):
  5295 -> 5291 (+9 / -13). Gains in both: enable_display *_ds_2 (5), scx_during_m3_ds_5/8, scy spx09_ds_3; losses: the
  m3 twins t016 won (scx_during_m3_ds_2/6/7, bgtilemap spx08/09 _ds, scy spx09_ds_2, stat-mode-sprites-ds, m2int lcdoffds_2).
  These are exactly the t016 twin pairs (GB-TESTROMS/t016/RESULT.md "per-register write commit point" ticket): the m3
  tests sync on a mode-2 IRQ after a double-speed LCD-on, and their pass windows need the late LCD phase. Moving the write
  commit or the DS late-IRQ rule did not change them (tried). Needs the per-register commit / half-dot PPU ticket first.
- Artifacts: branch lego fa484d26 (v2, WIP, not for main); C:/BrokenNes-work/wt/lego.out (sw0 = main sweep, sw1 = v1,
  sw2 = v2, flips_v1.txt / flips_v2.txt, naive.patch = v1); probes C:/BrokenNes-work/bisect5/out/lego_v1, lego_v2.

### Lane lego, 2026-12-11: LEGO fixed on the branch, test-ROM gate holds, NOT landed (golden 220 / 2)
- v2 plus three calibrated offsets while the LCD was switched on in double speed (PPU_GB.DsLcdOnGrid, state v11): from line 1
  on, drawing 2 dots early, HBlank interrupt 2 dots after the last pixel, STAT mode 0 one dot early.
- gbtests on DIAMOND, main and branch on the same PC: 5295 -> 5300 cases, per case +5 / -0, monochrome unchanged
  (wt/lego.out/fleet_Main, fleet_G, cmpcase.py). LEGO probe = 44679121 / 0d4cf78e x3 / 9e5339ea.
- This is a FIT, not the half-dot picture clock the ticket asks for: about 35 variants were tried on the same ROMs that then
  judge it, so +5 / -0 is not independent evidence. (interrupt +3, mode 0 +1) also loses nothing (+3). Draw -1 / -3 were not
  searched with those offsets. LEGO is no check of the offsets either: v1 and v2 already fixed it without them.
- Golden: hb-gbc-zelda-dx and hc-gbc-shantae fail on audioHash only (pictures identical). Isolated: LCD-on fix off = both pass;
  old 4-dot sound round trip forced = no change. Both games switch to double speed once and never back, then switch the LCD on.
  So 10cb91bc's reason for re-recording Zelda (the sound unit's round trip) is wrong: it recorded the late LCD-on.
  Zelda is back to its pre-t016 hash 8D616C8E601F270D; Shantae is a new value, DA92FAB763F268AB (pre-t016 1B8ABA45B56A7263).
  Not re-recorded: needs a decision.

### Lane lego2, 2026-12-11: leak fixed, the two golden sounds checked against Gambatte and Mesen, still NOT landed
- Review bug: the calibrated offsets (DsLcdOnGrid) leaked into single speed after double-speed LCD-on -> single speed -> LCD-on
  (3 of 400 STAT reads at SCX 0 and 4; repro wt/lego.out/leak). The mirror bug too: a double-speed LCD-on after a trip through single
  speed did not get them. Now every LCD switch-on sets phase 0 and DsLcdOnGrid = DoubleSpeed. Four gbtests controls (built in memory)
  fail before and pass after.
- halfPhase MAY be true in single speed, on purpose (reason in BOARD_GB). Forcing it false there changes no case of the sweep, so no
  test ROM backs either choice.
- gbtests DIAMOND 5295 -> 5300, +5 / -0, monochrome 0 changes. State audit gb + gbc 94 supported, 0 broken; version 10 states of 4
  games load and draw the same 120 pictures as on main. LEGO probe good. Golden 220 / 2, only the two audio hashes.
- The sound: LCD-on fix off = both goldens pass (golden_lcdon_off.log). Write times of the sound / LCDC registers since the LCD
  switch-on, against Gambatte (BizHawk's libgambatte.dll, no firmware) and Mesen 2.1.1:
  Zelda DX, 588 writes with the same order in Gambatte: the branch is a constant 1 M-cycle (0.5 us) late on 577 and exact on 11;
  main is off by that 1 only on 432 and wanders (-265 .. +305) on 145; nowhere is main closer. Mesen does not decide here (77 / 61).
  Shantae, place within the frame: most common error branch 0 / main +1 M-cycle against both (exact: Gambatte 368 vs 214 of 1127,
  Mesen 324 vs 218 of 1107). Both our builds reach the title music one frame before both references: an older difference.
  Recorded sound: every Zelda onset sits at the same distance from Mesen's within 7 ms; main and branch differ by at most 3 ms.
  Pictures (no input, 1500 frames; the golden cases only compare the last one): Zelda's intro differs between main and branch in
  1059 frames (up to 539 pixels). Of 63 sampled, the branch equals Gambatte's picture of the same frame, all pixels, in all 63
  and main in none. Shantae: 28 frames, top line only, no side closer.
  Tools, logs: C:/BrokenNes-work/wt/lego.out (clk, gam, wrec, cmpg.py, modframe.py, piccmp.py, audio_compare.log, piccmp.log).
- Recommendation: re-record both hashes and land. Waits for the user's yes.

## (a) GBC LEGO Racers - c66fadac2, (c) SNES Captain Commando, (d) GBC Rayman / Puzzle Master
Not started in this session. Bisect results in bisect_lego/rayman/puzzle.log (rayman good-hash cfb10454, puzzle 8b032dc4,
lego 44679121 at frame 300).

## (d) GBC Rayman / Puzzle Master - verdict: NOT regressions (timing phase only), no fix
Lane rayman, 2026-12-10. Bisect (C:/BrokenNes-work/bisect5/bisect_rayman.log, bisect_puzzle.log):
- Rayman: first bad 4d48201d0 (t013 CGB speed-switch stall = 32,768 M-cycles). Frame stream 590-610 (out/rl):
  bad build is the good build delayed by exactly ONE frame, every picture identical (cfb10454 appears at 601).
  Frames 900/1500/2400 already matched. The longer, test-ROM-correct speed-switch stall costs one frame.
- Puzzle Master: first bad e05640273 (CGB+Color cart post-boot hand-over at line 144, DIV $1E9C; gambatte evidence).
  Frame stream 600-1000 step 4 (out/rl3): bad build runs the title animation a few frames ahead; the scripted
  Start at frame 630 then lands at a different game phase, so the PAUSE blink phase differs later. No corrupt
  pictures, same screens. (Shifting input +-1 frame does not recover the hash: offset is several frames.)
Both commits are test-ROM-backed accuracy fixes; reverting would lose gbtests passes. Mesen was not used to
arbitrate: cross-emulator frame alignment is not tighter than the 1-few frame phase in question.
Action: re-baseline the probe hashes for rayman (600) and puzzle (900+) to the current build; nothing shipped.

## (c) SNES Captain Commando - FIXED (lane capcom, 2026-12-10): power-on S
- The bisect "good" build was not good: 012d0d57f froze on a 3-colour picture (0ab2ff01 at every probe frame), and
  6a2ea9b77 (auto-joypad leaves the serial registers exhausted) only changed how the crash looked (blank, ff0de078).
  Both builds are already in RAM at frame 143 (`--snesrun --frames 143`: PC $28:2B75 on both).
- Trace (temporary per-instruction hook in SnesRunCli): at frame 143 an RTS at C0:07D3 with S=$00FE pops $00FF/$0100 and
  runs into RAM. The stack lives in page 0. Mesen lock-step (lua exec trace) shows S=$01FA in the same SPC-upload loop
  (C0:3340) where we had S=$00FB: the game never sets S, Reset keeps S's low byte, and our CPU_SFC started with S=0, so
  the stack began at $0100 and grew down over the direct-page variables. bsnes and Mesen power on with S=$01FF.
- Fix: CPU_SFC constructor sets S=$01FF (bc0f1171). Title/menu/attract demo now run; the copyright screen matches
  Mesen's frame 308 pixel for pixel (shape mask, 0 differing pixels). Probe (bisect5/out/capfix2.json):
  360a2e06 / 47abc243 / 21dc76ea / bdfefde7 / 55bb0b73 (300/600/900/1500/2400) - the new baseline; the old "good"
  hashes are a frozen screen and cannot be matched.
- Gates: --snestest cputest-basic/full + spctest Success 0 failures; --snes-state-test 145/5/1 and --snes-timing-test PASS,
  identical to main; golden 222 pass 0 fail (C:/BrokenNes-work/capcom/gold_fix2.log).
- Side note, not fixed: our SPC upload runs ~5.6% faster than Mesen's (IRQs enabled at frame 140 vs Mesen 148):
  394 vs 416 bytes per frame in the C0:3340 / SPC $067C handshake loop. The CPU side is clock-identical to Mesen; the
  difference is when an SPC port read sees a CPU write (reading the port ~5/8 SPC cycle before instruction end matches
  Mesen, but no principled model found; bsnes-style CPU read 4 clocks early moves it only part way). Logs/tools:
  C:/BrokenNes-work/capcom (hs_*.txt, mesen/*.lua, SnesRunCli.trace.cs).

## spillprof (2026-12-10): the x86 overlay spill cost found and fixed

Win2k soak (`--bugringmem --pc` st_k1, 4000 frames, `--disk-save`, SAPPHIRE): spill on 340 s vs spill off 319 s. Profile
(`X86_SPILL_PROF=1`, new counters in DiskImage, printed by `--bugringmem --pc`): one ReadFile per spilled sector cost ~85 us on the
i3; 274k of them on the emulation thread (23.3 s), 967k in the periodic disk saves' worker (27.5 s), SaveDiffAt 4.6 s. Spill-outs
(1 call, 0.1 s) and GC (pause ~1.05 s on vs 1.31 s off) were not the cost, so batching (branch spillbatch) could not help much.
Fix: the spill file is mapped into memory in 64 MB segments (each a DeleteOnClose temp file); a spilled sector read/write is a copy.
After: slot reads 274k calls 0.1 s, snapshot reads 0.3 s. Interleaved A/B on SAPPHIRE: main 338/333/334 s, fix 316/314/313 s
(= spill off). Bit-exact: state 5ec01a8f...cb52 at 1800 frames with spill default/0/32 MB. `--bugringmem` self-test OK, golden
suite 222 pass 0 fail (merged build). Logs: C:/BrokenNes-work/heavy/spillprof_ab (out_sp = profile, out_sp2 = exactness + A/B),
C:/BrokenNes-work/wt/spillprof_pub/gold. Open: SaveDiffAt still 2.9 s for one call on spill (0.7 s off): its per-sector
SlotArray allocations (journal path), small.
