"""Synthetic self-test suite of cogrig (spec section 10, extended by the two skeptic reviews of 2026-12-04).

    python -I tools/cogrig/cogrig.py selftest --quick     300 sessions per row, 20,000 null sessions
    python -I tools/cogrig/cogrig.py selftest --full      2,000 sessions per row, 200,000 null sessions
    ... --only exact,cross,sim,null,tau,cert,unit,e2e     --out report.json

Parts:
  exact  tests/test_estimator.py: exact levels, brute force, the exact worst-case any-look error, golden vectors
  cross  the fast simulator against the real judge path, session by session
  sim    noise models x planted gains through the real decision code: M1-M10 (the builder's) and the skeptic's
         models D* P* F* O* A* H* as permanent rows, with the rig's default quad primer; P*n = the same without it
  null   sign-only any-look crossing: iid noise (limit 2.7%) and noise growing over the session (the worst case)
  tau    build mode: a zero-gain try with a build-layout offset, tau estimated from 6 builds (upper 80% bound)
  cert   synthetic certification: C1 pass rate of a perfect rig, the heavy-tail gate, the true detection at the
         certified CDC, the plant check
  unit   pure checks of the audit helpers (pull verification, atomic verdict, job numbering, infra reasons, ...)
  e2e    session -> chunk -> verdict through runners/fake.py, with kill and resume, reboot, dirty quad, hash
         mismatch, tampering, wrong host, stale build, lost lines, lock, canary reference, priority
Single core, pure Python.
"""
import json, math, os, random, shutil, subprocess, sys, tempfile, time

HERE = os.path.dirname(os.path.abspath(__file__))
import audit
import estimator as E
import schedule as S

CDC = 0.01
DELTA, PHI = E.delta_of(CDC), E.phi_of(CDC)
GAINS = [0.0, 0.005, 0.01, 0.02, 0.05]
# (id, description, leg SD, quad primer, class). class: "hard" = every pass criterion applies; "m7" = the 1% row is
# report only (the builder's unseen bursts); "collapse" = a known collapse of detection: only the gain-0 limits and
# the flag criteria apply, the detection columns are reported.
MODELS = [
    ("M1", "normal", 0.0070, True, "hard"),
    ("M2", "student t3, unit variance", 0.0070, True, "hard"),
    ("M3", "normal + 0.4%/leg ramp in the quad + 1% over the session", 0.0070, True, "hard"),
    ("M4", "normal + random walk across legs, step 0.35%", 0.0070, True, "hard"),
    ("M5", "10% of quads at 5x SD", 0.0050, True, "hard"),
    ("M6", "4% of legs +5%, reported as foreign CPU (dropped)", 0.0070, True, "hard"),
    ("M7", "4% of legs +5%, not reported (unseen)", 0.0070, True, "m7"),
    ("M8", "20% of legs +1% (two tiering modes)", 0.0070, True, "hard"),
    ("M9", "first leg of each quad +0.3%", 0.0070, True, "hard"),
    ("M10", "slot bias AR(0.7) per position + 0.35% white", 0.0070, True, "hard"),
    ("D1", "linear drift +10% over the run", 0.0070, True, "hard"),
    ("D2", "linear drift +50% over the run", 0.0070, True, "hard"),
    ("D3", "warm-up curve +20% decaying (8 legs)", 0.0070, True, "hard"),
    ("D4", "sine drift 5%, period 23 legs, random phase", 0.0070, True, "hard"),
    ("P1", "first leg after the pause +1%", 0.0070, True, "hard"),
    ("P2", "first leg after the pause +3%, second +0.9%", 0.0070, True, "hard"),
    ("P3", "first leg after the pause +3%, leg SD 0.1%", 0.0010, True, "hard"),
    ("P1n", "P1 without the quad primer", 0.0070, False, "collapse"),
    ("P2n", "P2 without the quad primer", 0.0070, False, "collapse"),
    ("P3n", "P3 without the quad primer", 0.0010, False, "collapse"),
    ("F1", "bimodal: whole quad +15% in 30% of quads", 0.0070, True, "hard"),
    ("F2", "bimodal: each leg +8% with p 0.25", 0.0070, True, "collapse"),
    ("F3", "bimodal: leg mode +8%, share 25%, runs of 6 legs", 0.0070, True, "collapse"),
    ("F4", "bimodal: leg mode +2%, share 50%, runs of 3 legs", 0.0070, True, "collapse"),
    ("O1", "1 in 10 quads: one leg +30%", 0.0070, True, "collapse"),
    ("O2", "1 in 10 quads at 20x SD", 0.0070, True, "collapse"),
    ("A1", "AR(1) rho +0.9 across legs", 0.0070, True, "hard"),
    ("A2", "AR(1) rho -0.8 across legs", 0.0070, True, "hard"),
    ("A3", "AR(1) rho +0.99 SD 3% + white", 0.0070, True, "hard"),
    ("A4", "period-4 pattern locked to the quad, 0.5%", 0.0070, True, "collapse"),
    ("H1", "noise SD grows 0.2% to 2% over the run", 0.0070, True, "hard"),
    ("H2", "noise SD shrinks 2% to 0.2% over the run", 0.0070, True, "collapse"),
]
# In a collapse model a session that does not end "keep" at a true 1% gain must carry this flag at least this often,
# and M1 (clean noise) must carry any flag at most FLAG_CLEAN_MAX of the time. Rows without an entry here (P2, F4,
# H2) are NOT detectable inside one session: the certification replay has to absorb them (README).
FLAG_WANT = {"P1n": ("first_leg_slow", 0.50), "P2n": ("first_leg_slow", 0.90), "P3n": ("first_leg_slow", 0.90),
             "F2": ("leg_outliers", 0.45), "F3": ("leg_outliers", 0.80), "O1": ("leg_outliers", 0.60),
             "O2": ("leg_outliers", 0.70), "A4": ("quad_pattern", 0.65)}
FLAG_CLEAN_MAX = 0.07
PLAN = E.plan_looks()
NPLANNED = PLAN[-1][0]
NREPL = S.n_replacements(NPLANNED)
DIRTY_LIM = max(E.RULE["dirty_min"], int(math.ceil(E.RULE["dirty_frac"] * NPLANNED)))
WORST = 1843.0 / 65536.0          # exact worst-case one-sided any-look error (tests/test_estimator.py proves the count)


def fk_limit(nsess):
    """Limit for a measured false-keep (or false-slower) rate: the exact worst case plus 3 Monte Carlo SE."""
    return WORST + 3.0 * math.sqrt(WORST * (1 - WORST) / nsess)


class Noise:
    """Per-leg noise in log units for one session of one model. The physical leg stream has 5 legs per quad with
    the quad primer (the first one is the discarded primer leg) and 4 without."""

    def __init__(self, model, sd, rng, primer=True):
        self.m, self.sd, self.r, self.primer = model, sd, rng, primer
        self.k = 0                      # physical leg index in the session
        self.P = 5 if primer else 4
        self.total = self.P * NPLANNED - 1.0
        self.walk = 0.0
        self.ar = None
        self.state = None
        if model == "M10":
            self.sar = math.sqrt(max(0.0, sd * sd - 0.0035 ** 2))
            self.slot = [rng.gauss(0, self.sar) for _ in range(4)]
        if model in ("A1", "A2", "A3"):
            self.rho = {"A1": 0.9, "A2": -0.8, "A3": 0.99}[model]
            self.ar = rng.gauss(0, 1)
        if model in ("F3", "F4"):
            self.share, self.run, self.amp = (0.25, 6.0, 0.08) if model == "F3" else (0.5, 3.0, 0.02)
            self.state = rng.random() < self.share
        if model == "D4":
            self.phase = rng.random()

    def quad(self):
        """-> ([noise of the 4 measured legs], dirty)"""
        r, m, sd = self.r, self.m, self.sd
        out, dirty = [], False
        mult = 1.0
        if m == "M5" and r.random() < 0.10:
            mult = 5.0
        if m == "O2" and r.random() < 0.10:
            mult = 20.0
        quad_add = 0.15 if (m == "F1" and r.random() < 0.3) else 0.0
        o1 = r.randrange(4) if (m == "O1" and r.random() < 0.10) else -1
        for pp in range(self.P):
            pos = pp - (1 if self.primer else 0)          # -1 = the primer leg
            t = min(1.0, self.k / self.total)
            if m == "M2":
                c = r.gauss(0, 1) ** 2 + r.gauss(0, 1) ** 2 + r.gauss(0, 1) ** 2
                x = sd * (r.gauss(0, 1) / math.sqrt(c / 3.0)) / math.sqrt(3.0)
            elif m == "M10":
                if pos >= 0:
                    self.slot[pos] = 0.7 * self.slot[pos] + r.gauss(0, self.sar * math.sqrt(1 - 0.49))
                    x = self.slot[pos] + r.gauss(0, 0.0035)
                else:
                    x = r.gauss(0, sd)
            elif m in ("A1", "A2", "A3"):
                if self.k:
                    self.ar = self.rho * self.ar + math.sqrt(1 - self.rho ** 2) * r.gauss(0, 1)
                x = (0.03 * self.ar + r.gauss(0, sd)) if m == "A3" else sd * self.ar
            elif m == "H1":
                x = r.gauss(0, 1) * (0.002 + 0.018 * t)
            elif m == "H2":
                x = r.gauss(0, 1) * (0.02 - 0.018 * t)
            else:
                x = r.gauss(0, sd * mult)
            if m == "M3":
                x += 0.004 * max(pos, 0) + 0.01 * self.k / (self.P * NPLANNED)
            elif m == "M4":
                self.walk += r.gauss(0, 0.0035)
                x += self.walk
            elif m in ("M6", "M7"):
                if r.random() < 0.04:
                    x += math.log(1.05)
                    dirty = dirty or (m == "M6" and pos >= 0)
            elif m == "M8":
                if r.random() < 0.20:
                    x += math.log(1.01)
            elif m == "M9" and pp == 0:
                x += 0.003
            elif m == "D1":
                x += 0.10 * t
            elif m == "D2":
                x += 0.50 * t
            elif m == "D3":
                x += 0.20 * math.exp(-self.k / 8.0)
            elif m == "D4":
                x += 0.05 * math.sin(2 * math.pi * (self.k / 23.0 + self.phase))
            elif m in ("P1", "P1n") and pp == 0:
                x += 0.01
            elif m in ("P2", "P2n") and pp < 2:
                x += 0.03 if pp == 0 else 0.009
            elif m in ("P3", "P3n") and pp == 0:
                x += 0.03
            elif m == "F2":
                if r.random() < 0.25:
                    x += 0.08
            elif m in ("F3", "F4"):
                if self.state:
                    x += self.amp
                off = 1.0 / self.run
                on = off * self.share / (1 - self.share)
                u = r.random()
                self.state = (u >= off) if self.state else (u < on)
            elif m == "O1" and pos == o1:
                x += 0.30
            elif m == "A4" and pos >= 0:
                x += 0.005 * (1, -1, -1, 1)[pos]
            x += quad_add
            if pos >= 0:
                out.append(x)
            self.k += 1
        return out, dirty


def quad_y(order, noise, g):
    """Leg log times: A = noise, B = noise - g. y = mean ln A - mean ln B."""
    a = [n for o, n in zip(order, noise) if o == "A"]
    b = [n - g for o, n in zip(order, noise) if o == "B"]
    return 0.5 * (a[0] + a[1]) - 0.5 * (b[0] + b[1])


