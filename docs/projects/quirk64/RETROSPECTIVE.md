# Quirk 64 retrospective: building our N64 emulator

Written 2026-11-29 as the first step of Quirk 64, the future N64 game that reimplements, on purpose, the game-specific hardware quirks that made accurate N64 emulation hard. This is mostly a look back at our own work. Every quirk is a row in [LEDGER.md](LEDGER.md) (IDs like Q050); the evidence key is at the top of that file.

## Where the work happened

- The core (cor64, with parallel-rdp for the RDP) was built in the cer64plus project, `C:\Users\philt\Desktop\cer64plus` (cor64 git, cer64plus main `2fa17d7`). It was merged into BrokenNes as `ad7f20d3`, and main moved to `4e296747` on 2026-11-20. Only about 30 N64 commits came after that in BrokenNes.
- The record of what was hard is in the per-lane findings (`cer64plus\findings\compat_lanes\<lane>_findings\FINDINGS.md`, about 95 lanes), the main lane log `cer64plus\cor64\findings\FINDINGS.md`, the SM64 bring-up "hills", and `integration\brokennes\KNOWN_ISSUES.md` (open at the merge).
- The per-game rules we ended up with live in `third_party/cor64/src/cor64/Session/GameDb.cs`, plus per-game sets in `ParallelRdp.cs`, `Video.cs`, `CartSave.cs` and the joybus code. The size of that table is itself the main finding of this retrospective.
- After the merge, fleet sweeps (`C:\BrokenNes-work\n64\fleet\SUMMARY.md`, `C:\BrokenNes-work\n64\revive\agg.json`) flagged 63 of 348 games, mostly for speed on the Intel HD 630 boxes rather than for compatibility.

One early decision shaped everything: we used a low-level RSP and the parallel-rdp LLE renderer from the start. That is why the classic HLE pain (custom microcode, framebuffer effects) mostly did not hurt us, and why our hard problems were elsewhere.

## The hardest areas, in order

### 1. Timing ratios, and our own speed shortcut

The largest family of game-specific trouble was guest timing: how much CPU work, how many Count ticks, how many RSP instructions and how much DMA time fit into one VI field.

- **Count rate.** cor64 counts 1 Count tick per instruction and has no cache or RDRAM stall model, so our boot is faster than a real console. BattleTanx calls osContInit before its timer list exists and only survives because a real boot is already past 500 ms (Q076). FIFA 64's init loses a race to a timer thread (Q077). Gauntlet needs Count x2 for its pak notice (Q050). mupen64plus ships a per-game CountPerOp table for the same reason, and we rediscovered it game by game.
- **FASTER_VI.** Our default sped up the VI so that one CPU step stood for 11 cycles of VI time. That cut the CPU and RSP budget per field by 11x and made OS time run 5.5x slow against the VI. It caused RSP starvation in Wave Race 64, Majora's Mask and Banjo-Tooie (Q015), dropped inputs in games whose logic is not VI-locked (Q080), CPU-bound per-field work that never caught up (Cruis'n Exotica, Q079), striped frames (Q082), a 10x longer SM64 cold boot (Q083) and lost-progress hangs whose cause we never found (Q081).
- **Instant DMA.** PI and SI DMAs completed inside the register write, and that changes how libultra's threads interleave. Toukon Road lost a thread to an interrupt arriving on the store that started the DMA, GT 64's pad thread starved the RSP thread (Q071), Rat Attack read a pointer before it was set (Q072), DK64's shared timer queue was corrupted (Q073), and Lamborghini's race data overwrote a display list the RSP had not read yet (Q074).
- **Count/Compare wrap.** Timers armed across the 32-bit wrap never fired, which froze Blast Corps, SF64, Conker and BT after long play (Q075).

What it taught us: each of these was fixed with a per-game knob (Count scale, VI cap, RSP scale, DMA duration), because the general fix changed SM64's golden hashes. That left a long tail of GameDb rows. The real lessons were to certify at VI_SPEEDUP=1, and that a speed trick must keep every clock ratio intact or it will create dozens of fake quirks. For Quirk 64, the useful part is that timing-dependent races are real N64 behaviour. A game that depends on DMA time, Count rate or the VI beam (Q005) is a strong accuracy test.

### 2. VI register semantics that games poll or rely on

These were small register details, and each one blacked out a famous game:

- the interlace field bit in VI_V_CURRENT for Factor 5's one-field-per-frame rendering (Q001),
- VI gamma left on by Star Fox 64 and others, so Corneria looked like night (Q002),
- RE2's stride, where hardware always strides by VI_WIDTH even when the visible span is wider (Q004),
- VI_CURRENT having to sweep the whole 525-line field for Roadsters and Puzzle League (Q005),
- PAL region and 50 Hz (Q006).

