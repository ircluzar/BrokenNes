# L0 Corpus / M0 (lane x64-L0) - model: Fable 5.2 (claude-fable-5-2)
NEXT STEP: none for L0's own work. Left open: a DLL hash read-back of ref8c05 on SAPPHIRE and EMERALD (timed leases of L13/L11 during the fix pass; one line each: `go.py PC "(Get-FileHash C:\brokennes\x86\bin\ref8c05\BrokenNes.Workshop.dll).Hash"`, expect 495a5895...). Optional later: a Win2000 desktop boot leg needs the user (only key-bearing disks reach the desktop).

Branch x64-L0 (worktree C:/BrokenNes-work/x64sprint/wt/L0), commits 835aeb92, 681c6c16, 91c357cf, fix pass 868eea9f, 30a2e265 + final; tools in tools/x64sprint/L0. Nothing pushed, main not moved.
Go-aheads this lane relied on (verbatim, from the task): "Resume all work, we are starting our x64 megasprint, hyper-parallelize to saturate building, keep track of drive usage and other resorce usages, and fully use the fleet to its full extent." and "Go for all of it".

## 1. Pinned reference bin (G13) - on all 8 fleet PCs since 20:18
- Commit 8c05d286943ffe515b2fb92bdeb70d532265ea64 (tip of x86r9-land; FPUFAST2 and GWGEN default on).
- Built on OPAL with the portable SDK 10.0.116, `dotnet publish Workshop -c Release -r win-x64 --self-contained`, rc=0.
- Fleet path `C:\brokennes\x86\bin\ref8c05\BrokenNes.Workshop.exe` on OPAL, CORAL, DIAMOND, EMERALD, SAPPHIRE, ZIRCON, QUARTZ, AMBER (x86sync.py --bin, every PC "missing: []"; log L0/x86sync_ref.log).
- SHA256 BrokenNes.Workshop.dll `495a5895eaab9dc3dfac9f112e820bd901fa905c5365cfcb56ef798d36d8ae76`; BrokenNes.Workshop.exe `fdece1e2f59a3fae7f4c2b85bfde843b527ca8e56b666b1ed8b0b29007ee87e4`.
- Per-file list (296 files): refbuild/8c05d286/workshop.SHA256SUMS, its SHA256 `029f5cd82ace25a0e90f30aa911c89da14928557475e1fa506a57a6cd8265590`. Local copy refbuild/8c05d286/workshop. refbuild/98f4b93c is superseded.
- DLL hash read back (Get-FileHash on the PC) and equal to 495a5895...: **OPAL, AMBER, QUARTZ, DIAMOND, CORAL, ZIRCON** (6 of 8; each also has 296 files in the folder). Not read back: SAPPHIRE and EMERALD held timed leases for the whole fix pass; for them the evidence is still only the x86sync log ("missing: []"). SAPPHIRE did run the golden legs from that bin with results equal to OPAL's.

