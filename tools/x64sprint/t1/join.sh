#!/bin/sh
# usage: join.sh LANE-BRANCH NAME  -> throwaway join (T1-tests + REFFIX + the lane) in wt/T1-join, overlay ovj, build bin NAME on ZIRCON (job id printed)
set -e
J=C:/BrokenNes-work/x64sprint/wt/T1-join; T=C:/BrokenNes-work/x64sprint/T1
cd $J; git merge --abort 2>/dev/null || true; git checkout -q -f --detach t1join-base
if [ "$1" != "none" ]; then
  git merge --no-commit $1 >/dev/null 2>&1 || true
  for f in $(git diff --name-only --diff-filter=U); do
    case $f in
      Workshop/*) git checkout --ours -- $f; git add $f;;
      Windows/NesEmulator/x86/X64Backend.Core.cs) python $T/resolve_core.py $f; git add $f;;
      *) echo "UNRESOLVED $f"; exit 1;;
    esac
  done
  git commit -q -m "THROWAWAY join (never merge): T1-tests + REFFIX + $1"
fi
echo "join $(git rev-parse --short HEAD) = t1join-base + $1 ($(git rev-parse --short $1 2>/dev/null))"
cd $T; python mkov.py 9a759143 $J ovj | tail -1
# (the push never deletes: without this the overlay of the PREVIOUS join stays on the PC and is built in)
timeout 100 python fl.py ps ZIRCON "Remove-Item -Recurse -Force C:\\brokennes\\x86\\x64s\\T1\\ovj -EA 0; Test-Path C:\\brokennes\\x86\\x64s\\T1\\ovj" | tail -1
python fl.py push ZIRCON $T/ovj C:/brokennes/x86/x64s/T1/ | tail -1
python fl.py job ZIRCON t1j$2 "C:\\brokennes\\kit\\pwsh\\pwsh.exe -NoProfile -File C:\\brokennes\\x86\\x64s\\T1\\build.ps1 -Name $2 -Seed C:\\brokennes\\x86\\x64s\\S6\\src -Ov ovj" 1800
