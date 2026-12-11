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
