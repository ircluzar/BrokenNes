"""Run one leg: spawn the runner, parse its COGRIG line, account the CPU of its process tree, enforce the timeout.

Runner contract (README section "Runner contract"): one command line per leg, exactly one stdout line
  COGRIG v1 key=<preset> ms=<float> clock=cpu|wall units=<int> hash=<hex> work=<int> [cpu_ms=] [wall_ms=] [plant_ms=] [warm_ms=] [head_ms=] [gc=a/b/c] [fgn_cpu=] [fgn_span_s=] [load_ms=] [load_s=]
and exit code 0. head_ms is the time of the first COGRIG_HEAD_UNITS units of the timed window (the warm-up leak check).
fgn_cpu (rule cogrig-hl3): a runner whose leg has a load phase may measure the foreign CPU itself over the span that
matters (warm-up + timed window) and report it in logical CPUs. That value is then the leg's foreign_cpu (source
"runner_span"); the whole-leg value from the job object stays in the record as foreign_cpu_leg.
"""
import datetime, os, shlex, subprocess, sys, time
import audit
import idle

FLOATS = ("ms", "cpu_ms", "wall_ms", "plant_ms", "warm_ms", "head_ms", "fgn_cpu", "fgn_span_s", "load_ms", "load_s")
INTS = ("units", "work")


def parse_line(text):
    """The COGRIG v1 line of a runner's stdout -> dict, or raises ValueError. More than one line is an error."""
    found = [l.strip() for l in text.splitlines() if l.strip().startswith("COGRIG v1 ")]
    if len(found) != 1:
        raise ValueError("expected exactly one 'COGRIG v1' line, got %d" % len(found))
    d = {}
    for tok in found[0].split()[2:]:
        if "=" not in tok:
            raise ValueError("bad token %r" % tok)
        k, v = tok.split("=", 1)
        d[k] = v
    for k in ("key", "ms", "clock", "units", "hash", "work"):
        if k not in d:
            raise ValueError("missing %s=" % k)
    for k in FLOATS:
        if k in d:
            d[k] = float(d[k])
    for k in INTS:
        d[k] = int(d[k])
    if d["clock"] not in ("cpu", "wall"):
        raise ValueError("clock must be cpu or wall")
    if not d["ms"] > 0:
        raise ValueError("ms must be > 0")
    return d


def expand(template, build, preset, out, arm):
    """Split the template first, then fill the placeholders, so paths with spaces stay one argument."""
    parts = shlex.split(template, posix=False)
    res = []
    for p in parts:
        if len(p) >= 2 and p[0] == p[-1] and p[0] in "\"'":
            p = p[1:-1]
        p = p.replace("{build}", build).replace("{preset}", preset).replace("{out}", out).replace("{arm}", arm)
        p = p.replace("{python}", sys.executable).replace("{cogrig}", os.path.dirname(os.path.abspath(__file__)))
        res.append(p)
    return res


def head_units(recipe):
    """Units of the head of the timed window: its first tenth (at least 1)."""
    import estimator as E
    return max(1, int(round(E.RULE["head_frac"] * int(recipe.get("timed_units", 0) or 0))))


