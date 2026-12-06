#!/usr/bin/env python
"""RIG-GATE Stage B: the kill matrix, the holes and the 5-minute gate, from the mutant runs.

  python -I tools/coggate/matrix.py --ticket T [--cost-json <suite.json of the dev PC>] [--write-gate]

Reads T/out/<PC>/*.json (pc_driver.py results), T/mut/build.json, tools/coggate/mutants.json and tools/coggate/holes.json (the proposed
case for each surviving mutant, written by hand). Writes T/matrix.json, T/matrix.md, T/verdict.json; with --write-gate also UAT/gate5.json.

Rules (fixed before the runs, see T/prediction.md):
- A case KILLS a mutant when it is PASS on the unmutated build and FAIL / TIMEOUT on the mutant build, on the same PC.
- A case that is not PASS on a PC's unmutated build is masked on that PC (it cannot kill there).
- Controls: ctl-null and ctl-equiv must kill nothing; ctl-gross must kill every romtest case and nothing else.
  Scope probes (runs named <id>@all) must show no kill outside the mutant's declared scope. Any control failing = verdict INVALID.
- A mutant counts when it built, its DLL differs from the unmutated one and its run finished. Others are listed, not counted.
- Gate = greedy cover of the killed mutants (most new kills first, cheaper case on a tie), then cases that became redundant are dropped.
"""
import argparse, collections, glob, json, os, sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
X86_MS = {'x86:x86test': 18668, 'x86:x86dev': 2787, 'x86:x86video': 3954, 'x86:x86ide': 606, 'x86:x86pci': 549, 'x86:x86voodoo': 1082,
          'x86:x86engines': 29175, 'x86:x86cards': 38097, 'x86:x86fdc': 492, 'x86:x86cpu': 763}      # dev PC, 2026-12-04 (T/x86probe)
BAD = ('FAIL', 'TIMEOUT', 'NORESULT')