def sim_fast(model, sd, gain, rng, orders=None, primer=True, want_flags=False):
    """One session through the rule. Returns (outcome, clean blocks used, quads run, noise flags).
    outcome: keep | slower | below_cdc | unclear | rig_dirty | rig_plan_exhausted."""
    g = -math.log(1.0 - gain)
    nz = Noise(model, sd, rng, primer)
    ys, legs, dirty, pending, quads = [], [], 0, 0, 0
    look_at = {n: (i, T) for i, (n, T) in enumerate(PLAN)}

    def one():
        nonlocal quads
        order = orders[quads] if orders else ("ABBA" if rng.random() < 0.5 else "BAAB")
        quads += 1
        noise, d = nz.quad()
        if want_flags:
            # the cross-check path: the same numbers the judge sees (leg ms as written to a block line, the block
            # value through E.quad_value), so a diagnostic flag at its threshold cannot differ by float rounding
            ms = [1000.0 * math.exp(x - (g if c == "B" else 0.0)) for c, x in zip(order, noise)]
            return order, ms, E.quad_value(order, ms), d
        return order, noise, quad_y(order, noise, g), d

    def look():
        n = len(ys)
        if n in look_at:
            i, T = look_at[n]
            v, r, th, _, _ = E.decide(ys, T, DELTA, PHI, 0.0, final=(i == len(PLAN) - 1))
            if v:
                fl = ()
                if want_flags:
                    fl = tuple(E.noise_diag(legs, th, DELTA)["flags"])
                return ("keep" if v == "keep" else r if v == "revert" else "unclear"), fl
        return None

    for _ in range(NPLANNED):
        order, noise, y, d = one()
        if d:
            dirty += 1
            pending += 1
            if dirty > DIRTY_LIM:
                return "rig_dirty", len(ys), quads, ()
            continue
        ys.append(y)
        legs.append((order, noise))
        res = look()
        if res:
            return res[0], len(ys), quads, res[1]
    repl = 0
    while pending and repl < NREPL:
        repl += 1
        order, noise, y, d = one()
        if d:
            dirty += 1
            if dirty > DIRTY_LIM:
                return "rig_dirty", len(ys), quads, ()
            continue
        pending -= 1
        ys.append(y)
        legs.append((order, noise))
        res = look()
        if res:
            return res[0], len(ys), quads, res[1]
    return "rig_plan_exhausted", len(ys), quads, ()


SIM_SHA = "5e1f" * 16
SIM_RIG = {"host": "SIM", "probe": "fake", "rig_sha": "sim", "python": audit.python_version(), "priority": None,
           "dotnet_env": {}, "build_sha": {"A": "a" * 64, "B": "a" * 64}}


def fake_session(sid="SELFTEST/sim/m1"):
    seed, sched = S.build(sid, ["p"], 1, NPLANNED)
    return {"schema": 1, "rule_id": E.RULE["rule_id"], "session": sid, "cell": "sim@SIM", "cert_sha256": "", "mode": "switch",
            "arms": {"A": {"build": "x", "exe_sha256": "a" * 64, "env": {}}, "B": {"build": "x", "exe_sha256": "a" * 64, "env": {}}},
            "runner": "", "presets": ["p"], "recipe": {},
            "weights": [1.0], "q": 1, "seed": seed, "schedule": sched, "looks": [p[0] for p in PLAN], "T": [p[1] for p in PLAN],
            "cdc": CDC, "delta": DELTA, "phi": PHI, "tau": 0.0, "expect": None, "guard": False, "fixed": None}


def sim_line(nq, noise, g, dirty=False):
    legs = [{"pos": i, "arm": o, "rc": 0, "hash": "h", "work": 1, "units": 1,
             "ms": 1000.0 * math.exp(n - (g if o == "B" else 0.0))} for i, (o, n) in enumerate(zip(nq["order"], noise))]
    ln = {"quad": nq["quad"], "block": nq["block"], "preset": nq["preset"], "order": nq["order"], "legs": legs,
          "session_sha256": SIM_SHA, "rig": SIM_RIG, "dirty": dirty, "reasons": ["foreign_cpu"] if dirty else []}
    if "replaces" in nq:
        ln["replaces"] = nq["replaces"]
    return ln


def sim_judge(model, sd, gain, rng, session, primer=True):
    """The same session through the real schedule, next_quad and judge (slow path, for the cross-check)."""
    g = -math.log(1.0 - gain)
    nz = Noise(model, sd, rng, primer)
    lines = []
    while True:
        v = E.judge(session, lines, session_sha=SIM_SHA)
        if v["status"] == "final":
            out = v["reason"] if v["verdict"] != "keep" else "keep"
            return (("unclear" if out in ("straddles", "real_below_floor") else out), v["blocks"].get("used", v["blocks"]["clean"]),
                    len(lines), tuple((v.get("noise") or {}).get("flags") or ()))
        nq = S.next_quad(session, E.assemble(session, lines))
        if nq is None:
            return "rig_plan_exhausted", v["blocks"]["clean"], len(lines), ()
        noise, d = nz.quad()
        lines.append(sim_line(nq, noise, g, d))


# ---------------------------------------------------------------- parts

def part_exact(rep):
    sys.path.insert(0, os.path.join(HERE, "tests"))
    import io, contextlib
    import test_estimator
    buf = io.StringIO()
    with contextlib.redirect_stdout(buf):
        rc = test_estimator.main()
    text = buf.getvalue()
    rep["exact"] = {"pass": rc == 0, "checks": text.count("\nok ") + text.startswith("ok "), "failed": [l for l in text.splitlines() if l.startswith("FAIL")],
                    "info": [l for l in text.splitlines() if l.startswith("info")]}
    return rc == 0


def part_crosscheck(rep, seed, n=150):
    """The fast simulator and the real judge path must agree session by session (outcome, quads, noise flags)."""
    session = fake_session()
    orders = [q["order"] for q in session["schedule"]]
    bad, total = [], 0
    for model, _, sd, primer, _ in MODELS:
        if model not in ("M1", "M5", "M6", "M7", "P2n", "F2"):
            continue
        for gain in (0.0, 0.01):
            for i in range(n):
                s = "%d|%s|%g|%d" % (seed, model, gain, i)
                a = sim_fast(model, sd, gain, random.Random(s), orders, primer, want_flags=True)
                b = sim_judge(model, sd, gain, random.Random(s), session, primer)
                total += 1
                if a[0] != b[0] or a[2] != b[2] or (a[0] not in ("rig_dirty", "rig_plan_exhausted") and a[3] != b[3]):
                    bad.append((model, gain, i, a, b))
    rep["crosscheck"] = {"sessions": total, "mismatches": len(bad), "first": bad[:3], "pass": not bad}
    return not bad


def part_sim(rep, nsess, seed, log):
    rows, fails = [], []
    lim = fk_limit(nsess)
    for model, desc, sd, primer, klass in MODELS:
        keep_at = {}
        for gain in GAINS:
            rng = random.Random("%d|sim|%s|%g" % (seed, model, gain))
            cnt, flagged, nonkeep, nonkeep_flag = {}, 0, 0, {}
            blocks = quads = 0
            for _ in range(nsess):
                o, nb, nq, fl = sim_fast(model, sd, gain, rng, None, primer, want_flags=True)
                cnt[o] = cnt.get(o, 0) + 1
                blocks += nb
                quads += nq
                flagged += bool(fl)
                if o != "keep":
                    nonkeep += 1
                    for f in fl:
                        nonkeep_flag[f] = nonkeep_flag.get(f, 0) + 1
            row = {"model": model, "desc": desc, "leg_sd": sd, "quad_primer": primer, "class": klass, "gain": gain, "sessions": nsess,
                   "keep": cnt.get("keep", 0) / nsess, "slower": cnt.get("slower", 0) / nsess,
                   "below_cdc": cnt.get("below_cdc", 0) / nsess, "unclear": cnt.get("unclear", 0) / nsess,
                   "infra": (cnt.get("rig_dirty", 0) + cnt.get("rig_plan_exhausted", 0)) / nsess,
                   "mean_blocks": blocks / nsess, "mean_quads": quads / nsess, "flagged": flagged / nsess,
                   "nonkeep": nonkeep / nsess,
                   "nonkeep_flag": {f: (c / nonkeep if nonkeep else None) for f, c in sorted(nonkeep_flag.items())}}
            keep_at[gain] = row["keep"]
            crit = []
            if gain == 0.0:
                crit.append(("false keep <= %.2f%%" % (100 * lim), row["keep"] <= lim))
                crit.append(("false slower <= %.2f%%" % (100 * lim), row["slower"] <= lim))
                if model == "M1":
                    crit.append(("clean noise flagged <= %.0f%%" % (100 * FLAG_CLEAN_MAX), row["flagged"] <= FLAG_CLEAN_MAX))
            elif gain == 0.01:
                if klass == "hard":
                    crit.append(("keep>=90%", row["keep"] >= 0.90))
                if model == "M1":
                    crit.append(("clean noise flagged <= %.0f%%" % (100 * FLAG_CLEAN_MAX), row["flagged"] <= FLAG_CLEAN_MAX))
                if model in FLAG_WANT:
                    f, want = FLAG_WANT[model]
                    got = row["nonkeep_flag"].get(f) or 0.0
                    crit.append(("non-keep sessions flagged %s >= %.0f%%" % (f, 100 * want), nonkeep == 0 or got >= want))
            elif gain in (0.02, 0.05) and klass in ("hard", "m7"):
                crit.append(("keep>=97%", row["keep"] >= 0.97))
            row["criteria"] = [{"name": c, "pass": ok} for c, ok in crit]
            rows.append(row)
            for c, ok in crit:
                if not ok:
                    fails.append("%s gain %g: %s (keep %.4f slower %.4f infra %.4f flagged %.4f %s)" % (
                        model, gain, c, row["keep"], row["slower"], row["infra"], row["flagged"], row["nonkeep_flag"]))
            log("  %-4s gain %4.1f%%  keep %6.2f%%  slower %5.2f%%  below_cdc %6.2f%%  unclear %5.2f%%  infra %5.2f%%  blocks %4.1f  flagged %5.1f%%" % (
                model, 100 * gain, 100 * row["keep"], 100 * row["slower"], 100 * row["below_cdc"], 100 * row["unclear"],
                100 * row["infra"], row["mean_blocks"], 100 * row["flagged"]))
        if klass in ("hard", "m7"):
            ok05 = keep_at[0.005] <= 0.50 and keep_at[0.005] < keep_at[0.01]
            if not ok05:
                fails.append("%s gain 0.005: keep %.4f must be <= 50%% and below the 1%% row (%.4f)" % (model, keep_at[0.005], keep_at[0.01]))
    z = [r for r in rows if r["gain"] == 0.0]
    rep["sim"] = {"sessions_per_row": nsess, "cdc": CDC, "delta": DELTA, "phi": PHI, "rows": rows, "fails": fails, "pass": not fails,
                  "false_keep_limit": lim, "false_keep_max": max(r["keep"] for r in z), "false_keep_max_model": max(z, key=lambda r: r["keep"])["model"],
                  "false_keep_mean": sum(r["keep"] for r in z) / len(z), "false_slower_max": max(r["slower"] for r in z)}
    return not fails


