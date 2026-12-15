# [UAT/n64] saves/verdict.py <mode> <id> <A run> <B run>: the pass line for saves/restart.sh (see there).
import hashlib, json, os, re, sys
mode, gid, A, B = sys.argv[1:5]

def rep(d):
    return json.load(open(os.path.join(d, 'report.json')))

def ok_run(d):
    r = rep(d); log = open(os.path.join(d, 'probe.log'), errors='replace').read().strip().splitlines()
    bad = []
    if not log or log[-1].strip() != 'rc=0': bad.append('%s: probe %s' % (os.path.basename(d), log[-1] if log else 'no log'))
    if r.get('error'): bad.append('%s: error %s' % (os.path.basename(d), str(r['error']).splitlines()[0]))
    if r.get('firstChanceExceptions'): bad.append('%s: exceptions %d' % (os.path.basename(d), len(r['firstChanceExceptions'])))
    return bad

def cps(d):
    return {c['name']: c for c in rep(d).get('checkpoints') or []}

def rd(d, f):
    p = os.path.join(d, f)
    return open(p, 'rb').read() if os.path.exists(p) else None

def sha(b):
    return hashlib.sha1(b).hexdigest()[:12] if b is not None else 'missing'

bad = ok_run(A) + ok_run(B); info = []
if mode == 'state':
    # a = A ran on from speed (no load), c = A loaded speed in its own (already running) session, b = B loaded speed in a
    # fresh process after 1 frame. Pass: b's picture equals c's and b equals a or c in every emulated field (leaf field
    # hashes, COR64_SAVESTATE_FIELDHASH; the RSP JIT spin-loop cache m_SpinGen/m_SpinOk is not machine state).
    # exact = b also equals a (the restart continues as if the game had never been saved).
    a, b, c = cps(A).get('a300'), cps(B).get('b300'), cps(A).get('c300')
    if not a or not b or not c: bad.append('checkpoint missing')
    else:
        info.append('frameHash a/b/c %s/%s/%s' % (a['frameHash'], b['frameHash'], c['frameHash']))
        if b['frameHash'] != c['frameHash'] and b['frameHash'] != a['frameHash']: bad.append('picture after restart matches neither run')
    CACHE = ('m_SpinGen', 'm_SpinOk')
    def leaves(d, n):
        p = os.path.join(d, 'fields_%d.txt' % n)
        if not os.path.exists(p): return None
        ls = [l.split() for l in open(p) if l.strip()]
        out = {}
        for i, l in enumerate(ls):
            if i > 0 and int(ls[i - 1][0]) > int(l[0]): continue   # a parent (listed after its fields)
            if l[1].rsplit('.', 1)[-1] in CACHE: continue
            out.setdefault(l[1], []).append(l[3])
        return out
    def fdiff(x, y):
        if x is None or y is None: return None
        return sorted(k for k in set(x) | set(y) if x.get(k) != y.get(k))
    # every session saves its power-on state first
    # fields_<n>: n = 1 + the save's place among the script's savestate lines (cert scripts may save states before speed)
    def fidx(d, name):
        ss = [l.split()[1] for l in open(os.path.join(d, 'script.txt')) if l.split()[:1] == ['savestate'] and len(l.split()) > 1]
        return 2 + ss.index(name) if name in ss else -1
    la, lb, lc = leaves(A, fidx(A, 'a300')), leaves(B, fidx(B, 'b300')), leaves(A, fidx(A, 'c300'))
    dbc, dba = fdiff(lb, lc), fdiff(lb, la)
    if dbc is None: bad.append('no field hashes')
    else:
        info.append('fields b~c %d b~a %d %s' % (len(dbc), len(dba), ','.join(k.rsplit('.', 2)[-2] + '.' + k.rsplit('.', 1)[-1] for k in (dba if not dbc else dbc)[:4])))
        info.append('exact' if not dba else 'same-as-inprocess-load' if not dbc else 'neither')
        if dbc and dba: bad.append('restart load matches neither the run nor the in-process load')
elif mode == 'battery':
    pre, post, rst = rd(A, 'pre_reset.sav'), rd(A, 'post_reset.sav'), rd(B, 'post_restart.sav')
    typ = rep(A).get('saveType')
    fill = 0xFF if typ == 'FlashRam' else 0
    nz = sum(1 for x in (pre or b'') if x != fill)
    info.append('type=%s size=%d nonfill=%d pre=%s post_reset=%s post_restart=%s' % (typ, len(pre or b''), nz, sha(pre), sha(post), sha(rst)))
    if nz == 0: bad.append('the game wrote no save')
    if rst is None or rst != post: bad.append('save after restart differs from save after in-process reset')
    # the boot-to-file-screen pictures: every screenshot in B must match A's of the same name (A took them after its reset)
    ca, cb = cps(A), cps(B)
    shots = [n for n, c in cb.items() if c.get('kind') == 'screenshot']
    diff = [n for n in shots if n in ca and ca[n]['frameHash'] != cb[n]['frameHash']]
    info.append('screens %d same %d' % (len(shots), len([n for n in shots if n in ca]) - len(diff)))
    if diff: bad.append('file-screen pictures differ: ' + ','.join(diff))
elif mode == 'pak':
    a, b = rd(A, 'a.mpk'), rd(B, 'b.mpk')
    info.append('pak %s/%s' % (sha(a), sha(b)))
    if a is None or a != b: bad.append('Controller Pak differs after restart')
    if a is not None and a[0x20:0x40] == bytes(32): bad.append('no libultra pak header')
elif mode == 'dezaemon':
    log = open(os.path.join(B, 'probe.log'), errors='replace').read()
    want = {'0': 'B4A40001', '7FFC': 'B4A4001F', '40000': 'B4A40002', '47FFC': 'B4A4002F', '80000': 'B4A40003', '87FFC': 'B4A4003F'}
    got = dict(re.findall(r'^DOM2 (\S+) frame=\d+ (\S+)', log, re.M))
    info.append('type=%s size=%d words %s' % (rep(A).get('saveType'), len(rd(A, 'a.sav') or b''), ' '.join('%s=%s' % (k, got.get(k)) for k in want)))
    if rep(A).get('saveType') != 'Sram96K': bad.append('not Sram96K')
    if any(got.get(k) != v for k, v in want.items()): bad.append('banked words lost')
    av = rd(A, 'a.sav')
    if av is not None and len(av) == 0x18000 and len({av[0:4], av[0x8000:0x8004], av[0x10000:0x10004]}) != 3: bad.append('banks alias')
print('L4 %s %s %s %s | A=%s B=%s %s' % (mode, gid, 'PASS' if not bad else 'FAIL', '; '.join(info), A, B, '; '.join(bad)))
sys.exit(1 if bad else 0)
