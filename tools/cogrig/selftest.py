"""Synthetic self-test suite of cogrig (spec section 10).

    python -I tools/cogrig/cogrig.py selftest --quick     300 sessions per row, 20,000 null sessions
    python -I tools/cogrig/cogrig.py selftest --full      2,000 sessions per row, 200,000 null sessions
    ... --only sim,null,exact,e2e,cert     --out report.json

Parts: exact (tests/test_estimator.py), sim (noise models M1-M10 x planted gains, in-process, the real decision
code), null (sign-only any-look crossing), e2e (session -> chunk -> verdict through runners/fake.py, with kill and
resume, reboot, dirty quad, hash mismatch, tampering), cert (synthetic certification, report only).
Single core, pure Python.
"""
import json, math, os, random, shutil, subprocess, sys, tempfile, time

HERE = os.path.dirname(os.path.abspath(__file__))
import estimator as E
import schedule as S

CDC = 0.01
DELTA, PHI = E.delta_of(CDC), E.phi_of(CDC)
GAINS = [0.0, 0.005, 0.01, 0.02, 0.05]
MODELS = [("M1", "normal", 0.0070), ("M2", "student t3, unit variance", 0.0070),
          ("M3", "normal + 0.4%/leg ramp in the quad + 1% over the session", 0.0070),
          ("M4", "normal + random walk across legs, step 0.35%", 0.0070),
          ("M5", "10% of quads at 5x SD", 0.0050),
          ("M6", "4% of legs +5%, reported as foreign CPU (dropped)", 0.0070),
          ("M7", "4% of legs +5%, not reported (unseen)", 0.0070),
          ("M8", "20% of legs +1% (two tiering modes)", 0.0070),
          ("M9", "first leg of each quad +0.3%", 0.0070),
          ("M10", "slot bias AR(0.7) per position + 0.35% white", 0.0070)]
PLAN = E.plan_looks()
NPLANNED = PLAN[-1][0]
NREPL = S.n_replacements(NPLANNED)
DIRTY_LIM = max(E.RULE["dirty_min"], int(math.ceil(E.RULE["dirty_frac"] * NPLANNED)))


class Noise:
    """Per-leg noise in log units for one session of one model."""

    def __init__(self, model, sd, rng):
        self.m, self.sd, self.r = model, sd, rng
        self.k = 0
        self.walk = 0.0
        if model == "M10":
            self.sar = math.sqrt(max(0.0, sd * sd - 0.0035 ** 2))
            self.ar = [rng.gauss(0, self.sar) for _ in range(4)]

    def quad(self):
        """-> ([4 leg noises], dirty)"""
        r, m, sd = self.r, self.m, self.sd
        out, dirty = [], False
        mult = 5.0 if (m == "M5" and r.random() < 0.10) else 1.0
        for pos in range(4):
            if m == "M2":
                c = r.gauss(0, 1) ** 2 + r.gauss(0, 1) ** 2 + r.gauss(0, 1) ** 2
                x = sd * (r.gauss(0, 1) / math.sqrt(c / 3.0)) / math.sqrt(3.0)
            elif m == "M10":
                self.ar[pos] = 0.7 * self.ar[pos] + r.gauss(0, self.sar * math.sqrt(1 - 0.49))
                x = self.ar[pos] + r.gauss(0, 0.0035)
            else:
                x = r.gauss(0, sd * mult)
            if m == "M3":
                x += 0.004 * pos + 0.01 * self.k / (4.0 * NPLANNED)
            elif m == "M4":
                self.walk += r.gauss(0, 0.0035)
                x += self.walk
            elif m in ("M6", "M7"):
                if r.random() < 0.04:
                    x += math.log(1.05)
                    dirty = dirty or m == "M6"
            elif m == "M8":
                if r.random() < 0.20:
                    x += math.log(1.01)
            elif m == "M9" and pos == 0:
                x += 0.003
            out.append(x)
            self.k += 1
        return out, dirty


def quad_y(order, noise, g):
    """Leg log times: A = noise, B = noise - g. y = mean ln A - mean ln B."""
    a = [n for o, n in zip(order, noise) if o == "A"]
    b = [n - g for o, n in zip(order, noise) if o == "B"]
    return 0.5 * (a[0] + a[1]) - 0.5 * (b[0] + b[1])


