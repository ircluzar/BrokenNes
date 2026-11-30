#!/bin/bash
# [UAT/n64] Stale header CRC fix gate (COR64_SPDCAT6_CRCFIX; Quirk 64 ledger Q069 / M12: the fix was once dropped by a merge).
# 1) SessionProbe - crcfix: synthetic carts (no ROM, no copyrighted code): the fix exists, is default on, rewrites only a
#    stale CRC (6102/6103/6106, z64/v64/n64), leaves correct/6105/unknown carts as the same array, and N64Session applies it.
# 2) Real cart (when the library has it): Bomberman 64 Arcade Edition [f1] (PAL) (stale CRC DF6FF0F4 29D14238, should be
#    E87F1ACE 809F204B) must be rewritten and boot to the same video/audio hash as the [f2] (PAL-CRC) dump: goldens/crcfix_expected.tsv.
#    ROM: N64_CRC_ROM=<the [f1] .z64>, else "Bomberman 64 - Arcade Edition.7z" in N64_LIBRARY_DIR; neither -> "real cart SKIP".
# Prints "CRCFIX GATE PASS" (exit 0) or "CRCFIX GATE FAIL" (exit 1). gate.sh runs it.
. "$(dirname "$0")/lib/n64env.sh"
FAIL=0; SEVENZ=${SEVENZ:-"/c/Program Files/7-Zip/7z.exe"}
[ -x "$N64_BIN/SessionProbe.exe" ] || { echo "missing $N64_BIN/SessionProbe.exe (run UAT/n64/build.sh)"; exit 2; }
o=$(cd "$N64_BIN" && env -u COR64_SPDCAT6_CRCFIX ./SessionProbe.exe - crcfix 2>/dev/null)
echo "$o" | grep -a "^FAIL" ; echo "$o" | grep -aq "^CRCFIX PASS" && echo "synthetic ok ($(echo "$o" | grep -ac '^PASS') checks)" || { echo "SYNTHETIC CRCFIX FAIL"; FAIL=1; }
echo "$o" | grep -aq "CRCFIX enabled=True" || { echo "CRCFIX NOT DEFAULT ON"; FAIL=1; }
ROM="$N64_CRC_ROM"; TMP=""
if [ -z "$ROM" ] && [ -f "$N64_LIBRARY_DIR/Bomberman 64 - Arcade Edition.7z" ]; then
  TMP="$N64_WORK/crcfix_gate"; rm -rf "$TMP"; mkdir -p "$TMP"
  "$SEVENZ" e -y -o"$(cygpath -w "$TMP")" "$(cygpath -w "$N64_LIBRARY_DIR/Bomberman 64 - Arcade Edition.7z")" "*[f1]*" >/dev/null 2>&1
  ROM=$(ls "$TMP"/*"[f1]"*.z64 2>/dev/null | head -1)
fi
if [ -n "$ROM" ] && [ -f "$ROM" ]; then
  want=$(awk -F'\t' '$1=="bm64ae_f1" {print $2}' "$N64_GOLD/crcfix_expected.tsv" | tr -d '\r')
  r=$(cd "$N64_BIN" && env -u COR64_SPDCAT6_CRCFIX PROBE_WARMUP=1500 COR64_VI_SPEEDUP=1 COR64_PIF_PAK=controller PROBE_LOWEND=1 DOTNET_EnableAVX512F=0 timeout 600 ./SessionProbe.exe "$(cygpath -m "$ROM")" bench boot 300 2>&1)
  h=$(echo "$r" | grep -aoE 'video=[0-9A-F]+ audio=[0-9A-F]+' | head -1)
  echo "$r" | grep -aq "^CRCFIX header CRC was stale" || { echo "REAL CART: header CRC not rewritten"; FAIL=1; }
  [ "$h" = "$want" ] && echo "real cart ok ($h, $(echo "$r" | grep -aoE 'realtime=[0-9]+%' | head -1))" || { echo "REAL CART MISMATCH: $h (want $want)"; FAIL=1; }
else echo "real cart SKIP (no N64_CRC_ROM and no Bomberman 64 - Arcade Edition.7z in N64_LIBRARY_DIR)"; fi
[ -n "$TMP" ] && rm -rf "$TMP"
[ $FAIL = 0 ] && echo "CRCFIX GATE PASS" || { echo "CRCFIX GATE FAIL"; exit 1; }