def case_info():
    info = {}
    for f in sorted(glob.glob(os.path.join(REPO, 'UAT', 'cases', '*.json'))):
        d = json.load(open(f, encoding='utf-8-sig'))
        for c in d.get('cases', []):
            info[c['id']] = dict(suite=d.get('suite', os.path.basename(f)[:-5]), kind=c.get('kind', 'romtest'), rom=os.path.basename(str(c.get('rom', ''))))
    for k in X86_MS:
        info[k] = dict(suite='x86-battery', kind='x86check', rom='')
    scf = os.path.join(HERE, 'selfchecks.json')
    if os.path.exists(scf):
        for k, v in json.load(open(scf, encoding='utf-8'))['checks'].items():
            info['sc:' + k] = dict(suite='selfcheck', kind='selfcheck', rom='')
            X86_MS['sc:' + k] = int(v.get('ms', 0))
    return info


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--ticket', required=True); ap.add_argument('--cost-json', action='append', default=[]); ap.add_argument('--write-gate', action='store_true')
    a = ap.parse_args()
    T = a.ticket
    muts = json.load(open(os.path.join(HERE, 'mutants.json'), encoding='utf-8'))['mutants']
    mby = {m['id']: m for m in muts}
    build = json.load(open(os.path.join(T, 'mut', 'build.json'), encoding='utf-8'))
    hf = os.path.join(HERE, 'holes.json')
    proposals = json.load(open(hf, encoding='utf-8')) if os.path.exists(hf) else {}
    info = case_info()
    cost = dict(X86_MS)
    for cj in a.cost_json:
        for c in json.load(open(cj, encoding='utf-8-sig'))['cases']:
            cost[c['id']] = int(c.get('ms') or 0)

    runs = collections.defaultdict(dict)        # pc -> run name -> doc
    for f in glob.glob(os.path.join(T, 'out', '*', '*.json')):
        d = json.load(open(f, encoding='utf-8'))
        runs[d['pc']][d['run']] = d
    problems, base = [], {}
    for pc, rs in runs.items():
        if 'base' not in rs:
            if any('@' not in n for n in rs):                   # a PC with only candidate runs (@hb/@hc/@sc) has their own base@ references
                problems.append('%s has no base run' % pc)
            continue
        base[pc] = rs['base']['cases']
    masked = {pc: sorted(k for k, v in b.items() if v['status'] != 'PASS' and not k.startswith('_')) for pc, b in base.items()}

    def kills_of(doc):
        b = base.get(doc['pc'], {})
        return sorted(k for k, v in doc.get('cases', {}).items() if not k.startswith('_') and v.get('status') in BAD and b.get(k, {}).get('status') == 'PASS')

    result, probes, hb = {}, {}, {}
    for pc, rs in runs.items():
        for name, d in rs.items():
            if name == 'base' or name.startswith('base@'):
                continue
            sfx = name.rsplit('@', 1)[1] if '@' in name else ''
            if sfx in ('hb', 'hc', 'sc'):            # candidate hole closers (t102 hb, t104 hc game cases, t104 sc self-checks): their own unmutated run on the same PC is the reference
                hbase = rs.get('base@' + sfx, {}).get('cases', {})
                e = hb.setdefault(name[:-len(sfx) - 1], dict(pc=pc, status='done', ran=0, kills=[]))
                e['ran'] += len(d.get('cases', {}))
                if d['status'] != 'done':
                    e['status'] = d['status']
                e['kills'] = sorted(set(e['kills']) | set(k for k, v in d.get('cases', {}).items()
                                     if not k.startswith('_') and v.get('status') in BAD and hbase.get(k, {}).get('status') == 'PASS'))
                continue
            entry = dict(pc=pc, scope=d['scope'], status=d['status'], secs=d.get('secs'), kills=kills_of(d), ran=len([k for k in d.get('cases', {}) if not k.startswith('_')]))
            if '@' in name:
                probes[name] = entry
            elif name in result:
                problems.append('%s ran twice (%s, %s)' % (name, result[name]['pc'], pc))
            else:
                result[name] = entry

    # ---- controls
    ctl = {}
    for cid, want in (('ctl-null', 'none'), ('ctl-equiv', 'none'), ('ctl-gross', 'romtest')):
        r = result.get(cid)
        if not r or r['status'] != 'done':
            ctl[cid] = dict(ok=False, note='not run'); continue
        if want == 'none':
            ctl[cid] = dict(ok=not r['kills'], note='%d kills' % len(r['kills']), kills=r['kills'][:10])
        else:
            b = base[r['pc']]
            should = sorted(k for k, v in b.items() if v['status'] == 'PASS' and info.get(k, {}).get('kind') == 'romtest')
            ctl[cid] = dict(ok=r['kills'] == should, note='%d kills, %d romtest cases' % (len(r['kills']), len(should)),
                            missed=sorted(set(should) - set(r['kills']))[:10], extra=sorted(set(r['kills']) - set(should))[:10])
    for name, r in probes.items():
        mid = name.split('@')[0]
        if mid not in result:
            ctl['probe ' + name] = dict(ok=False, note='the declared-scope run is missing'); continue
        inner = set(result.get(mid, {}).get('kills', []))
        outside = sorted(set(r['kills']) - inner)
        ctl['probe ' + name] = dict(ok=not outside and r['status'] == 'done', note='%d kills at full scope, %d in the declared scope' % (len(r['kills']), len(inner)), extra=outside[:10])

    # ---- the matrix
    rows, excluded = [], []
    for m in muts:
        if m['family'] == 'control':
            continue
        b = build.get(m['id'], {})
        r = result.get(m['id'])
        if b.get('status') != 'built':
            excluded.append(dict(id=m['id'], why='build: ' + b.get('status', 'not built') + (' ' + b.get('note', '')[:140] if b.get('note') else ''))); continue
        if not r:
            excluded.append(dict(id=m['id'], why='not run')); continue
        if r['status'] != 'done':
            excluded.append(dict(id=m['id'], why='run ' + r['status'])); continue
        rows.append(dict(id=m['id'], family=m['family'], kind=m['kind'], scope=r['scope'], pc=r['pc'], why=m['why'], expect=m.get('expect', ''), kills=r['kills'], ran=r['ran'], secs=r['secs']))
    # adopted hole closers (t103): the hb cases that went into the golden suite (UAT/cases/holes-b.json) count as golden kills
    adopted = set()
    for af in glob.glob(os.path.join(REPO, 'UAT', 'cases', 'holes-*.json')):        # holes-b (t103), holes-c (t104)
        adopted |= set(c['id'] for c in json.load(open(af, encoding='utf-8-sig'))['cases'])
    scf = os.path.join(HERE, 'selfchecks.json')                                        # t104: the self-checks the gate runs (sc:<name>)
    if os.path.exists(scf):
        adopted |= set('sc:' + n for n in json.load(open(scf, encoding='utf-8'))['checks'])
    for r in rows:
        if r['id'] in hb and hb[r['id']]['status'] == 'done':
            add = sorted(set(hb[r['id']]['kills']) & adopted)
            if add:
                r['kills'] = sorted(set(r['kills']) | set(add)); r['adopted'] = add
    killed = [r for r in rows if r['kills']]
    holes = [r for r in rows if not r['kills']]
    for r in rows:
        if r['id'] in hb and hb[r['id']]['status'] == 'done':
            r['hb_kills'] = hb[r['id']]['kills']
    closed = [r for r in holes if r.get('hb_kills')]
    hb_base_bad = {pc: sorted(k for k, v in rs.get('base@hb', {}).get('cases', {}).items() if v.get('status') != 'PASS') for pc, rs in runs.items() if 'base@hb' in rs}
    fam = collections.OrderedDict()
    for r in rows:
        f = fam.setdefault(r['family'], dict(mutants=0, killed=0))
        f['mutants'] += 1; f['killed'] += 1 if r['kills'] else 0

    # ---- greedy gate
    left = {r['id']: set(r['kills']) for r in killed}
    gate = []
    while left:
        cnt = collections.Counter(c for ks in left.values() for c in ks)
        best = sorted(cnt, key=lambda c: (-cnt[c], cost.get(c, 10 ** 9), c))[0]
        gate.append(best)
        left = {k: v for k, v in left.items() if best not in v}
    for c in sorted(gate, key=lambda c: -cost.get(c, 0)):                   # drop what the others already cover
        rest = set(gate) - {c}
        if all(set(r['kills']) & rest for r in killed):
            gate.remove(c)
    gate_ms = sum(cost.get(c, 0) for c in gate)
    by_case = collections.Counter(c for r in killed for c in r['kills'])
    only = {c: [r['id'] for r in killed if r['kills'] == [c] or (c in r['kills'] and not (set(r['kills']) & (set(gate) - {c})))] for c in gate}

    ok_controls = all(v['ok'] for v in ctl.values()) and not problems
    rate = len(killed) / len(rows) if rows else 0
    verdict = dict(ticket='RIG-GATE t101', valid=ok_controls, controls=ctl, problems=problems, mutants_counted=len(rows), killed=len(killed), holes=len(holes),
                   kill_rate=round(rate, 4), gate_cases=len(gate), gate_kill_rate=round(rate, 4), gate_cpu_ms_dev=gate_ms, summit=0.90,
                   candidates=dict(holes_tried=len([r for r in holes if 'hb_kills' in r]), holes_closed=len(closed), closed={r['id']: r['hb_kills'] for r in closed},
                                   kill_rate_with_candidates=round((len(killed) + len(closed)) / len(rows), 4) if rows else 0, base_not_pass=hb_base_bad),
                   summit_reached=bool(ok_controls and rate >= 0.90), excluded=excluded, masked=masked, families=fam,
                   verdict=('INVALID: a control failed' if not ok_controls else ('SUMMIT' if rate >= 0.90 else 'BELOW SUMMIT: %d holes to close' % len(holes))))
    json.dump(verdict, open(os.path.join(T, 'verdict.json'), 'w', encoding='utf-8'), indent=1)
    json.dump(dict(rows=rows, gate=gate, gate_only=only, case_kill_counts=by_case, probes=probes, controls=ctl), open(os.path.join(T, 'matrix.json'), 'w', encoding='utf-8'), indent=1)

    L = []
    L.append('# RIG-GATE Stage B: mutation kill matrix\n')
    L.append('Verdict by script (`tools/coggate/matrix.py`): **%s**. %d mutants counted, %d killed, %d holes: kill rate %.1f%% (summit 90%%).\n' % (verdict['verdict'], len(rows), len(killed), len(holes), rate * 100))
    L.append('The gate: %d cases kill every killed mutant; their summed single-run time on the dev PC is %.0f s.\n' % (len(gate), gate_ms / 1000))
    L.append('## Controls\n\n| control | ok | result |\n|---|---|---|')
    for k, v in ctl.items():
        L.append('| %s | %s | %s%s |' % (k, 'yes' if v['ok'] else '**NO**', v['note'], (' extra: ' + ', '.join(v['extra'])) if v.get('extra') else ''))
    for p in problems:
        L.append('\n- PROBLEM: ' + p)
    L.append('\n## Kill rate per family\n\n| family | mutants | killed | holes | rate |\n|---|---|---|---|---|')
    for f, v in fam.items():
        L.append('| %s | %d | %d | %d | %.0f%% |' % (f, v['mutants'], v['killed'], v['mutants'] - v['killed'], 100.0 * v['killed'] / v['mutants']))
    L.append('| **all** | %d | %d | %d | %.1f%% |' % (len(rows), len(killed), len(holes), rate * 100))
    L.append('\n## The gate (`UAT/gate5.json`, run with `UAT/gate5.ps1`)\n\n| case | suite | kills (of %d) | mutants only this gate case kills | dev PC ms |\n|---|---|---|---|---|' % len(killed))
    for c in gate:
        L.append('| %s | %s | %d | %s | %d |' % (c, info.get(c, {}).get('suite', '?'), by_case[c], ', '.join(only[c]) or '-', cost.get(c, 0)))
    L.append('\n## Holes: mutants no case kills\n\n| mutant | family | planted bug | cases run | candidate cases that kill it (t102, measured) | proposed new case |\n|---|---|---|---|---|---|')
    for r in holes:
        hk = ', '.join(r['hb_kills']) if r.get('hb_kills') else ('none of the candidates' if 'hb_kills' in r else 'not tried')
        L.append('| %s | %s | %s | %d | %s | %s |' % (r['id'], r['family'], r['why'], r['ran'], hk, proposals.get(r['id'], 'TO WRITE')))
    L.append('\nWith the candidate cases added: %d of %d holes closed, kill rate %.1f%%.' % (len(closed), len(holes), 100.0 * (len(killed) + len(closed)) / max(1, len(rows))))
    L.append('\n## Matrix: which cases kill which mutant\n\n| mutant | family | kind | planted bug | killed by (count) | cases |\n|---|---|---|---|---|---|')
    for r in killed:
        ks = r['kills']
        L.append('| %s | %s | %s | %s | %d of %d | %s |' % (r['id'], r['family'], r['kind'], r['why'], len(ks), r['ran'], ', '.join(ks[:6]) + (' ... +%d' % (len(ks) - 6) if len(ks) > 6 else '')))
    L.append('\n## Not counted\n')
    for e in excluded:
        L.append('- %s: %s' % (e['id'], e['why']))
    for pc, ms in masked.items():
        if ms:
            L.append('- masked on %s (not PASS on the unmutated build there): %s' % (pc, ', '.join(ms)))
    L.append('\n## Cases that kill nothing\n')
    dead = sorted(c for c in info if c not in by_case and info[c]['kind'] != 'benchmark')
    L.append('%d of %d cases killed no mutant of this set: %s' % (len(dead), len([c for c in info if info[c]['kind'] != 'benchmark']), ', '.join(dead)))
    open(os.path.join(T, 'matrix.md'), 'w', encoding='utf-8').write('\n'.join(L) + '\n')
    if a.write_gate:
        g = dict(_about='The 5-minute gate of RIG-GATE Stage B: the smallest set of golden cases (and x86 self-checks) that kills every mutant the full suite kills. '
                        'Made by tools/coggate/matrix.py --write-gate; do not edit by hand. Run: powershell -NoProfile -File UAT\\gate5.ps1',
                 made=__import__('time').strftime('%Y-%m-%d'), mutants=len(rows), killed=len(killed), kill_rate=round(rate, 4),
                 cases=[c for c in gate if not c.startswith(('x86:', 'sc:'))], x86=[c[4:] for c in gate if c.startswith('x86:')], selfchecks=[c[3:] for c in gate if c.startswith('sc:')])
        json.dump(g, open(os.path.join(REPO, 'UAT', 'gate5.json'), 'w', encoding='utf-8'), indent=1)
    print(verdict['verdict'], '| counted', len(rows), 'killed', len(killed), 'holes', len(holes), '| gate', len(gate), 'cases', gate_ms, 'ms | controls ok:', ok_controls, '| excluded', len(excluded))
    return 0


if __name__ == '__main__':
    sys.exit(main())
