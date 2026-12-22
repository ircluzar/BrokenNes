# x86census: which x86 instructions are still interpreted, and why

`X86_INTERPCENSUS=1` (Windows/NesEmulator/x86/I386.InterpCensus.cs, x64 megasprint lane L10) makes `Workshop --x86boot` count
every Exec1 step that ran no compiled block, by physical address and by reason, per VGA frame. Off by default; off = no code
left on any path (static readonly test) and no instance field added.

    set X86_INTERPCENSUS=1
    set X86_JITSYNC=1                      (deterministic: compiles in line, two runs give the same hash)
    set X86_INTERPCENSUS_OUT=C:\out\sc98   (prefix; default "interpcensus" in the working folder)
    set X86_INTERPCENSUS_WARM=600          (first frame of the warm window; default 600)
    BrokenNes.Workshop.exe --x86boot --machine WIN98-P166 ... --loadstate STATE --frames 2000

Add `X86_TIMEPROBE=1` for wall ticks per reason and per address (ns per interpreted step; the probe's own cost is printed).
With X86_TIMEPROBE or X86_JITSTAT a block that declines in its prologue counts as a block run (their wrappers run the block).

Files: `PREFIX.frames.csv` (one row per frame), `PREFIX.addr.csv` (one row per address, most-interpreted first),
`PREFIX.summary.txt` (totals, share per reason, hash).

Reasons: `skip_run` (sequential skip: no entry lookup after a cold instruction), `never_hot_counting` / `never_hot_new`
(below JITHOT), `fetch_page_edge` / `fetch_uncached` (uncacheable fetch), `failed_form` / `prologue_decline` (declined form),
`pending` / `queued_now`, `invalidated`, `jit_gated`, and `ool_in_block` (an out-of-line instruction inside a compiled block:
not an Exec1 step, counted apart).

    python -I x86census.py report PREFIX --top 200 --md report.md
    python -I x86census.py same PREFIX_A PREFIX_B          (determinism: rc 1 when two runs differ)
    python -I x86census.py split RUN.txt                   (X86_TIMEPROBE log -> interpreted share of Exec1, probe-corrected)

Frozen run (MC0): states sc98_st_sbingame2, aoe_st_a23, gf256_q2_timedemo, voodoo_st_q16, qdos_p166_f4500, 2000 frames each,
X86_JITSYNC=1. Fleet script: C:/BrokenNes-work/x64sprint/L10/fleet/run.ps1.
