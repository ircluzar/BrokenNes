#!/bin/bash
# oldbench.sh WORKSHOP_EXE OUTDIR [MACHINE:CPU ...]: TOPBENCH /i + Dhrystone 2.1 (DHRY16) on the 8088 / 8086 / 286 machines (x86old lane),
# compared with the real PCs in TopBench's DATABASE.INI (tbnear.py). Default runs: dos-xt:8088 dos-xt:8088@8 dos-xt:8086@8 dos-at:286@6 dos-at:286@8 dos-at:286.
# The FreeDOS 1.4 Lite image's KERNEL.SYS is the 386 build ("To use FreeDOS on this processor please obtain a compatible build"):
# the disk gets KERNL86.SYS from the same image's \PACKAGES\BASE\KERNEL.ZIP instead (no download). Inputs: C:\BrokenNes-tools\x86\tests (SOURCES.md).
B=$1; OUT=$2; shift 2; RUNSET=${@:-"dos-xt:8088 dos-xt:8088@8 dos-xt:8086@8 dos-at:286@6 dos-at:286@8 dos-at:286"}
T=C:/BrokenNes-tools/x86/tests; HERE=$(cd "$(dirname "$0")" && pwd); BS='\'
mkdir -p "$OUT"; cd "$OUT"
if [ ! -f KERNL86.SYS ]; then
  "$B" --x86disk --out plain.img > /dev/null || exit 1
  "$B" --x86boot --hdd plain.img --frames 2 --get "${BS}PACKAGES${BS}BASE${BS}KERNEL.ZIP=KERNEL.ZIP" > /dev/null 2>&1
  python -I -c "import zipfile; open('KERNL86.SYS','wb').write(zipfile.ZipFile('KERNEL.ZIP').read('BIN/KERNL86.SYS'))" || exit 1
fi
printf '%s\r\n' "${RUNS:-20000}" > N.TXT
printf '%s\r\n' "@ECHO OFF" "DHRY16 < N.TXT > D16.TXT" "TOPBENCH /i" "ECHO ALLDONE" > auto.bat
"$B" --x86disk --out bench.img --put "KERNL86.SYS=${BS}KERNEL.SYS" --put "$T/dhrystone/build/DHRY16.EXE=${BS}DHRY16.EXE" --put "N.TXT=${BS}N.TXT" \
  --put "$T/topbench/x/TOPBENCH.EXE=${BS}TOPBENCH.EXE" --put "$T/topbench/x/DATABASE.INI=${BS}DATABASE.INI" --autoexec auto.bat > /dev/null || exit 1
for r in $RUNSET; do
  m=${r%%:*}; c=${r#*:}; tag=$(echo "$r" | tr ':@' '__')
  "$B" --x86boot --hdd bench.img --machine $m --cpu $c --frames ${FRAMES:-150000} --until ALLDONE --get "${BS}D16.TXT=d16_$tag.txt" > boot_$tag.txt 2>&1
  echo "== $m $c: $(grep -E '^x86boot: guest clock' boot_$tag.txt)"
  grep -E "^(Score|Memory|Effective addressing|Opcode exercise|Vid adapter speed|3DGame opcode exercise):" boot_$tag.txt | tr -s ' ' | tr '\n' ';'; echo
  python -I "$HERE/tbnear.py" "$T/topbench/x/DATABASE.INI" boot_$tag.txt d16_$tag.txt
done