def sim_fast(model, sd, gain, rng, orders=None):
    """One session through the rule. Returns (outcome, clean blocks used, quads run).
    outcome: keep | slower | below_cdc | unclear | rig_dirty | rig_plan_exhausted."""
    g = -math.log(1.0 - gain)
    nz = Noise(model, sd, rng)
    ys, dirty, pending, quads = [], 0, 0, 0
    look_at = {n: (i, T) for i, (n, T) in enumerate(PLAN)}

    def one():
        nonlocal quads
        order = orders[quads] if orders else ("ABBA" if rng.random() < 0.5 else "BAAB")
        quads += 1
        noise, d = nz.quad()
        return quad_y(order, noise, g), d

    def look():
        n = len(ys)
        if n in look_at:
            i, T = look_at[n]
            v, r, _, _, _ = E.decide(ys, T, DELTA, PHI, 0.0, final=(i == len(PLAN) - 1))
            if v:
                return "keep" if v == "keep" else r if v == "revert" else "unclear"
        return None

    for _ in range(NPLANNED):
        y, d = one()
        if d:
            dirty += 1
            pending += 1
            if dirty > DIRTY_LIM:
                return "rig_dirty", len(ys), quads
            continue
        ys.append(y)
        res = look()
        if res:
            return res, len(ys), quads
    repl = 0
    while pending and repl < NREPL:
        repl += 1
        y, d = one()
        if d:
            dirty += 1
            if dirty > DIRTY_LIM:
                return "rig_dirty", len(ys), quads
            continue
        pending -= 1
        ys.append(y)
        res = look()
        if res:
            return res, len(ys), quads
    return "rig_plan_exhausted", len(ys), quads


def fake_session(sid="SELFTEST/sim/m1"):
    seed, sched = S.build(sid, ["p"], 1, NPLANNED)
    return {"schema": 1, "rule_id": E.RULE["rule_id"], "session": sid, "cell": "sim@NONE", "cert_sha256": "", "mode": "switch",
            "arms": {"A": {"build": "x", "env": {}}, "B": {"build": "x", "env": {}}}, "runner": "", "presets": ["p"],
            "weights": [1.0], "q": 1, "seed": seed, "schedule": sched, "looks": [p[0] for p in PLAN], "T": [p[1] for p in PLAN],
            "cdc": CDC, "delta": DELTA, "phi": PHI, "tau": 0.0, "expect": None, "guard": False, "fixed": None}


def sim_judge(model, sd, gain, rng, session):
    """The same session through the real schedule, next_quad and judge (slow path, for the cross-check)."""
    g = -math.log(1.0 - gain)
    nz = Noise(model, sd, rng)
    lines = []
    while True:
        v = E.judge(session, lines)
        if v["status"] == "final":
            out = v["reason"] if v["verdict"] != "keep" else "keep"
            return ("unclear" if out in ("straddles", "real_below_floor") else out), v["blocks"].get("used", v["blocks"]["clean"]), len(lines)
        nq = S.next_quad(session, E.assemble(session, lines))
        if nq is None:
            return "rig_plan_exhausted", v["blocks"]["clean"], len(lines)
        noise, d = nz.quad()
        legs = [{"pos": i, "arm": o, "rc": 0, "hash": "h", "work": 1, "units": 1,
                 "ms": 1000.0 * math.exp(n - (g if o == "B" else 0.0))} for i, (o, n) in enumerate(zip(nq["order"], noise))]
        ln = {"quad": nq["quad"], "block": nq["block"], "preset": nq["preset"], "order": nq["order"], "legs": legs,
              "dirty": d, "reasons": ["foreign_cpu"] if d else []}
        if "replaces" in nq:
            ln["replaces"] = nq["replaces"]
        lines.append(ln)


# ---------------------------------------------------------------- parts

def part_exact(rep):
    sys.path.insert(0, os.path.join(HERE, "tests"))
    import io, contextlib
    import test_estimator
    buf = io.StringIO()
    with contextlib.redirect_stdout(buf):
        rc = test_estimator.main()
    text = buf.getvalue()
    rep["exact"] = {"pass": rc == 0, "checks": text.count("\nok ") + text.startswith("ok "), "failed": [l for l in text.splitlines() if l.startswith("FAIL")]}
    return rc == 0


