# x86census: which x86 instructions are still interpreted, and why

`X86_INTERPCENSUS=1` (Windows/NesEmulator/x86/I386.InterpCensus.cs, x64 megasprint lane L10) makes `Workshop --x86boot` count
every Exec1 step that ran no compiled block, by physical address and by reason, per VGA frame. Off by default; off = by design no code
left on any path (static readonly test) and no instance field added.

    set X86_INTERPCENSUS=1
    set X86_JITSYNC=1                      (deterministic: compiles in line, two runs give the same hash)
    set X86_INTERPCENSUS_OUT=C:\out\sc98   (prefix; default "interpcensus" in the working folder)
    set X86_INTERPCENSUS_WARM=600          (first frame of the warm window; default 600)
    BrokenNes.Workshop.exe --x86boot --machine WIN98-P166 ... --loadstate STATE --frames 2000

Off: the picture / sound hashes and the golden suite are identical to a build without the census. The speed with the switch off has
not been timed against the base build (the test is a static readonly bool, false, and no instance field is added).

Add `X86_TIMEPROBE=1` for wall ticks per reason and per address (ns per interpreted step; the probe's own cost is printed).

## With other switches (each case prints one `interpcensus:` line on stderr; nothing is silent)

- `X86_JITCENSUS` + `X86_INTERPCENSUS=1`: **refused**. Both censuses wrap the same Exec1 step and block-run sites, so they cannot run
  together. The JIT census runs with all its data; the interpreted census stays off, writes no files, and prints
  `interpcensus: REFUSED: ...`. Run them in two separate runs.
- `X86_TIMEPROBE=1`: Exec1 steps go through the census step, not the timeprobe's own. The census step fills the timeprobe's tables
  the same way, so its lines stay right: `Exec1 steps`, `steps without a compiled block`, `by decline path` (same slots: 0 = no
  lookup / page miss, which holds skip-run, page-edge, uncached and gated steps; 1-6 = JitTry's decline path) and `top by first byte`.
  Checked on qdos, 2000 frames, X86_JITSYNC=1: all these counts equal a plain X86_TIMEPROBE run. Exec1's total time includes the
  census bookkeeping, so take the interpreted share of Exec1 from a plain TIMEPROBE run (`x86census.py split RUN.txt`).
- `X86_TIMEPROBE=1` or `X86_JITSTAT`: a block that declines in its prologue counts as a block run, not as `prologue_decline`
  (their wrappers run the block; 7-31 such steps per 2000 frames).
- `X86_IPAGE=1`: the census step does Step1's page link first (same call), so reasons are classified on the page state Step1 sees.
- A second CPU in the same process is not censused (one census per process, the first CPU owns it); printed once.
- Not censused at all: the 8088 / 286 prefetch-queue models, the debugger loop, X86_IDLEPROF.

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
