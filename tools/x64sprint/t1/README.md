# x64 megasprint, lane T1-tests: the planted-error table tools

These are the scripts the lane used on its fleet PC (ZIRCON, folder `C:\brokennes\x86\x64s\T1`); the paths inside are that PC's.
The test net itself is in the exe: `BrokenNes.Workshop.exe --x86net quick|full` (Workshop/X86/X86ArmFuzzCli.Net.cs).

| file | what it does |
|---|---|
| `lists/ml_*.txt` | one planted error per line: `FAMILY|K=V|switch list of the lane` (an empty K=V = the control run: the net with that switch list and no error) |
| `kill.ps1` | runs `--x86net <level> --kill K=V` for every line of a list on one bin, one result line each (`CAUGHT ... by <leg> seed n` or `SURVIVED`) |
| `chain.ps1` | several lists one after the other (`bin:list:tag,...`) |
| `rejoin.sh`, `join.sh`, `resolve_core.py` | THROWAWAY joins for the lanes whose mutant switches are not in this branch: T1-tests + REFFIX 2affd3e0 + one lane, `X64Backend.Core.cs` hunks resolved as "keep both lanes' hook lines". Never merge those commits. |
| `mkov.py`, `build.ps1` | send the changed files to the fleet PC and build there |

The table of results is in `C:/BrokenNes-work/x64sprint/reports/T1-tests.md`.
