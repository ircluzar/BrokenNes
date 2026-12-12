# NES-LAZY speed switches t001-t005: fleet A/Bs and default-on (2026-12-11)

The five NES-LAZY switches (branch `cog-nes-stack2`, model `C:/BrokenNes-work/cog/NES-LAZY/MODEL.md`) were already
exact: 448/448 twin lines SAME (each switch alone and stacked) and the run-parallel suite green off / on4 / on5
(`C:/BrokenNes-work/cog/NES-LAZY/stack2/RESULT.md`). They were untimed because the ZIRCON cell never certified.

## What was measured

- Rig: cogrig (`stack/rigsnap/cogrig`), cell recipe identical to `nes-bench@QUARTZ` (7 presets smb1, mm2, contra, kirby,
  cv3, vrun4, vrun30; 600 warm + 3000 timed frames; wall clock; ship profile), build `ns1a` (sha checked equal on every PC),
  `--expect identical` (A and B hashes must agree every leg). Interleaved ABBA quads, one timed lease per PC.
- Cells `nes-bench@OPAL / CORAL / AMBER / SAPPHIRE` are NOT certified, so every verdict is PROVISIONAL (no certified
  CDC). For scale, the A/A pilots of the same recipe gave ratio intervals of [0.9970, 1.0012] (QUARTZ) and
  [0.9924, 1.0006] (EMERALD); every switch below wins by 4x that or more, and each was replicated on a second PC.

| Ticket | Switch | PC | ratio B/A [interval] | gain | verdict |
|---|---|---|---|---|---|
| t001 | LOOP | AMBER | 0.9598 [0.9529, 0.9702] | +4.0% | KEEP (prov.) |
| t001 | LOOP | SAPPHIRE | 0.9638 [0.9602, 0.9692] | +3.6% | KEEP (prov.) |
| t001 | LOOP | CORAL | 0.9661 [0.9580, 0.9742] | +3.4% | KEEP (prov.) |
| t002 | MMC5DEBT | AMBER | 0.9016 [0.8917, 0.9130] | +9.8% | KEEP (prov.) |
| t002 | MMC5DEBT | OPAL | 0.9052 [0.9011, 0.9126] | +9.5% | KEEP (prov.) |
| t003 | PRGPAGES | CORAL | 0.9729 [0.9707, 0.9762] | +2.7% | KEEP (prov.) |
| t003 | PRGPAGES | SAPPHIRE | 0.9710 [0.9649, 0.9751] | +2.9% | KEEP (prov.) |
| t004 | APUDEBT | OPAL | 0.9483 [0.9441, 0.9542] | +5.2% | KEEP (prov.) |
| t004 | APUDEBT | AMBER | 0.9440 [0.9368, 0.9490] | +5.6% | KEEP (prov.) |
| t005 | CHRPAGES | SAPPHIRE | 0.9866 [0.9823, 0.9908] | +1.3% | KEEP (prov.) |
| t005 | CHRPAGES | CORAL | 0.9878 [0.9828, 0.9927] | +1.2% | KEEP (prov.) |

Logs and sessions: `C:/BrokenNes-work/cog/NES-LAZY/pab/` (`ab.log`, `t00N_<PC>_<name>.log`, `t00N/rig-<name>/verdict.json`).
The model predicted t005 REVERT (slower); it measured a small, replicated win instead.

## What changed

- `NesLazySwitches.DefaultOn` lists all five: with `NESLAZY` / `NESLAZY_<name>` unset they are on (app, Lite, plugin,
  Workshop). `NESLAZY_<name>=0` turns one off; `NESLAZY=NONE` (or any list) sets exactly the named ones. The twin's
  reference machine still uses spec "" (all off), so `--nestwin` keeps comparing against the precise path.

## Open

- Certified numbers: `nes-bench@QUARTZ` (other workflow, `qcert/`) and `nes-bench@EMERALD` (`ecert/`) certifications were
  still running at merge; when one certifies, rerun one A/B of NESLAZY=NONE vs default on it to get a non-provisional figure.
- One OPAL t001 run ended infra (rig_not_idle, mem canary drift), not counted.
- EMERALD certification was stopped after its pilot (aa stamp e1r1 resumable); only QUARTZ's (other workflow) is still running.
- Lite (WASM) not measured.