def part_crosscheck(rep, seed, n=150):
    """The fast simulator and the real judge path must agree session by session."""
    session = fake_session()
    orders = [q["order"] for q in session["schedule"]]
    bad, total = [], 0
    for model, _, sd in MODELS:
        if model not in ("M1", "M5", "M6", "M7"):
            continue
        for gain in (0.0, 0.01):
            for i in range(n):
                s = "%d|%s|%g|%d" % (seed, model, gain, i)
                a = sim_fast(model, sd, gain, random.Random(s), orders)
                b = sim_judge(model, sd, gain, random.Random(s), session)
                total += 1
                if a[0] != b[0] or a[2] != b[2]:
                    bad.append((model, gain, i, a, b))
    rep["crosscheck"] = {"sessions": total, "mismatches": len(bad), "first": bad[:3], "pass": not bad}
    return not bad


def part_sim(rep, nsess, seed, log):
    rows, fails = [], []
    for model, desc, sd in MODELS:
        keep_at = {}
        for gain in GAINS:
            rng = random.Random("%d|sim|%s|%g" % (seed, model, gain))
            cnt = {}
            blocks = quads = 0
            for _ in range(nsess):
                o, nb, nq = sim_fast(model, sd, gain, rng)
                cnt[o] = cnt.get(o, 0) + 1
                blocks += nb
                quads += nq
            row = {"model": model, "desc": desc, "leg_sd": sd, "gain": gain, "sessions": nsess,
                   "keep": cnt.get("keep", 0) / nsess, "slower": cnt.get("slower", 0) / nsess,
                   "below_cdc": cnt.get("below_cdc", 0) / nsess, "unclear": cnt.get("unclear", 0) / nsess,
                   "infra": (cnt.get("rig_dirty", 0) + cnt.get("rig_plan_exhausted", 0)) / nsess,
                   "mean_blocks": blocks / nsess, "mean_quads": quads / nsess}
            keep_at[gain] = row["keep"]
            crit = []
            if gain == 0.0:
                crit.append(("keep<=5%", row["keep"] <= 0.05))
                crit.append(("keep+slower<=5%", row["keep"] + row["slower"] <= 0.05))
            elif gain == 0.01 and model != "M7":
                crit.append(("keep>=90%", row["keep"] >= 0.90))
            elif gain in (0.02, 0.05):
                crit.append(("keep>=97%", row["keep"] >= 0.97))
            row["criteria"] = [{"name": c, "pass": ok} for c, ok in crit]
            rows.append(row)
            for c, ok in crit:
                if not ok:
                    fails.append("%s gain %g: %s (keep %.4f slower %.4f infra %.4f)" % (model, gain, c, row["keep"], row["slower"], row["infra"]))
            log("  %-4s gain %4.1f%%  keep %6.2f%%  slower %5.2f%%  below_cdc %6.2f%%  unclear %5.2f%%  infra %5.2f%%  blocks %.1f" % (
                model, 100 * gain, 100 * row["keep"], 100 * row["slower"], 100 * row["below_cdc"], 100 * row["unclear"],
                100 * row["infra"], row["mean_blocks"]))
        ok05 = keep_at[0.005] <= 0.50 and keep_at[0.005] < keep_at[0.01]
        if not ok05:
            fails.append("%s gain 0.005: keep %.4f must be <= 50%% and below the 1%% row (%.4f)" % (model, keep_at[0.005], keep_at[0.01]))
    rep["sim"] = {"sessions_per_row": nsess, "cdc": CDC, "delta": DELTA, "phi": PHI, "rows": rows, "fails": fails, "pass": not fails,
                  "false_keep_max": max(r["keep"] for r in rows if r["gain"] == 0.0),
                  "false_keep_mean": sum(r["keep"] for r in rows if r["gain"] == 0.0) / len(MODELS)}
    return not fails


