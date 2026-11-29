"""report.md + contact.png for one gametest run dir (run.txt, meta.json, g_step<i>.png, mem.csv)."""
import glob, hashlib, json, os, re

FPS = 70.09
STEP = re.compile(r'x86boot: step (\d+) "(.*?)" (found|NOT found) after (\d+) frames \(total (\d+), (\d+) s, heap (\d+) MB\)(.*)')


def parse(run_txt):
    steps, ft, stopped, tail = [], None, None, []
    for l in open(run_txt, errors='replace'):
        l = l.rstrip()
        m = STEP.search(l)
        if m:
            steps.append(dict(i=int(m[1]), found=m[3] == 'found', total=int(m[5]), sec=int(m[6]), heap=int(m[7])))
            if 'STOPPED' in m[8]:
                stopped = m[8].split('STOPPED:', 1)[1].strip()
        if l.startswith('frametimes:'):
            ft = l
        if 'STOPPED' in l and not stopped:
            stopped = l
        tail.append(l)
    return steps, ft, stopped, tail[-8:]


def speed(steps, i, j):
    a = next((s for s in steps if s['i'] == i), None); b = next((s for s in steps if s['i'] == j), None)
    if not a or not b or b['sec'] <= a['sec']:
        return None
    return (b['total'] - a['total']) / FPS / (b['sec'] - a['sec']) * 100


def img_stats(path):
    from PIL import Image
    im = Image.open(path).convert('RGB')
    small = im.resize((80, 60))
    px = list(small.getdata())
    teal = sum(1 for r, g, b in px if abs(r) < 30 and 100 < g < 160 and 100 < b < 160) / len(px)
    black = sum(1 for r, g, b in px if r + g + b < 30) / len(px)
    colours = len(set((r >> 4, g >> 4, b >> 4) for r, g, b in px))
    return dict(size=im.size, teal=teal, black=black, colours=colours, h=hashlib.sha1(im.tobytes()).hexdigest()[:12])


