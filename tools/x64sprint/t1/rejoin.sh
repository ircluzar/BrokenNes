#!/bin/sh
# the throwaway join base = the tip of x64-T1-tests + REFFIX 2affd3e0 (I386.Jit.cs resolved as x64-int did), tag t1join-base
set -e
J=C:/BrokenNes-work/x64sprint/wt/T1-join; T=C:/BrokenNes-work/x64sprint/T1
cd $J; git merge --abort 2>/dev/null || true; git checkout -q -f --detach x64-T1-tests
cp $T/ovr/Windows/NesEmulator/x86/I386.Jit.cs Windows/NesEmulator/x86/I386.Jit.cs
git commit -q -am "THROWAWAY (never merge): T1-tests + REFFIX 2affd3e0 by hand, for validation builds"; git tag -f t1join-base >/dev/null
echo "t1join-base = $(git rev-parse --short HEAD) on $(git rev-parse --short x64-T1-tests)"