def run_leg(session, arm, preset, out_dir, timeout_s, probe, quad=None, pos=None, recipe=None):
    """-> leg record (rc 0 and ms set on success; rc != 0 with 'error' otherwise)."""
    recipe = recipe or session.get("recipe") or {}
    a = session["arms"][arm]
    os.makedirs(out_dir, exist_ok=True)
    cmd = expand(session["runner"], a["build"], preset, out_dir, arm)
    env = dict(os.environ)
    env.update({"COGRIG_SESSION": session.get("session", ""), "COGRIG_ARM": arm, "COGRIG_PRESET": preset, "COGRIG_OUT": out_dir,
                "COGRIG_WARM_UNITS": str(recipe.get("warm_units", 0)), "COGRIG_TIMED_UNITS": str(recipe.get("timed_units", 0)),
                "COGRIG_HEAD_UNITS": str(head_units(recipe)),
                "COGRIG_QUAD_POS": "" if pos is None else str(pos), "COGRIG_QUAD_PRIMER": "1" if recipe.get("quad_primer") else "0"})
    if recipe.get("profile") == "quiet":
        env.setdefault("DOTNET_TieredCompilation", "0")
        env.setdefault("DOTNET_gcConcurrent", "0")
    env.update({k: str(v) for k, v in (a.get("env") or {}).items()})
    rec = {"pos": pos, "arm": arm, "ms": None, "clock": None, "units": None, "hash": None, "work": None,
           "cpu_ms": None, "wall_ms": None, "plant_ms": None, "warm_ms": None, "head_ms": None, "gc": None, "rc": None,
           "wall_s": None, "tree_cpu_s": None, "foreign_cpu": None, "foreign_src": None, "top_foreign": [], "priority": None,
           "t0": datetime.datetime.now().isoformat(timespec="seconds"), "t1": None}
    job = idle.Job() if idle.WIN else None
    probe.leg_begin(quad, pos)
    w0 = time.perf_counter()
    flags = 0x4 if (idle.WIN and job and job.h) else 0            # CREATE_SUSPENDED: no child escapes the job
    # The priority class is always passed explicitly. A fleet job starts from a scheduled task, whose default
    # priority 7 is the BelowNormal class, and a child without a flag inherits it.
    pri = recipe.get("priority") or "normal"
    if idle.WIN:
        flags |= audit.PRIORITY_FLAGS.get(pri, 0x20)
    try:
        proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env, creationflags=flags)
    except OSError as e:
        probe.leg_end(None, quad, pos)
        rec.update(rc=-1, error="cannot start runner: %s" % e, t1=datetime.datetime.now().isoformat(timespec="seconds"))
        return rec
    in_job = False
    if idle.WIN:
        rec["priority"] = audit.priority_class(int(proc._handle))
    if flags & 0x4:
        in_job = job.assign(proc._handle) and not os.environ.get("COGRIG_TEST_NO_JOB")
        import ctypes
        ctypes.WinDLL("ntdll").NtResumeProcess(ctypes.c_void_p(int(proc._handle)))
    aff = recipe.get("affinity")
    if idle.WIN and aff:
        import ctypes
        ctypes.WinDLL("kernel32").SetProcessAffinityMask(ctypes.c_void_p(int(proc._handle)), ctypes.c_size_t(int(aff)))
    timed_out = False
    try:
        so, se = proc.communicate(timeout=timeout_s)
    except subprocess.TimeoutExpired:
        timed_out = True
        if in_job:
            job.kill()
        else:
            proc.kill()
        so, se = proc.communicate()
    wall = time.perf_counter() - w0
    # Without the job object the tree's CPU is unknown: the direct child is only the runner script, not the
    # emulator it starts. None here makes the fallback below (system busy minus the runner's cpu_ms) run.
    tree_cpu = job.cpu_s() if in_job else None
    foreign, top = probe.leg_end(tree_cpu, quad, pos)
    if job:
        job.close()
    so = so.decode("utf-8", "replace")
    se = se.decode("utf-8", "replace")
    with open(os.path.join(out_dir, "leg.log"), "w", encoding="utf-8") as fh:
        shown = {k: v for k, v in sorted(env.items()) if k.upper().startswith(("COGRIG_", "DOTNET_", "COMPLUS_")) or k in (a.get("env") or {})}
        fh.write("cmd: %r\nenv: %r\npriority: %s in_job: %s\n--- stdout\n%s\n--- stderr\n%s\n" % (cmd, shown, rec["priority"], in_job, so, se))
    rec.update(rc=proc.returncode, wall_s=round(wall, 3), tree_cpu_s=None if tree_cpu is None else round(tree_cpu, 3),
               foreign_cpu=foreign, top_foreign=top, t1=datetime.datetime.now().isoformat(timespec="seconds"))
    if timed_out:
        rec.update(rc=124, error="timeout after %.0f s" % timeout_s)
        return rec
    if proc.returncode != 0:
        rec["error"] = "runner exit %s: %s" % (proc.returncode, (se or so).strip()[-300:])
        return rec
    try:
        d = parse_line(so)
    except ValueError as e:
        rec.update(rc=-2, error="bad COGRIG line: %s" % e)
        return rec
    if d["key"] != preset:
        rec.update(rc=-2, error="runner answered key=%s for preset %s" % (d["key"], preset))
        return rec
    for k in ("ms", "clock", "units", "hash", "work", "cpu_ms", "wall_ms", "plant_ms", "warm_ms", "head_ms", "gc", "load_ms", "load_s"):
        if k in d:
            rec[k] = d[k]
    if rec["foreign_cpu"] is not None:
        rec["foreign_src"] = "job_object" if in_job else "probe"
    if d.get("fgn_cpu") is not None and d["fgn_cpu"] >= 0 and not getattr(probe, "fake", False):
        # the runner measured the foreign CPU over its frames span: that is the judged value (see the module docstring)
        rec.update(foreign_cpu_leg=rec["foreign_cpu"], foreign_src_leg=rec["foreign_src"], foreign_cpu=round(d["fgn_cpu"], 5),
                   foreign_src="runner_span", foreign_span_s=d.get("fgn_span_s"))
    if rec["foreign_cpu"] is None and rec["cpu_ms"] and getattr(probe, "last_busy_s", None) is not None:
        # fallback when the process tree could not be accounted: system busy minus the runner's own cpu_ms
        rec["foreign_cpu"] = round(max(0.0, probe.last_busy_s - rec["cpu_ms"] / 1000.0) / max(1e-6, wall), 5)
        rec["foreign_src"] = "runner_cpu_ms"
    return rec
