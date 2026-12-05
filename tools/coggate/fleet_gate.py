#!/usr/bin/env python
"""RIG-GATE Stage B: the dev-PC side of the mutant runs on leased fleet PCs.

  python -I tools/coggate/fleet_gate.py stage  --ticket T --mut T/mut --suite-json <a green suite.json of this PC>
  python -I tools/coggate/fleet_gate.py kit    --ticket T --pcs AMBER,CORAL
  python -I tools/coggate/fleet_gate.py send   --ticket T --pc AMBER --ids a,b,c            (mutant DLLs)
  python -I tools/coggate/fleet_gate.py queue  --ticket T --pc AMBER --file queue_AMBER.json (replace the PC's queue)
  python -I tools/coggate/fleet_gate.py start  --ticket T --pc AMBER --job gateb_amber_1 --jobs 4
  python -I tools/coggate/fleet_gate.py poll   --pc AMBER --job gateb_amber_1
  python -I tools/coggate/fleet_gate.py pull   --ticket T --pc AMBER

Everything on a PC lives under C:\\brokennes\\cog\\gateb (C:\\brokennes is the fleet's recorded folder). ROMs come from the local ROM store
(C:/BrokenNes-work/romstore) and go only there; nothing is downloaded. Use only the PCs the conductor leased to you.
The fleet tools are on the stick: E:\\fleet (jobs.put / job / poll, pull.pull).
"""
import argparse, json, os, shutil, sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
STORE = r'C:\BrokenNes-work\romstore'
REMOTE = os.environ.get('COGGATE_REMOTE', r'C:\brokennes\cog\gateb')   # t104 used C:\brokennes\cog\gatec
KITPY = r'C:\brokennes\kit\py\python.exe'


def fleet():
    sys.path.insert(0, r'E:\fleet')
    import fleet as f, jobs, pull
    return f, jobs, pull


def cmd_stage(a):
    st = os.path.join(a.ticket, 'stage')
    shutil.rmtree(st, ignore_errors=True)
    rec = json.load(open(os.path.join(a.mut, 'build.json'), encoding='utf-8'))
    shutil.copytree(rec['_bin'], os.path.join(st, 'base'))
    shutil.copy2(os.path.join(a.mut, 'base.dll'), os.path.join(st, 'base', 'BrokenNes.Workshop.dll'))     # the artifacts folder may hold a later build
    for p in ('BrokenNes.Workshop.pdb',):
        try: os.remove(os.path.join(st, 'base', p))
        except OSError: pass
    uat = os.path.join(st, 'repo', 'UAT')
    os.makedirs(uat)
    for f in ('run-suite.ps1', 'run-parallel.ps1'):
        shutil.copy2(os.path.join(REPO, 'UAT', f), uat)
    for d in ('cases', 'lib', 'butcher'):
        shutil.copytree(os.path.join(REPO, 'UAT', d), os.path.join(uat, d))
    shutil.copytree(os.path.join(REPO, 'Windows', 'Data', 'story'), os.path.join(st, 'repo', 'Windows', 'Data', 'story'))
    os.makedirs(os.path.join(st, 'repo', 'tools', 'x86-cpu'))
    shutil.copy2(os.path.join(REPO, 'tools', 'x86-cpu', 'cpuvec.bin'), os.path.join(st, 'repo', 'tools', 'x86-cpu'))
    shutil.copy2(os.path.join(HERE, 'pc_driver.py'), st)
    # the ROMs the cases resolved to on this PC (a green suite.json names each one)
    n = size = 0
    seen = set()
    for c in json.load(open(a.suite_json, encoding='utf-8-sig'))['cases']:
        p = c['rom'].split('#')[0]
        if p.lower() in seen:
            continue
        seen.add(p.lower())
        if p.lower().startswith(STORE.lower() + '\\'):
            dst = os.path.join(st, 'romstore', p[len(STORE) + 1:])
        elif os.path.basename(p).lower() == 'game.nes':
            dst = os.path.join(st, 'inplace', 'game.nes')
        else:
            continue                                   # story ROMs (in the repo copy) and the programs the Workshop writes itself
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        shutil.copy2(p, dst); n += 1; size += os.path.getsize(dst)
    shutil.copy2(os.path.join(STORE, 'index.json'), os.path.join(st, 'romstore'))
    print('staged %s: %d ROM files, %.1f MB' % (st, n, size / 1e6))


