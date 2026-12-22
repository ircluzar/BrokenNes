# Frozen JITCENSUS run definition (M0, lane L0, 2026-12-21; units corrected in the L0 fix pass)

Used by M3 (">=95% native") and MC0/MC1. Do not change it during the sprint.

- Bin: any build under test; baseline = ref8c05 (8c05d286).
- 5 states x 2000 frames, each `--x86boot ... --loadstate STATE --frames 2000 --framelog F`, machine args and state env exactly as in
  `reports/L0/m0_legs.json` (golden ids sc98, aoe, gf256, voodoo, qdos) and `tools/x64sprint/L0/legs_cen.txt` / `legs_g1.txt`:
  sc98_st_sbingame2, aoe_st_a23, gf256_q2_timedemo, voodoo_st_q16, qdos_p166_f4500.
- Env added: `X86_JITCENSUS=1;X86_JITSYNC=1;X86_CENSUSWIN=600-2000`. Windows: 0-600 (warm-up, compiles happen here) and **600-2000 (the measured window)**.
- Never time a census run. The census does not change the run: every census leg gave the same 2000 picture hashes and guest cycle counts as the plain leg.
- Deterministic: each state was run twice; both window hashes are equal in all 5 states (column "2 runs equal").
- **Units (corrected).** The JITCENSUS output and the framelog have no retired-instruction counter: framelog column 3 is the guest Cycle delta
  (cost-model cycles; the census output says so itself). The earlier version of this file divided interpreted steps by that column and called it
  "interpreted share (by instr)": wrong, about 2.4 times too low. That ratio is kept only as "interpreted steps per 100 guest cycles" (a repeatability figure).
- **Interpreted share of instructions** = interpreted steps of the window / retired instructions of the window. Retired instructions come from
  L10's `X86_INTERPCENSUS=1` run of the same five legs (`X86_JITSYNC=1`; reports/L10/data/<id>.c1.frames.csv, interp_steps + retired_in_blocks).
  L10's interpreted steps equal this run's "uncompiled steps" exactly in every window of every state (column "= L10 interpreted steps"), so the two censuses describe the same execution.
  For M3 a build must be measured with `X86_INTERPCENSUS=1` (tools/x86census, branch x64-L10), not with JITCENSUS alone.
- "In compiled blocks" still counts instructions that a block runs through an out-of-line helper, so for M3 the x64 backend must report its own native count on top of this.
- Baseline census files: reports/L0/census/{sc,aoe,gf256,voodoo,qdos_p166}_census.txt; numbers as JSON: reports/L0/census/frozen_census.json.

## Baseline on ref8c05 (JITCENSUS on OPAL, gf256 on SAPPHIRE; instruction counts from L10 on ZIRCON, bin cen2 = 8c05d286 + census)

| state | window | census hash | 2 runs equal | guest cycles (framelog col 3) | block entries from Exec1 | interpreted steps | = L10 interpreted steps | retired instructions (L10) | interpreted share of instructions | in compiled blocks (by instruction) | interpreted steps per 100 guest cycles | why: seq skip / JITHOT count / uncacheable fetch / entry failed |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| sc98_st_sbingame2 | 0-600 | AF2A83361B78681A | yes | 1275276309 | 8443761 | 50168310 | yes | 552591784 | **9.08%** | 90.92% | 3.93 | 38788497 / 10450170 / 813459 / 90073 |
| sc98_st_sbingame2 | 600-2000 | 1F8505FD9B8B2C8F | yes | 2980199761 | 21508095 | 36837594 | yes | 1289536003 | **2.86%** | 97.14% | 1.24 | 27939056 / 6736080 / 1887976 / 251313 |
| aoe_st_a23 | 0-600 | 5591FBF02BBF78FA | yes | 1220032932 | 8673531 | 68450863 | yes | 481966639 | **14.20%** | 85.80% | 5.61 | 54541618 / 13174630 / 552655 / 140568 |
| aoe_st_a23 | 600-2000 | 8699EEC6FA8477A0 | yes | 2858263080 | 22268240 | 60899711 | yes | 1130941875 | **5.38%** | 94.62% | 2.13 | 47185023 / 11990491 / 1310100 / 361382 |
| gf256_q2_timedemo | 0-600 | EA95BB65B7B1F5E3 | yes | 1288209903 | 15663736 | 61492448 | yes | 482262469 | **12.75%** | 87.25% | 4.77 | 49795973 / 10774129 / 894163 / 0 |
| gf256_q2_timedemo | 600-2000 | FAE447713304E745 | yes | 3010751765 | 36105598 | 46618924 | yes | 1176618689 | **3.96%** | 96.04% | 1.55 | 36662728 / 7896204 / 2039480 / 711 |
| voodoo_st_q16 | 0-600 | 24FC720575916A51 | yes | 1128841346 | 10089202 | 35322528 | yes | 378990487 | **9.32%** | 90.68% | 3.13 | 29996223 / 5258608 / 53213 / 0 |
| voodoo_st_q16 | 600-2000 | 37B93DC352C98BA0 | yes | 2562599802 | 23455903 | 18589883 | yes | 802536743 | **2.32%** | 97.68% | 0.72 | 15129818 / 3375900 / 78067 / 0 |
| qdos_p166_f4500 | 0-600 | 1F063A6E7391CB43 | yes | 837128447 | 2185005 | 23736331 | yes | 323571668 | **7.34%** | 92.66% | 2.83 | 21021644 / 2561054 / 146383 / 0 |
| qdos_p166_f4500 | 600-2000 | AA8FC4A24D45592C | yes | 1844891294 | 5408278 | 2553150 | yes | 717195666 | **0.36%** | 99.64% | 0.14 | 1917824 / 483947 / 151320 / 0 |

| state | whole run 0-2000: retired instructions (L10) | interpreted steps | interpreted share of instructions |
|---|---|---|---|
| sc98_st_sbingame2 | 1842127787 | 87005904 | 4.72% |
| aoe_st_a23 | 1612908514 | 129350574 | 8.02% |
| gf256_q2_timedemo | 1658881158 | 108111372 | 6.52% |
| voodoo_st_q16 | 1181527230 | 53912411 | 4.56% |
| qdos_p166_f4500 | 1040767334 | 26289481 | 2.53% |

Reading (corrected):
- By retired instruction the IL JIT runs 94.6-99.6% of the measured window 600-2000 in compiled blocks: SC 97.14%, **AoE 94.62% (under 95%)**, GF256 96.04%, Voodoo 97.68%, Quake DOS 99.64%.
- Over the whole 2000 frames the interpreted share is 4.72% (SC), 8.02% (AoE), 6.52% (GF256), 4.56% (Voodoo), 2.53% (Quake DOS): AoE and GF256 are under 95% compiled, SC and Voodoo just above.
- So M3's ">=95% of executed instructions native" is NOT met by JIT coverage alone: AoE misses it in the warm window before any x64 form gap is counted, and every instruction the x64 emitter hands back to IL or a helper comes off the top. The coverage lanes (L11 threshold, L12 skip-run) are needed for M3, not only for speed.
- CEILING9's "24% / 36% interpreted" is a share of host time (L10 re-measured 25.05% / 37.25% of Exec1 time): an interpreted step costs 56-100 ns against about 9 ns per instruction in a block.
- Cold start: the oracle's first 300M instructions (reports/L0/orc_sc.txt, orc_aoe.txt) show 77.5% (SC) and 70.1% (AoE) compiled.
