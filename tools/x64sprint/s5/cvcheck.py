#!/usr/bin/env python3
"""Lane S5-cover: does a run with X86_X64COLDSAMPLE / X86_X64DEMOTE still do its job?

  python -I cvcheck.py BASE.txt TEST.txt

BASE = the output (stdout + stderr) of an --x86boot ... --jitstat run with X86_BACKEND=x64 X86_X64COUNT=1, switches off.
TEST = the same run with the switch(es) on, plus X86_X64COLDSTAT=1.
Both switches are exact by construction (the interpreter runs what is not compiled), so guest state cannot show a policy error:
this checks the policy's own numbers instead. Exit 0 = all checks pass, 1 = a check failed, 2 = a line is missing.
"""
import re, sys

def grab(text, pat, name, need=True):
    m = re.search(pat, text)
    if not m:
        if need:
            print(f"cvcheck: MISSING line for {name}"); sys.exit(2)
        return None
    return [int(x) for x in m.groups()]

def main():
    base = open(sys.argv[1], errors="replace").read(); test = open(sys.argv[2], errors="replace").read()
    bad = 0
    def check(ok, msg):
        nonlocal bad
        print(("ok   " if ok else "FAIL ") + msg)
        if not ok: bad += 1
    pat_posted = r"jitpipe: posted (\d+) installed (\d+)"
    pat_native = r"x86 x64 native instructions run \(X86_X64COUNT\): (\d+); interpreter steps from blocks (\d+)"
    bp, bi = grab(base, pat_posted, "base jitpipe"); tp, ti = grab(test, pat_posted, "test jitpipe")
    bn, bs = grab(base, pat_native, "base native count"); tn, ts = grab(test, pat_native, "test native count")
    cs = grab(test, r"x86 coldsample: on 1 in (\d+), \d+ bytes per bit; lookups answered from the bitmap (\d+), real lookups there (\d+), bitmap misses (\d+)", "coldsample", need=False)
    dm = grab(test, r"x86 demote: under (\d+) retired per run over the first (\d+) runs; regions judged (\d+), GIVEN BACK to the interpreter (\d+) \((\d+) guest instructions", "demote", need=False)
    if cs is None and dm is None:
        print("cvcheck: MISSING: the test run prints neither an 'x86 coldsample:' nor an 'x86 demote:' line (switch off?)"); sys.exit(2)
    check(0.97 * bn <= tn, f"native instructions run: test {tn} >= 97% of base {bn} ({100.0 * tn / max(1, bn):.1f}%)")
    if cs is not None:
        n, skips, fulls, miss = cs
        check(miss == 0, f"coldsample: bitmap misses {miss} == 0 (a compiled or failed entry the bitmap did not know)")
        check(skips > 0 and fulls > 0, f"coldsample: it ran (answered {skips}, real {fulls}); X86_X64COLDSTAT=1 is needed for the counts")
        if fulls > 0:
            r = (skips + fulls) / fulls
            check(0.8 * n <= r <= 1.25 * n, f"coldsample: one real lookup in {r:.2f} (asked: {n})")
        check(0.7 * bp <= tp <= 1.6 * bp, f"regions posted: test {tp} within 70%..160% of base {bp} (the hot code is still found: a real lookup must count N visits)")
    if dm is not None:
        t, runs, judged, back, instrs = dm
        check(judged > 0, f"demote: regions judged {judged} > 0")
        check(back <= 0.4 * max(1, judged), f"demote: given back {back} of {judged} judged (at most 40%)")
        m = re.search(r"new trials (\d+) \(retry (\d+)", test)
        if m:
            check(int(m.group(1)) <= max(64, judged // 3), f"demote: new trials {m.group(1)} at most a third of the regions judged ({judged}; a region given back waits before its next trial)")
        check(ts <= bs, f"interpreter steps from blocks: test {ts} <= base {bs} (regions given back are the ones that leave at once)")
    print("cvcheck: " + ("PASS" if bad == 0 else f"FAIL ({bad})"))
    sys.exit(1 if bad else 0)

if __name__ == "__main__":
    main()