def part_null(rep, nsess, seed, log):
    """Sign-only null: symmetric noise, no stopping. One-sided rate of 'the interval excludes 0 at any look'."""
    rng = random.Random("%d|null" % seed)
    lo = hi = 0
    for _ in range(nsess):
        ys = [rng.gauss(0, 1) for _ in range(NPLANNED)]
        cl = ch = False
        for n, T in PLAN:
            w = E.walsh(ys[:n])
            if w[T] > 0:
                cl = True
            if w[len(w) - 1 - T] < 0:
                ch = True
        lo += cl
        hi += ch
    rate_lo, rate_hi = lo / nsess, hi / nsess
    se = math.sqrt(0.025 * 0.975 / nsess)
    rep["null"] = {"sessions": nsess, "cross_above_0": rate_lo, "cross_below_0": rate_hi, "mc_se": se,
                   "limit": 0.027, "pass": rate_lo <= 0.027 and rate_hi <= 0.027}
    log("  sign-only null, %d sessions: L>0 at any look %.5f, U<0 at any look %.5f (limit 0.027, MC se %.5f)" % (nsess, rate_lo, rate_hi, se))
    return rep["null"]["pass"]


def part_cert(rep, seed, log, nseeds=20):
    """Synthetic certification, report only: the C1 replay on 48 M1 blocks should give a CDC of 1% or less."""
    import certify
    got = []
    for k in range(nseeds):
        rng = random.Random("%d|cert|%d" % (seed, k))
        nz = Noise("M1", 0.0070, rng)
        ys = [quad_y("ABBA" if rng.random() < 0.5 else "BAAB", nz.quad()[0], 0.0) for _ in range(48)]
        st = certify.aa_stats(ys, 0.0, sessions=2000 if k == 0 else 600, seed=k + 1)
        got.append({"cdc": st["cdc"], "s": st["s"], "r1": st["r1"], "sign_p": st["sign_p"], "aa_pass": st["aa"]["pass"]})
    dist = {}
    for g in got:
        dist[str(g["cdc"])] = dist.get(str(g["cdc"]), 0) + 1
    rep["cert_synthetic"] = {"draws": nseeds, "cdc_distribution": dist,
                             "cdc_le_1pct": sum(1 for g in got if g["cdc"] is not None and g["cdc"] <= 0.01) / nseeds,
                             "aa_pass": sum(1 for g in got if g["aa_pass"]) / nseeds, "first": got[0], "report_only": True}
    log("  synthetic certification (report only): CDC over %d draws of 48 M1 blocks: %s; all C1 conditions pass in %d" % (
        nseeds, dist, sum(1 for g in got if g["aa_pass"])))
    return True


# ---------------------------------------------------------------- end to end through the fake runner

def validate(obj, sch, path="$"):
    """A small JSON-schema subset: type, enum, required, properties, items."""
    errs = []
    if "enum" in sch and obj not in sch["enum"]:
        errs.append("%s: %r not in enum" % (path, obj))
    if "type" in sch:
        ts = sch["type"] if isinstance(sch["type"], list) else [sch["type"]]
        ok = any((t == "object" and isinstance(obj, dict)) or (t == "array" and isinstance(obj, list)) or
                 (t == "string" and isinstance(obj, str)) or (t == "boolean" and isinstance(obj, bool)) or
                 (t == "integer" and isinstance(obj, int) and not isinstance(obj, bool)) or
                 (t == "number" and isinstance(obj, (int, float)) and not isinstance(obj, bool)) or
                 (t == "null" and obj is None) for t in ts)
        if not ok:
            errs.append("%s: %r is not %s" % (path, type(obj).__name__, ts))
            return errs
    if isinstance(obj, dict):
        for k in sch.get("required", []):
            if k not in obj:
                errs.append("%s: missing %s" % (path, k))
        for k, sub in sch.get("properties", {}).items():
            if k in obj:
                errs += validate(obj[k], sub, path + "." + k)
    if isinstance(obj, list) and "items" in sch:
        for i, it in enumerate(obj):
            errs += validate(it, sch["items"], "%s[%d]" % (path, i))
    return errs


def schema(name):
    with open(os.path.join(HERE, "schemas", name + ".schema.json"), encoding="utf-8") as fh:
        return json.load(fh)


