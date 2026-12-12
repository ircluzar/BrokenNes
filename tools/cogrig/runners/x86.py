"""x86 console adapter: one Workshop --x86boot leg from a savestate, timed from its --framelog.

    python -I x86.py --build {build} --preset {preset} --out {out} [--table fleet|dev] [--presets-json FILE] [--states DIR] [--work DIR]

The timed window is frames [COGRIG_WARM_UNITS, COGRIG_WARM_UNITS + COGRIG_TIMED_UNITS) after --loadstate.
ms    = the sum of the framelog's per-frame host ms over the window (a stopwatch inside Workshop: clock=wall);
hash  = sha256 over the window's frame hashes; work = the window's guest instructions;
cpu_ms = CPU time of the whole Workshop process (load and warm-up included: information only);
head_ms = the ms of the first COGRIG_HEAD_UNITS frames of the window (the pilot's warm-up leak check);
plant_ms = the ms the planted work burned inside the window's frames: only when the build links CogPlant and the
arm sets COGRIG_PLANT=1 COGRIG_PLANT_ITERS=N (the framelog then has a 7th column; see plant/CogPlant.cs);
fgn_cpu = CPU of everything except the Workshop process, in logical CPUs, over the FRAMES SPAN of the leg (the warm-up
frames and the timed window, starting when the state load has finished), with fgn_span_s = that span in seconds. Reason: a leg
first reads its disks and state (about 3.9 GB for sc98), and that makes the kernel work for it: measured on QUARTZ,
5.5 to 6 CPU-seconds of the System process and of interrupt time in the first 20 s of a 50 s leg, which is 0.12 to
0.14 logical CPU over the whole leg and nothing in the frames span (0.03). Over the whole leg the rule's limit of
0.08 would mark every leg dirty for work the leg itself causes; over the frames span it does what it is for.
The span is found from the process's exit time and the framelog's own frame times (see frames_span); it never starts
before the moment the Workshop's "x86boot: loadstate" line reached run.log (the load has finished then), so a cold
cell (warm 0) no longer counts the leg's own disk/state reading (kernel work, a virus scanner reading the image).
load_ms = the Workshop's own read + load ms of the state (its loadstate line); load_s = seconds from the process start
to that line (the leg's whole start-up: information only, it matters for compile-ahead's X86_AHEADWAIT).

Presets:
  --table fleet        x86_presets_fleet.json beside this file: sc98 and aoe as they are on a fleet PC
                       (C:/brokennes/x86/data, real file names from fleet/x86_manifest.json). Part of the rig code,
                       so the rig_sha in every block line covers it. THE way to run on a fleet PC.
  --table dev          (default) tools/x86bench/x86bench.py when it sits beside tools/cogrig (dev PC), else
                       x86_presets.json beside this file (a copy: `python -I x86.py --export-presets`). Dev-PC paths.
  --presets-json FILE  any other table {"<preset>": {"state": "..", "args": [..], "env": {..}}} (not covered by rig_sha).
  --states / --work    re-root dev-PC paths (kept for old cells; it cannot produce the fleet's file names for sc98).
The window: the x86bench presets alone run 600 frames from the state, which is the COLD window (35% slower, see
C:/BrokenNes-work/cog/X86-JIT/MODEL.md). A cell that means "warm" sets --warm-units 600 --timed-units 1200.
It never claims a heavy slot: on the dev PC the caller holds a coglock slot.
"""
import argparse, hashlib, json, os, subprocess, sys, time

HERE = os.path.dirname(os.path.abspath(__file__))
EXE = "BrokenNes.Workshop.exe"
DEV_WORK = r"C:\BrokenNes-work"
DEV_STATES = os.path.join(DEV_WORK, "x86bench", "states")