def part_null(rep, nsess, seed, log):
    """Sign-only null, no stopping: one-sided rate of 'the interval excludes 0 at any look'.
    iid: symmetric noise of one size (expected 2.40%; limit 2.7% is for iid noise ONLY).
    growing: the block values grow in size over the session, the exact worst case 1843/65536 = 2.812%."""
    out, ok = {}, True
    for name in ("iid", "growing"):
        rng = random.Random("%d|null|%s" % (seed, name))
        lo = hi = 0
        for _ in range(nsess):
            if name == "iid":
                ys = [rng.gauss(0, 1) for _ in range(NPLANNED)]
            else:
                ys = [(i + 1 + 0.5 * rng.random()) * (1 if rng.random() < 0.5 else -1) for i in range(NPLANNED)]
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
        limit = 0.027 if name == "iid" else fk_limit(nsess)
        se = math.sqrt(0.025 * 0.975 / nsess)
        out[name] = {"sessions": nsess, "cross_above_0": rate_lo, "cross_below_0": rate_hi, "mc_se": se, "limit": limit,
                     "pass": rate_lo <= limit and rate_hi <= limit}
        ok &= out[name]["pass"]
        log("  sign-only null (%s), %d sessions: L>0 at any look %.5f, U<0 at any look %.5f (limit %.4f, MC se %.5f)" % (
            name, nsess, rate_lo, rate_hi, limit, se))
    out["exact_worst_case"] = WORST
    out["pass"] = ok
    rep["null"] = out
    return ok


def part_tau(rep, nsess, seed, log):
    """Build mode. A zero-gain try has a build-layout offset b ~ N(0, tau0). tau is estimated from 6 dead-code builds
    of 12 blocks each (block SD 0.7%) through estimator.tau_estimates, and the rule runs with the upper 80% bound
    (what the rig uses), with the point estimate and with tau 0 (both report only)."""
    s = 0.007
    rows, fails = [], []
    lim = fk_limit(nsess)
    T12 = E.fixed_T(12)
    for tau0 in (0.0, 0.002, 0.004, 0.007):
        rng = random.Random("%d|tau|%g" % (seed, tau0))
        cnt = {k: {"keep": 0, "slower": 0} for k in ("upper", "point", "zero")}
        pw = {k: {0.01: 0, 0.02: 0} for k in ("upper", "point")}
        zero_pt = 0
        tu_sum = 0.0
        for _ in range(nsess):
            builds = []
            for _b in range(6):
                off = rng.gauss(0, tau0)
                ys = [off + rng.gauss(0, s) for _ in range(12)]
                builds.append({"theta": E.interval(ys, T12)[0], "s": E.mad_sd(ys), "n": 12})
            tp, tu = E.tau_estimates(builds)
            zero_pt += tp == 0.0
            tu_sum += tu
            off = rng.gauss(0, tau0)
            base = [rng.gauss(0, s) for _ in range(NPLANNED)]
            for name, tau in (("upper", tu), ("point", tp), ("zero", 0.0)):
                r = E.sequential([off + y for y in base], DELTA, PHI, tau)
                if r["verdict"] == "keep":
                    cnt[name]["keep"] += 1
                elif r["reason"] == "slower":
                    cnt[name]["slower"] += 1
            for gain in (0.01, 0.02):
                g = -math.log(1 - gain)
                for name, tau in (("upper", tu), ("point", tp)):
                    if E.sequential([off + g + y for y in base], DELTA, PHI, tau)["verdict"] == "keep":
                        pw[name][gain] += 1
        row = {"tau_true": tau0, "sessions": nsess, "tau_point_zero": zero_pt / nsess, "tau_upper_mean": tu_sum / nsess,
               "false_keep": {k: v["keep"] / nsess for k, v in cnt.items()},
               "false_slower": {k: v["slower"] / nsess for k, v in cnt.items()},
               "keep_at_1pct": {k: v[0.01] / nsess for k, v in pw.items()}, "keep_at_2pct": {k: v[0.02] / nsess for k, v in pw.items()}}
        ok = row["false_keep"]["upper"] <= lim and row["false_slower"]["upper"] <= lim
        row["pass"] = ok
        rows.append(row)
        if not ok:
            fails.append("tau %.1f%%: with the upper bound false keep %.4f / slower %.4f (limit %.4f)" % (
                100 * tau0, row["false_keep"]["upper"], row["false_slower"]["upper"], lim))
        log("  tau %.1f%%: zero-gain try keep/slower  upper80 %.2f/%.2f%%  point %.2f/%.2f%%  tau=0 %.2f/%.2f%%   real 1%% kept: upper %.1f%% point %.1f%%; real 2%%: upper %.1f%% point %.1f%%; point estimate 0 in %.1f%%" % (
            100 * tau0, 100 * row["false_keep"]["upper"], 100 * row["false_slower"]["upper"], 100 * row["false_keep"]["point"],
            100 * row["false_slower"]["point"], 100 * row["false_keep"]["zero"], 100 * row["false_slower"]["zero"],
            100 * row["keep_at_1pct"]["upper"], 100 * row["keep_at_1pct"]["point"], 100 * row["keep_at_2pct"]["upper"],
            100 * row["keep_at_2pct"]["point"], 100 * row["tau_point_zero"]))
    rep["tau"] = {"rows": rows, "limit": lim, "fails": fails, "pass": not fails, "block_sd": s}
    return not fails


def aa_blocks(model, sd, rng, n=48):
    nz = Noise(model, sd, rng, True)
    return [quad_y("ABBA" if rng.random() < 0.5 else "BAAB", nz.quad()[0], 0.0) for _ in range(n)]


def part_cert(rep, seed, log, full):
    """Synthetic certification. For each noise model: draws of 48 A/A blocks through certify.aa_stats; the truth
    (keep rate of a true gain of exactly the certified CDC, rule run at that CDC) comes from fresh sessions."""
    import certify
    draws = 40 if full else 8
    truth_n = 1500 if full else 300
    out, ok = {}, True
    for model, sd in (("M1", 0.0070), ("M2", 0.0070), ("O1", 0.0070), ("F4", 0.0070), ("P1", 0.0070)):
        truth = {}

        def true_keep(cdc):
            if cdc not in truth:
                rng = random.Random("%d|truth|%s|%g" % (seed, model, cdc))
                d, ph = E.delta_of(cdc), E.phi_of(cdc)
                k = 0
                for _ in range(truth_n):
                    nz = Noise(model, sd, rng, True)
                    ys = [quad_y("ABBA" if rng.random() < 0.5 else "BAAB", nz.quad()[0], d) for _ in range(NPLANNED)]
                    k += E.sequential(ys, d, ph)["verdict"] == "keep"
                truth[cdc] = k / truth_n
            return truth[cdc]
        got = []
        for k in range(draws):
            rng = random.Random("%d|cert|%s|%d" % (seed, model, k))
            st = certify.aa_stats(aa_blocks(model, sd, rng), 0.0, sessions=400, seed=k + 1)
            f = st["aa"]["flags"]
            got.append({"cdc": st["cdc"], "pass": st["aa"]["pass"], "tail_ok": f["tail_ok"], "mean_ok": f["mean_ok"],
                        "sign_ok": f["sign_p_ok"], "segments_ok": f["segments_ok"],
                        "true_keep": true_keep(st["cdc"]) if st["cdc"] is not None else None})
        issued = [g for g in got if g["pass"]]
        dist = {}
        for g in issued:
            dist[str(g["cdc"])] = dist.get(str(g["cdc"]), 0) + 1
        r = {"draws": draws, "issued": len(issued), "refused_tail": sum(1 for g in got if not g["tail_ok"]),
             "refused_other": sum(1 for g in got if g["tail_ok"] and not g["pass"]), "cdc_issued": dist,
             "issued_true_keep_min": min([g["true_keep"] for g in issued] or [None], default=None),
             "issued_below_90": sum(1 for g in issued if g["true_keep"] < 0.90),
             "issued_below_85": sum(1 for g in issued if g["true_keep"] < 0.85),
             "issued_below_80": sum(1 for g in issued if g["true_keep"] < 0.80), "truth": {str(k): v for k, v in sorted(truth.items())}}
        out[model] = r
        log("  cert %-3s: %d draws, %d certificates %s; refused by the heavy-tail gate %d, by another C1 check %d; "
            "issued with true keep at the CDC < 90%%: %d, < 80%%: %d (lowest %s)" % (
                model, draws, len(issued), dist, r["refused_tail"], r["refused_other"], r["issued_below_90"], r["issued_below_80"],
                "-" if r["issued_true_keep_min"] is None else "%.1f%%" % (100 * r["issued_true_keep_min"])))
    # criteria: a perfect rig (M1) certifies at least 85% of the time; no clean-ish cell (M1, M2, P1, F4) gets a
    # certificate whose true keep rate at the CDC is under 85%, and at most 15% of them are under 90% (one grid step
    # low); an outlier rig (O1) never gets a certificate that overstates detection below 80%.
    crit = [("M1 certifies in >= 85% of draws", out["M1"]["issued"] >= 0.85 * draws)]
    for m in ("M1", "M2", "P1", "F4"):
        crit.append(("%s certificates with true keep < 85%%: none" % m, out[m]["issued_below_85"] == 0))
        crit.append(("%s certificates with true keep < 90%%: at most 15%%" % m,
                     out[m]["issued_below_90"] <= 0.15 * max(1, out[m]["issued"]) + (0 if full else 1)))
    crit.append(("O1 certificates with true keep < 80%: none", out["O1"]["issued_below_80"] == 0))
    # plant check (C4) on a perfect rig: block SD 0.7% = 0.7 delta
    trials = 300 if full else 60
    s = 0.007
    rngp = random.Random("%d|plant" % seed)
    passed = {"certified_s": 0, "session_mad": 0}
    T16 = E.fixed_T(16)
    for _ in range(trials):
        rows = []
        for dose, fixed in [(1.0, None)] * 4 + [(2.0, None), (0.5, 16)]:
            g = dose * DELTA
            ys = [g + rngp.gauss(0, s) for _ in range(NPLANNED)]
            if fixed:
                v, rr, th, _, _ = E.decide(ys, T16, DELTA, PHI, final=True)
                res = {"verdict": v, "look": 0, "theta": th, "n": 16}
            else:
                q = E.sequential(ys, DELTA, PHI)
                res = {"verdict": q["verdict"], "look": q["look"], "theta": q["theta"], "n": q["n"]}
            rows.append(dict(res, dose=dose, truth=g, s=E.mad_sd(ys[:res["n"]])))
        passed["certified_s"] += certify.plant_check(rows, DELTA, s)[0]
        passed["session_mad"] += certify.plant_check(rows, DELTA, None)[0]
    pr = {k: v / trials for k, v in passed.items()}
    out["plant_perfect_rig"] = dict(pr, trials=trials)
    log("  plant check on a perfect rig (block SD 0.7 delta), %d trials: pass %.1f%% with the certified s (used), %.1f%% with the session MAD (old)" % (
        trials, 100 * pr["certified_s"], 100 * pr["session_mad"]))
    crit.append(("plant check passes a perfect rig >= 90%", pr["certified_s"] >= 0.90))
    out["criteria"] = [{"name": c, "pass": bool(p)} for c, p in crit]
    out["pass"] = all(p for _, p in crit)
    for c, p in crit:
        log("  %s cert %s" % ("ok  " if p else "FAIL", c))
    rep["cert_synthetic"] = out
    return out["pass"]


# ---------------------------------------------------------------- end to end through the fake runner

def validate(obj, sch, path="$"):
    """A small JSON-schema subset: type, enum, required, properties, items."""
    errs = []
    if not isinstance(sch, dict):
        return errs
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


