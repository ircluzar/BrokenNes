#!/bin/sh
# usage: mkjoin.sh LANE-REF|none NAME -> throwaway join (t1join-base + the lane) in wt/T1-join, its overlay in ovj_NAME (local) and on ZIRCON (fresh folder)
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
cd $T; python mkov.py 9a759143 $J ovj_$2 | tail -1
timeout 100 python fl.py ps ZIRCON "Remove-Item -Recurse -Force C:\\brokennes\\x86\\x64s\\T1\\ovj_$2 -EA 0" >/dev/null
python fl.py push ZIRCON $T/ovj_$2 C:/brokennes/x86/x64s/T1/ | tail -1
