#!/bin/sh
L=C:/BrokenNes-work/x64sprint/L0/w2k; W=C:/BrokenNes-work/x86_win2k; E=C:/BrokenNes-work/x64sprint/refbuild/8c05d286/workshop/BrokenNes.Workshop.exe
until T=$(sh C:/BrokenNes-work/cog/coglock.sh claim "x64-L0 win2k legs"); do sleep 30; done
trap 'sh C:/BrokenNes-work/cog/coglock.sh release $T; echo released' EXIT
cd $L
B="--x86boot --machine win2k-p3-866 --hdd $W/hd_w2k.img --cd $W/win2000_pro_sp4_nokey.iso"
$E $B --loadstate $W/st_fmt.bin --frames 4000 --framelog $L/w2kfmt_jit.fl --shot $L/w2kfmt_jit.png > $L/w2kfmt_jit.txt 2>&1 &
X86_NOJIT=1 $E $B --loadstate $W/st_fmt.bin --frames 4000 --framelog $L/w2kfmt_nojit.fl --shot $L/w2kfmt_nojit.png > $L/w2kfmt_nojit.txt 2>&1 &
$E $B --rtc 2026-12-06T12:00:00 --frames 6000 --framelog $L/w2kcd_jit.fl --shot $L/w2kcd_jit.png > $L/w2kcd_jit.txt 2>&1 &
wait