## 2. M0 table (every number re-measured on ref8c05)
| M0 item | Expected (source) | Measured on ref8c05 | Where |
|---|---|---|---|
| Golden suite | 225/0 (x86ceiling/m8-gate.md L4) | **225 pass, 0 fail, 0 skip, 3 info**, 228 cases, 8 runners, 170 s, dev PC slot1 | reports/L0/golden_ref8c05.txt, .json |
| SST 80386 | 1751887/1758699 = 99.61% (L0_corpusdocs.md; x86wall/acc/sst.txt is the older 99.10%) | **1751887/1758699 (99.61%)**, 529/941 files clean, 412 failing files; per-file table identical to the allow-list | reports/L0/sst_detail_ref8c05.txt (OPAL) |
| SST allow-list (G12) | - | sst_allowlist.txt re-verified; checker `tools/x64sprint/L0/sstcheck.py` returns 0 on the ref run; 1 on a seeded new/worse failure; **1 on an incomplete run** (fix pass: first 40 lines, first 900 lines, one clean file dropped, one file with fewer cases: all rc=1). The allow-list has a new `[complete]` section (941 files, 1758699 cases, the 529 clean files with their case counts) | sst_allowlist.txt |
| test386 f3 + f4 | EE 44926/44926 (m8-gate.md L4) | **POST FF PASS, EE 44926/44926** in all 4 runs (f3, f4, each JIT and X86_NOJIT=1) | reports/L0/t386_*.txt (OPAL) |
| x87jitdiff (no state) | pass | "every pass matched pass 0", rc=0 | reports/L0/x87jitdiff.txt |
| StarCraft 2000 fr | bc92d925bf / 82ac75aaf4 (m8-gate.md L7) | **bc92d925bf / 82ac75aaf4**, interpreter identical incl. end savestate ccd1a9670677a08b | m0_legs.json (OPAL) |
| AoE 2000 fr | 25e5088e17 / d38c89e60e (m8-gate.md L7) | **25e5088e17 / d38c89e60e**, interpreter identical incl. end savestate 571fd84f13d5186c | m0_legs.json (OPAL) |
| Oracle SC / AoE 300M | clean (x86wall/oracle.md) | **PASS** 300026604 instr, 4480 checks (SC); **PASS** 300051042 instr, 4472 checks (AoE); `--mutant` caught on both (rc=1, bisected to one instruction) | reports/L0/orc_*.txt (OPAL) |
| DIAMOND ms/frame, N=10, noise band | r9_split-14s.md L83-84/110 | **Measured by L8 (final, run L8m0b, timed lease, PC alone, 10 interleaved rounds x 2000 fr, same bin as two arms):** SC base 11.213 ms (148.6% RT), min 11.065, max 11.320, **noise band +-1.14%**; A/A arm 11.159 ms, +-0.88%. AoE base 11.037 ms (151.0%), 10.928..11.117, **+-0.86%**; A/A 11.019 ms, +-1.16%. A/A paired delta: SC -0.33% (95% CI -1.23..+0.05), AoE +0.18% (-0.82..+0.69). Hashes = M0 on all 40 runs. Bin is L8's own DIAMOND build of 8c05d286 (2100/2100 source files equal to git archive; its DLL bytes differ from ref8c05's, same source) | reports/L8.md, reports/L8/m0b/ab.md |
| Frozen JITCENSUS run | - | defined and measured, 5 states x 2000 fr, 2 runs each, all census hashes repeat. Interpreted share of retired instructions, window 600-2000: SC 2.86%, AoE 5.38%, GF256 3.96%, Voodoo 2.32%, Quake DOS 0.36% (instruction counts from L10; see section 5) | reports/L0/JITCENSUS_FROZEN.md, reports/L0/census/ |
| SUPERDEV twin 13/13 | CEILING9, r9_flat-twin.md | **13/13 caught on ref8c05** (OPAL, fix pass): control m00 rc 0, 0 DIFF; m01..m13 each rc 1, 8 of 8 arms failed, 54-128 DIFF. `--x86superb --seeds 8 --batches 2500`, X86_SUPERDEV=1, X86_TWINMUT=n, default env (no X86_FLAT) | reports/L0/superdev_ref8c05.txt, tools/x64sprint/L0/legs_sd.txt |

No leg was timed by L0: OPAL and SAPPHIRE were shared with other lanes, 2-3 jobs side by side. m0_legs.json and the manifests no longer carry any `ms` or `wall_s` field (fix pass); the raw `sum.txt` / `.rc` files in L0/runs from the first pass still show seconds: they are a progress aid, never timings.

## 3. Goldens (G2, G8): 15 legs, all with interpreter = JIT
pic = first 10 hex of MD5 over the concatenated per-frame picture hashes (the r9 sum.ps1 convention, so SC/AoE match the old reports); wav = MD5 of the --wav file, first 10 hex.
Full per-frame hash lists: reports/L0/golden/<id>_<frames>.hashes (15 files, LF only; also committed in tools/x64sprint/L0/m0/golden with `-text`, so the SHA-256 in m0_legs.json holds in git). mk_m0.py now refuses a list whose line count is not the leg's frame count or that does not recompute to the leg's pic value. All values, SHA-256 forms, args and env: reports/L0/m0_legs.json.