def part_unit(rep, log):
    """Pure checks of the audit helpers and of the driver's decisions (no process is started, except one real leg
    on Windows for the CPU-accounting fallback and the explicit priority)."""
    import certify, drive
    results = []

    def rec(name, ok, detail=""):
        results.append({"name": name, "pass": bool(ok), "detail": str(detail)})
        log("  %s unit %s %s" % ("ok  " if ok else "FAIL", name, detail))

    root = tempfile.mkdtemp(prefix="cogrig_unit_")
    try:
        # read_blocks: a bad line that is not the last one is an error, a torn tail is not
        p = os.path.join(root, "b.jsonl")
        open(p, "w").write('{"quad":0}\n{"quad":1}\n{"quad":2}\n')
        good = len(E.read_blocks(p)) == 3
        open(p, "w").write('{"quad":0}\n{"quad":1}\n{"qua')
        torn = len(E.read_blocks(p)) == 2
        open(p, "w").write('{"quad":0}\n{"qu\n{"quad":2}\n')
        try:
            E.read_blocks(p)
            mid = False
        except E.Refused:
            mid = True
        rec("read_blocks raises on a bad line that is not the last", good and torn and mid)
        # verified pull
        src = os.path.join(root, "pc")
        os.makedirs(os.path.join(src, "legs", "q000_0A"))
        for name, text in (("session.json", '{"a":1}'), ("session.sha256", "x\n"), ("chunk_log.jsonl", '{"e":1}\n'),
                           ("blocks.jsonl", '{"quad":0}\n{"quad":1}\n{"quad":2}\n'), ("legs/q000_0A/leg.log", "cmd\n")):
            open(os.path.join(src, name), "w", newline="\n").write(text)
        man = audit.pack(src)

        def pulled(mut=None):
            dst = os.path.join(root, "pull")
            shutil.rmtree(dst, ignore_errors=True)
            shutil.copytree(src, dst)
            if mut:
                mut(dst)
            return dst
        okfull = audit.verify_pack(pulled(), man) == 5 and man["blocks.jsonl"]["lines"] == 3

        def refused(mut):
            try:
                audit.verify_pack(pulled(mut), man)
                return False
            except audit.PullError:
                return True
        cut_line = refused(lambda d: open(os.path.join(d, "blocks.jsonl"), "w", newline="\n").write('{"quad":0}\n{"quad":1}\n'))
        cut_mid = refused(lambda d: open(os.path.join(d, "blocks.jsonl"), "w", newline="\n").write('{"quad":0}\n{"quad":1}\n{"qu'))
        flipped = refused(lambda d: open(os.path.join(d, "blocks.jsonl"), "w", newline="\n").write('{"quad":0}\n{"quad":9}\n{"quad":2}\n'))
        missing = refused(lambda d: os.remove(os.path.join(d, "chunk_log.jsonl")))
        nolog = refused(lambda d: os.remove(os.path.join(d, "legs", "q000_0A", "leg.log")))
        rec("truncated pull refused (line cut, cut inside a line, changed byte, missing file)",
            okfull and cut_line and cut_mid and flipped and missing and nolog,
            "%s" % [okfull, cut_line, cut_mid, flipped, missing, nolog])
        # adopt_pull: the PC's file must extend the local one
        loc = os.path.join(root, "loc")
        os.makedirs(loc)
        shutil.copy(os.path.join(src, "session.json"), loc)
        n = drive.adopt_pull(pulled(), loc, man)
        took = n == 3 and os.path.exists(os.path.join(loc, "legs", "q000_0A", "leg.log")) and os.path.exists(os.path.join(loc, "chunk_log.jsonl"))
        open(os.path.join(loc, "blocks.jsonl"), "w", newline="\n").write('{"quad":0}\n{"quad":1}\n{"quad":2}\n{"quad":3}\n')
        try:
            drive.adopt_pull(pulled(), loc, man)
            shrink = False
        except audit.PullError:
            shrink = True
        rec("pull-back takes the whole session folder and refuses a file that would lose local lines", took and shrink)
        # atomic verdict: a crash inside the write leaves the old file whole and no partial file
        vp = os.path.join(root, "verdict.json")
        audit.save_json_atomic(vp, {"verdict": "old", "pad": "x" * 5000})
        real_dump = json.dump

        def torn_dump(obj, fh, **kw):
            fh.write('{"verdict": "ne')
            fh.flush()
            raise KeyboardInterrupt("killed inside the write")
        json.dump = torn_dump
        try:
            audit.save_json_atomic(vp, {"verdict": "new"})
            crashed = False
        except KeyboardInterrupt:
            crashed = True
        finally:
            json.dump = real_dump
        left = [f for f in os.listdir(root) if f.startswith("verdict.json")]
        rec("torn verdict impossible: a crash inside the write leaves the old verdict whole",
            crashed and json.load(open(vp))["verdict"] == "old" and left == ["verdict.json"], "files %s" % left)
        # job numbering and the single-instance lock
        rec("drive continues the job numbering and waits for a running chunk",
            drive.next_job_number([("cog_ab_c000", True), ("cog_ab_c001", False)]) == (2, "cog_ab_c001")
            and drive.next_job_number([]) == (0, None) and drive.next_job_number([("cog_ab_c004", True)]) == (5, None))
        l1, l2 = audit.ChunkLock(root, 1000.0), audit.ChunkLock(root, 1000.0)
        a1 = l1.acquire()
        a2 = l2.acquire()                      # same pid: treated as stale (a restarted chunk in one process)
        l2.release()
        json.dump({"pid": os.getppid(), "boot": 1000.0}, open(os.path.join(root, "chunk.lock"), "w"))
        l3 = audit.ChunkLock(root, 1000.0)
        held = l3.acquire()                    # the parent process is alive: held
        json.dump({"pid": os.getppid(), "boot": 5.0}, open(os.path.join(root, "chunk.lock"), "w"))
        l4 = audit.ChunkLock(root, 1000.0)
        reboot = l4.acquire()                  # another boot: stale
        l4.release()
        json.dump({"pid": 2 ** 22 + 12345, "boot": 1000.0}, open(os.path.join(root, "chunk.lock"), "w"))
        l5 = audit.ChunkLock(root, 1000.0)
        dead = l5.acquire()                    # the pid is gone: stale
        l5.release()
        rec("chunk lock: held by a live pid, stale when the pid is gone or the PC rebooted",
            a1 is None and a2 is None and held is not None and reboot is None and dead is None, "held: %s" % held)
        # infra reasons name the cause
        rec("infra reasons name the cause", drive.infra_reason(["not_idle", "not_idle_budget", "not_idle"]) == "rig_not_idle"
            and drive.infra_reason(["primer_failed"] * 3) == "rig_primer_failed" and drive.infra_reason(["not_idle", "budget", "x"]) == "rig_chunk_fail")
        # warm-up check
        h_ok = {"median": 0.001, "sd": 0.001, "max": 0.002, "legs": 32, "head_units": 10}
        h_bad = dict(h_ok, median=0.02)
        w = certify.warm_verdict
        rec("warm-up check: head leak over half the CDC fails; without head_ms only below_cdc passes; keep/slower fail",
            w(h_ok, "unclear", "straddles", 0.01)[0] and not w(h_bad, "revert", "below_cdc", 0.01)[0]
            and not w(None, "unclear", "straddles", 0.01)[0] and w(None, "revert", "below_cdc", 0.01)[0]
            and not w(h_ok, "keep", "keep", 0.01)[0] and not w(h_ok, "revert", "slower", 0.01)[0])
        hl = certify.head_leak([{"legs": [{"rc": 0, "ms": 1030.0, "head_ms": 130.0}]}], {"timed_units": 100})
        rec("head leak = (head - rest rate x head units) / ms", hl and abs(hl["median"] - 30.0 / 1030.0) < 1e-9, hl and hl["median"])
        # loosened limits are never certified
        base = {"idle": dict(E.RULE["idle"]), "aa": {"pass": True}, "warm_check": {"pass": True}, "null_switch": {"pass": True},
                "plant_pass": True, "recipe": {"mode": "switch"}}
        loose = dict(base, idle=dict(E.RULE["idle"], busy_max=0.6))
        rec("a cell with loosened idle limits is never certified",
            certify.decide_status(base) == "certified" and certify.decide_status(loose) == "none" and certify.loosened(loose))
        # tau: the upper 80% bound
        rows = [{"theta": t, "s": 0.007, "n": 12} for t in (0.004, -0.003, 0.001, 0.005, -0.002, 0.0)]
        tp, tu = E.tau_estimates(rows)
        se2 = 0.007 ** 2 / (0.955 * 12)
        ss = sum(r["theta"] ** 2 for r in rows)
        rec("tau upper 80% bound = sqrt(sum(theta^2)/3.0701 - mean(se^2)) and is above the point estimate",
            abs(tu - math.sqrt(max(0.0, ss / 3.0701 - se2))) < 1e-12 and abs(tp - math.sqrt(max(0.0, ss / 6 - se2))) < 1e-12 and tu > tp,
            "point %.5f upper %.5f" % (tp, tu))
        # heavy-tail gate and the C1 thresholds
        rng = random.Random(5)
        clean = [rng.gauss(0, 0.007) for _ in range(48)]
        heavy = list(clean)
        for i in (3, 17, 30, 41):
            heavy[i] = 0.08 * (1 if i % 2 else -1)
        a = certify.aa_stats(clean, 0.0, sessions=200)
        b = certify.aa_stats(heavy, 0.0, sessions=200)
        rec("heavy-tail gate: clean A/A blocks pass it, outlier blocks are refused",
            a["aa"]["flags"]["tail_ok"] and not b["aa"]["flags"]["tail_ok"] and not b["aa"]["pass"],
            "tail ratio clean %.2f heavy %.2f" % (a["aa"]["tail_ratio"], b["aa"]["tail_ratio"]))
        # noise diagnostics
        rngd = random.Random(11)

        def quads(n, first=0.0, pat=0.0, out=()):
            q = []
            for i in range(n):
                o = "ABBA" if rngd.random() < 0.5 else "BAAB"
                x = [rngd.gauss(0, 0.003) for _ in range(4)]
                x[0] += first
                for k in range(4):
                    x[k] += pat * (1, -1, -1, 1)[k]
                if i in out:
                    x[2] += 0.2
                q.append((o, [1000 * math.exp(v) for v in x]))
            return q
        f0 = E.noise_diag(quads(16), 0.0, DELTA)["flags"]
        f1 = E.noise_diag(quads(16, first=0.03), 0.0, DELTA)["flags"]
        f2 = E.noise_diag(quads(16, pat=0.01), 0.0, DELTA)["flags"]
        f3 = E.noise_diag(quads(16, out=(2, 9)), 0.0, DELTA)["flags"]
        rec("noise diagnostics: clean = no flag; slow first leg, quad pattern and outlier legs are named",
            f0 == [] and "first_leg_slow" in f1 and "quad_pattern" in f2 and "leg_outliers" in f3, "%s %s %s %s" % (f0, f1, f2, f3))
        # identity: hash=none is no evidence
        lines = [{"preset": "p", "legs": [{"arm": a_, "rc": 0, "hash": "none", "work": 0, "units": 1} for a_ in "ABBA"]}]
        nd, ah, bh, same, ev = E.identity(lines)
        rec("hash=none gives no evidence of identity", same is None and ev is False and nd is None)
        # build hash covers exe, dll and runtimeconfig json; changes with the content
        bd = os.path.join(root, "build")
        os.makedirs(bd)
        open(os.path.join(bd, "a.exe"), "w").write("1")
        open(os.path.join(bd, "a.runtimeconfig.json"), "w").write("{}")
        open(os.path.join(bd, "notes.txt"), "w").write("x")
        h1 = audit.build_sha(bd)
        open(os.path.join(bd, "notes.txt"), "w").write("y")
        h2 = audit.build_sha(bd)
        open(os.path.join(bd, "a.runtimeconfig.json"), "w").write('{"x":1}')
        h3 = audit.build_sha(bd)
        rec("build hash: exe/dll/json of the folder, None when the path is not on this PC",
            h1 == h2 and h3 != h1 and audit.build_sha(os.path.join(root, "nope")) is None)
        # ---- fix round 3 (2026-12-04): lease mode, SSH retry, the watcher's answer, no verdict without the chunk log
        ld = os.path.join(root, "lease")
        os.makedirs(ld)
        open(os.path.join(ld, "lease.py"), "w").write("import sys\nsys.exit(0 if sys.argv[3] in ('tokT', 'tokS') else 1)\n")
        json.dump({"pcs": {"FAKEPC": {"leases": [{"mode": "timed", "token": "tokT"}]}, "OTHER": {"leases": [{"mode": "shared", "token": "tokS"}]}}},
                  open(os.path.join(ld, "leases.json"), "w"))

        def lease_ok(pc, tok):
            try:
                drive.check_lease(pc, tok, os.path.join(ld, "lease.py"))
                return True, ""
            except SystemExit as e:
                return False, str(e)
        l1, l2, l3 = lease_ok("FAKEPC", "tokT"), lease_ok("OTHER", "tokS"), lease_ok("FAKEPC", "nope")
        rec("check_lease: a timed lease passes, a shared lease and an unknown token are refused",
            l1[0] and not l2[0] and "'timed'" in l2[1] and not l3[0] and "not held" in l3[1], "%s | %s" % (l2[1][-60:], l3[1][-50:]))

        def seq(rcs):
            it = iter(rcs)
            calls, slept = [], []
            out = drive.retry_ssh(lambda: (calls.append(1), (next(it), "o", "e"))[1], tries=4, wait_s=1.0, sleep=slept.append)
            return out[0], len(calls), slept
        r1, r2, r3, r4 = seq([255, 124, 0]), seq([1]), seq([255] * 9), seq([0])
        rec("retry_ssh: transient SSH failures (rc 255, 124) are retried with a growing pause, other results are not",
            r1 == (0, 3, [1.0, 2.0]) and r2 == (1, 1, []) and r3 == (255, 4, [1.0, 2.0, 3.0]) and r4 == (0, 1, []), "%s %s %s" % (r1, r2, r3))
        pw = drive.parse_watch
        rec("the watcher's answer: rc and boot id, RUN and noise give no rc",
            pw("COGRIG-JOB 11\nCOGRIG-BOOT 1337\n") == (11, "1337") and pw("COGRIG-JOB RUN\nCOGRIG-BOOT 5") == (None, "5")
            and pw("") == (None, None) and pw("banner\nCOGRIG-JOB 0 \n") == (0, None) and "nojob.rc" in drive.watch_script("nojob", 30))
        vd = os.path.join(root, "nolog")
        os.makedirs(vd)
        json.dump({"cell": "x@Y", "session": "s"}, open(os.path.join(vd, "session.json"), "w"))
        open(os.path.join(vd, "blocks.jsonl"), "w").write('{"quad":0}\n')
        try:
            drive.write_verdict(vd, root)
            nolog = "no error"
        except E.Refused as e:
            nolog = str(e)
        rec("no verdict when blocks.jsonl has lines and chunk_log.jsonl is missing", "chunk_log.jsonl is missing" in nolog, nolog[:90])
        A = {"build": "b1", "env": {"K": "1"}}
        rcp = {"mode": "switch", "runner": "r", "presets": ["p"], "weights": [1.0], "q": 1, "warm_units": 600, "timed_units": 1200,
               "clock": "wall", "profile": "ship", "priority": "normal", "affinity": None, "quad_primer": True}
        old = {"session": "c/cert/aa_s", "cell": "c@P", "rule_id": E.RULE["rule_id"], "arms": {"A": dict(A, exe_sha256="x"), "B": dict(A, exe_sha256="x")},
               "fixed": 48, "expect": "identical", "mode": "switch", "recipe": dict(rcp, expected_leg_s=50.0)}
        ss = certify.same_session
        rec("certify adopts only the session it would make itself (id, cell, arms, plan, timed window)",
            ss(old, "c/cert/aa_s", "c@P", A, A, "identical", 48, rcp) == []
            and ss(old, "c/cert/aa_t", "c@P", A, A, "identical", 48, rcp)
            and ss(old, "c/cert/aa_s", "c@P", A, dict(A, env={"K": "2"}), "identical", 48, rcp)
            and ss(old, "c/cert/aa_s", "c@P", A, dict(A, build="b2"), "identical", 48, rcp)
            and ss(old, "c/cert/aa_s", "c@P", A, A, "identical", 16, rcp)
            and ss(old, "c/cert/aa_s", "c@P", A, A, "identical", 48, dict(rcp, warm_units=100)))
        # the x86 runner's framelog reading: 6 columns (plant off) and 7 (planted run)
        import importlib.util
        spec = importlib.util.spec_from_file_location("cogrig_x86_runner", os.path.join(HERE, "runners", "x86.py"))
        xr = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(xr)
        tb = xr.load_presets(None, "fleet")
        rec("fleet preset table: sc98 and aoe, every path under the fleet data folder, no dev-PC path",
            set(tb) == {"sc98", "aoe"} and all(x.lower().startswith("c:" + chr(92) + "brokennes" + chr(92) + "x86" + chr(92) + "data" + chr(92))
                                               for k in tb for x in [tb[k]["state"]] + tb[k]["args"][5::2])
            and tb["sc98"]["state"].endswith("st_sbingame2.bin") and tb["aoe"]["state"].endswith("st_a23.bin"), sorted(tb))
        # ---- rule cogrig-hl3: foreign CPU over the runner's frames span; exactness needs legs of both arms
        smp = [(float(t), 1.0 * t + (2.0 if t >= 4 else 0.5 * t), 0.9 * t) for t in range(0, 21)]     # 2 s of foreign work in the first 4 s
        fg, sp = xr.frames_span(smp, 20.0, 10.0)                 # span [9.7, 19.7]: busy 1.0/s, own 0.9/s
        fg2, sp2 = xr.frames_span(smp, 20.0, 18.0)               # span [1.7, 19.7]: takes in most of the early burst
        fg3, sp3 = xr.frames_span(smp, 20.0, 18.0, 4.0)          # the load was seen finished at 4.0: span [4.0, 19.7], burst outside
        rec("x86 runner: foreign CPU over the frames span, never before the state load finished (the load's own kernel work is outside it)",
            abs(fg - 0.1) < 1e-9 and abs(sp - 10.0) < 1e-9 and fg2 > 0.15 and abs(fg3 - 0.1) < 1e-9 and abs(sp3 - 15.7) < 1e-9
            and xr.frames_span(smp[:2], 20.0, 10.0) == (None, None)
            and xr.frames_span(smp, 20.0, 25.0) == (None, None), "span %.3f %.1f s; with the load phase %.3f; after load %.3f %.1f s" % (fg, sp, fg2, fg3, sp3))

        def idl(legs):
            return E.identity([{"preset": "p", "legs": [{"rc": 0, "arm": a, "hash": h, "work": 1, "units": 1} for a, h in legs]}])
        i1, i2, i3, i4 = idl([("A", "x")]), idl([("A", "x"), ("B", "x")]), idl([("A", "x"), ("B", "y")]), idl([("A", "x"), ("A", "y")])
        rec("exactness: a quad cut after one arm's leg is no evidence of a difference; two arms that differ are",
            i1[3] is None and i1[4] and i2[3] is True and i3[3] is False and i4[0] is not None, "%s %s %s" % (i1[3], i2[3], i3[3]))
        # one real leg on Windows: explicit NORMAL priority even under a below-normal parent, and the fallback CPU
        # accounting (system busy minus the runner's cpu_ms) when the job object is not available
        if audit.WIN:
            import idle, legrun
            sess = {"session": "unit", "arms": {"A": {"build": "x", "env": {}}}, "runner": "{python} -I {cogrig}/runners/fake.py {preset}"}
            pr = idle.RealProbe(dict(E.RULE["idle"]))
            before = audit.set_priority("normal")
            import ctypes
            k32 = ctypes.WinDLL("kernel32")
            k32.GetCurrentProcess.restype = ctypes.c_void_p
            k32.SetPriorityClass.argtypes = [ctypes.c_void_p, ctypes.c_ulong]
            k32.SetPriorityClass(k32.GetCurrentProcess(), 0x4000)          # below normal, as a scheduled task starts
            low = audit.priority_class()
            try:
                leg = legrun.run_leg(sess, "A", "p", os.path.join(root, "leg1"), 60, pr, 0, 0, {"timed_units": 100, "priority": "normal"})
                os.environ["COGRIG_TEST_NO_JOB"] = "1"
                leg2 = legrun.run_leg(sess, "A", "p", os.path.join(root, "leg2"), 60, pr, 0, 1, {"timed_units": 100})
            finally:
                os.environ.pop("COGRIG_TEST_NO_JOB", None)
                audit.set_priority("normal")
            rec("a leg gets NORMAL_PRIORITY_CLASS explicitly, also under a below-normal parent",
                low == "below_normal" and leg["rc"] == 0 and leg["priority"] == "normal" and leg2["priority"] == "normal",
                "parent %s leg %s" % (low, leg["priority"]))
            fr = os.path.join(root, "fgn_runner.py")
            open(fr, "w").write("print('COGRIG v1 key=p ms=10.0 clock=wall units=1 hash=h work=1 fgn_cpu=0.0123 fgn_span_s=27.5')" + chr(10))
            sess3 = dict(sess, runner="{python} -I %s" % fr.replace(chr(92), "/"))
            leg3 = legrun.run_leg(sess3, "A", "p", os.path.join(root, "leg3"), 60, pr, 0, 2, {"timed_units": 100})
            rec("a runner that reports fgn_cpu: its frames-span value is the leg's foreign CPU, the whole-leg value is kept beside it",
                leg3["rc"] == 0 and leg3["foreign_cpu"] == 0.0123 and leg3["foreign_src"] == "runner_span" and leg3["foreign_span_s"] == 27.5
                and "foreign_cpu_leg" in leg3 and leg3["foreign_src_leg"] == "job_object", "%s %s" % (leg3.get("foreign_cpu"), leg3.get("error")))
            rec("CPU accounting: job object normally; fallback system busy minus the runner's cpu_ms without it",
                leg["foreign_src"] == "job_object" and leg["tree_cpu_s"] is not None and leg2["rc"] == 0
                and leg2["tree_cpu_s"] is None and leg2["foreign_src"] == "runner_cpu_ms" and isinstance(leg2["foreign_cpu"], float),
                "job %s fallback %s" % (leg["foreign_src"], leg2["foreign_src"]))
    except Exception:
        import traceback
        rec("unit crashed", False, traceback.format_exc()[-700:])
    finally:
        shutil.rmtree(root, ignore_errors=True)
    rep["unit"] = {"results": results, "pass": all(r["pass"] for r in results)}
    return rep["unit"]["pass"]