def load_presets(path, table="dev"):
    if path:
        with open(path, encoding="utf-8") as fh:
            return json.load(fh)
    if table == "fleet":
        with open(os.path.join(HERE, "x86_presets_fleet.json"), encoding="utf-8") as fh:
            return {k: v for k, v in json.load(fh).items() if not k.startswith("_")}
    xb = os.path.join(os.path.dirname(os.path.dirname(HERE)), "x86bench")
    if not os.path.exists(os.path.join(xb, "x86bench.py")):
        local = os.path.join(HERE, "x86_presets.json")
        if os.path.exists(local):
            with open(local, encoding="utf-8") as fh:
                return json.load(fh)
        raise SystemExit("x86 runner: no tools/x86bench/x86bench.py beside tools/cogrig and no x86_presets.json; give --presets-json")
    sys.path.insert(0, xb)
    sys.dont_write_bytecode = True
    import x86bench
    return x86bench.PRESETS


def export_presets():
    pr = load_presets(None)
    out = {k: {"state": v["state"], "args": v["args"], "env": v.get("env") or {}} for k, v in sorted(pr.items())}
    with open(os.path.join(HERE, "x86_presets.json"), "w", encoding="utf-8", newline="\n") as fh:
        json.dump(out, fh, indent=1, sort_keys=True)
        fh.write("\n")
    return len(out)


def reroot(s, states, work):
    if states and s.lower().startswith(DEV_STATES.lower()):
        return states + s[len(DEV_STATES):]
    if work and s.lower().startswith(DEV_WORK.lower()):
        return work + s[len(DEV_WORK):]
    return s


FGN_TAIL_S = 0.3        # and ends this long before the process exit (the report lines and the exit itself)


def frames_span(samples, t_exit, frames_s, t_loaded=None):
    """samples = [(t, system busy CPU-seconds, Workshop CPU-seconds)], ascending t, the last one taken at the exit.
    -> (foreign CPU in logical CPUs over the frames span, span seconds), or (None, None) when it cannot be told.
    The span is [max(t_exit - FGN_TAIL_S - frames_s, t_loaded), t_exit - FGN_TAIL_S] (t_loaded = when the state load
    was seen finished, None = unknown); values between two samples are interpolated."""
    if len(samples) < 3 or frames_s <= 0:
        return None, None
    t1 = t_exit - FGN_TAIL_S
    t0 = t1 - frames_s
    if t_loaded is not None and t_loaded > t0:
        t0 = t_loaded
    if t0 < samples[0][0] or t1 > samples[-1][0] or t1 <= t0:
        return None, None

    def at(t, col):
        for a, b in zip(samples, samples[1:]):
            if a[0] <= t <= b[0]:
                f = (t - a[0]) / (b[0] - a[0]) if b[0] > a[0] else 0.0
                return a[col] + f * (b[col] - a[col])
        return samples[-1][col]
    busy = at(t1, 1) - at(t0, 1)
    own = at(t1, 2) - at(t0, 2)
    return max(0.0, busy - own) / (t1 - t0), t1 - t0


