# tools/gbtests: Game Boy / Game Boy Color test ROM sweep

One command runs every self-checking test ROM of the local collection through the stock GB core (BOARD_GB + CPU_GB +
PPU_GB + APU_GB, no boot ROM), headless, and writes one verdict per case and per ROM. Climb: GB-TESTROMS
(`docs/projects/cognitive-climb/PLAN.md`). What counts and how each suite signals pass / fail: `RULES.md`, as data in `rules.json`.

```
dotnet build tools/gbtests -c Release -m:2
tools/gbtests/bin/Release/net10.0/gbtests.exe --roms Windows/Resources/gb-test-roms --out <dir> --jobs 2 [--shots]
python -I tools/gbtests/report.py <dir> --manifest Workshop/Gb/gb-test-manifest.json
```

- `--filter <regex>` / `--list <file>`: a subset by collection-relative path. `--inventory`: classify only (`inventory.jsonl`).
- `--shots`: the frame of every failing picture case, in `<dir>/shots/`.
- Output: `results.jsonl` (per case: rom, sha256, suite, model, sub, detector, expect, verdict pass / fail / timeout / crash /
  excluded, evidence; the planted controls are suite `control`), `roms.jsonl` (per ROM, with its cases), `summary.json`,
  `summary.md`; `report.py` adds `report.md` (failure clusters, gambatte by folder, the old manifest) and `report.json`.
- Exit code 0 = the sweep ran, 2 = usage, 3 = a planted control gave the wrong answer (do not trust that run).
- Full sweep: 6,357 cases in about 80 s with 2 jobs (165 s with 1) on the dev PC. Results are byte-identical for 1 and 2 jobs.
- ROMs never enter git. The tool links the cores through `Core/BrokenNes.Core.csproj`; it changes no core.

First sweep (2026-12-04, main a5d64640): 2,825 of 4,334 ROMs pass (6,357 cases, 4,418 pass), 0 timeouts, 0 crashes.

## Save / savestate restart proof (any cart)

`gbtests --save-selftest --rom <cart> --dir <work> --phase write|read` (SaveSelfTest.cs) generalises `--rtc-selftest --rom`: the
write phase plays a fixed input schedule for 900 frames and writes the battery file, a pattern-filled battery file and a savestate;
the read phase (run as a new process = the restart) checks both battery files round-trip, the game boots on its own battery file,
and the savestate continues 300 frames bit-identically. `python -I save_check.py <gbtests.exe> <work> <rom>...` runs both phases.
