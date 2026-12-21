#!/bin/bash
# [UAT/n64] survey/pickrom.sh <archive> <tmpdir>: extract a library archive (.7z/.zip, or a bare ROM) and print the ROM to run.
# Pick order: (U) [!], (E) [!], any [!], then any dump that is not bad/overdump/hack/trained/fixed/alt ([b] [o] [h] [t] [f] [a]),
# then the largest file. Kiosk/demo/beta/proto builds are skipped while a better one exists.
# The archive path goes to 7-Zip through cygpath -w, so names with apostrophes or spaces (Milo's Astro Lanes, South Park -
# Chef's Luv Shack) work: the old survey run.sh passed the MSYS path and 7-Zip extracted nothing (NOROM).
# SEVENZ = 7z.exe (default the fleet copy C:/brokennes/n64/7z/7z.exe, else Program Files).
A="$1"; T="$2"; [ -n "$A" ] && [ -n "$T" ] || { echo "usage: pickrom.sh <archive> <tmpdir>" >&2; exit 2; }
Z=${SEVENZ:-/c/brokennes/n64/7z/7z.exe}; [ -x "$Z" ] || Z="/c/Program Files/7-Zip/7z.exe"
[ -f "$A" ] || { echo "NOROM $A" >&2; exit 3; }
mkdir -p "$T"
case "$A" in
  *.7z|*.zip|*.7Z|*.ZIP) "$Z" e -y -o"$(cygpath -w "$T")" "$(cygpath -w "$A")" >/dev/null 2>&1 ;;
  *) echo "$A"; exit 0 ;;
esac
L=$(cd "$T" && ls -S 2>/dev/null | grep -iE '\.(z64|v64|n64|rom|bin)$'); [ -n "$L" ] || L=$(cd "$T" && ls -S 2>/dev/null)
G=$(echo "$L" | grep -viE 'kiosk|demo|beta|proto'); [ -n "$G" ] || G="$L"
for pat in '\(U\).*\[!\]' '\(E\).*\[!\]' '\[!\]'; do
  S=$(echo "$G" | grep -E "$pat" | head -1); [ -n "$S" ] && break
done
[ -n "$S" ] || S=$(echo "$G" | grep -vE '\[(b|o|h|t|f|a)[0-9]*\]' | head -1)
[ -n "$S" ] || S=$(echo "$L" | head -1)
[ -n "$S" ] || { echo "NOROM (empty archive) $A" >&2; exit 3; }
echo "$T/$S"
