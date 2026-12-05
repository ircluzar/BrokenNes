#!/usr/bin/env python
"""RIG-GATE Stage B: build the mutants of tools/coggate/mutants.json.

  python -I tools/coggate/mutate.py check                     every operator finds its text, every revert applies
  python -I tools/coggate/mutate.py build --out DIR [--only a,b] [--artifacts DIR]

build: for each mutant, change the source in THIS worktree, `dotnet build Workshop -c Release`, keep BrokenNes.Workshop.dll as
DIR/<id>.dll, put the source back (git checkout). DIR/base.dll is the unmutated build; it is built first and again at the end
(the two must be byte-identical: the build is deterministic, so a mutant DLL equal to base.dll changed nothing).
DIR/build.json records every mutant: built / no-compile / identical / not-applicable, the DLL sha256 and the changed files.
A build is heavy on the dev PC: hold a slot (sh C:/BrokenNes-work/cog/coglock.sh claim ...) around the call.
The tracked source under Windows/ and Workshop/ must be clean when it starts (it restores files with git checkout).
"""
import argparse, hashlib, json, os, shutil, subprocess, sys, time

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
CORE = 'Windows/NesEmulator'


def git(*a, inp=None):
    return subprocess.run(['git', '-C', REPO, *a], input=inp, capture_output=True)


def load():
    return json.load(open(os.path.join(HERE, 'mutants.json'), encoding='utf-8'))['mutants']


def sha(path):
    return hashlib.sha256(open(path, 'rb').read()).hexdigest()


def op_apply(m, write):
    """-> (ok, message). Replaces the text in the file when write is True."""
    path = os.path.join(REPO, m['file'])
    if not os.path.exists(path):
        return False, 'no file ' + m['file']
    data = open(path, 'rb').read()
    find, repl = m['find'].encode('utf-8'), m['replace'].encode('utf-8')
    n = data.count(find)
    nth = int(m.get('nth') or 0)
    if nth == 0:
        if n != 1:
            return False, 'find occurs %d times (nth=0 needs exactly 1)' % n
        pos = data.find(find)
    else:
        if n < nth:
            return False, 'find occurs %d times (nth=%d)' % (n, nth)
        pos = -1
        for _ in range(nth):
            pos = data.find(find, pos + 1)
    if write:
        open(path, 'wb').write(data[:pos] + repl + data[pos + len(find):])
    return True, '%s (occurrence %d of %d)' % (m['file'], nth or 1, n)


def rev_files(m):
    out = git('show', '--format=', '--name-only', m['commit'], '--', CORE).stdout.decode('utf-8', 'replace').split('\n')
    return [f for f in out if f.endswith('.cs')]


def rev_apply(m, write):
    files = rev_files(m)
    if not files:
        return False, 'commit touches no core .cs file', []
    patch = git('show', '--format=', m['commit'], '--', *files).stdout
    r = git('apply', '-R', *([] if write else ['--check']), '-', inp=patch)
    if r.returncode != 0:
        return False, r.stderr.decode('utf-8', 'replace').strip().splitlines()[0][:200], files
    return True, '%s reverted on %d file(s)' % (m['commit'], len(files)), files


def cmd_check(args):
    bad = 0
    for m in load():
        if m['kind'] == 'operator':
            ok, msg = op_apply(m, False)
        elif m['kind'] == 'revert':
            ok, msg, _ = rev_apply(m, False)
        else:
            ok, msg = True, 'nothing to change'
        if not ok:
            bad += 1
        if not ok or args.verbose:
            print('%-4s %-34s %s' % ('ok' if ok else 'BAD', m['id'], msg))
    print('%d mutants, %d bad' % (len(load()), bad))
    return 1 if bad else 0


def dotnet_build(artifacts, log):
    t = time.time()
    r = subprocess.run(['dotnet', 'build', os.path.join(REPO, 'Workshop'), '-c', 'Release', '--artifacts-path', artifacts, '-nologo', '-v', 'q'],
                       capture_output=True, text=True, encoding='utf-8', errors='replace')
    open(log, 'w', encoding='utf-8').write(r.stdout + '\n' + r.stderr)
    errs = [l for l in r.stdout.splitlines() if ' error ' in l]
    return r.returncode == 0 and not errs, errs[:3], round(time.time() - t, 1)