| leg | frames | pic | wav | last frame hash | guest cycles | interpreter = JIT | repeats identical | PC |
|---|---|---|---|---|---|---|---|---|
| StarCraft in game (sc98_st_sbingame2) | 2000 | bc92d925bf | 82ac75aaf4 | 574997106AF403F5 | 4255476070 | yes | 5/5 | OPAL |
| Age of Empires in game (aoe_st_a23) | 2000 | 25e5088e17 | d38c89e60e | F28709884BFD0ED0 | 4078296012 | yes | 4/4 | OPAL |
| Quake II GeForce 256 timedemo (gf256_q2_timedemo) | 2000 | a1ef37b907 | eb2aad92d5 | 2FBDCA57F10CDBCA | 4298961668 | yes | 4/4 | SAPPHIRE |
| Quake II FX5200 (q2_demostart) | 150 | 290396c3fb | 3db953f630 | 9E7BEFA48A0E8224 | 1812449727 | yes | 1/1 | SAPPHIRE |
| Quake II Voodoo 1 (voodoo_st_q16) | 2000 | 38df536cb3 | a539ebd5da | E7B0C7BBF9048758 | 3691441148 | yes | 4/4 | SAPPHIRE |
| Quake DOS P166 (qdos_p166_f4500) | 2000 | 04141e2b25 | a539ebd5da | AE1B9EA0CA6F4C9D | 2682019741 | yes | 4/4 | SAPPHIRE |
| Quake DOS 386DX+387 (qdos_386_s30000) | 2000 | b999cbe5d1 | a539ebd5da | 4BC370C63689B23D | 213249533 | yes | 1/1 (OPAL) | SAPPHIRE |
| Quake DOS 486DX2 (qdos_486dx2_s9000) | 2000 | 69827c758c | a539ebd5da | 673A5E6FFE0CC8E1 | 931982048 | yes | 1/1 (OPAL) | SAPPHIRE |
| Quake DOS 486DX4 (qdos_486dx4_s6000) | 2000 | 09f255d2d2 | a539ebd5da | B89ED0705922F22D | 1403301552 | yes | 1/1 (OPAL) | SAPPHIRE |
| Quake DOS P2 (qdos_p2_s701) | 2000 | a44e9a9053 | a539ebd5da | E8DBA163A90F1D05 | 4955641226 | yes | 1/1 (OPAL) | SAPPHIRE |
| Quake DOS P3 (qdos_p3_s301) | 2000 | b099d6520f | a539ebd5da | 6BD0CCF1AB332041 | 6708363047 | yes | 1/1 (OPAL) | SAPPHIRE |
| Win98 cold boot (gate/hd_ipx.img) | 12500 | 77c5a8c665 | - | DE48A149351EEA35 | 5026918207 | yes | 2/2 | OPAL |
| FreeDOS cold boot (bench/quakedos.img) | 4500 | e8ef64a9a3 | - | FC3BE63742FF0DA9 | 9345288524 | yes | 1/1 | OPAL |
| Win2000 Setup cold boot from key-free CD | 6000 | a6428c7729 | - | F340F434534EDD55 | 74111750426 | yes | 1/1 | DEV |
| Win2000 GUI Setup state (st_eula) | 2000 | 1d8504a6a0 | - | A6E060AF32CF321D | 2495358 | yes | 1/1 | DEV |

- "guest cycles" = sum of the framelog column 3 = the guest Cycle delta (cost-model cycles). It is NOT a count of retired instructions (the first version of this report called it "guest instr"). JSON key: `guest_cycles_total`.
- "interpreter = JIT": the same leg with X86_NOJIT=1 gave the same picture hashes, guest cycle count and sound (and end savestate where one was saved).
- "repeats identical": other runs of the same leg (second run, census arms, S3PCIBUS arms, the other PC). Voodoo and all six Quake DOS states were run on both OPAL and SAPPHIRE: identical (the five non-P166 Quake DOS repeats were added in the fix pass, set g2 on OPAL).
- Voodoo and Quake DOS legs have no sound card argument, so their wav is the same silent file (a539ebd5da): it proves nothing about sound.
- Quake II FX5200 is 150 frames (the timedemo window is about 145); the other state legs are 2000 frames.
- Boots, fixed frame + "desktop" frame:
  - Win98 (hd_ipx.img, --mac 2, 12500 frames): fixed-frame hash DE48A149351EEA35 at frame 12499; **desktop at frame 2703** (hash DBD2A0B8487C5E21, Welcome dialog up, 12:00 PM, held 1631 frames); the taskbar clock redraws at 4334 and 8539. Screenshots reports/L0/boots/w98_f*.png.
  - FreeDOS (quakedos.img, 4500 frames): fixed-frame hash FC3BE63742FF0DA9 at 4499; text mode until 859, **Quake's mode 13h from frame 860**. End savestate 6cc61fbaa5e97cc6 equal for JIT, repeat and interpreter.
  - Win2000: **the desktop cannot be a leg without key-bearing files** (x86_win2k/finish, never opened). Instead: cold boot of the key-free CD into text-mode Setup (NT kernel), --rtc 2026-12-06T12:00:00, 6000 frames: fixed-frame hash F340F434534EDD55, **partition screen from frame 1127**, 74.1 G instructions, JIT = repeat = interpreter. Plus the key-free GUI Setup state st_eula (2000 frames, weak: only the caret blinks). Run on the dev PC only; inputs hashed in m0_legs.json.
