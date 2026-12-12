"""GB-TESTROMS regression gate (release round 1, 2026-12-12).

usage: python -I tools/gbtests/gate.py <sweep-out-dir> [--baseline tools/gbtests/baseline_pass.txt] [--write]

Fails (exit 1) when: passing cases < MIN_CASES, a case that passed in the baseline does not pass now, or a suite that was
perfect in the baseline is not perfect now. --write replaces the baseline with this sweep's passing cases (only after a
reviewed improvement). A case key = rom|model|sub.
"""
import json, os, sys
from collections import defaultdict

MIN_CASES = 5300
here = os.path.dirname(os.path.abspath(__file__))

def cases(d):
    out = {}
    with open(os.path.join(d, "results.jsonl"), encoding="utf-8") as f:
        for line in f:
            r = json.loads(line)
            if r.get("suite") == "control" or r.get("verdict") == "excluded": continue
            out[f'{r["rom"]}|{r.get("model","")}|{r.get("sub","")}'] = (r["suite"], r["verdict"])
    return out

def main():
    a = sys.argv[1:]
    if not a: print(__doc__); return 2
    d = a[0]
    base = a[a.index("--baseline") + 1] if "--baseline" in a else os.path.join(here, "baseline_pass.txt")
    now = cases(d)
    passing = sorted(k for k, (_, v) in now.items() if v == "pass")
    if "--write" in a:
        open(base, "w", encoding="utf-8", newline="\n").write("\n".join(passing) + "\n"); print(f"wrote {len(passing)} cases to {base}"); return 0
    old = [l for l in open(base, encoding="utf-8").read().splitlines() if l and not l.startswith("#")]
    bad = []
    lost = [k for k in old if now.get(k, ("", "missing"))[1] != "pass"]
    for k in lost: bad.append(f"REGRESSION {k}: {now.get(k, ('', 'missing'))[1]}")
    # perfect suites: every case of the suite passed in the baseline
    suite_all = defaultdict(set)
    for k, (s, _) in now.items(): suite_all[s].add(k)
    oldset = set(old)
    for s, ks in suite_all.items():
        if ks and all(k in oldset for k in ks) and not all(now[k][1] == "pass" for k in ks):
            bad.append(f"PERFECT SUITE BROKEN {s}")
    if len(passing) < MIN_CASES: bad.append(f"ONLY {len(passing)} passing cases (gate {MIN_CASES})")
    gained = len(set(passing) - oldset)
    print(f"gbtests gate: {len(passing)} cases pass (baseline {len(old)}, gate >= {MIN_CASES}); {len(lost)} lost, {gained} gained")
    for b in bad: print(b)
    print("GATE " + ("FAIL" if bad else "PASS"))
    return 1 if bad else 0

if __name__ == "__main__": sys.exit(main())