def part_e2e(rep, seed, log, with_cert=True):
    root = tempfile.mkdtemp(prefix="cogrig_selftest_")
    cells = os.path.join(root, "cells")
    py = [sys.executable, "-I", os.path.join(HERE, "cogrig.py"), "--cells", cells]
    script = os.path.join(root, "probe.json")
    results = []
    env0 = dict(os.environ)

    def probe(events=()):
        with open(script, "w") as fh:
            json.dump({"busy": 0.01, "events": list(events)}, fh)

    def run(args, env=None, **kw):
        e = dict(env0, COGRIG_PROBE="fake:" + script)
        e.update(env or {})
        return subprocess.run(py + args, capture_output=True, text=True, env=e, **kw)

    def cell(name, presets="p", extra=()):
        r = run(["cell", "new", name, "--pc", "FAKE", "--runner", "{python} -I {cogrig}/runners/fake.py {preset}",
                 "--presets", presets, "--clock", "cpu", "--warm-units", "10", "--timed-units", "100", "--min-free-mb", "100",
                 "--retry-wait-s", "0", "--sample-s", "0", *extra])
        assert r.returncode == 0, r.stderr
        return name + "@FAKE"

    def session(cellname, tname, aenv, benv, extra=()):
        t = os.path.join(root, "SELF", tname)
        r = run(["session", "--cell", cellname, "--ticket", t, "--a", "build=fake;env=" + aenv, "--b", "build=fake;env=" + benv, *extra])
        assert r.returncode == 0, r.stderr
        return os.path.join(t, "rig")

    def drive(sdir, env=None):
        r = run(["drive", "--session", sdir, "--local"], env)
        vp = os.path.join(sdir, "verdict.json")
        v = json.load(open(vp)) if os.path.exists(vp) else None
        return r.returncode, v, r

    def rec(name, ok, detail=""):
        results.append({"name": name, "pass": bool(ok), "detail": detail})
        log("  %s e2e %s %s" % ("ok  " if ok else "FAIL", name, detail))

    try:
        probe()
        c = cell("fake")
        sd = "COGRIG_FAKE_SD=0.003,COGRIG_FAKE_SEED=%d" % seed
        # one session per planted gain
        for gain in GAINS:
            sdir = session(c, "g%g" % (gain * 1000), sd, sd + ",COGRIG_FAKE_GAIN=%g" % gain)
            rc, v, r = drive(sdir)
            want = {0.0: lambda v: v["verdict"] == "revert" and rc == 10, 0.02: lambda v: v["verdict"] == "keep" and rc == 0,
                    0.05: lambda v: v["verdict"] == "keep" and rc == 0}.get(gain, lambda v: v["status"] == "final")
            ok = v is not None and want(v)
            errs = validate(v, schema("verdict")) if v else ["no verdict"]
            errs += validate(json.load(open(os.path.join(sdir, "session.json"))), schema("session"))
            for ln in E.read_blocks(os.path.join(sdir, "blocks.jsonl")):
                errs += validate(ln, schema("block"))
            rec("planted %.1f%%" % (100 * gain), ok and not errs,
                "rc %d %s/%s gain %s look %s blocks %s schema errors %d %s" % (
                    rc, v and v["verdict"], v and v["reason"], v and v["gain"], v and v["look"], v and v["blocks"].get("used"), len(errs), errs[:2] or ""))
            if gain == 0.02:
                # the verdict is a pure function of the files: computing it again gives the same content
                r2 = run(["verdict", "--session", sdir, "--out", os.path.join(sdir, "v2.json")])
                v2 = json.load(open(os.path.join(sdir, "v2.json")))
                same = {k: x for k, x in v.items() if k != "when"} == {k: x for k, x in v2.items() if k != "when"}
                rec("verdict recomputed from the files is identical", same and r2.returncode == 0)
                # tampering: an added look
                sp = os.path.join(sdir, "session.json")
                orig = open(sp).read()
                s = json.loads(orig)
                s["looks"] = [6, 7, 9, 12, 16]
                s["T"] = [0, 0, 2, 7, 21]
                json.dump(s, open(sp, "w"), indent=1)
                r3 = run(["verdict", "--session", sdir, "--out", os.path.join(sdir, "v3.json")])
                rec("unplanned look (edited session.json) refused", r3.returncode == 2 and "refused" in r3.stderr, r3.stderr.strip()[:90])
                open(sp, "w").write(orig)
                try:
                    E.check_session(s)
                    rec("check_session refuses looks that are not the rule's", False)
                except E.Refused:
                    rec("check_session refuses looks that are not the rule's", True)
                # a block that is not in the schedule
                bp = os.path.join(sdir, "blocks.jsonl")
                keep = open(bp).read()
                ln = json.loads(keep.splitlines()[0])
                ln["quad"] = 999
                open(bp, "a").write(json.dumps(ln) + "\n")
                r4 = run(["verdict", "--session", sdir, "--out", os.path.join(sdir, "v4.json")])
                rec("block outside the schedule refused", r4.returncode == 2 and "not in the schedule" in r4.stderr)
                open(bp, "w").write(keep)
                # a second session in the same folder
                r5 = run(["session", "--cell", c, "--ticket", os.path.dirname(sdir), "--a", "build=fake", "--b", "build=fake"])
                rec("second session in one folder refused", r5.returncode == 2)
        # kill and resume in mid chunk, with a torn last line
        sdir = session(c, "kill", sd, sd + ",COGRIG_FAKE_GAIN=0.003")
        e = dict(env0, COGRIG_PROBE="fake:" + script, COGRIG_FAKE_SLEEP="0.15")
        p = subprocess.Popen(py + ["chunk", "--session", sdir], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=e)
        bp = os.path.join(sdir, "blocks.jsonl")
        t0 = time.time()
        while time.time() - t0 < 120 and len(E.read_blocks(bp)) < 2 and p.poll() is None:
            time.sleep(0.05)
        p.kill()
        p.wait()
        time.sleep(0.5)
        n_before = len(E.read_blocks(bp))
        with open(bp, "ab") as fh:
            fh.write(b'{"quad": 77, "blo')
        rc, v, r = drive(sdir)
        lines = E.read_blocks(bp)
        logl = [json.loads(l) for l in open(os.path.join(sdir, "chunk_log.jsonl"))]
        torn = any(l.get("torn_bytes", 0) > 0 for l in logl)
        quads = [l["quad"] for l in lines]
        rec("kill and resume in mid chunk", v is not None and v["status"] == "final" and len(set(quads)) == len(quads) and torn
            and 2 <= n_before < len(lines) and len({l["chunk"] for l in lines}) >= 2,
            "lines before kill %d, after %d, torn tail dropped %s, verdict %s" % (n_before, len(lines), torn, v and v["reason"]))
        # a dirty quad that is replaced (fixed 6 blocks so that the replacement must run)
        probe([{"quad": 1, "leg": 2, "foreign_cpu": 0.5}])
        sdir = session(c, "dirty", sd, sd + ",COGRIG_FAKE_GAIN=0.02", ["--fixed", "6"])
        rc, v, r = drive(sdir)
        lines = E.read_blocks(os.path.join(sdir, "blocks.jsonl"))
        rec("dirty quad dropped and replaced", v and v["verdict"] == "keep" and v["blocks"]["quads_dirty"] == 1 and len(lines) == 7
            and lines[1]["dirty"] and lines[-1].get("replaces") == 1 and v["dirty_dropped"][0]["quad"] == 1
            and v["ratio_all_quads"] is not None,
            "lines %d, dirty %s, last replaces %s" % (len(lines), v and v["dirty_dropped"], lines[-1].get("replaces")))
        # simulated reboot inside a quad
        probe([{"quad": 2, "reboot": True}])
        sdir = session(c, "reboot", sd, sd + ",COGRIG_FAKE_GAIN=0.02", ["--fixed", "6"])
        rc, v, r = drive(sdir)
        lines = E.read_blocks(os.path.join(sdir, "blocks.jsonl"))
        logl = [json.loads(l) for l in open(os.path.join(sdir, "chunk_log.jsonl"))]
        primers = sum(1 for l in logl if l["event"] == "primer_leg")
        rec("simulated reboot: quad dirty, primer run again", v and v["status"] == "final" and lines[2]["dirty"]
            and "boot_changed" in lines[2]["reasons"] and primers == 4 and lines[2]["boot_id"] != lines[1]["boot_id"],
            "reasons %s, primer legs %d, verdict %s" % (lines[2]["reasons"], primers, v and v["reason"]))
        # too many dirty quads
        probe([{"quad": q, "leg": 0, "foreign_cpu": 0.5} for q in range(0, 8)])
        sdir = session(c, "toodirty", sd, sd, ["--fixed", "6"])
        rc, v, r = drive(sdir)
        rec("too many dirty quads -> infra rig_dirty", rc == 30 and v["reason"] == "rig_dirty" and v["infra"], "rc %d" % rc)
        probe()
        # nondeterministic arm
        sdir = session(c, "nondet", sd, sd + ",COGRIG_FAKE_NONDET=1")
        rc, v, r = drive(sdir)
        rec("hash mismatch inside one arm -> nondeterministic", rc == 30 and v["reason"] == "nondeterministic" and v["infra"]
            and len(E.read_blocks(os.path.join(sdir, "blocks.jsonl"))) == 1, "rc %d" % rc)
        # exactness
        sdir = session(c, "exact", sd, sd + ",COGRIG_FAKE_HASH=0ther,COGRIG_FAKE_GAIN=0.05", ["--expect", "identical"])
        rc, v, r = drive(sdir)
        rec("expect identical, B differs -> revert exactness", rc == 10 and v["reason"] == "exactness", "rc %d" % rc)
        # a failing leg makes its quad dirty
        sdir = session(c, "legfail", sd, sd + ",COGRIG_FAKE_GAIN=0.02,COGRIG_FAKE_FAIL=q003_", ["--fixed", "6"])
        rc, v, r = drive(sdir)
        lines = E.read_blocks(os.path.join(sdir, "blocks.jsonl"))
        rec("failing leg -> dirty quad, replaced", v and v["status"] == "final" and lines[3]["dirty"] and v["blocks"]["quads_dirty"] == 1,
            "reasons %s" % lines[3]["reasons"][:1])
        # session.json edited after the first leg
        sdir = session(c, "edit", sd, sd)
        run(["chunk", "--session", sdir, "--budget-s", "1"])
        sp = os.path.join(sdir, "session.json")
        s = json.load(open(sp))
        s["cdc"] = 0.05
        json.dump(s, open(sp, "w"))
        r6 = run(["chunk", "--session", sdir])
        r7 = run(["verdict", "--session", sdir])
        rec("session.json edited after the first leg refused", r6.returncode == 3 and r7.returncode == 2)
        # two presets with weights, q = 2, guard
        c2 = cell("fake2", "pa,pb", ["--q", "2"])
        sdir = session(c2, "multi", sd, sd + ",COGRIG_FAKE_GAIN=0.03", ["--guard"])
        rc, v, r = drive(sdir)
        lines = E.read_blocks(os.path.join(sdir, "blocks.jsonl"))
        rec("two presets, q=2", rc == 0 and v["blocks"]["used"] == 6 and len(lines) == 24 and len(v["per_preset"]) == 2
            and abs(v["gain"] - 0.03) < 0.004, "gain %s per-preset %s" % (v and v["gain"], [round(p["theta"], 4) for p in v["per_preset"]]))
        # tsv input
        tsv = os.path.join(root, "old.tsv")
        rng = random.Random(seed)
        with open(tsv, "w") as fh:
            for b in range(12):
                for arm in "ABBA":
                    fh.write("%d %s %.3f\n" % (b, arm, 1000 * (0.97 if arm == "B" else 1.0) * math.exp(rng.gauss(0, 0.003))))
        r8 = run(["verdict", "--tsv", tsv, "--out", os.path.join(root, "tsv_verdict.json")])
        tv = json.load(open(os.path.join(root, "tsv_verdict.json")))
        rec("tsv input", r8.returncode == 0 and tv["verdict"] == "keep" and tv["provisional"] and abs(tv["gain"] - 0.03) < 0.004, "gain %s" % tv["gain"])
        # over-long cell rejected
        r9 = run(["cell", "new", "long", "--pc", "FAKE", "--runner", "x", "--presets", "p", "--clock", "cpu", "--warm-units", "1",
                  "--timed-units", "1", "--min-free-mb", "1", "--leg-s", "200"])
        rec("over-long cell rejected at cell new", r9.returncode == 3, r9.stderr.strip()[:80])
        # certification steps through the fake runner
        if with_cert:
            c3 = cell("fakecert")
            envs = "COGRIG_FAKE_SD=0.003,COGRIG_FAKE_SEED=%d,COGRIG_FAKE_PLANT_MS_PER_ITER=0.001" % seed
            base = ["certify", "--cell", c3, "--local", "--build", "fake", "--env", envs, "--stamp", "st"]
            rp = run(base + ["--step", "pilot"])
            ra = run(base + ["--step", "aa"])
            rn = run(base + ["--step", "null"])
            cj = json.load(open(os.path.join(cells, c3 + ".json")))
            iters = int(round(1000.0 * (math.exp(E.delta_of(cj["cdc"])) - 1) / 0.001))
            rl = run(base + ["--step", "plant", "--plant-iters", str(iters)])
            rf = run(base + ["--step", "finish"])
            cj = json.load(open(os.path.join(cells, c3 + ".json")))
            errs = validate(cj, schema("cell"))
            rec("certification steps (pilot, aa, null, plant, finish) on the fake cell",
                [rp.returncode, ra.returncode, rn.returncode, rl.returncode, rf.returncode] == [0] * 5
                and cj["status"] == "certified" and not errs,
                "rcs %s status %s cdc %s s %.5f plant %s notes %s schema errors %s" % (
                    [rp.returncode, ra.returncode, rn.returncode, rl.returncode, rf.returncode], cj["status"], cj["cdc"], cj["s"] or 0,
                    [(p["dose"], p["verdict"], round(p["theta"], 5), round(p["truth"], 5)) for p in cj["plant"]],
                    cj.get("plant_notes"), errs[:2]) + "".join(" | " + (x.stdout + x.stderr).strip()[-200:] for x in (rp, ra, rn, rl, rf) if x.returncode))
            # a session on the certified cell is no longer provisional
            sdir = session(c3, "certified", sd, sd + ",COGRIG_FAKE_GAIN=0.02")
            rc, v, r = drive(sdir)
            rec("verdict on a certified cell is not provisional", v and v["provisional"] is False and v["certificate"]["status"] == "certified"
                and v["verdict"] == "keep", "cdc %s" % (v and v["certificate"]["cdc"]))
    except Exception as ex:      # a broken scenario is a failed self-test, not a crash
        import traceback
        rec("e2e crashed", False, traceback.format_exc()[-600:])
    finally:
        shutil.rmtree(root, ignore_errors=True)
    rep["e2e"] = {"results": results, "pass": all(r["pass"] for r in results)}
    return rep["e2e"]["pass"]


