#!/usr/bin/env python
r"""RIG-GATE Stage B: runs ON a test PC (fleet or dev). One queue of mutant runs, one result file per run, restartable.

  python -I pc_driver.py --root C:\\brokennes\\cog\\gateb --queue queue_AMBER.json --jobs 4 [--pc AMBER]

Layout under --root (made by fleet_gate.py kit):
  base\            the unmutated Workshop build (whole bin folder)
  mut\<id>.dll     one BrokenNes.Workshop.dll per mutant (base.dll = the unmutated one)
  repo\UAT\...     run-suite.ps1, run-parallel.ps1, lib, cases, butcher; repo\Windows\Data\story; repo\tools\x86-cpu\cpuvec.bin
  romstore\        the ROMs the cases name + index.json;  inplace\game.nes (the mapper-30 case's ROM)
  out\<run>.json   results;  w\<run>\  scratch (deleted after the run)
A queue entry is {"id": mutant id, "scope": nes|nesx|console|all|x86|all+x86, "run": result name (default id)}.
Scopes: nes = cases with a NES ROM (kinds romtest, savestate); console = kinds session, sega-run + the walls suite;
snes / gb / md = that console's own cases + every console case that names a core (cpu / ppu / apu / swap) + walls;
nesx = nes + the console cases that name a NES chip (ppu / apu / swap contains "NES"); all = every case; x86 = the battery's
ROM-free x86 self-checks (not golden cases: run here as extra cases named x86:<verb>). Benchmarks (informational) never run.
A case that does not finish inside its time limit is TIMEOUT. A run longer than --run-limit seconds is stopped: status "run-timeout".
"""
import argparse, json, os, re, shutil, socket, subprocess, sys, time

X86 = {'x86test': ['--x86test'], 'x86dev': ['--x86dev'], 'x86video': ['--x86video'], 'x86ide': ['--x86ide'], 'x86pci': ['--x86pci'],
       'x86voodoo': ['--x86voodoo'], 'x86engines': ['--x86engines'], 'x86cards': ['--x86cards'], 'x86fdc': ['--x86fdc'],
       'x86cpu': ['--x86cpu', '--vec', '{repo}\\tools\\x86-cpu\\cpuvec.bin']}


def console_of(case):
    """The console a case's ROM belongs to: the manifest root it names ({snes}/...), else the file extension."""
    rom = str(case.get('rom', '')).lower()
    for c in ('snes', 'gb', 'sms', 'gg', 'md'):
        if rom.startswith('{%s}' % c):
            return c
    ext = rom.rsplit('.', 1)[-1]
    return {'sfc': 'snes', 'smc': 'snes', 'gb': 'gb', 'gbc': 'gb', 'sms': 'sms', 'sg': 'sms', 'gg': 'gg', 'bin': 'md', 'md': 'md', 'nes': 'nes'}.get(ext, '?')


def in_scope(scope, suite, case):
    kind = case.get('kind', 'romtest')
    if kind == 'benchmark':
        return False
    if scope in ('hb', 'hc'):
        return True
    nes = kind in ('romtest', 'savestate')
    walls = suite == 'walls'
    console = (not nes) or walls
    neschip = any('NES' in str(case.get(k, '')) for k in ('ppu', 'apu', 'cpu', 'swap'))
    cross = any(case.get(k) for k in ('ppu', 'apu', 'cpu', 'swap'))          # a case that names a core: it may borrow another console's chip
    if scope == 'nes':
        return nes
    if scope == 'console':
        return console
    if scope == 'nesx':
        return nes or neschip
    if scope in ('snes', 'gb', 'md'):                                         # one console's own cases + every console case that names a core + walls
        return console and (walls or cross or console_of(case) == scope)
    return scope in ('all', 'all+x86')


