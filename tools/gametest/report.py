"""report.md + contact.png for one gametest run dir (run.txt, meta.json, go.steps, g_step<i>.png, mem.csv)."""
import glob, hashlib, json, os, re

FPS = 70.09
STEP = re.compile(r'x86boot: step (\d+) "(.*?)" (found|NOT found) after (\d+) frames \(total (\d+), (\d+) s, heap (\d+) MB\)(.*)')
BEAT = re.compile(r'x86boot: heartbeat (\d+) s: frames (\d+) \(\+(\d+)\), step (\d+), heap (\d+) MB')
WALL = re.compile(r'x86boot: wall-clock limit \((\d+) s\) reached in step (\d+) at frame (\d+)')
SAVE = re.compile(r'x86boot: \{save\} (.*?): (\d+) MB in (\d+) ms \(heap (\d+) MB\)')
HUNG_SEC = 180          # no new frame for this long (3 heartbeats) = hung


def parse(run_txt):
    steps, beats, saves, ft, stopped, wall, tail = [], [], [], None, None, None, []
    for l in open(run_txt, errors='replace'):
        l = l.rstrip()
        m = STEP.search(l)
        if m:
            steps.append(dict(i=int(m[1]), found=m[3] == 'found', frames=int(m[4]), total=int(m[5]), sec=int(m[6]), heap=int(m[7])))
            if 'STOPPED' in m[8]:
                stopped = m[8].split('STOPPED:', 1)[1].strip()
        elif (m := BEAT.search(l)):
            beats.append(dict(sec=int(m[1]), frames=int(m[2]), plus=int(m[3]), step=int(m[4]), heap=int(m[5])))
            continue                                   # (heartbeats stay out of the log tail)
        elif (m := WALL.search(l)):
            wall = dict(limit=int(m[1]), step=int(m[2]), frame=int(m[3]))
        elif (m := SAVE.search(l)):
            saves.append(dict(path=m[1], mb=int(m[2]), ms=int(m[3]), heap=int(m[4])))
        if l.startswith('frametimes:'):
            ft = l
        if 'STOPPED' in l and not stopped:
            stopped = l
        tail.append(l)
    return dict(steps=steps, beats=beats, saves=saves, ft=ft, stopped=stopped, wall=wall, tail=tail[-8:])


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


def is_picture(s):
    """A game picture: not the teal desktop, not (nearly) all black, more than a few colours."""
    return s['teal'] < 0.25 and s['black'] < 0.97 and s['colours'] > 8


