"""SST allow-list gate (x64 sprint G12).  python -I sstcheck.py SST_DETAIL.txt [ALLOWLIST]
Reads the per-file lines of `Workshop --x86sst DIR --detail --out FILE` ("  PASS|FAIL NAME  pass/total ...") and compares them with the
[files] table of sst_allowlist.txt. Exit 0 = no file outside the list fails and no listed file passes fewer cases; 1 = new failures (listed)."""
import re, sys
det = sys.argv[1]; al = sys.argv[2] if len(sys.argv) > 2 else 'C:/BrokenNes-work/x64sprint/sst_allowlist.txt'
allow = {}; sec = None
for ln in open(al, encoding='utf-8'):
    ln = ln.rstrip('\n')
    if ln.startswith('['): sec = ln; continue
    if sec == '[files]' and ln and not ln.startswith('#'):
        p = ln.split('\t'); a, b = p[1].split('/'); allow[p[0]] = (int(a), int(b))
got = {}; tot = [0, 0]
for ln in open(det, encoding='utf-8', errors='replace'):
    m = re.match(r'\s+(PASS|FAIL)\s+(\S+)\s+(\d+)/(\d+)', ln)
    if m: got[m.group(2)] = (int(m.group(3)), int(m.group(4))); tot[0] += int(m.group(3)); tot[1] += int(m.group(4))
bad = []
for f, (a, b) in sorted(got.items()):
    if a == b: continue
    if f not in allow: bad.append(f'NEW failing file {f}: {a}/{b}')
    elif a < allow[f][0]: bad.append(f'WORSE {f}: {a}/{b} (allow-list {allow[f][0]}/{allow[f][1]})')
better = [f for f, (a, b) in got.items() if f in allow and a > allow[f][0]]
missing = [f for f in allow if f not in got]
print(f'sstcheck: {len(got)} files, {tot[0]}/{tot[1]} pass; allow-list {len(allow)} files; new/worse {len(bad)}; better {len(better)}; listed files not in this run {len(missing)}')
for b in bad[:200]: print('  ' + b)
sys.exit(1 if bad or not got else 0)