def cmd_kit(a):
    f, jobs, pull = fleet()
    names = a.pcs.split(',')
    print(jobs.put(os.path.join(a.ticket, 'stage'), REMOTE, names))
    b = f.boxes()
    for n in names:
        print(n, f.run(b[n], r"(Get-ChildItem '%s' -Recurse -File | Measure-Object -Sum Length | ForEach-Object { '{0} files {1:0.0} MB' -f $_.Count, ($_.Sum/1MB) }); Test-Path '%s\base\BrokenNes.Workshop.exe'" % (REMOTE, REMOTE))[1])


def cmd_send(a):
    f, jobs, pull = fleet()
    tmp = os.path.join(a.ticket, 'send_' + a.pc)
    shutil.rmtree(tmp, ignore_errors=True); os.makedirs(tmp)
    for i in a.ids.split(','):
        src = os.path.join(a.ticket, 'mut', i + '.dll')
        try: os.link(src, os.path.join(tmp, i + '.dll'))
        except OSError: shutil.copy2(src, os.path.join(tmp, i + '.dll'))
    print(jobs.put(tmp, REMOTE + r'\mut', [a.pc]))
    shutil.rmtree(tmp, ignore_errors=True)


def cmd_queue(a):
    f, jobs, pull = fleet()
    tmp = os.path.join(a.ticket, 'q_' + a.pc)
    shutil.rmtree(tmp, ignore_errors=True); os.makedirs(tmp)
    shutil.copy2(a.file, os.path.join(tmp, 'queue.json'))
    shutil.copy2(os.path.join(HERE, 'pc_driver.py'), tmp)
    print(jobs.put(tmp, REMOTE, [a.pc]))
    shutil.rmtree(tmp, ignore_errors=True)


def cmd_start(a):
    f, jobs, pull = fleet()
    cmd = r'%s -I %s\pc_driver.py --root %s --queue queue.json --jobs %d --pc %s' % (KITPY, REMOTE, REMOTE, a.jobs, a.pc + os.environ.get('COGGATE_PCSUFFIX', ''))
    print(jobs.job(f.boxes()[a.pc], a.job, cmd, REMOTE, None, limit=a.limit, low=False))


def cmd_poll(a):
    f, jobs, pull = fleet()
    rc, tail = jobs.poll(f.boxes()[a.pc], a.job, a.tail)
    print('rc', rc); print(tail)


def cmd_pull(a):
    f, jobs, pull = fleet()
    dst = os.path.join(a.ticket, 'out', a.pc)
    print(pull.pull(f.boxes()[a.pc], REMOTE + r'\out', dst))


PROBES = ['nes-cpu-cmp-carry', 'nes-ppu-finex', 'nes-apu-frame-length', 'z80-djnz', 'snes-cpu-adc8-carry', 'x86-parity-table']


def plan():
    """The run order: controls, then the families in turn (so a stopped campaign is still balanced), the scope probes after the first 18."""
    import collections
    muts = json.load(open(os.path.join(HERE, 'mutants.json'), encoding='utf-8'))['mutants']
    out = [dict(id=m['id'], scope=m['scope'], run=m['id']) for m in muts if m['family'] == 'control']
    fam = collections.OrderedDict()
    for m in muts:
        if m['family'] != 'control':
            fam.setdefault(m['family'], []).append(m)
    rr = []
    while any(fam.values()):
        for f in list(fam):
            if fam[f]:
                m = fam[f].pop(0); rr.append(dict(id=m['id'], scope=m['scope'], run=m['id']))
    probes = [dict(id=i, scope='all+x86' if i.startswith('x86') else 'all', run=i + '@all') for i in PROBES]
    return out + rr[:18] + probes + rr[18:]