def classify(rd, meta, steps, stopped):
    shots = {int(re.search(r'_step(\d+)\.png$', p)[1]): p for p in glob.glob(os.path.join(rd, 'g_step*.png'))}
    st = {i: img_stats(p) for i, p in shots.items()}
    phase = {int(k): v for k, v in meta['phase'].items()}
    launch = meta['launch']
    out = {}
    d = [i for i, ph in phase.items() if ph in ('desktop', 'desktop_clear') and i in st]
    out['reached desktop'] = bool(d) and any(st[i]['teal'] > 0.25 for i in d)
    game = sorted(i for i in st if i >= launch)
    pre = st.get(launch - 1)
    # START ran: after Enter the picture is no longer the desktop with the Run box (a DOS box, a mode change, a game window)
    out['START ran'] = bool(game) and pre is not None and any(st[i]['h'] != pre['h'] for i in game[:5])
    # the game draws: late shots are not the teal desktop, not all black, and keep changing
    late = game[1:] if len(game) >= 2 else game
    hashes = [st[i]['h'] for i in late]
    moving = len(set(hashes)) > max(1, len(hashes) // 4) or (len(hashes) == 1 and st[late[0]]['colours'] > 40)
    notdesk = sum(1 for i in late if st[i]['teal'] < 0.25 and st[i]['black'] < 0.97 and st[i]['colours'] > 8)
    out['game drawing'] = bool(late) and moving and notdesk >= len(late) // 2
    # stuck: the last third of the shots is one picture, or the machine stopped
    tailh = [st[i]['h'] for i in game[-max(3, len(game) // 3):]] if game else []
    out['stuck'] = bool(stopped) or (len(tailh) >= 3 and len(set(tailh)) == 1)
    return out, shots, st


def contact(rd, shots, st, phase, cols=6, w=213, h=160):
    from PIL import Image, ImageDraw
    keys = sorted(shots)
    if len(keys) > 48:                                  # at most 48 tiles: every k-th shot, always the first and last
        k = (len(keys) + 47) // 48
        keys = sorted(set(keys[::k]) | {keys[0], keys[-1]})
    rows = (len(keys) + cols - 1) // cols
    sheet = Image.new('RGB', (cols * w, rows * (h + 14)), (24, 24, 24))
    dr = ImageDraw.Draw(sheet)
    for n, i in enumerate(keys):
        im = Image.open(shots[i]).convert('RGB').resize((w, h))
        x, y = (n % cols) * w, (n // cols) * (h + 14)
        sheet.paste(im, (x, y + 14))
        dr.text((x + 3, y + 1), f'#{i} {phase.get(i, "")} {st[i]["size"][0]}x{st[i]["size"][1]}', fill=(230, 230, 230))
    out = os.path.join(rd, 'contact.png')
    sheet.save(out)
    return out


def write(rd):
    meta = json.load(open(os.path.join(rd, 'meta.json')))
    res = open(os.path.join(rd, 'result.txt')).read().strip() if os.path.exists(os.path.join(rd, 'result.txt')) else '(no result.txt)'
    steps, ft, stopped, tail = parse(os.path.join(rd, 'run.txt'))
    phase = {int(k): v for k, v in meta['phase'].items()}
    verdict, shots, st = classify(rd, meta, steps, stopped) if steps else ({}, {}, {})
    cs = contact(rd, shots, st, phase) if shots else None
    launch = meta['launch']; last = steps[-1]['i'] if steps else None
    boot = speed(steps, 0, 2)
    game_from = launch + 1 if last is not None and last - launch >= 2 else launch   # skip the launch shot when there is more
    gs = speed(steps, game_from, last) if last and last > game_from else None
    whole = speed(steps, 0, last) if last else None
    peak = {}
    pj = os.path.join(rd, 'mem.csv.peak.json')
    if os.path.exists(pj):
        peak = json.load(open(pj))
    states = [p for p in (os.path.join(rd, 'end.bin'), os.path.join(rd, 'cp.bin')) if os.path.exists(p)]
    L = [f"# gametest: {meta['name']}", '',
         f"- Where: {meta['where']}, started {meta['started']}",
         f"- Machine: Win98 SE, Pentium III 866, GeForce FX 5200 (45.23), 256 MB, SB16; C: = 2 GB FX disk, D: = the game drive",
         f"- Result: {res}",
         f"- Shots: {len(shots)} (one every {meta['every']} frames after START.BAT), contact sheet: {cs or '-'}", '',
         '| check | |', '|---|---|']
    for k in ('reached desktop', 'START ran', 'game drawing', 'stuck'):
        if k in verdict:
            L.append(f"| {k} | {'yes' if verdict[k] else 'no'} |")
    L += ['', '## Speed (100% = real time, 70.09 frames per second of machine time)', '',
          f"- Boot (steps 0-2): {f'{boot:.0f}%' if boot else '-'}",
          f"- Game (first shot after START.BAT to the last): {f'{gs:.2g}%' if gs else '-'}",
          f"- Whole run: {f'{whole:.0f}%' if whole else '-'}",
          f"- {ft or 'frametimes: -'}", '',
          f"## Host RAM", '', f"- Peak working set: {peak.get('ws_mb', '-')} MB, peak private: {peak.get('private_mb', '-')} MB"
          + ('' if peak else ' (not sampled: fleet run)'), '',
          '## Last state', '', f"- Last step: {last} (frame {steps[-1]['total'] if steps else '-'})" + (f", STOPPED: {stopped}" if stopped else ''),
          f"- States: {', '.join(states) if states else '-'}",
          f"- Last shot: {os.path.join(rd, 'g.png') if os.path.exists(os.path.join(rd, 'g.png')) else '-'}", '',
          '## Log tail', '', '```'] + tail + ['```', '']
    out = os.path.join(rd, 'report.md')
    open(out, 'w').write('\n'.join(L))
    res_dir = os.path.join(os.path.dirname(os.path.dirname(rd)), 'results')
    if os.path.isdir(res_dir):
        open(os.path.join(res_dir, os.path.basename(rd) + '.md'), 'w').write('\n'.join(L))
    return out