def cmd_build(args):
    out = os.path.abspath(args.out)
    os.makedirs(os.path.join(out, 'logs'), exist_ok=True)
    artifacts = os.path.abspath(args.artifacts or os.path.join(out, '_artifacts'))
    dll = os.path.join(artifacts, 'bin', 'BrokenNes.Workshop', 'release', 'BrokenNes.Workshop.dll')
    if git('diff', '--quiet', '--', 'Windows', 'Workshop', 'Core').returncode != 0:
        print('tracked source under Windows/ Workshop/ Core/ is not clean: commit or stash first')
        return 2
    recf = os.path.join(out, 'build.json')
    rec = json.load(open(recf, encoding='utf-8')) if os.path.exists(recf) else {}
    head = git('rev-parse', 'HEAD').stdout.decode().strip()
    if rec.get('_head') not in (None, head):
        print('build.json was made from %s, HEAD is %s: use a fresh --out' % (rec.get('_head'), head))
        return 2
    rec['_head'] = head

    def save():
        json.dump(rec, open(recf, 'w', encoding='utf-8'), indent=1)

    ok, errs, secs = dotnet_build(artifacts, os.path.join(out, 'logs', 'base.txt'))
    if not ok:
        print('base build failed', errs)
        return 2
    shutil.copy2(dll, os.path.join(out, 'base.dll'))
    base = sha(dll)
    if rec.get('_base_sha') not in (None, base):
        print('base.dll differs from the recorded one: use a fresh --out')
        return 2
    rec['_base_sha'] = base
    rec['_bin'] = os.path.dirname(dll)
    save()
    print('base %s (%.0fs)' % (base[:12], secs))
    only = set(args.only.split(',')) if args.only else None
    muts = [m for m in load() if not only or m['id'] in only]
    for i, m in enumerate(muts):
        if rec.get(m['id'], {}).get('status') in ('built', 'identical') and os.path.exists(os.path.join(out, m['id'] + '.dll')):
            continue
        files = []
        try:
            if m['kind'] == 'operator':
                ok, msg = op_apply(m, True)
                files = [m['file']]
            elif m['kind'] == 'revert':
                ok, msg, files = rev_apply(m, True)
            else:
                ok, msg = True, 'null'
            if not ok:
                rec[m['id']] = dict(status='not-applicable', note=msg)
            else:
                diff = git('diff', '--stat', '--', *files).stdout.decode('utf-8', 'replace').strip().splitlines()[-1:] if files else ['']
                bok, errs, secs = dotnet_build(artifacts, os.path.join(out, 'logs', m['id'] + '.txt'))
                if not bok:
                    rec[m['id']] = dict(status='no-compile', note=' | '.join(e[-220:] for e in errs), files=files)
                else:
                    h = sha(dll)
                    shutil.copy2(dll, os.path.join(out, m['id'] + '.dll'))
                    rec[m['id']] = dict(status='identical' if h == base else 'built', sha256=h, files=files, secs=secs, diff=diff[0] if diff else '')
        finally:
            if files:
                r = git('checkout', '--', *files)
                if r.returncode != 0:
                    print('RESTORE FAILED', files, r.stderr)
                    save()
                    return 3
        save()
        print('[%d/%d] %-34s %s %s' % (i + 1, len(muts), m['id'], rec[m['id']]['status'], rec[m['id']].get('note', '')[:120]), flush=True)
    if git('diff', '--quiet', '--', 'Windows', 'Workshop', 'Core').returncode != 0:
        print('SOURCE NOT CLEAN after the run')
        return 3
    ok, errs, secs = dotnet_build(artifacts, os.path.join(out, 'logs', 'base_again.txt'))
    again = sha(dll) if ok else ''
    rec['_base_again_sha'] = again
    rec['_deterministic'] = again == base
    save()
    print('base rebuilt: %s' % ('identical (deterministic build)' if again == base else 'DIFFERENT: ' + again[:12]))
    return 0 if again == base else 3


if __name__ == '__main__':
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest='cmd', required=True)
    c = sub.add_parser('check'); c.add_argument('-v', '--verbose', action='store_true')
    b = sub.add_parser('build'); b.add_argument('--out', required=True); b.add_argument('--only'); b.add_argument('--artifacts')
    a = ap.parse_args()
    sys.exit(cmd_check(a) if a.cmd == 'check' else cmd_build(a))