def cmd_feed(a):
    """Give every built, not yet assigned run to a PC (--pcs AMBER:3,CORAL:2 = weights), send its DLL, extend the PC's queue, start a job if none runs."""
    f, jobs, pull = fleet()
    build = json.load(open(os.path.join(a.ticket, 'mut', 'build.json'), encoding='utf-8'))
    af = os.path.join(a.ticket, 'assign.json')
    st = json.load(open(af, encoding='utf-8')) if os.path.exists(af) else dict(runs={}, jobs={}, sent={})
    weights = [(x.split(':')[0], int(x.split(':')[1]) if ':' in x else 1) for x in a.pcs.split(',')]
    wheel = [pc for pc, w in weights for _ in range(w)]
    ready = [q for q in plan() if q['run'] not in st['runs'] and build.get(q['id'], {}).get('status') in ('built', 'identical')]
    if a.skip_scope:
        ready = [q for q in ready if q['scope'] not in a.skip_scope.split(',')]
    if a.max:
        ready = ready[:a.max]
    load = {pc: sum(1 for v in st['runs'].values() if v['pc'] == pc) / w for pc, w in weights}
    new = {pc: [] for pc, _ in weights}
    for q in ready:
        pc = min(load, key=lambda k: (load[k], k))
        load[pc] += 1.0 / dict(weights)[pc]
        st['runs'][q['run']] = dict(pc=pc, id=q['id'], scope=q['scope'])
        new[pc].append(q)
    b = f.boxes()
    for pc, _ in weights:
        need = sorted(set(q['id'] for q in new[pc]) - set(st['sent'].get(pc, [])))
        if need:
            a2 = argparse.Namespace(ticket=a.ticket, pc=pc, ids=','.join(need)); cmd_send(a2)
            st['sent'].setdefault(pc, []).extend(need)
        queue = [dict(id=v['id'], scope=v['scope'], run=k) for k, v in st['runs'].items() if v['pc'] == pc]
        qf = os.path.join(a.ticket, 'queue_%s.json' % pc)
        json.dump(queue, open(qf, 'w', encoding='utf-8'))
        if new[pc]:
            cmd_queue(argparse.Namespace(ticket=a.ticket, pc=pc, file=qf))
        last = st['jobs'].get(pc)
        rc = jobs.poll(b[pc], last, 1)[0] if last else 0
        if rc is not None and new[pc]:
            n = int(last.rsplit('_', 1)[1]) + 1 if last else 1
            job = 'gateb_%s_%d' % (pc.lower(), n)
            cmd_start(argparse.Namespace(pc=pc, job=job, jobs=a.jobs, limit=a.limit))
            st['jobs'][pc] = job
        print(pc, 'new', len(new[pc]), 'queue', len(queue), 'job', st['jobs'].get(pc))
        json.dump(st, open(af, 'w', encoding='utf-8'), indent=1)


def cmd_status(a):
    f, jobs, pull = fleet()
    st = json.load(open(os.path.join(a.ticket, 'assign.json'), encoding='utf-8'))
    b = f.boxes()
    for pc, job in st['jobs'].items():
        rc, tail = jobs.poll(b[pc], job, a.tail)
        n = f.run(b[pc], r"(Get-ChildItem '%s\out' -Filter *.json).Count" % REMOTE)[1]
        print('== %s %s rc=%s results=%s of %d' % (pc, job, rc, n, sum(1 for v in st['runs'].values() if v['pc'] == pc) + 1))
        print(tail)


if __name__ == '__main__':
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest='cmd', required=True)
    for name in ('stage', 'kit', 'send', 'queue', 'start', 'poll', 'pull', 'feed', 'status'):
        s = sub.add_parser(name)
        s.add_argument('--ticket'); s.add_argument('--pc'); s.add_argument('--pcs'); s.add_argument('--mut'); s.add_argument('--suite-json')
        s.add_argument('--ids'); s.add_argument('--file'); s.add_argument('--job'); s.add_argument('--jobs', type=int, default=4)
        s.add_argument('--limit', type=int, default=8 * 3600); s.add_argument('--max', type=int, default=0); s.add_argument('--skip-scope', default=''); s.add_argument('--tail', type=int, default=8)
    a = ap.parse_args()
    globals()['cmd_' + a.cmd](a)