What it taught us: the VI is not a passive scan-out. Games read it back and author their art for its gamma and dither stages.

### 3. CPU reading what the RDP is still drawing

This was the main GPU-side difficulty, and it came from our design. parallel-rdp runs deferred on the GPU, so a CPU or DMA read of RDRAM could race the batch still being drawn. RE2, Blast Corps, Dr. Mario and many others became non-deterministic depending on host timing (Q030). We went from a per-game full-sync list, to finishing the batch on the DP-interrupt ack (DPACK), to a general readback guard: page tables of in-flight writes, then exact byte ranges, costing about 1%. After that, the famous framebuffer effects (MK64 jumbotron Q031, Snap scoring Q032, pause backgrounds and blur) worked. Pokemon Snap's photo score changes with the guard on or off (3300 vs 3070), which makes it a free sync benchmark.

Banjo-Tooie added the strangest RDP behaviour we met: the DPC_STATUS freeze bit, a ring-buffer command list with DP_END below CURRENT, and a microcode spin of about 1M loops per frame (Q033). DKR feeds the RDP from RSP DMEM over XBUS (Q034).

### 4. Boot, CIC, bus and memory-map edge cases

- CIC-6103/6106 IPL3s jump 1 or 2 MB before the header entry (Q065). The 6105 needs a challenge/response and starts its own RSP program (Q066).
- Gauntlet Legends hides a checksum routine at the TLB-refill vector, so any refill we took by mistake was a certain hang. We were taking refills because our TLB VPN2 was 8 bits short and kseg2/kseg3 entries never matched (Q050, and Paper Mario's overlays Q051).
- Traveller's Tales games map to physical 0x80000000 by mistake (Q052) and rely on the PI bus latch returning the word just written to cart space (Q090).
- 64DD probes expect open-bus echoes of the address (Q091). JFG probes empty domain 2 (Q092).
- Header CRC checks (Q069) and warm reset with RDRAM kept (Q070). The audit for this write-up found that the Q069 fix was lost in a later cor64 merge and never reached BrokenNes (M12).

What it taught us: the boot and bus "nothing is there" cases are part of compatibility. Open bus, latches and checksums have to be modelled, not stubbed to 0.

### 5. Single-instruction CPU and RSP semantics, one game each

GoldenEye's `sllv` by 33 (Q053), Yoshi's DSRA sign bit (Q057), libultra's lazy FPU context in SM64 and Kirby (Q056), RE2's LFV/SFV in its FMV microcode (Q010), and SM64's unaligned DMEM load in Fast3D (Q011). Each was one wrong edge case that only one game exercised. JFG's RSP branches on DPC_CLOCK's low bits (Q013).

What it taught us: differential checkers found these much faster than staring at symptoms. They were a Python MIPS replay (msim.py, which found the sllv bug at step 1060), the CpuRef ares-semantics checker, and hash comparison of interpreter vs IL vs native x64 (which isolated Kirby's delay-slot bug).

### 6. Accessories and save detection per cart

Saves and accessories had to match each cart exactly: the save type (DKR 4K EEPROM Q100, Kirby "no EEPROM" Q101, JFG FlashRAM Q102, the FlashRAM ID and addressing Q103), the cart RTC (Q105), the VRU (Q107), the Transfer Pak (Q108), Jeopardy refusing a fourth controller (Q106), and Chameleon Twist mistaking our default Controller Pak for a broken Rumble Pak (Q109). Small work each, but every game here hard-stops without it.

### 7. Speed of honest games

Some games are simply heavy or never idle. Doom 64's yield ping-pong and other poll loops (Q060), GoldenEye's TLB-mapped code (Q054), Duke's 64-bit helpers (Q061), and Racer's flat CPU load (Q059). Exact poll-skip fast-forwards with identical output hashes worked well. Racer is still the slowest game.

## The debugging recipe that worked best

Reading libultra's OSThread, OSTimer and OSMesgQueue structures out of RAM dumps (threads.py, q.py) solved more hangs than anything else. Many apparent "TLB exceptions" were symptoms of corrupt OS lists caused by timing (Q073, Q075, Q076), not TLB bugs.

## False quirks

Two "RDP bugs" were the games themselves: Naboo's white sky is correct frustum culling by Factor 5's microcode, proved with a new RSP instruction tracer (Q012), and Quake II is dark because gamma is off (Q003). Knockout Kings' "upside-down fighter" was its knockdown camera (Q082), and Pocket Monsters Stadium's "ignored A" was navigation (Q098). Each cost days. Rule: check the game's own data before blaming the renderer.

## Our own mistakes

These are kept separately in the ledger (M01-M12) because they first looked like N64 quirks: picking bad ROM dumps, .NET saturating float casts, host byte order in four places, a wrong PIF controller type, an IL argument not pushed, the JIT block cache inside savestates, a static clock counter, a parallel-rdp memory leak, two emulators sharing one GPU on the fleet, noisy speed A/Bs on the shared dev PC, a lane merge that silently dropped another lane's fix (M12), and above all the FASTER_VI shortcut.

## What still fails

- **Dezaemon 3D:** black stage playfield, unknown gfx ucode DC3C65D7C985B290 (Q017, KNOWN_ISSUES #1).
- **Robotech: Crystal Dreams:** audio dies for good around frames 6300-7100 (Q096, KNOWN_ISSUES #2).
- **Stunt Racer 64:** black rectangle on the track (Q036).
- **RDP fill-rate slowdown:** the model is off by default, so MM's file menu runs at 60 fps instead of ~30 and MK64 3-4P is not slowed (Q035).
- **Lost-progress hangs under reduced CPU per VI** (SSSV, Hercules, Shadow Man): capped per game, root cause unknown (Q081).
- **Hey You, Pikachu!:** no speech (Q107). **Mario no Photopie:** SmartMedia is out of scope (Q110).
- **Majora's Mask:** File 1 shows empty after reset, probably game behaviour, unverified (Q104).
- **Racer:** speed and the LAZYBR divergence (Q059). **Public Domain carts:** code in DMEM not compiled (Q058).
- **BattleTanx: Global Assault:** the lane notes disagree on whether Start on the title works; recheck (Q076).
- **Stale header CRC carts (Bomberman 64 Arcade Edition):** the CRC rewrite (4a51e4c) was dropped by merge f76f935, so on BrokenNes they are expected to sit in IPL3 again (not re-measured); port it back and re-check (Q069, M12).
- **Battlezone:** gameplay audio never checked (blocked at the Rumble Pak prompt; KNOWN_ISSUES #3). This is an open check, not a quirk.
- **Fleet:** a rare rc=139 crash, about 1 in 350 runs (M09).

## Web supplement (minor)

No new web search was done for this write-up. The web rows reuse URLs from our agents' 2026-11-14 quirk research (`cer64plus\findings\quirks\QUIRKS*.md`, which covered 203 quirks across 30 certified games: 93 handled, 12 missing, 92 needing a test, 6 not applicable) and one later web-only pass. We found no ranked "most popular quirks" list. The best sources were the GLideN64 author's blog, ares release notes and the mupen64plus source.

What the web adds:

- **Depth and framebuffer tricks** we have not tested yet: OoT's sun flare reads Z (Q038), MM's Lens of Truth saves and restores the depth buffer (Q039), Mario Golf keeps the last frame in Z (Q041), Pilotwings and ISS64 draw shadows into Z (Q042), plus Mario Tennis and NFL QBC98 (Q043), BK's jigsaw and Kirby's shatter (Q044), Yoshi's CI8 buffer (Q047), F-Zero X's copy-mode bars (Q048) and Conker's 8-bit shadow buffer (Q049). These are the best Quirk 64 candidates we have not yet met ourselves.
- **Custom microcode** (Factor 5 Q018, Boss Game Studios Q020) is famous because HLE has to reverse-engineer it. On LLE it ran without changes.
- **Timing** that ares fixed and we have not modelled: RSP scalar-unit stalls for DK64 and BT (Q022), PI DMA timing for JFG and Mickey's Speedway (Q085), and RSP DMA during long blocks for Tarzan (Q086).
- **Hardware slowdown as design:** GoldenEye smoke and SF64's Andross line (Q035).

Libretro's ParaLLEl team says 90-95% of remaining N64 problems are at the RDP level. Our experience was the opposite, because we used LLE parallel-rdp from day one: our hard bugs were CPU, TLB, VI, timing and DMA.

## What this means for Quirk 64

The quirks that best separate an accurate emulator from a convenient one are:

1. timing races (DMA time, Count rate, VI beam, Count wrap),
2. CPU readback of RDP colour and depth,
3. VI field, gamma and stride,
4. bus echoes and anti-tamper checks,
5. rare instruction edge cases.

Pure custom microcode matters to HLE, but an LLE emulator gets it for free. The ledger's mechanic-idea column is the starting list.