def part_e2e(rep, seed, log, with_cert=True):
    root = tempfile.mkdtemp(prefix="cogrig_selftest_")
    cells = os.path.join(root, "cells")
    py = [sys.executable, "-I", os.path.join(HERE, "cogrig.py"), "--cells", cells]
    script = os.path.join(root, "probe.json")
    results = []
    env0 = {k: v for k, v in os.environ.items() if not k.startswith("COGRIG_")}
    build = os.path.join(root, "build_a.bin")
    build2 = os.path.join(root, "build_b.bin")
    open(build, "w").write("build a")
    open(build2, "w").write("build b")

    def probe(events=(), **kw):
        with open(script, "w") as fh:
            json.dump(dict({"busy": 0.01, "events": list(events)}, **kw), fh)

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

    def session(cellname, tname, aenv, benv, extra=(), b=None):
        t = os.path.join(root, "SELF", tname)
        r = run(["session", "--cell", cellname, "--ticket", t, "--a", "build=%s;env=%s" % (build, aenv),
                 "--b", "build=%s;env=%s" % (b or build, benv), *extra])
        assert r.returncode == 0, r.stderr
        return os.path.join(t, "rig")

    def drive(sdir, env=None):
        r = run(["drive", "--session", sdir, "--local"], env)
        vp = os.path.join(sdir, "verdict.json")
        v = json.load(open(vp)) if os.path.exists(vp) else None
        return r.returncode, v, r

    def chunk(sdir, extra=(), env=None):
        return run(["chunk", "--session", sdir, *extra], env)

    def verdict(sdir, name="vx.json"):
        r = run(["verdict", "--session", sdir, "--out", os.path.join(sdir, name)])
        return r

    def blocks(sdir):
        return E.read_blocks(os.path.join(sdir, "blocks.jsonl"))

    def rewrite(sdir, fn):
        bp = os.path.join(sdir, "blocks.jsonl")
        lines = blocks(sdir)
        keep = open(bp, "rb").read()
        with open(bp, "w", newline="\n") as fh:
            for i, ln in enumerate(lines):
                fn(i, ln)
                fh.write(json.dumps(ln) + "\n")
        return keep

    def clog(sdir):
        return [json.loads(l) for l in open(os.path.join(sdir, "chunk_log.jsonl"))]

    def rec(name, ok, detail=""):
        results.append({"name": name, "pass": bool(ok), "detail": str(detail)})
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
            for ln in blocks(sdir):
                errs += validate(ln, schema("block"))
            rec("planted %.1f%%" % (100 * gain), ok and not errs,
                "rc %d %s/%s gain %s look %s blocks %s schema errors %d %s %s" % (
                    rc, v and v["verdict"], v and v["reason"], v and v["gain"], v and v["look"], v and v["blocks"].get("used"), len(errs), errs[:2] or "",
                    "" if v else (r.stdout + r.stderr)[-300:]))
            if gain == 0.02:
                lines = blocks(sdir)
                sj = json.load(open(os.path.join(sdir, "session.json")))
                au = v["audit"]
                # the verdict is complete: who measured what, with which code, at which priority
                complete = (v["host"] == "FAKE" and v["arms"]["A"]["exe_sha256"] == audit.sha256_file(build)
                            and v["arms"]["A"]["registered_sha256"] == v["arms"]["A"]["exe_sha256"]
                            and v["arms"]["B"]["env"].get("COGRIG_FAKE_GAIN") == "0.02" and v["runner"] == sj["runner"]
                            and au["blocks_sha256"] == audit.sha256_file(os.path.join(sdir, "blocks.jsonl"))
                            and len(au["block_values"]) == v["blocks"]["used"] and au["rig_sha_chunk"] == audit.rig_sha()
                            and au["judge"]["rig_sha"] == audit.rig_sha() and au["python_chunk"] == [audit.python_version()]
                            and au["judge"]["python"] == audit.python_version() and isinstance(au["dotnet_env"], dict)
                            and au["probe"] == "fake" and au["quad_starts"]["started"] == len(lines)
                            and au["quad_starts"]["started_not_recorded"] == [] and v["session_sha256"] == audit.sha256_file(os.path.join(sdir, "session.json"))
                            and (not audit.WIN or (au["priority_chunk"] == ["normal"] and au["priority_legs"] == ["normal"])))
                rec("verdict carries host, arms (build, hash, env), runner, blocks sha256, rig version, Python, priority, runtime variables",
                    complete, "host %s priority chunk %s legs %s" % (v["host"], au["priority_chunk"], au["priority_legs"]))
                rec("every block line carries the measured host and the build hashes; every quad has a discarded primer leg",
                    all(l["rig"]["host"] == "FAKE" and l["rig"]["build_sha"]["A"] == audit.sha256_file(build) and l["primer"]
                        and l["primer"]["arm"] == l["order"][0] and l["primer"]["rc"] == 0 for l in lines)
                    and all(e.get("host") == "FAKE" for e in clog(sdir) if e["event"] == "start"))
                # the verdict is a pure function of the files: computing it again gives the same content
                r2 = verdict(sdir, "v2.json")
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
                r3 = verdict(sdir, "v3.json")
                rec("unplanned look (edited session.json) refused", r3.returncode == 2 and "refused" in r3.stderr, r3.stderr.strip()[:90])
                open(sp, "w").write(orig)
                try:
                    E.check_session(s)
                    rec("check_session refuses looks that are not the rule's", False)
                except E.Refused:
                    rec("check_session refuses looks that are not the rule's", True)
                # a block that is not in the schedule
                bp = os.path.join(sdir, "blocks.jsonl")
                keep = open(bp, "rb").read()
                ln = json.loads(keep.splitlines()[0])
                ln["quad"] = 999
                open(bp, "ab").write((json.dumps(ln) + "\n").encode())
                r4 = verdict(sdir, "v4.json")
                rec("block outside the schedule refused", r4.returncode == 2 and "not in the schedule" in r4.stderr)
                open(bp, "wb").write(keep)
                # host: every line from another PC; one line from another PC; no host at all
                keep = rewrite(sdir, lambda i, ln: ln["rig"].update(host="OTHERPC"))
                r_a = verdict(sdir)
                open(bp, "wb").write(keep)
                rewrite(sdir, lambda i, ln: ln["rig"].update(host="OTHERPC") if i == 3 else None)
                r_b = verdict(sdir)
                open(bp, "wb").write(keep)
                rewrite(sdir, lambda i, ln: ln.pop("rig"))
                r_c = verdict(sdir)
                open(bp, "wb").write(keep)
                rec("host mismatch refused by the judge (all lines, one line = mixed hosts, no host)",
                    all(x.returncode == 2 and "refused" in x.stderr for x in (r_a, r_b, r_c)) and "measured on OTHERPC" in r_a.stderr
                    and "OTHERPC" in r_b.stderr and "no measured host" in r_c.stderr, r_b.stderr.strip()[:100])
                # build hash: the lines say another build than the registered one; the hash changes inside the session
                rewrite(sdir, lambda i, ln: ln["rig"].update(build_sha={"A": "0" * 64, "B": "0" * 64}))
                r_d = verdict(sdir)
                open(bp, "wb").write(keep)
                rewrite(sdir, lambda i, ln: ln["rig"].update(build_sha={"A": ln["rig"]["build_sha"]["A"], "B": "1" * 64}) if i >= 2 else None)
                r_e = verdict(sdir)
                open(bp, "wb").write(keep)
                rec("stale build hash refused by the judge (not the registered build; changed during the session)",
                    r_d.returncode == 2 and "not the registered one" in r_d.stderr and r_e.returncode == 2 and "refused" in r_e.stderr,
                    r_d.stderr.strip()[:110])
                # session_sha256 is required on every line
                rewrite(sdir, lambda i, ln: ln.pop("session_sha256") if i == 1 else None)
                r_f = verdict(sdir)
                open(bp, "wb").write(keep)
                rec("missing session_sha256 refused", r_f.returncode == 2 and "no session_sha256" in r_f.stderr, r_f.stderr.strip()[:90])
                # a damaged line in the middle is an error, not a shorter file
                parts = keep.decode().splitlines()
                open(bp, "w", newline="\n").write("\n".join(parts[:2] + [parts[2][:40]] + parts[3:]) + "\n")
                r_g = verdict(sdir)
                open(bp, "wb").write(keep)
                rec("damaged line in the middle of blocks.jsonl refused", r_g.returncode == 2 and "damaged" in r_g.stderr)
                # the tail cut off: chunk_log.jsonl recorded more lines than the file holds
                open(bp, "w", newline="\n").write("\n".join(parts[:-2]) + "\n")
                r_h = verdict(sdir)
                r_i = chunk(sdir)
                open(bp, "wb").write(keep)
                rec("blocks.jsonl cut back (tail removed) refused by verdict and by the next chunk",
                    r_h.returncode == 2 and "lines were removed" in r_h.stderr and r_i.returncode == 3 and "lines were removed" in r_i.stdout,
                    r_h.stderr.strip()[:90])
                # verified pull-back of this real session folder
                import drive as D
                man = audit.pack(sdir)
                loc = os.path.join(root, "pulled_local")
                os.makedirs(loc)
                shutil.copy(os.path.join(sdir, "session.json"), loc)
                tmp = os.path.join(root, "pulled_tmp")
                shutil.copytree(sdir, tmp)
                with open(os.path.join(tmp, "blocks.jsonl"), "r+b") as fh:
                    fh.truncate(os.path.getsize(os.path.join(tmp, "blocks.jsonl")) - 700)
                try:
                    D.adopt_pull(tmp, loc, man)
                    trunc = False
                except audit.PullError as ex:
                    trunc = "blocks.jsonl" in str(ex)
                shutil.rmtree(tmp)
                shutil.copytree(sdir, tmp)
                n_ok = D.adopt_pull(tmp, loc, man)
                v_loc = D.write_verdict(loc, cells)
                rec("truncated pull refused; a whole pull (blocks, chunk_log, session.sha256, legs) gives the same verdict",
                    trunc and n_ok == len(lines) and os.path.isdir(os.path.join(loc, "legs")) and v_loc["verdict"] == v["verdict"]
                    and v_loc["audit"]["blocks_sha256"] == v["audit"]["blocks_sha256"] and v_loc["ratio"] == v["ratio"])
                # torn verdict impossible: the write dies in the middle, the old verdict stays whole
                real_dump = json.dump

                def torn_dump(obj, fh, **kw):
                    fh.write('{"schema": 2, "verd')
                    raise KeyboardInterrupt
                json.dump = torn_dump
                try:
                    D.write_verdict(sdir, cells)
                    died = False
                except KeyboardInterrupt:
                    died = True
                finally:
                    json.dump = real_dump
                still = json.load(open(os.path.join(sdir, "verdict.json")))
                rec("torn verdict impossible (write killed in the middle: old verdict.json intact, no partial file)",
                    died and still == v and not [f for f in os.listdir(sdir) if f.endswith(".tmp")])
                # a second session in the same folder
                r5 = run(["session", "--cell", c, "--ticket", os.path.dirname(sdir), "--a", "build=" + build, "--b", "build=" + build])
                rec("second session in one folder refused", r5.returncode == 2)
        # wrong host at run time: the PC is not the cell's
        probe(host="OTHERPC")
        sdir = session(c, "wronghost", sd, sd)
        r1 = chunk(sdir)
        rc, v, r2 = drive(sdir)
        probe()
        rec("host mismatch refused where the legs run (chunk rc 3, drive refuses before the first chunk, no block written)",
            r1.returncode == 3 and "this PC is OTHERPC" in r1.stdout and rc == 2 and "refused" in r2.stderr and not blocks(sdir) and v is None,
            r2.stderr.strip()[:100])
        # stale build: the file under the registered path changes after the session was registered
        sdir = session(c, "stale", sd, sd)
        keepb = open(build).read()
        open(build, "w").write("build a, rebuilt under the same name")
        r1 = chunk(sdir)
        rc, v, r2 = drive(sdir)
        open(build, "w").write(keepb)
        ends = [e for e in clog(sdir) if e["event"] == "end"]
        rec("stale build hash refused where the legs run (chunk rc 3 before any leg)",
            r1.returncode == 3 and "stale or replaced build" in r1.stdout and not blocks(sdir) and rc != 0 and v is None
            and ends and ends[0]["reason"] == "build_hash_mismatch" and not os.path.isdir(os.path.join(sdir, "legs")), r1.stdout.strip()[-100:])
        # the build is replaced in the middle of a session
        sdir = session(c, "swap", sd, sd)
        r1 = chunk(sdir, ["--max-quads", "2"])
        keepb = open(build).read()
        s = json.load(open(os.path.join(sdir, "session.json")))
        nlines = len(blocks(sdir))
        open(build, "w").write("another build")
        r2 = chunk(sdir)
        open(build, "w").write(keepb)
        rec("build replaced in the middle of a session refused", r1.returncode == 11 and nlines == 2 and r2.returncode == 3 and len(blocks(sdir)) == 2)
        # hash=none with --expect identical: no evidence, infra
        sdir = session(c, "nohash", sd + ",COGRIG_FAKE_HASH=none", sd + ",COGRIG_FAKE_HASH=none", ["--expect", "identical"])
        rc, v, r = drive(sdir)
        rec("expect identical with hash=none -> infra no_hash (no evidence is not a pass)", rc == 30 and v["reason"] == "no_hash" and v["infra"]
            and v["identity"]["evidence"] is False, "rc %d" % rc)
        # kill and resume in mid chunk, with a torn last line; a second chunk is refused while one runs
        sdir = session(c, "kill", sd, sd + ",COGRIG_FAKE_GAIN=0.003")
        e = dict(env0, COGRIG_PROBE="fake:" + script, COGRIG_FAKE_SLEEP="0.15")
        p = subprocess.Popen(py + ["chunk", "--session", sdir], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=e)
        bp = os.path.join(sdir, "blocks.jsonl")
        t0 = time.time()
        while time.time() - t0 < 120 and len(E.read_blocks(bp)) < 1 and p.poll() is None:
            time.sleep(0.05)
        second = chunk(sdir)
        while time.time() - t0 < 120 and len(E.read_blocks(bp)) < 2 and p.poll() is None:
            time.sleep(0.05)
        time.sleep(0.4)                         # be inside a quad
        p.kill()
        p.wait()
        time.sleep(0.5)
        n_before = len(E.read_blocks(bp))
        with open(bp, "ab") as fh:
            fh.write(b'{"quad": 77, "blo')
        rc, v, r = drive(sdir)
        lines = blocks(sdir)
        logl = clog(sdir)
        torn = any(l.get("torn_bytes", 0) > 0 for l in logl)
        quads = [l["quad"] for l in lines]
        rec("second chunk while one runs refused (single-instance lock, rc 13)", second.returncode == 13 and "another chunk" in second.stdout,
            "rc %d" % second.returncode)
        rec("kill and resume in mid chunk", v is not None and v["status"] == "final" and len(set(quads)) == len(quads) and torn
            and 2 <= n_before < len(lines) and len({l["chunk"] for l in lines}) >= 2,
            "lines before kill %d, after %d, torn tail dropped %s, verdict %s" % (n_before, len(lines), torn, v and v["reason"]))
        qs = v["audit"]["quad_starts"] if v else {}
        rec("quads started but not recorded are reported (the quad the kill interrupted was started twice)",
            v is not None and qs["started"] > len(lines) - 0 and qs["started_more_than_once"] and qs["lines_lost"] == 0,
            "started %s lines %d again %s" % (qs.get("started"), len(lines), qs.get("started_more_than_once")))
        # a dirty quad that is replaced (fixed 6 blocks so that the replacement must run)
        probe([{"quad": 1, "leg": 2, "foreign_cpu": 0.5}])
        sdir = session(c, "dirty", sd, sd + ",COGRIG_FAKE_GAIN=0.02", ["--fixed", "6"])
        rc, v, r = drive(sdir)
        lines = blocks(sdir)
        rec("dirty quad dropped and replaced", v and v["verdict"] == "keep" and v["blocks"]["quads_dirty"] == 1 and len(lines) == 7
            and lines[1]["dirty"] and lines[-1].get("replaces") == 1 and v["dirty_dropped"][0]["quad"] == 1
            and v["ratio_all_quads"] is not None,
            "lines %d, dirty %s, last replaces %s" % (len(lines), v and v["dirty_dropped"], lines[-1].get("replaces")))
        # simulated reboot inside a quad
        probe([{"quad": 2, "reboot": True}])
        sdir = session(c, "reboot", sd, sd + ",COGRIG_FAKE_GAIN=0.02", ["--fixed", "6"])
        rc, v, r = drive(sdir)
        lines = blocks(sdir)
        logl = clog(sdir)
        primers = sum(1 for l in logl if l["event"] == "primer_leg")
        rec("simulated reboot: quad dirty, primer run again, reference checked again", v and v["status"] == "final" and lines[2]["dirty"]
            and "boot_changed" in lines[2]["reasons"] and primers == 4 and lines[2]["boot_id"] != lines[1]["boot_id"]
            and any(l["event"] == "reference_check" and l.get("after") == "reboot" for l in logl),
            "reasons %s, primer legs %d, verdict %s" % (lines[2]["reasons"], primers, v and v["reason"]))
        # too many dirty quads
        probe([{"quad": q, "leg": 0, "foreign_cpu": 0.5} for q in range(0, 8)])
        sdir = session(c, "toodirty", sd, sd, ["--fixed", "6"])
        rc, v, r = drive(sdir)
        rec("too many dirty quads -> infra rig_dirty", rc == 30 and v["reason"] == "rig_dirty" and v["infra"], "rc %d" % rc)
        # unknown foreign CPU (no job object, no cpu_ms): never passes silently
        probe(foreign_cpu="unknown")
        sdir = session(c, "nocpu", sd, sd, ["--fixed", "6"])
        rc, v, r = drive(sdir)
        lines = blocks(sdir)
        rec("unknown foreign CPU makes the quad dirty (never a silent pass)", rc == 30 and v["reason"] == "rig_dirty"
            and all("foreign_cpu unknown" in " ".join(l["reasons"]) for l in lines), "rc %d" % rc)
        # the canary reference is guarded: it is taken only after a passing load sample
        probe(ref_busy=2)
        sdir = session(c, "refguard", sd, sd + ",COGRIG_FAKE_GAIN=0.05")
        rc, v, r = drive(sdir)
        logl = clog(sdir)
        waits = [l for l in logl if l["event"] == "not_idle" and l.get("stage") == "reference"]
        refs = [l for l in logl if l["event"] == "reference"]
        rec("canary reference taken only after a passing load sample", rc == 0 and len(waits) == 2 and len(refs) == 1 and refs[0]["session_ref"]
            and logl.index(refs[0]) > logl.index(waits[-1]), "busy samples before the reference: %d" % len(waits))
        # the reference is one per session: a later chunk on a slower PC is not idle
        probe()
        sdir = session(c, "refsession", sd, sd)
        r1 = chunk(sdir, ["--max-quads", "2"])
        probe(canary_ms=10.5)
        r2 = chunk(sdir)
        rc, v, r = drive(sdir)
        probe()
        ends = [e for e in clog(sdir) if e["event"] == "end"]
        rec("session-level canary reference: a chunk whose canaries moved 5% from the session's first is not idle -> infra rig_not_idle",
            r1.returncode == 11 and r2.returncode == 11 and len(blocks(sdir)) == 2 and rc == 30 and v["reason"] == "rig_not_idle"
            and "session's first" in (v["reason_detail"] or "") and ends[1]["reason"] == "not_idle"
            and all(l["pre"]["ref_canary_ms"] == 10.0 for l in blocks(sdir)), (v or {}).get("reason_detail", "")[:120])
        # a foreign workload process is retried, not fatal on first sight; when it stays, the chunk ends rc 12
        probe(foreign_procs=["Workshop.exe(4242) 1.20s"], foreign_tries=3)
        sdir = session(c, "foreign", sd, sd + ",COGRIG_FAKE_GAIN=0.05")
        rc, v, r = drive(sdir)
        seen = [l for l in clog(sdir) if l["event"] == "not_idle" and "foreign workload" in " ".join(l["why"])]
        probe(foreign_procs=["Workshop.exe(4242) 1.20s"])
        sdir2 = session(c, "foreign2", sd, sd)
        r2 = chunk(sdir2)
        rc2, v2, _ = drive(sdir2)
        probe()
        rec("foreign workload process: retried while it lasts; a lasting one ends the chunk (rc 12) and the session as foreign_job",
            rc == 0 and len(seen) == 3 and r2.returncode == 12 and rc2 == 30 and v2["reason"] == "foreign_job" and "Workshop.exe" in v2["reason_detail"],
            "retries %d" % len(seen))
        # primer failure is named
        sdir = session(c, "primerfail", sd + ",COGRIG_FAKE_FAIL=primer_", sd + ",COGRIG_FAKE_FAIL=primer_")
        rc, v, r = drive(sdir)
        rec("three failed primers -> infra rig_primer_failed (the cause is named)", rc == 30 and v["reason"] == "rig_primer_failed", "rc %d" % rc)
        # a chunk never starts a leg it cannot end before the job's hard limit
        cl = cell("fakelimit", extra=["--chunk-limit", "49"])
        sdir = session(cl, "limit", sd, sd)
        t0 = time.time()
        r1 = chunk(sdir, ["--budget-s", "1000"], {"COGRIG_FAKE_SLEEP": "1.0"})
        took = time.time() - t0
        ends = [e for e in clog(sdir) if e["event"] == "end"]
        rec("a chunk stops before the job's hard limit instead of overrunning it", r1.returncode == 11
            and ends[-1]["reason"] in ("budget", "job_limit", "primer_failed") and took < 49 and len(blocks(sdir)) <= 1,
            "ended %s after %.1f s with %d lines" % (ends[-1]["reason"], took, len(blocks(sdir))))
        # nondeterministic arm
        sdir = session(c, "nondet", sd, sd + ",COGRIG_FAKE_NONDET=1")
        rc, v, r = drive(sdir)
        rec("hash mismatch inside one arm -> nondeterministic", rc == 30 and v["reason"] == "nondeterministic" and v["infra"]
            and len(blocks(sdir)) == 1, "rc %d" % rc)
        # exactness
        sdir = session(c, "exact", sd, sd + ",COGRIG_FAKE_HASH=0ther,COGRIG_FAKE_GAIN=0.05", ["--expect", "identical"])
        rc, v, r = drive(sdir)
        rec("expect identical, B differs -> revert exactness", rc == 10 and v["reason"] == "exactness", "rc %d" % rc)
        # a failing leg makes its quad dirty
        sdir = session(c, "legfail", sd, sd + ",COGRIG_FAKE_GAIN=0.02,COGRIG_FAKE_FAIL=q003_", ["--fixed", "6"])
        rc, v, r = drive(sdir)
        lines = blocks(sdir)
        rec("failing leg -> dirty quad, replaced", v and v["status"] == "final" and lines[3]["dirty"] and v["blocks"]["quads_dirty"] == 1,
            "reasons %s" % lines[3]["reasons"][:1])
        # session.json edited after the first leg
        sdir = session(c, "edit", sd, sd)
        chunk(sdir, ["--max-quads", "1"])
        sp = os.path.join(sdir, "session.json")
        s = json.load(open(sp))
        s["cdc"] = 0.05
        json.dump(s, open(sp, "w"))
        r6 = chunk(sdir)
        r7 = verdict(sdir)
        rec("session.json edited after the first leg refused", r6.returncode == 3 and r7.returncode == 2)
        # the position effect: without the quad primer a slow first leg is named; with it the primer leg absorbs it
        cn = cell("fakenoprimer", extra=["--no-quad-primer"])
        slow = ",COGRIG_FAKE_FIRST_SLOW=0.03"
        sdir = session(cn, "firstslow", sd + slow, sd + slow + ",COGRIG_FAKE_GAIN=0.01")
        rc, v, r = drive(sdir)
        sdir2 = session(c, "firstslow_primer", sd + slow, sd + slow + ",COGRIG_FAKE_GAIN=0.01")
        rc2, v2, r2 = drive(sdir2)
        rec("slow first leg: named in the verdict without the quad primer, absorbed by the primer leg with it",
            v and "first_leg_slow" in v["noise"]["flags"] and all(l["primer"] is None for l in blocks(sdir))
            and v2 and "first_leg_slow" not in v2["noise"]["flags"] and rc2 == 0
            and (v["verdict"] == "keep" or "first_leg_slow" in (v["reason_detail"] or "")),
            "no primer: %s/%s %s | primer: %s/%s %s" % (v and v["verdict"], v and v["reason"], v and v["noise"]["flags"],
                                                        v2 and v2["verdict"], v2 and v2["reason"], v2 and v2["noise"]["flags"]))
        # two presets with weights, q = 2, guard
        c2 = cell("fake2", "pa,pb", ["--q", "2"])
        sdir = session(c2, "multi", sd, sd + ",COGRIG_FAKE_GAIN=0.03", ["--guard"])
        rc, v, r = drive(sdir)
        lines = blocks(sdir)
        rec("two presets, q=2", rc == 0 and v["blocks"]["used"] == 6 and len(lines) == 24 and len(v["per_preset"]) == 2
            and abs(v["gain"] - 0.03) < 0.004, "gain %s per-preset %s" % (v and v["gain"], [round(p["theta"], 4) for p in v["per_preset"]]))
        # build mode: the session's tau is the cell's upper 80% bound, and the interval includes it
        c4 = cell("fakebuild", extra=["--mode", "build"])
        cp = os.path.join(cells, c4 + ".json")
        cj = json.load(open(cp))
        cj["tau"], cj["tau_upper80"] = 0.001, 0.002
        json.dump(cj, open(cp, "w"))
        sdir = session(c4, "buildmode", sd, sd + ",COGRIG_FAKE_GAIN=0.05", b=build2)
        sj = json.load(open(os.path.join(sdir, "session.json")))
        rc, v, r = drive(sdir)
        rec("build mode uses the upper 80% bound of tau in the interval", sj["tau"] == 0.002 and v and v["log"]["tau"] == 0.002
            and v["interval"]["includes_tau"] and v["arms"]["B"]["exe_sha256"] == audit.sha256_file(build2)
            and v["arms"]["A"]["exe_sha256"] != v["arms"]["B"]["exe_sha256"], "tau %s" % sj["tau"])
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
            # a recipe whose warm-up leaks into the timed window fails the pilot
            cw = cell("fakeleak")
            envs = "COGRIG_FAKE_SD=0.003,COGRIG_FAKE_SEED=%d,COGRIG_FAKE_PLANT_MS_PER_ITER=0.001" % seed
            rw = run(["certify", "--cell", cw, "--local", "--build", build, "--env", envs + ",COGRIG_FAKE_HEAD_EXCESS=0.02", "--stamp", "st", "--step", "pilot"])
            cj = json.load(open(os.path.join(cells, cw + ".json")))
            rec("pilot fails a recipe whose warm-up leaks into the timed window (head of the window 2% over the rest)",
                rw.returncode == 3 and cj["warm_check"]["pass"] is False and cj["warm_check"]["head"]["median"] > 0.015
                and "tiered_compilation" in cj["pilot"], "%s" % cj["warm_check"].get("note"))
            c3 = cell("fakecert")
            base = ["certify", "--cell", c3, "--local", "--build", build, "--env", envs, "--stamp", "st"]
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
                and cj["status"] == "certified" and not errs and cj["canary"] and cj["canary"]["canary_ms"] == 10.0
                and cj["warm_check"]["head"] is not None and cj["aa"]["flags"]["tail_ok"] and cj["aa_attempts"] == 1,
                "rcs %s status %s cdc %s s %.5f plant %s notes %s schema errors %s" % (
                    [rp.returncode, ra.returncode, rn.returncode, rl.returncode, rf.returncode], cj["status"], cj["cdc"], cj["s"] or 0,
                    [(p["dose"], p["verdict"], round(p["theta"], 5), round(p["truth"], 5)) for p in cj["plant"]],
                    cj.get("plant_notes"), errs[:2]) + "".join(" | " + (x.stdout + x.stderr).strip()[-200:] for x in (rp, ra, rn, rl, rf) if x.returncode))
            # an interrupted certification step is resumed by the same command: its folder is adopted, a finished
            # session is not run again, and a different session under the same stamp is refused
            import certify
            c5 = cell("fakeresume")
            env5 = dict(kv.split("=", 1) for kv in envs.split(","))
            arm5 = {"build": build, "exe_sha256": audit.build_sha(build), "env": env5}
            sd5 = os.path.join(cells, c5 + ".cert", "null_rs")
            os.environ["COGRIG_PROBE"] = "fake:" + script
            try:
                certify.open_session(cells, c5, sd5, "%s/cert/null_rs" % c5, arm5, dict(arm5, env=dict(env5, COGRIG_NULL="1")), "identical", 16, log=lambda *_: None)
            finally:
                os.environ.pop("COGRIG_PROBE", None)
            rk = chunk(sd5, ["--max-quads", "2"])
            n_cut = len(blocks(sd5))
            base5 = ["certify", "--cell", c5, "--local", "--build", build, "--env", envs, "--stamp", "rs", "--step", "null"]
            rr1 = run(base5)
            cj5 = json.load(open(os.path.join(cells, c5 + ".json")))
            n_done = len(blocks(sd5))
            rr2 = run(base5)
            rr3 = run(["certify", "--cell", c5, "--local", "--build", build, "--env", envs + ",COGRIG_FAKE_GAIN=0.01", "--stamp", "rs", "--step", "null"])
            rec("certify resumes an interrupted step (adopts the folder), re-uses a finished session, refuses another session under the same stamp",
                rk.returncode == 11 and n_cut == 2 and rr1.returncode == 0 and "adopting the interrupted session" in rr1.stdout
                and "(2 lines" in rr1.stdout and n_done == 16 and (cj5["null_switch"] or {}).get("pass") is True
                and os.path.normcase(os.path.abspath(cj5["null_switch"]["session"])) == os.path.normcase(os.path.abspath(sd5))
                and rr2.returncode == 0 and "nothing is run again" in rr2.stdout and len(blocks(sd5)) == 16
                and rr3.returncode == 2 and "another session" in rr3.stderr,
                "chunk rc %s lines %d -> %d, rcs %s %s %s %s" % (rk.returncode, n_cut, n_done, rr1.returncode, rr2.returncode, rr3.returncode, (rr1.stderr + rr3.stderr).strip()[-160:]))
            # a session on the certified cell is no longer provisional
            sdir = session(c3, "certified", sd, sd + ",COGRIG_FAKE_GAIN=0.02")
            rc, v, r = drive(sdir)
            rec("verdict on a certified cell is not provisional", v and v["provisional"] is False and v["certificate"]["status"] == "certified"
                and v["verdict"] == "keep", "cdc %s" % (v and v["certificate"]["cdc"]))
            # the certified canaries guard every later session: a PC that is 3% slower than at certification is not idle
            probe(canary_ms=10.3)
            sdir = session(c3, "slowpc", sd, sd)
            rc, v, r = drive(sdir)
            probe()
            rec("certified canaries: a PC 3% slower than at certification is not idle (no leg is timed)",
                rc == 30 and v["reason"] == "rig_not_idle" and "cell's certified" in (v["reason_detail"] or "") and not blocks(sdir),
                (v or {}).get("reason_detail", "")[:110])
            # the memory canary's level is per process: 2% off the certified one is a new process, 4% is not idle
            probe(mem_canary_ms=20.4)
            sdir = session(c3, "memproc", sd, sd)
            rc_m, v_m, _ = drive(sdir)
            n_m = len(blocks(sdir))
            probe(mem_canary_ms=20.8)
            sdir = session(c3, "memslow", sd, sd)
            rc_s, v_s, _ = drive(sdir)
            probe()
            rec("certified memory canary: 2% off (another process's pages) is timed, 4% off is not idle (mem_canary_tol)",
                n_m > 0 and (v_m or {}).get("reason") != "rig_not_idle" and rc_s == 30 and (v_s or {}).get("reason") == "rig_not_idle"
                and "mem canary reference" in ((v_s or {}).get("reason_detail") or ""),
                "rc %s lines %d reason %s / rc %s %s" % (rc_m, n_m, (v_m or {}).get("reason"), rc_s, ((v_s or {}).get("reason_detail") or "")[:90]))
    except Exception:      # a broken scenario is a failed self-test, not a crash
        import traceback
        rec("e2e crashed", False, traceback.format_exc()[-900:])
    finally:
        shutil.rmtree(root, ignore_errors=True)
    rep["e2e"] = {"results": results, "pass": all(r["pass"] for r in results)}
    return rep["e2e"]["pass"]


