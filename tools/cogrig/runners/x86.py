"""x86 console adapter: one Workshop --x86boot leg from a savestate, timed from its --framelog.

    python -I x86.py --build {build} --preset {preset} --out {out} [--presets-json FILE] [--states DIR] [--work DIR]

The timed window is frames [COGRIG_WARM_UNITS, COGRIG_WARM_UNITS + COGRIG_TIMED_UNITS) after --loadstate.
ms    = the sum of the framelog's per-frame host ms over the window (a stopwatch inside Workshop: clock=wall);
hash  = sha256 over the window's frame hashes; work = the window's guest instructions;
cpu_ms = CPU time of the whole Workshop process (load and warm-up included: information only).

Presets come from tools/x86bench/x86bench.py (dev PC paths) unless --presets-json names a file
{"<preset>": {"state": "..", "args": [..], "env": {..}}}; --states / --work re-root the dev-PC paths for a fleet PC.
It never claims a heavy slot: on the dev PC the caller holds a coglock slot.
"""
import argparse, hashlib, json, os, subprocess, sys, time

HERE = os.path.dirname(os.path.abspath(__file__))
EXE = "BrokenNes.Workshop.exe"
DEV_WORK = r"C:\BrokenNes-work"
DEV_STATES = os.path.join(DEV_WORK, "x86bench", "states")


def load_presets(path):
    if path:
        with open(path, encoding="utf-8") as fh:
            return json.load(fh)
    xb = os.path.join(os.path.dirname(os.path.dirname(HERE)), "x86bench")
    if not os.path.exists(os.path.join(xb, "x86bench.py")):
        raise SystemExit("x86 runner: no tools/x86bench/x86bench.py beside tools/cogrig; give --presets-json")
    sys.path.insert(0, xb)
    import x86bench
    return x86bench.PRESETS


def reroot(s, states, work):
    if states and s.lower().startswith(DEV_STATES.lower()):
        return states + s[len(DEV_STATES):]
    if work and s.lower().startswith(DEV_WORK.lower()):
        return work + s[len(DEV_WORK):]
    return s


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--build", required=True, help="BrokenNes.Workshop.exe or the folder holding it")
    ap.add_argument("--preset", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--presets-json")
    ap.add_argument("--states")
    ap.add_argument("--work")
    a = ap.parse_args()
    exe = a.build if os.path.isfile(a.build) else os.path.join(a.build, EXE)
    if not os.path.isfile(exe):
        raise SystemExit("x86 runner: no %s" % exe)
    presets = load_presets(a.presets_json)
    if a.preset not in presets:
        raise SystemExit("x86 runner: no preset %s" % a.preset)
    pr = presets[a.preset]
    warm = int(os.environ.get("COGRIG_WARM_UNITS", "0") or 0)
    timed = int(os.environ.get("COGRIG_TIMED_UNITS", "0") or 0)
    if timed <= 0:
        raise SystemExit("x86 runner: COGRIG_TIMED_UNITS must be > 0")
    os.makedirs(a.out, exist_ok=True)
    flog = os.path.join(a.out, "framelog.txt")
    if os.path.exists(flog):
        os.remove(flog)
    margs = [reroot(x, a.states, a.work) for x in pr["args"]]
    cmd = [exe, "--x86boot", *margs, "--loadstate", reroot(pr["state"], a.states, a.work),
           "--frames", str(warm + timed), "--framelog", flog]
    env = dict(os.environ)
    for k, v in (pr.get("env") or {}).items():
        env.setdefault(k, v)          # the arm's own variables win over the preset's
    t = time.perf_counter()
    with open(os.path.join(a.out, "run.log"), "w", encoding="utf-8") as fh:
        p = subprocess.Popen(cmd, stdout=fh, stderr=subprocess.STDOUT, env=env)
        rc = p.wait()
    wall = (time.perf_counter() - t) * 1000.0
    cpu = None
    if sys.platform == "win32":
        sys.path.insert(0, os.path.dirname(HERE))
        import idle
        c = idle.process_cpu(int(p._handle))
        cpu = None if c is None else c * 1000.0
    if rc != 0 or not os.path.exists(flog):
        sys.stderr.write("x86 runner: Workshop rc %s, framelog %s (see %s)\n" % (rc, os.path.exists(flog), a.out))
        return rc or 1
    ms = warm_ms = 0.0
    work = n = 0
    h = hashlib.sha256()
    gc = None
    with open(flog, encoding="utf-8") as fh:
        for line in fh:
            if line.startswith("# end"):
                t_ = line.split()
                if "gc012" in t_:
                    gc = t_[t_.index("gc012") + 1]
                continue
            if not line.strip() or line.startswith("#"):
                continue
            i, fms, ins, fh_, _w, _h = line.split()
            i = int(i)
            if i < warm:
                warm_ms += float(fms)
            elif i < warm + timed:
                ms += float(fms)
                work += int(ins)
                h.update((fh_ + "\n").encode())
                n += 1
    if n != timed:
        sys.stderr.write("x86 runner: the window has %d frames, wanted %d\n" % (n, timed))
        return 1
    print("COGRIG v1 key=%s ms=%.4f clock=wall units=%d hash=%s work=%d wall_ms=%.1f warm_ms=%.3f%s%s" % (
        a.preset, ms, n, h.hexdigest()[:32], work, wall, warm_ms,
        "" if cpu is None else " cpu_ms=%.1f" % cpu, "" if not gc else " gc=%s" % gc))
    return 0


if __name__ == "__main__":
    sys.exit(main())
