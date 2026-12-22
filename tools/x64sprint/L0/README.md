# x64 sprint lane L0 (corpus / M0) tools
Scripts used to build the pinned reference bin (8c05d286 -> fleet bin `ref8c05`) and re-measure the M0 baseline.
- `go.py PC cmd ...`: push/pull/job/poll helper over E:/fleet.
- `build.ps1`: fleet-side publish with the portable SDK 10 (C:\brokennes\kit\sdk10).
- `legs.ps1 -Set NAME [-Bin ref8c05] [-Par 3]`: runs `legs_NAME.txt` (tag|args|env) side by side, writes per-leg framelog hash lists and `sum.txt`
  (pic = MD5 of the concatenated per-frame hashes, first 10 hex: the r9 convention; picsha = SHA-256 of the same, first 16 hex).
- `legs_m0a.txt` (OPAL gate), `legs_cen.txt` (frozen JITCENSUS run), `legs_g0.txt` / `legs_g1.txt` (SAPPHIRE goldens), `legs_shots.txt` (boot screenshots).
- `golden.sh`: golden suite on the pinned bin (one heavy slot). `w2k*.sh`: key-free Win2000 legs (dev PC only).
Results: C:/BrokenNes-work/x64sprint/reports/L0.md and reports/L0/.
- Fix pass (2026-12-21): `legs_g2.txt` (repeat of the five non-P166 Quake DOS legs, OPAL), `legs_sd.txt` (SUPERDEV twin, 14 jobs: control + 13 mutants).
  `sstcheck.py` fails an incomplete SST run ([complete] section of sst_allowlist.txt). `cen_tab.py` takes retired-instruction counts from L10's census
  (framelog column 3 is guest cycles, not instructions). m0/golden/*.hashes are LF only (`-text`).