def main():
    if "--export-presets" in sys.argv:
        print("x86_presets.json: %d presets" % export_presets())
        return 0
    ap = argparse.ArgumentParser()
    ap.add_argument("--build", required=True, help="BrokenNes.Workshop.exe or the folder holding it")
    ap.add_argument("--preset", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--presets-json")
    ap.add_argument("--table", choices=("dev", "fleet"), default="dev")
    ap.add_argument("--states")
    ap.add_argument("--work")
    a = ap.parse_args()
    exe = a.build if os.path.isfile(a.build) else os.path.join(a.build, EXE)
    if not os.path.isfile(exe):
        raise SystemExit("x86 runner: no %s" % exe)
    presets = load_presets(a.presets_json, a.table)
    if a.preset not in presets:
        raise SystemExit("x86 runner: no preset %s" % a.preset)
    pr = presets[a.preset]
    warm = int(os.environ.get("COGRIG_WARM_UNITS", "0") or 0)
    timed = int(os.environ.get("COGRIG_TIMED_UNITS", "0") or 0)
    head_n = int(os.environ.get("COGRIG_HEAD_UNITS", "0") or 0)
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
    idle = None
    if sys.platform == "win32":
        sys.path.insert(0, os.path.dirname(HERE))
        import idle
    samples = []
    rlog = os.path.join(a.out, "run.log")
    t_loaded = None
    t = time.perf_counter()
    with open(rlog, "w", encoding="utf-8") as fh:
        p = subprocess.Popen(cmd, stdout=fh, stderr=subprocess.STDOUT, env=env)
        while True:
            if t_loaded is None and "--loadstate" in cmd:
                try:
                    with open(rlog, encoding="utf-8", errors="replace") as rf:
                        if "x86boot: loadstate " in rf.read():
                            t_loaded = time.perf_counter()
                except OSError:
                    pass
            if idle:
                c = idle.process_cpu(int(p._handle))
                samples.append((time.perf_counter(), idle.system_times()[0], c or 0.0))
            try:
                rc = p.wait(timeout=0.25 if idle else None)
                break
            except subprocess.TimeoutExpired:
                pass
    t_exit = time.perf_counter()
    wall = (t_exit - t) * 1000.0
    cpu = None
    if idle:
        c = idle.process_cpu(int(p._handle))
        cpu = None if c is None else c * 1000.0
        samples.append((t_exit, idle.system_times()[0], c or 0.0))
    if rc != 0 or not os.path.exists(flog):
        sys.stderr.write("x86 runner: Workshop rc %s, framelog %s (see %s)\n" % (rc, os.path.exists(flog), a.out))
        return rc or 1
    load_ms = None
    with open(rlog, encoding="utf-8", errors="replace") as rf:
        for line in rf:
            if line.startswith("x86boot: loadstate "):     # x86boot: loadstate N MB: read X ms + load Y ms
                w = line.split()
                try:
                    load_ms = float(w[w.index("read") + 1]) + float(w[w.index("load", 3) + 1])
                except (ValueError, IndexError):
                    pass
                break
    ms = warm_ms = head_ms = plant_ms = 0.0
    work = n = planted = 0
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
            cols = line.split()
            i, fms, ins, fh_ = cols[:4]          # then width, height and, in a planted run, the plant's ms in this frame
            i = int(i)
            if i < warm:
                warm_ms += float(fms)
            elif i < warm + timed:
                ms += float(fms)
                if i < warm + head_n:
                    head_ms += float(fms)
                work += int(ins)
                h.update((fh_ + "\n").encode())
                n += 1
                if len(cols) >= 7:
                    plant_ms += float(cols[6])
                    planted += 1
    if n != timed:
        sys.stderr.write("x86 runner: the window has %d frames, wanted %d\n" % (n, timed))
        return 1
    if planted not in (0, n):
        sys.stderr.write("x86 runner: %d of %d frames of the window carry a plant column\n" % (planted, n))
        return 1
    fgn, span = frames_span(samples, t_exit, (warm_ms + ms) / 1000.0, t_loaded)
    print("COGRIG v1 key=%s ms=%.4f clock=wall units=%d hash=%s work=%d wall_ms=%.1f warm_ms=%.3f%s%s%s%s%s%s" % (
        a.preset, ms, n, h.hexdigest()[:32], work, wall, warm_ms,
        "" if cpu is None else " cpu_ms=%.1f" % cpu, "" if not gc else " gc=%s" % gc,
        "" if not 0 < head_n < timed else " head_ms=%.4f" % head_ms, "" if not planted else " plant_ms=%.4f" % plant_ms,
        "" if fgn is None else " fgn_cpu=%.5f fgn_span_s=%.2f" % (fgn, span),
        ("" if load_ms is None else " load_ms=%.1f" % load_ms) + ("" if t_loaded is None else " load_s=%.2f" % (t_loaded - t))))
    return 0


if __name__ == "__main__":
    sys.exit(main())