def classify(rd, meta, stopped):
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
    # the game draws: some shot after the launch shot is a game picture (not the desktop, not black) and either the pictures change
    # or the newest shot is one. A slow game is black for minutes before its first picture: black shots do not count against it.
    late = game[1:] if len(game) >= 2 else game
    pics = [i for i in late if is_picture(st[i]) and (pre is None or st[i]['h'] != pre['h'])]
    out['game drawing'] = bool(pics) and (len(set(st[i]['h'] for i in pics)) >= 2 or late[-1] in pics)
    # stuck: the last third of the shots is one picture, or the machine stopped
    tailh = [st[i]['h'] for i in game[-max(3, len(game) // 3):]] if game else []
    out['stuck'] = bool(stopped) or (len(tailh) >= 3 and len(set(tailh)) == 1)
    return out, shots, st, pics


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


def result_info(rd):
    """(text, rc, wall seconds) from result.txt."""
    p = os.path.join(rd, 'result.txt')
    if not os.path.exists(p):
        return '(no result.txt: still running, or not fetched)', None, None
    t = open(p).read().strip()
    m = re.search(r'rc=(-?\d+)', t); w = re.search(r'wall=(\d+)', t)
    rc = int(m[1]) if m else None
    if rc is not None and rc >= 2**31:
        rc -= 2**32
    return t, rc, int(w[1]) if w else None


def end_state(p, rc, wall_sec):
    """How the run ended; for a run that did not finish: slow (frames still advancing) or hung (no frame progress)."""
    steps, beats = p['steps'], p['beats']
    last = steps[-1] if steps else None
    if p['wall']:
        return (f"stopped itself at the wall-clock limit ({p['wall']['limit'] // 60} min) in step {p['wall']['step']}, "
                f"frame {p['wall']['frame']} (end.bin and g.png written); it stops between frames, so it was slow, not hung")
    if p['stopped']:
        return f"the machine stopped: {p['stopped']}"
    if rc == 0:
        return 'finished all steps'
    how = {124: 'killed at the wall-clock limit', None: 'no result yet'}.get(rc, f'ended with exit code {rc} (crashed, or killed from outside)')
    if not beats:
        ran = f", {wall_sec - last['sec']} s after the last step line" if last and wall_sec else ''
        return f"{how}{ran}; slow or hung: unknown (this log has no heartbeat lines: a build before 2026-11-29 r2)"
    b = beats[-1]
    after = [x for x in beats if not last or x['sec'] > last['sec']]
    # how long the frame counter has stood still at the end (0 when the last heartbeat saw new frames)
    still = 0
    for k in range(len(beats) - 1, 0, -1):
        if beats[k]['frames'] != beats[k - 1]['frames']:
            break
        still = b['sec'] - beats[k - 1]['sec']
    if still >= HUNG_SEC:
        return f"{how}; HUNG: no new frame for {still} s (frame counter {b['frames']}, step {b['step']}, last heartbeat at {b['sec']} s)"
    recent = [x for x in beats if x['sec'] > b['sec'] - 600]
    adv = sum(x['plus'] for x in recent)
    span = max(1, b['sec'] - recent[0]['sec'] + 60)
    tail = f", {len(after)} heartbeats after the last step line" if after else ''
    if adv == 0:
        return (f"{how}; slow or hung: unknown (no new frame in the last {span} s, under the {HUNG_SEC} s that count as hung; "
                f"frame counter {b['frames']}, step {b['step']}{tail})")
    stall = f"; but no new frame in the last {still} s" if still else ''
    return (f"{how}; SLOW, not hung: frames still advancing (+{adv} frames in the last {span} s = "
            f"{adv / FPS / span * 100:.2g}% real time, step {b['step']}{tail}{stall})")


def pct(v):
    return f'{v:.0f}%' if v >= 10 else f'{v:.2g}%'


def fmt_sec(s):
    s = int(s)
    return f'{s // 3600}h{s % 3600 // 60:02d}m' if s >= 3600 else f'{s // 60}m{s % 60:02d}s' if s >= 60 else f'{s}s'


def step_table(p, meta, keys):
    phase = {int(k): v for k, v in meta['phase'].items()}
    L = ['| step | phase | step line | frames | at frame | wall at end | took | speed |', '|---|---|---|---|---|---|---|---|']
    prev_sec, prev_total = 0, 0
    for s in p['steps']:
        took = s['sec'] - prev_sec
        df = s['total'] - prev_total
        sp = pct(df / FPS / took * 100) if took > 0 else '-'
        k = keys.get(s['i'], '')
        k = ((k[:34] + '...') if len(k) > 37 else k).replace('|', '\\|').replace('`', "'")
        L.append(f"| {s['i']} | {phase.get(s['i'], '')} | `{k}` | {s['frames']} | {s['total']} | {fmt_sec(s['sec'])} | {fmt_sec(took)} | {sp} |")
        prev_sec, prev_total = s['sec'], s['total']
    # the step that was running when the log ends
    b = p['beats'][-1] if p['beats'] else None
    if b and (not p['steps'] or b['sec'] > p['steps'][-1]['sec']) and not p['wall']:
        L.append(f"| {b['step']} | (running) | | | (frame counter {b['frames']}) | {fmt_sec(b['sec'])} | | |")
    return L


def write(rd):
    meta = json.load(open(os.path.join(rd, 'meta.json')))
    res, rc, wall_sec = result_info(rd)
    p = parse(os.path.join(rd, 'run.txt'))
    steps = p['steps']
    phase = {int(k): v for k, v in meta['phase'].items()}
    keys = {}
    gs_path = os.path.join(rd, 'go.steps')
    if os.path.exists(gs_path):
        keys = dict(enumerate(l for l in open(gs_path).read().splitlines() if '=>' in l))
    verdict, shots, st, pics = classify(rd, meta, p['stopped']) if steps else ({}, {}, {}, [])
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
    ended = end_state(p, rc, wall_sec)
    # states: the end state (written when the run finishes or stops itself at its limit) and the newest checkpoint
    states = [f"{q} ({os.path.getsize(q) >> 20} MB, {'end of run' if q.endswith('end.bin') else 'newest checkpoint'})"
              for q in (os.path.join(rd, 'end.bin'), os.path.join(rd, 'cp.bin')) if os.path.exists(q)]
    if states:
        state_txt = '; '.join(states)
    elif rc in (0, None) or p['wall']:
        state_txt = 'none written'
    else:
        state_txt = ('none: the run was ended before its first checkpoint (cp.bin) and did not finish, so no end.bin '
                     '(runs from 2026-11-29 r2 on stop themselves at the time limit and write end.bin)')
    # the last picture: g.png (written at the end) or else the newest step shot
    g = os.path.join(rd, 'g.png')
    newest = max(shots) if shots else None
    last_shot = (g + ' (end of run)' if os.path.exists(g) else
                 f"{shots[newest]} (step {newest}; no g.png: the run did not finish)" if shots else '-')
    stx = meta.get('steps_txt')
    L = [f"# gametest: {meta['name']}", '',
         f"- Where: {meta['where']}, started {meta['started']}",
         f"- Machine: Win98 SE, Pentium III 866, GeForce FX 5200 (45.23), 256 MB, SB16; C: = 2 GB FX disk, D: = the game drive",
         f"- Result: {res}",
         f"- How it ended: {ended}",
         f"- Shots: {len(shots)} (one every {meta['every']} frames after START.BAT), contact sheet: {cs or '-'}"]
    if stx:
        L.append(f"- STEPS.txt: steps {stx[0]}-{stx[1] - 1} (after the two early shots)")
    L += ['', '| check | |', '|---|---|']
    for k in ('reached desktop', 'START ran', 'game drawing', 'stuck'):
        if k in verdict:
            extra = f" (game pictures in shots {', '.join(map(str, pics))})" if k == 'game drawing' and pics else ''
            L.append(f"| {k} | {'yes' if verdict[k] else 'no'}{extra} |")
    L += ['', '## Speed (100% = real time, 70.09 frames per second of machine time)', '',
          f"- Boot (steps 0-2): {f'{boot:.0f}%' if boot else '-'}",
          f"- Game (first shot after START.BAT to the last): {pct(gs) if gs else '-'}",
          f"- Whole run: {f'{whole:.0f}%' if whole else '-'}",
          f"- {p['ft'] or 'frametimes: - (written when the run finishes)'}", '',
          '## Steps', '',
          'frames = guest frames the step waited, at frame = guest frames so far, wall = host time since the start. '
          'Each step\'s shot (g_step<N>.png) is taken at its end, before its keys.', '']
    L += step_table(p, meta, keys) if steps else ['(no step finished)']
    L += ['', '## Host RAM', '', f"- Peak working set: {peak.get('ws_mb', '-')} MB, peak private: {peak.get('private_mb', '-')} MB"
          + ('' if peak else ' (not sampled: fleet run)')]
    if p['saves']:
        L.append('- Saves: ' + ', '.join(f"{s['mb']} MB in {s['ms']} ms (heap after: {s['heap']} MB)" for s in p['saves']))
    L += ['', '## Last state', '',
          f"- Last step: {last} (frame {steps[-1]['total'] if steps else '-'}, at {fmt_sec(steps[-1]['sec']) if steps else '-'})"
          + (f", STOPPED: {p['stopped']}" if p['stopped'] else ''),
          f"- States: {state_txt}",
          f"- Last shot: {last_shot}", '',
          '## Log tail', '', '```'] + p['tail'] + ['```', '']
    out = os.path.join(rd, 'report.md')
    open(out, 'w').write('\n'.join(L))
    res_dir = os.path.join(os.path.dirname(os.path.dirname(rd)), 'results')
    if os.path.isdir(res_dir):
        open(os.path.join(res_dir, os.path.basename(rd) + '.md'), 'w').write('\n'.join(L))
    return out
