# T1 (throwaway joins only): resolve the X64Backend.Core.cs conflicts of "T1-tests (= S6-hard) x one lane": every hunk is two lanes' hook lines at
# the same place; both are kept. Unknown shapes stop the script.
import re, sys
P = sys.argv[1]; t = open(P, encoding='utf-8', newline='').read(); crlf = '\r\n' in t; t = t.replace('\r\n', '\n')
JI = 'cpu.JInterp(ipd + (uint)rec.Arg0, cyc, st)'
HD = '(HardDevMut != 0 ? HardDevStep(cpu, ipd + (uint)rec.Arg0, cyc, st) /* W3-S6 */ : ' + JI + ')'
n = 0
def res(m):
    global n; n += 1
    ours = m.group(1).split('\n')[:-1]; theirs = m.group(2).split('\n')[:-1]; out = []
    if any('X64Rt.Extra' in l for l in ours):
        th = [l.replace('FpuSummary()', 'FpuSummary() + Environment.NewLine + HardSummary()', 1) for l in theirs]
        assert sum('HardSummary' in l for l in th) == 1, theirs
        return '\n'.join(th + [l for l in ours if 'rt.Arena.Fit' in l]) + '\n'
    if any('HardDevStep' in l for l in ours):
        assert len(ours) == 1 and sum(JI in l for l in theirs) == 1, (ours, theirs)
        return '\n'.join(l.replace(JI, HD) for l in theirs) + '\n'
    keep = [l for l in ours if 'HardC16' in l]
    rest = [l for l in ours if 'HardC16' not in l and l.strip() != 'Commit();']
    assert keep and not rest, (ours, theirs)
    return '\n'.join(keep + theirs) + '\n'
t2 = re.sub(r'<<<<<<< [^\n]*\n(.*?)=======\n(.*?)>>>>>>> [^\n]*\n', res, t, flags=re.S)
assert '<<<<<<<' not in t2
open(P, 'w', encoding='utf-8', newline='').write(t2.replace('\n', '\r\n') if crlf else t2)
print('resolved', n, 'hunks')
