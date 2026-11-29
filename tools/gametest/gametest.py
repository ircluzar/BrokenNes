"""BrokenNes x86 "test any game" runner (Win98 SE, Pentium III 866, GeForce FX 5200 + NVIDIA 45.23, 256 MB, SB16).

    python -I gametest.py list                               what is waiting in inbox\\
    python -I gametest.py run NAME [--frames N] [--every N]  build the drive, boot, start D:\\GAME\\START.BAT, watch (this PC, 1 heavy slot)
    python -I gametest.py fleet NAME --pc PC [--wall MIN]    the same job on one 16 GB fleet PC (never PEARL)
    python -I gametest.py fleetfetch RUNDIR                  collect a finished fleet run into RUNDIR and write its report
    python -I gametest.py report RUNDIR                      (re)write RUNDIR\\report.md + contact.png

Work dir: C:\\BrokenNes-work\\gametest (inbox\\<NAME>\\ = the game + START.BAT, runs\\<NAME>_<stamp>\\, results\\<NAME>_<stamp>.md).
STEPS.txt in the game folder (optional): more step lines ("@FRAMES=>KEYS", e.g. a held left click "@600=>{m:0,0,1}{wait:70}{m:0,0,0}"),
run after the two early shots; kept off the game drive.
Every disk is copy-on-write: the library and the game folder are only read.
"""
import argparse, ctypes, ctypes.wintypes as wt, json, os, re, shutil, subprocess, sys, threading, time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import mkgamedrive  # noqa: E402
import report  # noqa: E402

WORK = r'C:\BrokenNes-work\gametest'
EXE = os.environ.get('GAMETEST_EXE', r'C:\BrokenNes-work\x86fleet\pub\gt2\BrokenNes.Workshop.exe')   # gt2: --heartbeat, --wallsec, lean {save:}
FLEET_BIN = os.environ.get('GAMETEST_BIN', 'gt2')
LIB_BASE = r'C:\BrokenNes-work\library\disks\x86\win98_dx90c_fx5200_45.23_2gb__93010cb2.img'  # Win98 + DX9.0c + 45.23, 2000 MB
BASE_FILE = WORK + r'\base\win98_fx5200_2gb_gametest.img'  # LIB_BASE with Welcome/Tips/Channel Bar off (mkbase.py), only read
BASE_LOCAL = BASE_FILE
FLEET_GAMES = r'C:\brokennes\x86\games'                    # jobs.put target on the PC (not the read-only data dir)
FLEET_BASE = FLEET_GAMES + r'\base\Win98_FX5200_2gb.img'
MACHINE = ['--machine', 'WIN98-P3-866', '--video', 'fx5200', '--mem', '256', '--apu', 'SB16_D072']
HEAVYLOCK = 'C:/BrokenNes-work/heavylock.sh'
FLEET_OK = {'SAPPHIRE', 'CORAL', 'DIAMOND', 'EMERALD', 'OPAL'}  # 16 GB PCs; PEARL is reserved by the user
FPS = 70.09                                                 # guest frames per second of machine time
DRM = re.compile(r'nosteam|no[-_ ]?steam|crack|no[-_ ]?cd|nocd|steam_emu|smartsteam|steamclient|3dmgame|skidrow|reloaded'
                 r'|codex|razor1911|\bcpy\b|ali213|revlo|steam_api.*\.ini|steam_appid|steam_interfaces|cream_api|goldberg|emu.*steam', re.I)


# ---------------------------------------------------------------- checks
def drm_hits(folder):
    hits = []
    for root, ds, fs in os.walk(folder):
        for n in ds + fs:
            if DRM.search(n):
                hits.append(os.path.relpath(os.path.join(root, n), folder))
    return hits


def stamp():
    return time.strftime('%Y%m%d_%H%M%S')


