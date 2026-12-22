# Frozen JITCENSUS run definition (M0, lane L0, 2026-12-21)

Used by M3 (">=95% native") and MC0/MC1. Do not change it during the sprint.

- Bin: any build under test; baseline = ref8c05 (8c05d286).
- 5 states x 2000 frames, each `--x86boot ... --loadstate STATE --frames 2000 --framelog F`, machine args and state env exactly as in
  `reports/L0/m0_legs.json` (golden ids sc98, aoe, gf256, voodoo, qdos) and `tools/x64sprint/L0/legs_cen.txt` / `legs_g1.txt`:
  sc98_st_sbingame2, aoe_st_a23, gf256_q2_timedemo, voodoo_st_q16, qdos_p166_f4500.
- Env added: `X86_JITCENSUS=1;X86_JITSYNC=1;X86_CENSUSWIN=600-2000`. Windows: 0-600 (warm-up, compiles happen here) and **600-2000 (the measured window)**.
- Never time a census run. The census does not change the run: every census leg gave the same 2000 picture hashes and instruction counts as the plain leg.
- Deterministic: each state was run twice; both window hashes are equal in all 5 states (column "2 runs equal").
- Interpreted share (by instruction) = "uncompiled steps" of the window / guest instructions of the window (sum of the framelog instr column).
  "In compiled blocks" is 100 minus that; it still counts instructions that a block runs through an out-of-line helper, so for M3 the x64
  backend must report its own native count on top of this.
- Baseline census files: reports/L0/census/{sc,aoe,gf256,voodoo,qdos_p166}_census.txt; numbers as JSON: reports/L0/census/frozen_census.json.

## Baseline on ref8c05 (OPAL; gf256 on SAPPHIRE)

| state | window | census hash | 2 runs equal | guest instr | block entries from Exec1 | interpreted steps | interpreted share (by instr) | in compiled blocks | why: seq skip / JITHOT count / uncacheable fetch / entry failed |
|---|---|---|---|---|---|---|---|---|---|
| sc98_st_sbingame2 | 0-600 | AF2A83361B78681A | yes | 1275276309 | 8443761 | 50168310 | 3.93% | 96.07% | 38788497 / 10450170 / 813459 / 90073 |
| sc98_st_sbingame2 | 600-2000 | 1F8505FD9B8B2C8F | yes | 2980199761 | 21508095 | 36837594 | 1.24% | 98.76% | 27939056 / 6736080 / 1887976 / 251313 |
| aoe_st_a23 | 0-600 | 5591FBF02BBF78FA | yes | 1220032932 | 8673531 | 68450863 | 5.61% | 94.39% | 54541618 / 13174630 / 552655 / 140568 |
| aoe_st_a23 | 600-2000 | 8699EEC6FA8477A0 | yes | 2858263080 | 22268240 | 60899711 | 2.13% | 97.87% | 47185023 / 11990491 / 1310100 / 361382 |
| gf256_q2_timedemo | 0-600 | EA95BB65B7B1F5E3 | yes | 1288209903 | 15663736 | 61492448 | 4.77% | 95.23% | 49795973 / 10774129 / 894163 / 0 |
| gf256_q2_timedemo | 600-2000 | FAE447713304E745 | yes | 3010751765 | 36105598 | 46618924 | 1.55% | 98.45% | 36662728 / 7896204 / 2039480 / 711 |
| voodoo_st_q16 | 0-600 | 24FC720575916A51 | yes | 1128841346 | 10089202 | 35322528 | 3.13% | 96.87% | 29996223 / 5258608 / 53213 / 0 |
| voodoo_st_q16 | 600-2000 | 37B93DC352C98BA0 | yes | 2562599802 | 23455903 | 18589883 | 0.72% | 99.28% | 15129818 / 3375900 / 78067 / 0 |
| qdos_p166_f4500 | 0-600 | 1F063A6E7391CB43 | yes | 837128447 | 2185005 | 23736331 | 2.83% | 97.17% | 21021644 / 2561054 / 146383 / 0 |
| qdos_p166_f4500 | 600-2000 | AA8FC4A24D45592C | yes | 1844891294 | 5408278 | 2553150 | 0.14% | 99.86% | 1917824 / 483947 / 151320 / 0 |

Reading: by instruction count the IL JIT already runs 97.9-99.9% of the measured window in compiled blocks (SC 98.76%, AoE 97.87%).
CEILING9's "24% / 36% interpreted" is a share of host TIME, not of instructions: an interpreted step costs far more than a compiled one.
So M3's ">=95% of executed instructions" is close to met by coverage alone on this run; MC1's time-share targets (X86_TIMEPROBE) are the harder bar.
The oracle's first 300M instructions (cold, reports/L0/orc_sc.txt, orc_aoe.txt) show 77.5% (SC) and 70.1% (AoE) compiled: the cold start is where coverage is low.