def main(a):
    full = a.full and not a.quick
    nsess = 2000 if full else 300
    nnull = 200000 if full else 20000
    only = set((a.only or "exact,cross,sim,null,e2e,cert").split(","))
    rep = {"mode": "full" if full else "quick", "seed": a.seed, "rule_id": E.RULE["rule_id"], "started": time.strftime("%Y-%m-%dT%H:%M:%S")}
    t0 = time.time()

    def log(s):
        print(s)
        sys.stdout.flush()
    ok = True
    if "exact" in only:
        r = part_exact(rep)
        log("exact levels, brute force and golden vectors: %s (%d checks)" % ("pass" if r else "FAIL", rep["exact"]["checks"]))
        ok &= r
    if "cross" in only or "sim" in only:
        r = part_crosscheck(rep, a.seed, 150 if full else 40)
        log("fast simulator vs the real judge path: %d sessions, %d mismatches" % (rep["crosscheck"]["sessions"], rep["crosscheck"]["mismatches"]))
        ok &= r
    if "sim" in only:
        log("simulation, %d sessions per row, CDC 1%%:" % nsess)
        r = part_sim(rep, nsess, a.seed, log)
        log("simulation: %s %s" % ("pass" if r else "FAIL", rep["sim"]["fails"]))
        ok &= r
    if "null" in only:
        ok &= part_null(rep, nnull, a.seed, log)
    if "cert" in only:
        part_cert(rep, a.seed, log, 20 if full else 6)
    if "e2e" in only:
        log("end to end through runners/fake.py:")
        ok &= part_e2e(rep, a.seed, log)
    rep["seconds"] = round(time.time() - t0, 1)
    rep["pass"] = bool(ok)
    if a.out:
        with open(a.out, "w", encoding="utf-8") as fh:
            json.dump(rep, fh, indent=1)
    log("cogrig selftest %s: %s in %.0f s" % (rep["mode"], "PASS" if ok else "FAIL", rep["seconds"]))
    return 0 if ok else 1
