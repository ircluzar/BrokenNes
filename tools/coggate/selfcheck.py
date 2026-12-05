#!/usr/bin/env python
r"""RIG-GATE t104: the ROM-free (or repo-ROM) self-checks of the Workshop, run against mutant DLLs on the dev PC.

  python -I tools/coggate/selfcheck.py --mut T/mut --out T/out/DEVPC [--only a,b] [--jobs 3]

For every DLL in --mut (base.dll first): a copy of the build folder named in T/mut/build.json (_bin) with the DLL swapped in runs each
check of CHECKS. The verdict of a check on a mutant is differential, the way the golden suite is: PASS when its exit code and its
output (timings removed, see norm()) equal those of base.dll on the same PC, FAIL otherwise. On base.dll a check is PASS when it
finished inside its time limit (its own exit code may be non-zero: --gbtest lists the ROMs this core still fails, which is the golden).
Results: <out>/base@sc.json and <out>/<id>@sc.json in pc_driver's format (matrix.py reads them as candidate runs, suffix @sc).
The test sets are local to the dev PC (C:\BrokenNes-tools\sega\test-sets, the repo's Windows\Resources); nothing is downloaded.
"""
import argparse, hashlib, json, os, re, shutil, subprocess, sys, time
from concurrent.futures import ThreadPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
PRIMARY = r'C:\Users\philt\OneDrive\Documents\PROJECTS\BrokenNes'          # git-excluded test ROM folders live in the primary checkout only
RES = os.path.join(REPO, 'Windows', 'Resources')
SETS = r'C:\BrokenNes-tools\sega\test-sets'
GBROMS = os.path.join(PRIMARY, 'Windows', 'Resources', 'gb-test-roms')
CHECKS = {
    'spctest':      ['--snestest', '--rom', os.path.join(RES, 'snes-test-roms', 'spctest', 'spctest.sfc')],
    'cputest':      ['--snestest', '--rom', os.path.join(RES, 'snes-test-roms', 'cputest', 'cputest-full.sfc')],
    'm68k-mul':     ['--m68ktest', '--set', '680x0', '--only', 'MUL'],
    'm68k-self':    ['--m68ktest', '--selftest'],
    'z80-inc':      ['--z80test', '--vectors', os.path.join(SETS, 'singlesteptests-z80', 'v1'), '--only', '3c'],
    'z80-self':     ['--z80test', '--selftest'],
    'z80-zexdoc':   ['--z80test', '--zex', os.path.join(SETS, 'zexall', 'zexdoc.com'), '--timeout', '400'],
    'md-test':      ['--md-test'],
    'md-pic-test':  ['--md-pic-test'],
    'gbtest':       ['--gbtest', '--roms', GBROMS, '--out', '{work}'],
}
LIMIT = {'z80-zexdoc': 500}


def norm(txt):
    out = []
    for l in txt.splitlines():
        if re.search(r'(?i)\bwall\b|elapsed|per second|/s\b|MHz|speed', l):
            continue
        l = re.sub(r'\d[\d,]*(\.\d+)?\s*(ms|s)\b', '#t', l)
        out.append(l.rstrip())
    return '\n'.join(out)


def run_check(exe, name, work):
    w = os.path.join(work, name); os.makedirs(w, exist_ok=True)
    args = [a.replace('{work}', w) for a in CHECKS[name]]
    t0 = time.time()
    try:
        p = subprocess.run([exe] + args, capture_output=True, timeout=LIMIT.get(name, 300), cwd=w)
        rc, txt = p.returncode, (p.stdout + p.stderr).decode('utf-8', 'replace')
    except subprocess.TimeoutExpired:
        rc, txt = 'timeout', ''
    return name, rc, norm(txt), int((time.time() - t0) * 1000)


