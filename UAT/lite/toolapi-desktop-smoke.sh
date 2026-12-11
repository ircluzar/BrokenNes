#!/bin/bash
# smoke.sh <exe> <outfile> : runs the tool routes on a fresh desktop instance (own saves dir), records status+body
EXE="$1"; OUT="$2"; S=$(dirname "$0")
SAVES=$(mktemp -d); export BROKENNES_SAVES_DIR=$(cygpath -w "$SAVES")
"$EXE" & PID=$!
WPID=""; for i in $(seq 1 90); do sleep 1; for f in "$LOCALAPPDATA/BrokenNes/instances/"*.json; do [ -f "$f" ] || continue; WP=$(basename "$f" .json); if tasklist //FI "PID eq $WP" 2>/dev/null | grep -q BrokenNes && grep -q "$(cygpath -w "$EXE" | sed 's/\/\\/g' | head -c 5)" /dev/null; then :; fi; done; WIN=$(cat /proc/$PID/winpid 2>/dev/null); [ -f "$LOCALAPPDATA/BrokenNes/instances/$WIN.json" ] && break; done
PORT=$(python -c "import json,sys;print(json.load(open(sys.argv[1]))['httpPort'])" "$LOCALAPPDATA/BrokenNes/instances/$WIN.json")
B=http://127.0.0.1:$PORT
: > "$OUT"
c(){ m=$1; p=$2; d=$3; if [ -n "$d" ]; then r=$(curl -s -m 20 -w '\n%{http_code}' -X $m -H 'Content-Type: application/json' -d "$d" $B$p); else r=$(curl -s -m 20 -w '\n%{http_code}' -X $m $B$p); fi; echo "$m $p -> $(echo "$r"|tail -1) $(echo "$r"|head -n -1 | sed -E 's/"[0-9a-f]{8}-[0-9a-f-]{27}"/"ID"/g; s/"20[0-9]{2}-[0-9T:.Z-]+"/"T"/g' | cut -c1-400)" >> "$OUT"; }
ROM="C:/BrokenNes-work/romstore/nes/1942 (JU) [!].nes"
c POST /api/emulator/load-rom "{\"path\":\"$ROM\"}"; sleep 4
c GET /api/rtc/domains; c POST /api/rtc/domains/selection '{"selectedDomains":["RAM"]}'
c GET /api/rtc/intensity; c POST /api/rtc/intensity '{"intensity":5}'
c GET /api/rtc/blast-type; c POST /api/rtc/blast-type '{"blastType":"BITFLIP"}'
c GET /api/rtc/auto-corrupt; c POST /api/rtc/auto-corrupt '{}'
c GET /api/rtc/stubborn-mode; c GET /api/rtc/crash-behavior; c GET /api/rtc/true-domain-sizes
c POST /api/rtc/blast; c GET /api/apu/channels
c POST /api/gh/base-state '{"name":"smoke"}'; c GET /api/gh/base-states; c GET /api/gh/load-on-operation
c POST /api/gh/corrupt-and-stash; c GET /api/gh/stash; c GET /api/gh/stockpile; c GET /api/gh/stockpile/export
c DELETE /api/gh/stash/nope; c POST /api/gh/stash/nope/replay; c PUT /api/gh/stockpile/nope/rename '{"name":"x"}'
c POST /api/gh/stockpile/import ''; c GET /api/gh/status
c GET /api/butcher/reach; c GET /api/butcher/settings; c GET /api/butcher/stats; c GET /api/butcher/catalog; c GET /api/butcher/presets
c POST /api/butcher/presets '{"name":"smk","settings":{}}'; c DELETE /api/butcher/presets/smk; c POST /api/butcher/off; c GET /api/butcher/popout
taskkill //PID $WIN //F >/dev/null 2>&1; rm -rf "$SAVES"