def main(a):
    full = a.full and not a.quick
    nsess = 2000 if full else 300
    nnull = 200000 if full else 20000
    only = set((a.only or "exact,cross,sim,null,tau,cert,unit,e2e").split(","))
    rep = {"mode": "full" if full else "quick", "seed": a.seed, "rule_id": E.RULE["rule_id"], "rig_sha": audit.rig_sha(),
           "python": audit.python_version(), "started": time.strftime("%Y-%m-%dT%H:%M:%S")}
    t0 = time.time()

    def log(s):
        print(s)
        sys.stdout.flush()
    ok = True
    if "exact" in only:
        r = part_exact(rep)
        log("exact levels, worst-case any-look error, brute force and golden vectors: %s (%d checks)" % ("pass" if r else "FAIL %s" % rep["exact"]["failed"], rep["exact"]["checks"]))
        ok &= r
    if "cross" in only or "sim" in only:
        r = part_crosscheck(rep, a.seed, 100 if full else 25)
        log("fast simulator vs the real judge path: %d sessions, %d mismatches %s" % (rep["crosscheck"]["sessions"], rep["crosscheck"]["mismatches"], rep["crosscheck"]["first"] or ""))
        ok &= r
    if "sim" in only:
        log("simulation, %d sessions per row, CDC 1%%, false-keep limit %.2f%% (exact worst case 2.81%% + 3 MC SE):" % (nsess, 100 * fk_limit(nsess)))
        r = part_sim(rep, nsess, a.seed, log)
        log("simulation: %s %s" % ("pass" if r else "FAIL", rep["sim"]["fails"]))
        ok &= r
    if "null" in only:
        ok &= part_null(rep, nnull, a.seed, log)
    if "tau" in only:
        log("build mode (tau), %d sessions per row:" % nsess)
        r = part_tau(rep, nsess, a.seed, log)
        log("build mode: %s %s" % ("pass" if r else "FAIL", rep["tau"]["fails"]))
        ok &= r
    if "cert" in only:
        log("synthetic certification:")
        ok &= part_cert(rep, a.seed, log, full)
    if "unit" in only:
        log("unit checks of the audit helpers:")
        ok &= part_unit(rep, log)
    if "e2e" in only:
        log("end to end through runners/fake.py:")
        ok &= part_e2e(rep, a.seed, log)
    rep["seconds"] = round(time.time() - t0, 1)
    rep["pass"] = bool(ok)
    if a.out:
        audit.save_json_atomic(a.out, rep)
    log("cogrig selftest %s: %s in %.0f s" % (rep["mode"], "PASS" if ok else "FAIL", rep["seconds"]))
    return 0 if ok else 1