def make_cases(root, scope, dst):
    """Writes the scoped copies of the manifests; returns the case ids."""
    os.makedirs(dst, exist_ok=True)
    ids = []
    src = os.path.join(root, 'repo', 'UAT', 'cases_' + scope if scope in ('hb', 'hc') else 'cases')   # hc: the t104 candidates      # hb: the candidate hole closers (suite holes-b), kept apart from the golden suite
    for f in sorted(os.listdir(src)):
        if not f.endswith('.json'):
            continue
        doc = json.load(open(os.path.join(src, f), encoding='utf-8-sig'))
        suite = doc.get('suite', f[:-5])
        doc['cases'] = [c for c in doc.get('cases', []) if in_scope(scope, suite, c)]
        if not doc['cases']:
            continue
        roots = doc.get('roots') or {}
        if 'desktop' in roots and not os.path.exists(os.path.join(roots['desktop'], 'game.nes')):
            roots['desktop'] = os.path.join(root, 'inplace').replace('\\', '/')     # the mapper-30 ROM is indexed in place on the dev PC
        for k, v in list(roots.items()):
            vv = str(v).replace('\\', '/')                                         # a root inside the dev PC's ROM store: the PC's own copy
            if vv.lower().startswith('c:/brokennes-work/romstore') and not os.path.isdir(vv):
                roots[k] = os.path.join(root, 'romstore').replace('\\', '/') + vv[len('c:/brokennes-work/romstore'):]
        ids += [c['id'] for c in doc['cases']]
        json.dump(doc, open(os.path.join(dst, f), 'w', encoding='utf-8'))
    return ids


def env_for(root):
    e = dict(os.environ)
    e['BROKENNES_ROMSTORE'] = os.path.join(root, 'romstore')
    e['PSExecutionPolicyPreference'] = 'Bypass'
    for d in (r'C:\brokennes\kit\dotnet',):
        if os.path.exists(os.path.join(d, 'dotnet.exe')) and not shutil.which('dotnet'):
            e['DOTNET_ROOT'] = d
    for z in (r'C:\brokennes\n64\7z\7z.exe',):
        if os.path.exists(z) and not os.path.exists(r'C:\Program Files\7-Zip\7z.exe'):
            e['BROKENNES_7Z'] = z
    return e


def run_x86(root, exe, env, jobs, limit, work):
    res = {}
    pend = list(X86.items())
    live = []
    while pend or live:
        while pend and len(live) < jobs:
            k, a = pend.pop(0)
            a = [x.replace('{repo}', os.path.join(root, 'repo')) for x in a]
            fo = open(os.path.join(work, k + '.txt'), 'w', encoding='utf-8', errors='replace')
            live.append((k, subprocess.Popen([exe] + a, stdout=fo, stderr=subprocess.STDOUT, env=env, cwd=work), time.time(), fo))
        time.sleep(0.5)
        for it in list(live):
            k, p, t0, fo = it
            rc = p.poll()
            if rc is None and time.time() - t0 > limit:
                p.kill(); p.wait(); rc = 'timeout'
            if rc is None:
                continue
            fo.close(); live.remove(it)
            txt = open(os.path.join(work, k + '.txt'), encoding='utf-8', errors='replace').read().splitlines()
            last = ([l for l in txt if l.strip()] or [''])[-1]
            # the battery's rule (UAT/battery.ps1 4b)
            bad = rc != 0 or any(re.search(r'FAILED|CRASH|NOT EXACT', l) for l in txt) or re.search(r'[1-9]\d* flagged', last)
            res['x86:' + k] = dict(status='TIMEOUT' if rc == 'timeout' else ('FAIL' if bad else 'PASS'), note=last[:200] if bad else '', ms=int((time.time() - t0) * 1000))
    return res