- Quake DOS states other than P166 need `--cpu` (386DX+387, 486DX2, 486DX4, P2, P3) or the load throws; the first SAPPHIRE pass failed on that and was re-run correctly (set g1).

## 4. Manifests (G3) and the S3PCIBUS rule (G1)
- states_manifest.json: 23 entries (20 + boot_freedos, boot_win2k_cd, win2k_st_eula), 17 now carry an `m0_ref8c05` block (args, env, frames, hashes, interpreter agreement, hash-list path). The copy before my change: L0/states_manifest.before_L0.json.
- One manifest per state: C:/BrokenNes-work/x86bench/states/manifests/<id>.manifest.json (23 files).
- No m0 block (not run by L0): sc98pair st_sbmenu, st_camp1, st_sby, st_dmaingame, st_dmamenu, qdos_disk_bench.
- G1 rule, now measured: a loadstate leg is unaffected by X86_S3PCIBUS. SC with =0 and =1 and AoE with =0 gave the same pictures, sound and end savestate as unset. So no pin on loadstate legs. Win98 cold boot with =0 gives the same 12500 pictures as unset; only the end savestate differs (1f581f2435dfc821 vs 161988b058f1a634). Cold-boot legs leave it unset, as the gates do.

## 5. Frozen JITCENSUS run (units corrected in the fix pass)
Definition in reports/L0/JITCENSUS_FROZEN.md: 5 states x 2000 frames, `X86_JITCENSUS=1;X86_JITSYNC=1;X86_CENSUSWIN=600-2000`, measured window 600-2000.

**Correction.** The first version of this table divided interpreted steps by the framelog column 3 and called it "interpreted share (by instr)". That column is the guest Cycle delta (cost-model cycles), so the figure was about 2.4 times too low (SC 1.24%, AoE 2.13%, Quake DOS 0.14%). The JITCENSUS output has no retired-instruction counter. The instruction counts below come from L10's X86_INTERPCENSUS run of the same five legs (reports/L10/data/<id>.c1.frames.csv: interp_steps + retired_in_blocks). L10's interpreted steps equal this run's interpreted steps exactly in every window of every state, so both describe the same execution.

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

**Finding for the plan (M3 / MC1), corrected:**
- By retired instruction, the IL JIT runs 94.6-99.6% of the window 600-2000 in compiled blocks: SC 97.14%, **AoE 94.62%**, GF256 96.04%, Voodoo 97.68%, Quake DOS 99.64%. Over the whole 2000 frames: SC 95.28%, **AoE 91.98%**, **GF256 93.48%**, Voodoo 95.44%, Quake DOS 97.47%.
- So M3's ">=95% of executed instructions native" is **not** met by JIT coverage alone. AoE is under 95% even warm, before any instruction the x64 emitter hands back is counted. The coverage lanes (L11 threshold, L12 skip-run) are needed to reach M3. My earlier line "M3 nearly met by coverage alone" is withdrawn.
- CEILING9's 24% / 36% "interpreted" is a share of host time (L10 re-measured 25.05% / 37.25% of Exec1 time).
- M3 must be measured with X86_INTERPCENSUS (branch x64-L10, tools/x86census); JITCENSUS alone cannot give an instruction share.
- Cold start: the oracle's first 300M instructions are 77.5% (SC) and 70.1% (AoE) compiled.

