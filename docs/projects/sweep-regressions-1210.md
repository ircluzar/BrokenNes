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

## (a) GBC LEGO Racers - c66fadac2, (c) SNES Captain Commando, (d) GBC Rayman / Puzzle Master
Not started in this session. Bisect results in bisect_lego/rayman/puzzle.log (rayman good-hash cfb10454, puzzle 8b032dc4,
lego 44679121 at frame 300).