def run_dll(binsrc, dll, rid, only, work_root, jobs):
    work = os.path.join(work_root, rid)
    shutil.rmtree(work, ignore_errors=True)
    shutil.copytree(binsrc, os.path.join(work, 'bin'))
    shutil.copy2(dll, os.path.join(work, 'bin', 'BrokenNes.Workshop.dll'))
    exe = os.path.join(work, 'bin', 'BrokenNes.Workshop.exe')
    with ThreadPoolExecutor(jobs) as ex:
        res = list(ex.map(lambda n: run_check(exe, n, os.path.join(work, 'w')), only))
    shutil.rmtree(work, ignore_errors=True)
    return {n: (rc, txt, ms) for n, rc, txt, ms in res}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--mut', required=True); ap.add_argument('--out', required=True); ap.add_argument('--only', default='')
    ap.add_argument('--checks', default=','.join(CHECKS)); ap.add_argument('--jobs', type=int, default=3); ap.add_argument('--pc', default='DEVPC')
    a = ap.parse_args()
    build = json.load(open(os.path.join(a.mut, 'build.json'), encoding='utf-8'))
    binsrc = build['_bin']
    checks = a.checks.split(',')
    os.makedirs(a.out, exist_ok=True)
    work_root = os.path.join(os.path.dirname(os.path.abspath(a.out)), '_scwork')
    basef = os.path.join(a.out, 'base@sc.json')
    gold = os.path.join(os.path.dirname(os.path.abspath(a.out)), 'sc_golden.json')
    if os.path.exists(gold):
        g = json.load(open(gold, encoding='utf-8'))
    else:
        r = run_dll(binsrc, os.path.join(a.mut, 'base.dll'), 'base', checks, work_root, a.jobs)
        g = {n: dict(rc=rc, sha=hashlib.sha256(txt.encode()).hexdigest(), text=txt, ms=ms) for n, (rc, txt, ms) in r.items()}
        json.dump(g, open(gold, 'w', encoding='utf-8'), indent=1)
        cases = {'sc:' + n: dict(status='TIMEOUT' if v['rc'] == 'timeout' else 'PASS', ms=v['ms'], note='rc=%s' % v['rc']) for n, v in g.items()}
        json.dump(dict(run='base@sc', id='base', pc=a.pc, scope='sc', status='done', cases=cases), open(basef, 'w', encoding='utf-8'))
        print('base:', {n: (v['rc'], v['ms']) for n, v in g.items()}, flush=True)
    ids = [x for x in a.only.split(',') if x] if a.only else sorted(k for k, v in build.items() if not k.startswith('_') and v.get('status') == 'built')
    for i in ids:
        of = os.path.join(a.out, i + '@sc.json')
        if os.path.exists(of):
            continue
        t0 = time.time()
        r = run_dll(binsrc, os.path.join(a.mut, i + '.dll'), i, checks, work_root, a.jobs)
        cases = {}
        for n, (rc, txt, ms) in r.items():
            same = rc == g[n]['rc'] and hashlib.sha256(txt.encode()).hexdigest() == g[n]['sha']
            note = ''
            if not same:
                gl, ml = g[n]['text'].splitlines(), txt.splitlines()
                diff = [l for l in ml if l not in set(gl)][:3]
                note = ('rc %s vs %s; ' % (rc, g[n]['rc']) if rc != g[n]['rc'] else '') + ' | '.join(diff)
            cases['sc:' + n] = dict(status='TIMEOUT' if rc == 'timeout' else ('PASS' if same else 'FAIL'), ms=ms, note=note[:300])
        json.dump(dict(run=i + '@sc', id=i, pc=a.pc, scope='sc', status='done', secs=round(time.time() - t0, 1), cases=cases), open(of, 'w', encoding='utf-8'))
        bad = [k for k, v in cases.items() if v['status'] != 'PASS']
        print('%s %-34s %5.0fs kills: %s' % (time.strftime('%H:%M:%S'), i, time.time() - t0, ', '.join(bad) or '-'), flush=True)
    return 0


if __name__ == '__main__':
    sys.exit(main())
