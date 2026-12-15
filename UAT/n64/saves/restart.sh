#!/bin/bash
# [UAT/n64] saves/restart.sh <mode> <id>: N64 saves and save states across an app restart (lane L4-saves, n64release).
# Every check runs two SEPARATE SessionProbe processes (compat mode, run_game.sh): pass A plays and writes the files,
# pass B is a fresh process that only has those files, as the app has after it is closed and opened again
# (MainForm LoadSessionSave: N64Saves\<id>.sav -> ImportSave before the first frame).
#   state <id>    A: the game's cert script up to "savestate speed", then 300 frames, "savestate a300"
#                 then in the same process loadstate speed, 300 frames, "savestate c300" (an in-process load)
#                 B: loadsave A/bat300.sav (a state holds no battery: the app loads N64Saves\<id>.sav at open, the newest
#                 battery, which is what the in-process load c300 also runs with), loadstate A/speed.state, 300 frames, "savestate b300"
#                 B runs 1 frame first, as the app does (the game is open and running when the player loads): a
#                 state loaded into a session that has never run a frame continues differently (open item, n64release/L4-saves.md)
#                 pass: a300/b300/c300 pictures equal and b300 == c300 in every emulated field (leaf field hashes;
#                 the RSP JIT's spin-loop cache m_SpinGen/m_SpinOk is serialized but is not machine state) (a restart loads exactly like an in-process
#                 load); a300 vs b300 bytes are reported only (a state does not hold everything a run from power-on has)
#   battery <id>  A: the cert script up to its "savefile post_reset" (gameplay, savefile pre_reset, reset, boot to the
#                 file screen, savefile post_reset)
#                 B: loadsave A/pre_reset.sav, then A's boot-to-file-screen block, savefile post_restart
#                 pass: pre_reset has non-fill bytes, post_restart == A's post_reset (same save after an in-process
#                 reset and after a process restart), and the file-screen picture is the same
#   pak <id>      A: pak 1 controller, the cert script up to "savestate speed", savepak 1 a  (the game reads/formats it)
#                 B: pak 1 controller, loadpak 1 A/a.mpk, the same boot, savepak 1 b   pass: b == a, a is a libultra pak
#   dezaemon      Dezaemon 3D (96 KB banked SRAM): A boots 20 s, writes a different word into each 32 KB bank through
#                 the cart bus (dom2poke), savefile; B loadsave, reads the words back at power-on (dom2peek), boots, savefile
# Env: BUILD (SessionProbe folder), RESULTS (default $N64_WORK/l4saves). Prints "L4 <mode> <id> PASS|FAIL ..." last.
set -e
S=$(cd "$(dirname "$0")" && pwd); C="$S/../compat"; MODE="$1"; ID="$2"
. "$S/../lib/n64env.sh"
export RESULTS=${RESULTS:-$N64_WORK/l4saves}
TMP="$RESULTS/_scripts"; mkdir -p "$TMP"
W() { cygpath -m "$1"; }
run() { TAG="$2" bash "$C/tools/run_game.sh" "$ID" "$1" | tail -1; }   # -> run folder
upto() { awk -v pat="$2" '{print} $0 ~ pat {exit}' "$1"; }            # script lines up to the first line matching pat

case "$MODE" in
state)
  CS="$C/scripts/$ID.txt"
  { upto "$CS" '^savestate speed'; echo "run 300"; echo "savestate a300"; echo "screenshot a300"; echo "savefile bat300"; echo "loadstate speed"; echo "run 300"; echo "savestate c300"; echo "screenshot c300"; } > "$TMP/${ID}_stateA.txt"
  A=$(COR64_SAVESTATE_FIELDHASH=. run "$TMP/${ID}_stateA.txt" l4stA)   # per-field hashes: fields_<n>.txt in the run folder
  [ -f "$A/speed.state" ] || { echo "L4 state $ID FAIL no speed.state in $A"; exit 1; }
  printf 'run 1\nloadsave %s\nloadstate %s\nrun 300\nsavestate b300\nscreenshot b300\n' "$(W "$A/bat300.sav")" "$(W "$A/speed.state")" > "$TMP/${ID}_stateB.txt"
  B=$(COR64_SAVESTATE_FIELDHASH=. run "$TMP/${ID}_stateB.txt" l4stB)
  python -I "$S/verdict.py" state "$ID" "$A" "$B" ;;
battery)
  CS="$C/scripts/$ID.txt"
  upto "$CS" '^savefile post_reset' > "$TMP/${ID}_batA.txt"
  A=$(run "$TMP/${ID}_batA.txt" l4batA)
  [ -f "$A/pre_reset.sav" ] || { echo "L4 battery $ID FAIL no pre_reset.sav in $A"; exit 1; }
  { printf 'loadsave %s\n' "$(W "$A/pre_reset.sav")"
    awk '/^savefile pre_reset/{f=1;next} f&&/^reset/{g=1;next} g&&/^savefile post_reset/{exit} g{print}' "$CS"
    echo "savefile post_restart"; } > "$TMP/${ID}_batB.txt"
  B=$(run "$TMP/${ID}_batB.txt" l4batB)
  python -I "$S/verdict.py" battery "$ID" "$A" "$B" ;;
pak)
  CS="$C/scripts/$ID.txt"
  { echo "pak 1 controller"; upto "$CS" '^savestate speed'; echo "savepak 1 a"; } > "$TMP/${ID}_pakA.txt"
  A=$(run "$TMP/${ID}_pakA.txt" l4pakA)
  { echo "pak 1 controller"; printf 'loadpak 1 %s\n' "$(W "$A/a.mpk")"; upto "$CS" '^savestate speed'; echo "savepak 1 b"; } > "$TMP/${ID}_pakB.txt"
  B=$(run "$TMP/${ID}_pakB.txt" l4pakB)
  python -I "$S/verdict.py" pak "$ID" "$A" "$B" ;;
dezaemon)
  ID=dezaemon; export GAMES_TSV="$S/games_extra.tsv"
  { echo "run 1200"; echo "screenshot boot20"
    echo "dom2poke 0 B4A40001"; echo "dom2poke 7FFC B4A4001F"; echo "dom2poke 40000 B4A40002"; echo "dom2poke 47FFC B4A4002F"
    echo "dom2poke 80000 B4A40003"; echo "dom2poke 87FFC B4A4003F"; echo "savefile a"; } > "$TMP/dezA.txt"
  A=$(run "$TMP/dezA.txt" l4dezA)
  # read back at power-on, before the game runs: the game re-initialises all 96 KB (00 01 02 ..) at boot whenever
  # its own save header is not valid, which the test words are not
  { printf 'loadsave %s\n' "$(W "$A/a.sav")"; for o in 0 7FFC 40000 47FFC 80000 87FFC; do echo "dom2peek $o"; done
    echo "run 1200"; echo "screenshot boot20"; echo "savefile b"; } > "$TMP/dezB.txt"
  B=$(run "$TMP/dezB.txt" l4dezB)
  python -I "$S/verdict.py" dezaemon "$ID" "$A" "$B" ;;
*) echo "usage: restart.sh state|battery|pak <id> | restart.sh dezaemon" >&2; exit 2 ;;
esac
