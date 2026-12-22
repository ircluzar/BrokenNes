#!/bin/sh
# dev PC, one heavy slot: the fix pass's dev legs with bin f2, PAR side by side
T=C:/BrokenNes-work/x64sprint/wt/ORC2/tools/x64sprint/orc2; R=C:/BrokenNes-work/x64sprint/ORC2
until TK=$(sh C:/BrokenNes-work/heavylock.sh claim "x64-orc2 fix pass dev legs ($1)"); do sleep 30; done
echo "claimed $TK $(date)"
trap 'sh C:/BrokenNes-work/heavylock.sh release $TK; echo released' EXIT
f=$(df -BG /c | tail -1 | awk '{print $4}' | tr -d G); if [ "$f" -lt 62 ]; then echo "STOP: dev PC C: free $f GB"; exit 9; fi
pwsh -NoProfile -File "$T/run.ps1" -Legs "$R/legs_dev/legs_$1.txt" -Exe 'C:\BrokenNes-work\x64sprint\ORC2\bin\f6\BrokenNes.Workshop.exe' -Out "C:\\BrokenNes-work\\x64sprint\\ORC2\\runs\\$1" -Par ${2:-2}
echo "set $1 done $(date)"
