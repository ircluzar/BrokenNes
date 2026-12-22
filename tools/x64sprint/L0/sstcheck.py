"""SST allow-list gate (x64 sprint G12).  python -I sstcheck.py SST_DETAIL.txt [ALLOWLIST]
Reads the per-file lines of `Workshop --x86sst DIR --detail --out FILE` ("  PASS|FAIL NAME  pass/total ...") and compares them with the
[files] table of sst_allowlist.txt. Exit 0 = the run is COMPLETE (every file of the reference run present: 941 files, 1758699 cases, per-file case totals unchanged) and no file
outside the list fails and no listed file passes fewer cases; 1 = new/worse failures or an incomplete (crashed, truncated, partial) run.
The [complete] section of the allow-list carries the file count, the case total and every clean file with its case count.
Known weakness: the comparison is per file (pass counts), not per case id."""
import re, sys
det = sys.argv[1]; al = sys.argv[2] if len(sys.argv) > 2 else 'C:/BrokenNes-work/x64sprint/sst_allowlist.txt'
allow = {}; clean = {}; exp = {}; sec = None
for ln in open(al, encoding='utf-8'):
    ln = ln.rstrip('\n')
    if ln.startswith('['): sec = ln; continue
    if sec == '[files]' and ln and not ln.startswith('#'):
        p = ln.split('\t'); a, b = p[1].split('/'); allow[p[0]] = (int(a), int(b))
    if sec == '[complete]' and ln and not ln.startswith('#'):
        p = ln.split('\t')
        if p[0] in ('files', 'cases'): exp[p[0]] = int(p[1])
        else: clean[p[0]] = int(p[1])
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
inc = []   # completeness: a crashed or partial run must not pass
if not exp or not clean: inc.append('allow-list has no [complete] section (file count, case total, clean files): cannot prove the run is complete')
if missing: inc.append(f'{len(missing)} allow-listed files are not in this run (first: {", ".join(sorted(missing)[:5])})')
mc = [f for f in clean if f not in got]
if mc: inc.append(f'{len(mc)} clean reference files are not in this run (first: {", ".join(sorted(mc)[:5])})')
if exp and len(got) != exp.get('files'): inc.append(f'file count {len(got)}, reference {exp.get("files")}')
if exp and tot[1] != exp.get('cases'): inc.append(f'case total {tot[1]}, reference {exp.get("cases")}')
ct = [f for f, (a, b) in got.items() if (f in allow and b != allow[f][1]) or (f in clean and b != clean[f])]
if ct: inc.append(f'{len(ct)} files ran a different number of cases than the reference (first: {", ".join(sorted(ct)[:5])})')
extra = [f for f in got if f not in allow and f not in clean]
if extra and clean: inc.append(f'{len(extra)} files are not in the reference run (first: {", ".join(sorted(extra)[:5])})')
print(f'sstcheck: {len(got)} files, {tot[0]}/{tot[1]} pass; allow-list {len(allow)} files; new/worse {len(bad)}; better {len(better)}; listed files not in this run {len(missing)}')
for b in bad[:200]: print('  ' + b)
for b in inc: print('  INCOMPLETE: ' + b)
print('sstcheck: ' + ('FAIL' if bad or inc or not got else 'PASS'))
sys.exit(1 if bad or inc or not got else 0)