## 6. Notes for other lanes
- `I386.Census.cs` already exists in 8c05d286 (the X86_JITCENSUS code). PLAN 10.2 lists it as a NEW file owned by L10: L10 must extend it or pick another name.
- SAPPHIRE has the goldens' states that the fleet kit lacks, in `C:\brokennes\x86\x64s\L0\data` (1.6 GB: gf256_q2_timedemo.bin, voodoo_hd_q2.img, voodoo_st_q16.bin, six qdos_*.bin). L7 needs them for M5; left in place on purpose. Kit files that are the same bytes as the bench copies (checked by SHA256): geforce/q2.img = gf256_q2_c.img, gametest/base.img = q2_win98_fx5200_2gb.img, gametest/quake2.n98d = q2_game.n98d, gametest/q2_demostart.bin, bench/quakedos.img = qdos_quakedos.img.
- OPAL keeps one source tree (C:\brokennes\x86\x64s\L0\src, 8c05d286) and one bin (ref8c05). Run folders there are under 1 GB; wav and savestate outputs were deleted after hashing.
- The SST gate is per file (pass counts), not per case: a file that fixes one case and breaks another would pass. --x86sst has no full failing-case list today. Since the fix pass the gate also fails any run that is not complete (941 files, 1758699 cases, same case count per file).
- Disk after the fix pass: OPAL 23 GB free, AMBER 13, QUARTZ 24, DIAMOND 16, CORAL 17, ZIRCON 29, dev PC 105 GB free. OPAL now also holds the five non-P166 Quake DOS states (340 MB with the earlier files, `C:\brokennes\x86\x64s\L0\data`), kept for L7/M5. All L0 leases released; the two stray lease token files are deleted.

## 7. Fix pass (review of 91c357cf), 2026-12-21
| review issue | what was done | proof |
|---|---|---|
| 1. Five Quake DOS hash lists empty, five stray `_0` files | `hl()` in mk_m0.py now reads the list from the leg's own run set and stops if the line count is not the frame count or the list does not recompute to the pic value; the golden folder is rebuilt from scratch | 15 lists, each `frames` lines, each recomputes to its pic and to `hash_list_sha256` (checked by script); no `_0` file left in reports/L0/golden or in git |
| 2. Census "by instr" column mixed units | column renamed (guest cycles), instruction counts taken from L10's census, section 5 / JITCENSUS_FROZEN.md / frozen_census.json rewritten, finding corrected | interpreted steps equal L10's in 10 of 10 windows; warm shares 2.86 / 5.38 / 3.96 / 2.32 / 0.36% = L10's |
| 3. sstcheck passed a truncated run | fails when an allow-listed or clean reference file is missing, when files != 941, cases != 1758699, or a file ran a different number of cases | ref run rc=0; 40-line cut rc=1; 900-line cut rc=1; one clean file dropped rc=1; one file 2400/2400 rc=1; seeded failure rc=1 |
| ref8c05 unverified on 7 PCs | DLL hash read back on AMBER, QUARTZ, DIAMOND, CORAL, ZIRCON (plus OPAL earlier) | all 495a5895...; SAPPHIRE and EMERALD still open (timed leases) |
| M0 exit too strong | DIAMOND row now cites L8's final run L8m0b; SUPERDEV re-run on ref8c05 | SC 11.213 ms +-1.14%, AoE 11.037 ms +-0.86% (N=10); SUPERDEV 13/13, control clean |
| Weak legs | the five non-P166 Quake DOS legs got a repeat run on OPAL | all five identical to SAPPHIRE (pic, wav, last frame, guest cycles) |
| `ms` / `wall_s` fields, token files | fields dropped from m0_legs.json and the manifests; legs.ps1 no longer writes `ms`; token files deleted | grep of m0_legs.json and states_manifest.json: 0 hits |

Still weak, unchanged (no new run): Voodoo and the six Quake DOS legs carry no sound evidence (silent wav a539ebd5da); Quake II FX5200 is 150 frames with one repeat; the Win2000 CD leg is static for its last 4873 frames and st_eula has 2 distinct pictures; there is no Win2000 desktop golden (key-bearing disks only), so M4's "Win2k boot hash at the desktop frame" has no M0 reference.
JSON key change for other lanes: `instr_total` is now `guest_cycles_total`, leg key `instr` is now `guest_cycles` (m0_legs.json, states_manifest.json, per-state manifests). No other lane's tool or report used the old keys (grep of x64sprint/tools and reports).
