# fix pass: one line per leg from the pulled logs. usage: python -I fix_res.py DIR...
import sys, re, glob, os
for d in sys.argv[1:]:
    for f in sorted(glob.glob(os.path.join(d, '*.log'))):
        t = open(f, encoding='utf-8', errors='replace').read().splitlines()
        n = os.path.basename(f)[:-4]
        dead = sum(1 for l in t if 'LEFT NO TRACE' in l)
        made = sum(1 for l in t if ': MADE inside' in l or 'was rewritten on BOTH' in l or ': made on machine A' in l)
        seen = [m.group(1) for l in t for m in [re.search(r'seen (\d+) instructions later', l)] if m]
        sp = [m.group(1) + '/' + m.group(2) for l in t for m in [re.search(r'^REAL COMPARE SPACING[^:]*: mean (\d+), largest (\d+)', l)] if m]
        v = [l for l in t if re.match(r'(MUTANT|CONTROL|NOT REPRODUCED|PASS|FAIL)', l)]
        rc = open(f[:-4] + '.rc').read().split()[0] if os.path.exists(f[:-4] + '.rc') else '?'
        ver = v[-1] if v else 'NO VERDICT'
        m = re.match(r'MUTANT \S+ (CAUGHT; BISECTED TO THE BLOCK: (YES \(to a window\)|YES|NO)|CAUGHT|NOT CAUGHT|NOT MADE)', ver)
        short = m.group(1) if m else ver[:60]
        why = ''
        if 'NOT MADE' in ver or 'NOT CAUGHT' in ver:
            mm = re.search(r'(\d+) runs (?:of blocks with \S+ opcodes )?seen', ver); why = (' runs=' + mm.group(1)) if mm else ''
            mm = re.search(r'(?:why not, by run|did not make it): (.*)$', ver)
            if mm: why += ' why[' + ', '.join(x for x in mm.group(1).split(', ') if not x.endswith(' 0')) + ']'
        chk = [m.group(1) for l in t for m in [re.search(r'^PASS \d+ instructions, (\d+) checks', l)] if m]
        print(f"{n} | rc {rc} | made {made} dead {dead} | seen {seen[-1] if seen else '-'} | spacing {sp[-1] if sp else '-'} | {short}{why}" + (f" | checks {chk[-1]}" if chk else ''))
