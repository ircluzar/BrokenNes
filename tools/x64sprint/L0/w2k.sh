#!/bin/sh
L=C:/BrokenNes-work/x64sprint/L0/w2k; W=C:/BrokenNes-work/x86_win2k; E=C:/BrokenNes-work/x64sprint/refbuild/8c05d286/workshop/BrokenNes.Workshop.exe
until T=$(sh C:/BrokenNes-work/cog/coglock.sh claim "x64-L0 win2k legs"); do sleep 30; done
trap 'sh C:/BrokenNes-work/cog/coglock.sh release $T; echo released' EXIT
cd $L
run() { tag=$1; shift; env "$@" $E --x86boot --machine win2k-p3-866 --hdd $W/hd_w2k.img --cd $W/win2000_pro_sp4_nokey.iso --loadstate $W/st_eula.bin --frames 2000 --framelog $L/$tag.fl --shot $L/$tag.png $EXTRA > $L/$tag.txt 2>&1; echo "$tag rc=$?"; }
EXTRA="" run w2k_jit A=1 &
EXTRA="--rtc 2001-02-03T04:05:06" run w2k_jit_rtc A=1 &
EXTRA="" run w2k_nojit X86_NOJIT=1 &
wait
