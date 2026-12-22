#!/bin/sh
# golden suite on the pinned ref bin, one heavy slot
L=C:/BrokenNes-work/x64sprint/L0
until T=$(sh C:/BrokenNes-work/cog/coglock.sh claim "x64-L0 golden ref8c05"); do sleep 30; done
echo "claimed $T $(date)"; set -- $T
trap 'sh C:/BrokenNes-work/cog/coglock.sh release $T; echo released' EXIT
cd C:/BrokenNes-work/x64sprint/wt/L0
env -u PSModulePath BROKENNES_HEAVYSLOT=$1 /c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe -NoProfile -ExecutionPolicy Bypass -File UAT/run-parallel.ps1 -Exe 'C:\BrokenNes-work\x64sprint\refbuild\8c05d286\workshop\BrokenNes.Workshop.exe' -Jobs 8 -Json 'C:\BrokenNes-work\x64sprint\reports\L0\golden_ref8c05.json' > $L/golden.txt 2>&1
echo "golden rc=$? $(date)"
