# Frozen JITCENSUS table from the cen legs (reports/L0/JITCENSUS_FROZEN.md body)
import re, os, json
L = 'C:/BrokenNes-work/x64sprint/L0/runs'; out = []; J = {}
S = [('sc98_st_sbingame2', 'cen/sc_cen'), ('aoe_st_a23', 'cen/aoe_cen'), ('gf256_q2_timedemo', 'g1/gf256_cen'), ('voodoo_st_q16', 'cen/voodoo_cen'), ('qdos_p166_f4500', 'cen/qdos_p166_cen')]
def rd(p):
    t = open(p + '.txt', encoding='utf-8', errors='replace').read()
    h = dict(re.findall(r'census (\S+) \| hash (\w+)', t))
    def cnt(win, label):
        m = re.search(r'census %s \|\s+(\d+)\s+[\d.]+ \|\s+%s' % (re.escape(win), re.escape(label)), t); return int(m.group(1)) if m else None
    fl = [x.split() for x in open(p + '.fl') if x[0] != '#']
    r = {}
    for win, lo, hi in (('0-600', 0, 600), ('600-2000', 600, 2000)):
        ins = sum(int(x[2]) for x in fl[lo:hi]); unc = cnt(win, 'uncompiled steps'); why = {k: cnt(win, '  why %d' % k) for k in range(9)}
        r[win] = dict(hash=h.get(win), instr=ins, exec1_steps=cnt(win, 'Exec1 steps'), block_entries=cnt(win, 'block entries from Exec1'), uncompiled_steps=unc, interp_share_pct=round(100.0 * unc / ins, 3), why=why)
    return r
for name, p in S:
    if not os.path.exists(f'{L}/{p}_a.txt'): out.append(f'| {name} | NOT MEASURED YET |'); continue
    a = rd(f'{L}/{p}_a'); b = rd(f'{L}/{p}_b') if os.path.exists(f'{L}/{p}_b.txt') else None
    J[name] = dict(a, repeat_identical=(b is not None and all(a[w]['hash'] == b[w]['hash'] for w in a)))
    for w in ('0-600', '600-2000'):
        x = a[w]; y = x['why']
        out.append('| %s | %s | %s | %s | %d | %d | %d | %.2f%% | %.2f%% | %d / %d / %d / %d |' % (name, w, x['hash'], 'yes' if J[name]['repeat_identical'] else 'NO', x['instr'], x['block_entries'], x['uncompiled_steps'], x['interp_share_pct'], 100 - x['interp_share_pct'], y[0], y[5], y[8], y[2]))
json.dump(J, open('C:/BrokenNes-work/x64sprint/reports/L0/census/frozen_census.json', 'w'), indent=1)
print('| state | window | census hash | 2 runs equal | guest instr | block entries from Exec1 | interpreted steps | interpreted share (by instr) | in compiled blocks | why: seq skip / JITHOT count / uncacheable fetch / entry failed |')
print('|---|---|---|---|---|---|---|---|---|---|')
print('\n'.join(out))