# ---------------------------------------------------------------- steps
def make_steps(save_dir, monitor_frames, every, cp_every, extra=()):
    """(step lines, meta). save_dir uses forward slashes: the step parser turns \\r \\d \\n ... into keys, {save:} paths included.
    Each step costs N + 35 frames, and its PNG (_step<i>.png) is taken BEFORE its keys.
    extra: the game's own STEPS.txt lines, run after the two early shots (about 225 frames after START.BAT), before the regular shots."""
    save_dir = save_dir.replace('\\', '/')
    st, meta = [], {'phase': {}}
    def add(line, phase):
        meta['phase'][len(st)] = phase; st.append(line)
    add('@4000=>', 'boot'); add('@4000=>', 'boot')
    add('@4000=>', 'desktop')                         # the base has no Welcome box / Channel Bar (mkbase.py): nothing to close
    add('@300=>{win+r}', 'desktop_clear')
    add('@150=>{end}{shift+home}{del}', 'run_dialog')  # clear the Run box's old text
    add(r'@10=>D:\GAME\START.BAT', 'run_dialog')       # upper case: \G \S are no key escapes
    add('@10=>{enter}', 'typed')
    meta['launch'] = len(st)                            # first shot after START.BAT was started
    # two early shots (95 and 190 frames after Enter): a 3D game on the FX rasteriser can run at ~0.4% real time
    # (Quake II GL 640x480: 95 frames = 6 min on the dev PC), so the first 600-frame shot could take most of an hour
    add('@60=>', 'game'); add('@60=>', 'game')
    if extra:
        meta['steps_txt'] = [len(st), len(st) + len(extra)]
    for line in extra:
        add(line, 'STEPS.txt')
    k, gap, per_cp = 0, max(1, every - 35), max(1, cp_every // every)
    while k * every < monitor_frames:
        k += 1
        add(f'@{gap}=>' + (f'{{save:{save_dir}/cp.bin}}' if k % per_cp == 0 else ''), 'game')
    meta['every'] = every
    return st, meta


def base_args(c_disk, d_disk, wall_min):
    # --heartbeat 60: a line a minute (frames so far) tells a slow run from a hung one; --wallsec: the run stops itself at the limit
    # and still writes end.bin + g.png (the hard kill only comes after a grace period)
    return ['--x86boot'] + MACHINE + ['--hdd', c_disk, '--hdd2', d_disk, '--frames', '1', '--frametimes', '--stepframes', '20000',
            '--heartbeat', '60', '--wallsec', str(wall_min * 60)]


STEP_LINE = re.compile(r'^(@\d+|#[0-9A-Fa-f]{6}@\d+,\d+(/\d+)?)[?!]?=>')


def read_steps_txt(src):
    """The optional STEPS.txt of a game folder: runner step lines ("@FRAMES=>KEYS", "#RRGGBB@X,Y/N=>KEYS"); blank lines and lines
    starting with ";" or "# " are comments. Returns (lines, errors)."""
    name = next((f for f in os.listdir(src) if f.upper() == 'STEPS.TXT'), None)
    if not name:
        return [], []
    lines, errs = [], []
    for k, l in enumerate(open(os.path.join(src, name), encoding='latin1').read().splitlines(), 1):
        t = l.strip()
        if not t or t.startswith(';') or t.startswith('# ') or t == '#':
            continue
        if not STEP_LINE.match(t):
            errs.append(f'STEPS.txt line {k}: not a step ("@FRAMES=>KEYS"): {t[:60]}')
        elif re.search(r'\{(save|load|typefile|cd):', t, re.I):
            errs.append(f'STEPS.txt line {k}: {{save:}} {{load:}} {{cd:}} {{typefile:}} are not allowed in STEPS.txt: {t[:60]}')
        elif (bad := bad_token(t[t.index('=>') + 2:])):
            errs.append(f'STEPS.txt line {k}: {bad}')
        else:
            lines.append(t)
    return lines, errs


# the {token}s x86boot's TypeText knows (X86BootCli.TokenKey): a typo would only fail when the step runs, maybe an hour into the run
_KEY_NAMES = {'win', 'menu', 'esc', 'tab', 'enter', 'space', 'bs', 'alt', 'ctrl', 'shift', 'up', 'down', 'left', 'right',
              'home', 'end', 'pgup', 'pgdn', 'del', 'ins', 'kpmul'}
_INT = r'-?\d+'


def bad_token(keys):
    """None, or what is wrong with the first {token} of a step's keys that x86boot would refuse (or crash on) when it runs."""
    i = 0
    while i < len(keys):
        if keys[i] == '{' and i + 1 < len(keys) and keys[i + 1] == '{':
            i += 2; continue                                    # "{{" types a literal '{'
        e = keys.find('}', i) if keys[i] == '{' else -1
        if e < 0:
            i += 1; continue
        tok = keys[i + 1:e].lower(); i = e + 1
        ok = True
        if tok.startswith('m:'):
            ok = re.fullmatch(rf'{_INT},{_INT}(,{_INT})?', tok[2:]) is not None
        elif tok.startswith('click:'):
            ok = re.fullmatch(rf'{_INT},{_INT}', tok[6:]) is not None
        elif tok.startswith('wait:'):
            ok = re.fullmatch(r'\d+', tok[5:]) is not None
        elif tok.startswith('until:') or tok.startswith('peek:'):
            ok = True
        else:
            parts = tok.split('+')
            key = parts[-1]
            ok = all(p in ('ctrl', 'alt', 'shift', 'win') for p in parts[:-1]) and (
                key in _KEY_NAMES or re.fullmatch(r'f\d+', key) is not None or (len(key) == 1 and ' ' <= key <= '~'))
        if not ok:
            return (f'{{{tok}}} is not a key or command x86boot knows (keys: {{enter}} {{esc}} {{f1}} {{alt+f4}} ...; '
                    f'mouse: {{m:DX,DY}} or {{m:DX,DY,BUTTONS}}; {{wait:FRAMES}}; {{click:DX,DY}})')
    return None


# ---------------------------------------------------------------- host memory (peak working set of the emulator)
class PMC(ctypes.Structure):
    _fields_ = [('cb', wt.DWORD), ('PageFaultCount', wt.DWORD), ('PeakWorkingSetSize', ctypes.c_size_t),
                ('WorkingSetSize', ctypes.c_size_t), ('QuotaPeakPagedPoolUsage', ctypes.c_size_t),
                ('QuotaPagedPoolUsage', ctypes.c_size_t), ('QuotaPeakNonPagedPoolUsage', ctypes.c_size_t),
                ('QuotaNonPagedPoolUsage', ctypes.c_size_t), ('PagefileUsage', ctypes.c_size_t),
                ('PeakPagefileUsage', ctypes.c_size_t)]


def mem_watch(proc, out, stop):
    k32 = ctypes.WinDLL('kernel32'); ps = ctypes.WinDLL('psapi')
    h = k32.OpenProcess(0x1000 | 0x0010, False, proc.pid)   # QUERY_LIMITED_INFORMATION | VM_READ
    peak = {'ws_mb': 0, 'private_mb': 0}
    with open(out, 'w') as f:
        f.write('sec,ws_mb,private_mb\n'); t0 = time.time()
        while not stop.is_set():
            c = PMC(); c.cb = ctypes.sizeof(PMC)
            if h and ps.GetProcessMemoryInfo(h, ctypes.byref(c), c.cb):
                peak['ws_mb'] = max(peak['ws_mb'], c.PeakWorkingSetSize >> 20)
                peak['private_mb'] = max(peak['private_mb'], c.PeakPagefileUsage >> 20)
                f.write(f'{time.time() - t0:.0f},{c.WorkingSetSize >> 20},{c.PagefileUsage >> 20}\n'); f.flush()
            stop.wait(5)
    json.dump(peak, open(out + '.peak.json', 'w'))


# ---------------------------------------------------------------- local run
def heavy(cmd, *a):
    r = subprocess.run(['sh', HEAVYLOCK, cmd, *a], capture_output=True, text=True)
    return r.returncode, (r.stdout + r.stderr).strip()


def ensure_base():
    if not os.path.exists(BASE_FILE):
        import mkbase
        os.makedirs(os.path.dirname(BASE_FILE), exist_ok=True)
        tmp = BASE_FILE + '.tmp'; shutil.copyfile(LIB_BASE, tmp); mkbase.patch(tmp); os.replace(tmp, BASE_FILE)


def start_warnings(src):
    bat = open(os.path.join(src, next(f for f in os.listdir(src) if f.upper() == 'START.BAT')), 'rb').read().decode('latin1')
    if re.search(r'^\s*START\s', bat, re.I | re.M):
        return ['START.BAT uses the START command: START.EXE is a Win32 console program and its DOS box hangs in this '
                'emulator (open bug), so the game may never start. Call the game directly (GAME.EXE) instead.']
    return []


def prepare(name):
    ensure_base()
    src = os.path.join(WORK, 'inbox', name)
    if not os.path.isdir(src):
        raise SystemExit(f'gametest: no folder {src}')
    rd = os.path.join(WORK, 'runs', f'{name}_{stamp()}')
    os.makedirs(rd)
    hits = drm_hits(src)
    if hits:
        open(os.path.join(rd, 'SKIPPED.txt'), 'w').write('skipped: DRM removed\n' + '\n'.join(hits) + '\n')
        raise SystemExit(f'gametest: skipped: DRM removed ({", ".join(hits[:5])})')
    if not any(f.upper() == 'START.BAT' for f in os.listdir(src)):
        raise SystemExit('gametest: the folder has no START.BAT')
    for n in ('NOTE.txt', 'NOTE.TXT', 'note.txt'):
        if os.path.exists(os.path.join(src, n)):
            shutil.copy(os.path.join(src, n), os.path.join(rd, 'NOTE.txt')); break
    shutil.copy(os.path.join(src, next(f for f in os.listdir(src) if f.upper() == 'START.BAT')), os.path.join(rd, 'START.BAT'))
    extra, errs = read_steps_txt(src)
    if errs:
        raise SystemExit('gametest: ' + '\n  '.join(errs))
    if extra:
        open(os.path.join(rd, 'STEPS.txt'), 'w').write('\n'.join(extra) + '\n')
        print(f'gametest: STEPS.txt: {len(extra)} steps after START.BAT')
    warn = start_warnings(src)
    for w in warn:
        print('gametest: WARNING:', w)
    open(os.path.join(rd, 'WARN.txt'), 'w').write('\n'.join(warn))
    p256, n, total = mkgamedrive.build(src, os.path.join(rd, 'game.n98d'))
    print(f'gametest: drive {n} files {total / 1e6:.0f} MB {p256}')
    return rd, extra


def cmd_run(a):
    rd, extra = prepare(a.name)
    steps, meta = make_steps(rd, a.frames, a.every, a.cp, extra)
    open(os.path.join(rd, 'go.steps'), 'w').write('\n'.join(steps) + '\n')
    args = base_args(BASE_LOCAL, os.path.join(rd, 'game.n98d'), a.wall) + ['--stepsfile', os.path.join(rd, 'go.steps'),
                                                                    '--shot', os.path.join(rd, 'g.png'), '--savestate', os.path.join(rd, 'end.bin')]
    meta.update(name=a.name, where='this PC', args=args, started=time.strftime('%Y-%m-%d %H:%M'), exe=EXE)
    json.dump(meta, open(os.path.join(rd, 'meta.json'), 'w'), indent=1)
    rc, out = heavy('claim', 'gametest ' + a.name)
    if rc:
        raise SystemExit('gametest: no heavy slot free on this PC (' + out + '); use: gametest.py fleet')
    slot, tok = out.split()[:2]
    try:
        env = dict(os.environ, X86_NONIC='1')            # the FX disk was made with the NIC off the bus (fleet default too)
        t0 = time.time()
        with open(os.path.join(rd, 'run.txt'), 'w') as log:
            p = subprocess.Popen([EXE] + args, stdout=log, stderr=subprocess.STDOUT, env=env, cwd=rd)
            stop = threading.Event(); th = threading.Thread(target=mem_watch, args=(p, os.path.join(rd, 'mem.csv'), stop)); th.start()
            try:
                rc = p.wait(timeout=a.wall * 60 + 900)   # it stops itself at --wallsec; the kill is for a hang inside a frame
            except subprocess.TimeoutExpired:
                p.kill(); rc = 124
            stop.set(); th.join()
        open(os.path.join(rd, 'result.txt'), 'w').write(f'rc={rc} wall={time.time() - t0:.0f}s\n')
    finally:
        print(heavy('release', slot, tok)[1])
    print(report.write(rd))


# ---------------------------------------------------------------- fleet
def fleet_mods():
    sys.path.insert(0, r'E:\fleet')
    import jobs, fleet, pull  # noqa
    return jobs, fleet, pull


def remote_has(fleet, box, path, size):
    ps = f"$f = Get-Item '{path}' -ErrorAction SilentlyContinue; if ($f) {{ $f.Length }} else {{ 0 }}"
    out = fleet.run(box, fleet.enc(ps), 120)[1].strip().splitlines()
    try:
        return int(out[-1]) == size
    except Exception:
        return False


def cmd_fleet(a):
    pc = a.pc.upper()
    if pc not in FLEET_OK:
        raise SystemExit(f'gametest: {pc} is not one of the 16 GB fleet PCs {sorted(FLEET_OK)} (never PEARL)')
    hold = subprocess.run([sys.executable, 'hold.py', 'status'], cwd=r'E:\fleet', capture_output=True, text=True).stdout
    line = next((l for l in hold.splitlines() if pc in l), '')
    print('gametest: hold:', line.strip())
    if 'for brokennes' not in line:
        raise SystemExit(f'gametest: {pc} is not held for brokennes ({line.strip() or "no answer"})')
    jobs, fleet, pull = fleet_mods()
    box = fleet.boxes([pc])[pc]
    ps = ("$t = @(schtasks /query /fo csv /nh | Select-String 'FleetJob_' | Select-String 'Running' | % { ($_.Line -split ',')[0] }); "
          "$o = Get-CimInstance Win32_OperatingSystem; ('{0:F1} ' -f ($o.FreePhysicalMemory / 1MB)) + ($t -join ' ')")
    busy = fleet.run(box, fleet.enc(ps), 60)[1].strip().splitlines()
    print('gametest: free GB + running jobs:', busy[-1] if busy else '?')
    if busy and len(busy[-1].split()) > 1 and not a.share:
        raise SystemExit(f'gametest: {pc} is running other jobs ({busy[-1]}); pick another PC or pass --share')
    inv = json.load(open(r'C:\BrokenNes-work\fleet\x86_inventory.json'))
    if f'bin/{FLEET_BIN}.zip' not in inv.get(pc, {}).get('verified', []):
        raise SystemExit(f'gametest: {pc} has no verified bin/{FLEET_BIN}.zip: run x86sync.py --bin {FLEET_BIN}=... --pcs {pc} first')
    rd, extra = prepare(a.name)
    job = re.sub(r'[^A-Za-z0-9_]', '', f'gt_{a.name}')[:14] + time.strftime('%H%M')
    sid = 'x86a' + re.sub(r'[^A-Za-z0-9]', '', job)[:20] + '_r0'
    rdir = FLEET_GAMES + '\\' + job                       # this job's inputs on the PC
    steps, meta = make_steps(f'C:/brokennes/x86/runs/{sid}', a.frames, a.every, a.cp, extra)
    open(os.path.join(rd, 'go.steps'), 'w').write('\n'.join(steps) + '\n')
    if not remote_has(fleet, box, FLEET_BASE, os.path.getsize(BASE_FILE)):
        print('gametest: putting the 2 GB base disk on', pc)
        stage = os.path.join(WORK, 'stage_base'); os.makedirs(stage, exist_ok=True)
        dst = os.path.join(stage, 'Win98_FX5200_2gb.img')
        if not os.path.exists(dst) or os.path.getsize(dst) != os.path.getsize(BASE_FILE):
            shutil.copyfile(BASE_FILE, dst)               # a copy: the library file is only read
        jobs.put(stage, FLEET_GAMES + r'\base', [pc])
    stage = os.path.join(rd, 'put'); os.makedirs(stage)
    shutil.copy(os.path.join(rd, 'game.n98d'), stage); shutil.copy(os.path.join(rd, 'go.steps'), stage)
    jobs.put(stage, rdir, [pc])
    args = base_args(FLEET_BASE, rdir + r'\game.n98d', a.wall) + ['--stepsfile', rdir + r'\go.steps', '--shot', r'{O}\g.png',
                                                           '--savestate', r'{O}\end.bin']
    meta.update(name=a.name, where=pc, job=job, sid=sid, args=args, started=time.strftime('%Y-%m-%d %H:%M'), bin=FLEET_BIN)
    json.dump(meta, open(os.path.join(rd, 'meta.json'), 'w'), indent=1)
    cmd = [sys.executable, '-I', 'submit.py', 'x86', job, '--direct', '--pc', pc, '--pcs', pc, '--bin', FLEET_BIN,
           '--wall', str(a.wall), '--run', ' '.join(args)]
    r = subprocess.run(cmd, cwd=r'C:\BrokenNes-work\fleet', capture_output=True, text=True)
    print(r.stdout[-2000:], r.stderr[-2000:])
    print(f'gametest: submitted {job} ({sid}) on {pc}; results -> C:\\BrokenNes-work\\x86fleet\\results\\{job}\\r0\\{pc}\\ ; '
          f'then: gametest.py fleetfetch {rd}')


def cmd_fleetfetch(a):
    meta = json.load(open(os.path.join(a.rundir, 'meta.json')))
    res = os.path.join(r'C:\BrokenNes-work\x86fleet\results', meta['job'], 'r0', meta['where'])
    if not os.path.exists(os.path.join(res, 'result.txt')):
        raise SystemExit(f'gametest: not finished yet ({res} has no result.txt)')
    for f in os.listdir(res):
        if f.endswith(('.png', '.txt')):
            shutil.copy(os.path.join(res, f), a.rundir)
    print(report.write(a.rundir))


def cmd_list(a):
    for n in sorted(os.listdir(os.path.join(WORK, 'inbox'))):
        p = os.path.join(WORK, 'inbox', n)
        if os.path.isdir(p):
            sz = sum(os.path.getsize(os.path.join(r, f)) for r, _, fs in os.walk(p) for f in fs)
            hits = drm_hits(p)
            ex, errs = read_steps_txt(p)
            print(f'{n:24} {sz / 1e6:8.0f} MB  ' + ('skipped: DRM removed' if hits else 'START.BAT ok' if any(
                f.upper() == 'START.BAT' for f in os.listdir(p)) else 'NO START.BAT')
                  + (f', STEPS.txt: {len(ex)} steps' if ex else '') + (f', STEPS.txt ERRORS: {errs[0]}' if errs else ''))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest='cmd', required=True)
    sub.add_parser('list')
    for c in ('run', 'fleet'):
        s = sub.add_parser(c); s.add_argument('name')
        s.add_argument('--frames', type=int, default=30000, help='guest frames to watch after START.BAT (70 per second of machine time)')
        s.add_argument('--every', type=int, default=600, help='frames between screenshots')
        s.add_argument('--cp', type=int, default=24000, help='frames between checkpoint states (cp.bin, overwritten)')
        s.add_argument('--wall', type=int, default=240 if c == 'run' else 300, help='wall-clock minutes (fleet kills at 2x)')
        if c == 'fleet':
            s.add_argument('--pc', required=True)
            s.add_argument('--share', action='store_true', help='allow a PC that already runs other jobs')
    for c in ('report', 'fleetfetch'):
        sub.add_parser(c).add_argument('rundir')
    a = ap.parse_args()
    {'list': cmd_list, 'run': cmd_run, 'fleet': cmd_fleet, 'fleetfetch': cmd_fleetfetch,
     'report': lambda a: print(report.write(a.rundir))}[a.cmd](a)


if __name__ == '__main__':
    main()
