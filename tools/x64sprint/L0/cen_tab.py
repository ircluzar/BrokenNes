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
# Retired-instruction counts: the JITCENSUS run has no instruction counter (the framelog "instr" column is the guest Cycle delta, cost-model cycles).
# L10's X86_INTERPCENSUS run of the same 5 states (same args, X86_JITSYNC=1, reports/L10/data/<id>.c1.frames.csv) counts retired instructions per frame.
import csv
L10 = 'C:/BrokenNes-work/x64sprint/reports/L10/data/'; L10ID = {'sc98_st_sbingame2': 'sc98', 'aoe_st_a23': 'aoe', 'gf256_q2_timedemo': 'gf256', 'voodoo_st_q16': 'voodoo', 'qdos_p166_f4500': 'qdos'}
def l10(name):
    f = L10 + L10ID[name] + '.c1.frames.csv'
    if not os.path.exists(f): return None
    rows = list(csv.DictReader(open(f))); r = {}
    for win, lo, hi in (('0-600', 0, 600), ('600-2000', 600, 2000), ('0-2000', 0, 2000)):
        w = [x for x in rows if lo <= int(x['frame']) < hi]
        r[win] = dict(frames=len(w), interp_steps=sum(int(x['interp_steps']) for x in w), retired_in_blocks=sum(int(x['retired_in_blocks']) for x in w), ool_in_block=sum(int(x['ool_in_block']) for x in w))
    return r
def rd(p):
    t = open(p + '.txt', encoding='utf-8', errors='replace').read()
    h = dict(re.findall(r'census (\S+) \| hash (\w+)', t))
    def cnt(win, label):
        m = re.search(r'census %s \|\s+(\d+)\s+[\d.]+ \|\s+%s' % (re.escape(win), re.escape(label)), t); return int(m.group(1)) if m else None
    fl = [x.split() for x in open(p + '.fl') if x[0] != '#']
    r = {}
    for win, lo, hi in (('0-600', 0, 600), ('600-2000', 600, 2000)):
        cyc = sum(int(x[2]) for x in fl[lo:hi]); unc = cnt(win, 'uncompiled steps'); why = {k: cnt(win, '  why %d' % k) for k in range(9)}
        r[win] = dict(hash=h.get(win), guest_cycles=cyc, exec1_steps=cnt(win, 'Exec1 steps'), block_entries=cnt(win, 'block entries from Exec1'), uncompiled_steps=unc, interp_steps_per_100_guest_cycles=round(100.0 * unc / cyc, 3), why=why)
    return r
for name, p in S:
    if not os.path.exists(f'{L}/{p}_a.txt'): out.append(f'| {name} | NOT MEASURED YET |'); continue
    a = rd(f'{L}/{p}_a'); b = rd(f'{L}/{p}_b') if os.path.exists(f'{L}/{p}_b.txt') else None
    t = l10(name)
    J[name] = dict(a, repeat_identical=(b is not None and all(a[w]['hash'] == b[w]['hash'] for w in ('0-600', '600-2000'))))
    for w in ('0-600', '600-2000'):
        x = a[w]; y = x['why']; ins = '-'; sh = '-'; nat = '-'; same = '-'
        if t and t[w]['frames'] == (600 if w == '0-600' else 1400):
            q = t[w]; tot = q['interp_steps'] + q['retired_in_blocks']; same = 'yes' if q['interp_steps'] == x['uncompiled_steps'] else 'NO (%d)' % q['interp_steps']
            x['retired_instr_L10'] = tot; x['retired_in_blocks_L10'] = q['retired_in_blocks']; x['ool_in_block_L10'] = q['ool_in_block']; x['interp_steps_L10'] = q['interp_steps']
            x['interp_share_of_instr_pct'] = round(100.0 * x['uncompiled_steps'] / tot, 2); x['in_blocks_share_of_instr_pct'] = round(100 - 100.0 * x['uncompiled_steps'] / tot, 2)
            ins = str(tot); sh = '%.2f%%' % x['interp_share_of_instr_pct']; nat = '%.2f%%' % x['in_blocks_share_of_instr_pct']
        out.append('| %s | %s | %s | %s | %d | %d | %d | %s | %s | **%s** | %s | %.2f | %d / %d / %d / %d |' % (name, w, x['hash'], 'yes' if J[name]['repeat_identical'] else 'NO', x['guest_cycles'], x['block_entries'], x['uncompiled_steps'], same, ins, sh, nat, x['interp_steps_per_100_guest_cycles'], y[0], y[5], y[8], y[2]))
    if t:
        q = t['0-2000']; tot = q['interp_steps'] + q['retired_in_blocks']
        J[name]['whole_run_L10'] = dict(retired_instr=tot, interp_steps=q['interp_steps'], interp_share_of_instr_pct=round(100.0 * q['interp_steps'] / tot, 2))
J['_units'] = ('guest_cycles = sum of the framelog column 3 = guest Cycle delta (cost-model cycles), NOT instructions. interp_share_of_instr_pct = interpreted steps / retired instructions, '
               'retired instructions from L10 X86_INTERPCENSUS (reports/L10/data/*.c1.frames.csv: interp_steps + retired_in_blocks). interp_steps_per_100_guest_cycles is a ratio of two different units, kept only as a repeatability figure.')
json.dump(J, open('C:/BrokenNes-work/x64sprint/reports/L0/census/frozen_census.json', 'w'), indent=1)
print('| state | window | census hash | 2 runs equal | guest cycles (framelog col 3) | block entries from Exec1 | interpreted steps | = L10 interpreted steps | retired instructions (L10) | interpreted share of instructions | in compiled blocks (by instruction) | interpreted steps per 100 guest cycles | why: seq skip / JITHOT count / uncacheable fetch / entry failed |')
print('|---|---|---|---|---|---|---|---|---|---|---|---|---|')
print('\n'.join(out))
print()
print('| state | whole run 0-2000: retired instructions (L10) | interpreted steps | interpreted share of instructions |')
print('|---|---|---|---|')
for name, _ in S:
    if 'whole_run_L10' in J.get(name, {}): q = J[name]['whole_run_L10']; print('| %s | %d | %d | %.2f%% |' % (name, q['retired_instr'], q['interp_steps'], q['interp_share_of_instr_pct']))