def run_one(root, q, jobs, run_limit, case_limit, pc):
    rid = q.get('run') or q['id']
    outf = os.path.join(root, 'out', rid + '.json')
    if os.path.exists(outf):
        return
    work = os.path.join(root, 'w', rid)
    shutil.rmtree(work, ignore_errors=True)
    shutil.copytree(os.path.join(root, 'base'), os.path.join(work, 'bin'))
    dll = os.path.join(root, 'mut', q['id'] + '.dll')
    if not os.path.exists(dll):
        json.dump(dict(run=rid, id=q['id'], pc=pc, scope=q['scope'], status='no-dll'), open(outf, 'w'))
        return
    shutil.copy2(dll, os.path.join(work, 'bin', 'BrokenNes.Workshop.dll'))
    exe = os.path.join(work, 'bin', 'BrokenNes.Workshop.exe')
    env = env_for(root)
    env['TEMP'] = env['TMP'] = os.path.join(work, 'tmp')          # the suite's generated programs and scratch stay inside the run
    os.makedirs(env['TEMP'], exist_ok=True)
    t0 = time.time()
    res, status, scope = {}, 'done', q['scope']
    if scope != 'x86':
        ids = make_cases(root, scope, os.path.join(work, 'cases'))
        sj = os.path.join(work, 'suite.json')
        cmd = ['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', os.path.join(root, 'repo', 'UAT', 'run-parallel.ps1'), '-Exe', exe, '-Jobs', str(jobs),
               '-CasesDir', os.path.join(work, 'cases'), '-Json', sj, '-WorkDir', os.path.join(work, 'shards'), '-TimeoutSeconds', str(case_limit)]
        lf = open(os.path.join(work, 'suite.txt'), 'w', encoding='utf-8', errors='replace')
        p = subprocess.Popen(cmd, stdout=lf, stderr=subprocess.STDOUT, env=env, cwd=work)
        try:
            p.wait(timeout=run_limit)
        except subprocess.TimeoutExpired:
            subprocess.run(['taskkill', '/T', '/F', '/PID', str(p.pid)], capture_output=True)      # only the tree this run started
            status = 'run-timeout'
        lf.close()
        rows = []
        if os.path.exists(sj):
            rows = json.load(open(sj, encoding='utf-8-sig')).get('cases', [])
        else:                                                                                     # a stopped run: take what the shards finished
            sh = os.path.join(work, 'shards')
            for f in (os.listdir(sh) if os.path.isdir(sh) else []):
                if re.fullmatch(r'shard\d+\.json', f):
                    try:
                        rows += json.load(open(os.path.join(sh, f), encoding='utf-8-sig')).get('cases', [])
                    except Exception:
                        pass
        for r in rows:
            st = r.get('status')
            note = str(r.get('note') or '')
            if st == 'FAIL' and 'timed out' in note.lower():
                st = 'TIMEOUT'
            res[r['id']] = dict(status=st, ms=r.get('ms'), note=(note[:160] if st != 'PASS' else ''), actual=(str(r.get('actual'))[:60] if st != 'PASS' else ''))
        for i in ids:
            res.setdefault(i, dict(status='NORESULT', note=status))
        if status == 'done' and not rows:
            status = 'no-results'
            try:
                res['_log'] = dict(status='', note=open(os.path.join(work, 'suite.txt'), encoding='utf-8', errors='replace').read()[-600:])
            except Exception:
                pass
    if scope in ('x86', 'all+x86'):
        xw = os.path.join(work, 'x86'); os.makedirs(xw, exist_ok=True)
        res.update(run_x86(root, exe, env, jobs, 400, xw))
    doc = dict(run=rid, id=q['id'], pc=pc, scope=scope, status=status, jobs=jobs, secs=round(time.time() - t0, 1), cases=res)
    tmp = outf + '.tmp'
    json.dump(doc, open(tmp, 'w', encoding='utf-8'))
    os.replace(tmp, outf)
    shutil.rmtree(work, ignore_errors=True)
    n = sum(1 for v in res.values() if v.get('status') in ('FAIL', 'TIMEOUT', 'NORESULT'))
    print('%s %-36s %-8s %3d cases %3d not-pass %6.0fs %s' % (time.strftime('%H:%M:%S'), rid, scope, len(res), n, doc['secs'], status), flush=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--root', required=True); ap.add_argument('--queue', required=True)
    ap.add_argument('--jobs', type=int, default=os.cpu_count() or 4)
    ap.add_argument('--run-limit', type=int, default=1800); ap.add_argument('--case-limit', type=int, default=240)
    ap.add_argument('--pc', default=socket.gethostname().upper())
    a = ap.parse_args()
    os.makedirs(os.path.join(a.root, 'out'), exist_ok=True)
    qf = a.queue if os.path.isabs(a.queue) else os.path.join(a.root, a.queue)
    done = set()
    while True:                                   # the queue file may grow while the job runs
        try:
            queue = json.load(open(qf, encoding='utf-8'))
        except Exception:                         # the file is being replaced
            time.sleep(3); continue
        todo = [q for q in queue if (q.get('run') or q['id']) not in done]
        if not todo:
            break
        q = todo[0]
        try:
            run_one(a.root, q, a.jobs, a.run_limit, a.case_limit, a.pc)
        except Exception as e:
            print('ERROR %s %r' % (q, e), flush=True)
        done.add(q.get('run') or q['id'])
    print('QUEUE DONE', flush=True)


if __name__ == '__main__':
    main()
