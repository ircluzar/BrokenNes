"""Certification of a cell (steps C0-C5) and the certificate file.

Each step makes its own fixed or sequential sessions under <cells>/<cell>.cert/, drives them (--local, or
--lease TOKEN on the cell's PC), analyses the blocks and updates the cell file. `finish` sets the status.
The analysis functions (aa_stats, tau_from_builds, plant_check) are pure and are tested by selftest.py.
"""
import datetime, json, math, os, time
import estimator as E

RULE = E.RULE


def now():
    return datetime.datetime.now().isoformat(timespec="seconds")


# ---------------------------------------------------------------- pure analysis

def binom_two_sided(k, n):
    """Exact two-sided fair-coin binomial p value."""
    if n == 0:
        return 1.0
    pk = [math.comb(n, i) / 2.0 ** n for i in range(n + 1)]
    return min(1.0, sum(p for p in pk if p <= pk[k] * (1 + 1e-12)))


def lag1(ys):
    n = len(ys)
    m = sum(ys) / n
    den = sum((y - m) ** 2 for y in ys)
    return sum((ys[i] - m) * (ys[i + 1] - m) for i in range(n - 1)) / den if den > 0 else 0.0


def aa_stats(ys, tau=0.0, sessions=2000, seed=1):
    """Step C1 on the A/A block values. Returns the certificate's aa record and the pass flags."""
    n = len(ys)
    mean = sum(ys) / n
    sd = math.sqrt(sum((y - mean) ** 2 for y in ys) / (n - 1))
    se = sd / math.sqrt(n)
    pos = sum(1 for y in ys if y > 0)
    nz = sum(1 for y in ys if y != 0)
    sign_p = binom_two_sided(pos, nz)
    r1 = lag1(ys)
    cdc, table = E.certify_cdc(ys, tau, sessions, seed)
    row = next((t for t in table if t["cdc"] == cdc), None)
    alarms = None
    if cdc is not None:
        alarms = 0
        d, ph = E.delta_of(cdc), E.phi_of(cdc)
        for k in range(n // 16):
            r = E.sequential(ys[16 * k:16 * k + 16], d, ph, tau)
            if r["verdict"] == "keep" or r["reason"] == "slower":
                alarms += 1
    flags = {"mean_within_2se": abs(mean) <= 2 * se, "sign_p_ok": sign_p > 0.05, "r1_flag": abs(r1) > 0.3,
             "cdc_found": cdc is not None, "segments_ok": alarms is not None and alarms <= 1}
    rec = {"blocks": n, "mean": mean, "se": se, "y": ys, "replay_alarm": row and row["alarm"],
           "replay_keep_at_cdc": row and row["keep_at_cdc"], "replay_keep_at_2cdc": row and row["keep_at_2cdc"],
           "unclear": row and row["unclear"], "segment_alarms": alarms, "table": table, "flags": flags,
           "pass": bool(flags["mean_within_2se"] and flags["sign_p_ok"] and flags["cdc_found"] and flags["segments_ok"])}
    return {"aa": rec, "s": E.mad_sd(ys), "s_sd": sd, "r1": r1, "sign_p": sign_p, "cdc": cdc}


def tau_from_builds(rows):
    """rows = [{theta, s, n}] of the dead-code builds. tau^2 = max(0, mean(theta^2) - mean(se^2)), se = s/sqrt(0.955 n)."""
    for r in rows:
        r["se"] = r["s"] / math.sqrt(0.955 * r["n"])
    t2 = sum(r["theta"] ** 2 for r in rows) / len(rows) - sum(r["se"] ** 2 for r in rows) / len(rows)
    return math.sqrt(max(0.0, t2))


def plant_truth(lines, arm="A"):
    """Median over the planted arm's legs of ln(1 + plant_ms / (ms - plant_ms)). None without plant_ms."""
    vals = []
    for ln in lines:
        for l in ln.get("legs") or []:
            if l.get("arm") == arm and l.get("rc") == 0 and l.get("plant_ms"):
                vals.append(math.log(1.0 + l["plant_ms"] / (l["ms"] - l["plant_ms"])))
    return E.median(vals) if vals else None


def plant_check(rows, delta):
    """rows = [{dose, truth, theta, verdict, look, s, n}]. Returns (pass, notes).
    Accuracy is judged per dose on the mean theta of its sessions, with tolerance
    max(0.25 delta, 15% of truth, 2.5 standard errors): the spec's fixed tolerance alone is about one standard
    error of a 6-block session at s = 0.6 delta, so it would fail a correct rig about one time in three."""
    def se_of(group):
        v = [(r["s"] or 0.0) ** 2 / (0.955 * r["n"]) for r in group if r.get("n")]
        return math.sqrt(sum(v)) / len(group) if v else 0.0
    notes, ok = [], True
    d1 = [r for r in rows if r["dose"] == 1.0]
    d2 = [r for r in rows if r["dose"] == 2.0]
    if len(d1) < 4 or sum(r["verdict"] == "keep" for r in d1) < 3:
        ok = False
        notes.append("dose 1.0: keep in %d of %d sessions (need 3 of 4)" % (sum(r["verdict"] == "keep" for r in d1), len(d1)))
    if not d2 or d2[0]["verdict"] != "keep" or d2[0]["look"] is None or d2[0]["look"] > 1:
        ok = False
        notes.append("dose 2.0: not kept by the second look")
    for dose in sorted({r["dose"] for r in rows}):
        grp = [r for r in rows if r["dose"] == dose]
        if any(r["truth"] is None or r["theta"] is None for r in grp):
            ok = False
            notes.append("dose %s: the runner reported no plant_ms (or no estimate)" % dose)
            continue
        th = sum(r["theta"] for r in grp) / len(grp)
        tr = sum(r["truth"] for r in grp) / len(grp)
        tol = max(0.25 * delta, 0.15 * tr, 2.5 * se_of(grp))
        if abs(th - tr) > tol:
            ok = False
            notes.append("dose %s: mean theta %.5f vs truth %.5f (tolerance %.5f)" % (dose, th, tr, tol))
    if d1 and d2 and all(r["theta"] is not None for r in d1 + d2):
        t1 = sum(r["theta"] for r in d1) / len(d1)
        ratio = (math.exp(d2[0]["theta"]) - 1) / (math.exp(t1) - 1) if t1 > 0 else float("nan")
        rel = 2.5 * math.sqrt((se_of(d1) / t1) ** 2 + (se_of(d2) / d2[0]["theta"]) ** 2) if t1 > 0 and d2[0]["theta"] > 0 else 0.0
        if not abs(ratio / 2 - 1) <= max(0.20, rel):
            ok = False
            notes.append("dose ratio %.3f is not 2 within %.0f%%" % (ratio, 100 * max(0.20, rel)))
    return ok, notes


def decide_status(cell):
    """certified / tau-provisional / provisional / none from the recorded steps."""
    aa = cell.get("aa") or {}
    warm = cell.get("warm_check") or {}
    if not aa.get("pass") or not warm.get("pass"):
        return "none"
    null_ok = (cell.get("null_switch") or {}).get("pass")
    plant_ok = cell.get("plant_pass")
    if not (null_ok and plant_ok):
        return "provisional"
    if cell["recipe"]["mode"] == "build" and not cell.get("builds_pass"):
        return "tau-provisional"
    return "certified"


# ---------------------------------------------------------------- steps

def main(a):
    import cogrig, drive
    cell, cpath = cogrig.load_cell(a.cells, a.cell)
    work = a.work or os.path.join(a.cells, a.cell + ".cert")
    pc = cell["pc"]
    if not a.local and not a.lease and a.step != "finish":
        cogrig.die("certify needs --lease TOKEN (exclusive 'timed' lease on %s) or --local" % pc)
    if a.step != "finish" and not a.build and a.step not in ("pairs",):
        cogrig.die("give --build (the base build, as a path on the PC)")
    base_env = dict(kv.split("=", 1) for kv in (a.env or "").split(",") if kv)
    stamp = getattr(a, "stamp", None) or time.strftime("%m%d_%H%M%S")

    def arm(build=None, **env):
        b = build or a.build
        return {"build": b, "exe_sha256": cogrig.build_sha(b), "env": dict(base_env, **{k: str(v) for k, v in env.items()})}

    def run(name, arm_a, arm_b, fixed=None, expect=None, recipe_over=None):
        sdir = os.path.join(work, "%s_%s" % (name, stamp))
        cogrig.make_session(a.cells, a.cell, sdir, "%s/cert/%s_%s" % (a.cell, name, stamp), arm_a, arm_b, expect, False, fixed, recipe_over)
        v = drive.drive_local(sdir, a.cells) if a.local else drive.drive_pc(sdir, a.cells, pc, a.lease)
        lines = E.read_blocks(os.path.join(sdir, "blocks.jsonl"))
        with open(os.path.join(sdir, "session.json"), encoding="utf-8") as fh:
            session = json.load(fh)
        ys = [b["y"] for b in E.assemble(session, lines)["blocks"]]
        print(drive.summary(v))
        if v["infra"]:
            cogrig.die("certify %s: infra result %s in %s; nothing recorded" % (a.step, v["reason"], sdir), 30)
        return v, ys, lines, sdir

    def save():
        cogrig.save_json(cpath, cell)

    def theta_of(v):
        return v["log"]["theta"] if v.get("log") else None

    if a.step == "pilot":
        v, ys, lines, sdir = run("pilot_aa", arm(), arm(), fixed=8, expect="identical")
        legs = [l["wall_s"] for ln in lines for l in ln["legs"] if l.get("rc") == 0]
        leg_s = E.median(legs)
        cell["pilot"] = {"leg_s": leg_s, "s": E.mad_sd(ys), "blocks": len(ys), "session": sdir}
        rec = cell["recipe"]
        need = 6 * leg_s + 2 * RULE["idle"]["sample_s"] + 30
        if need > rec.get("budget_s", rec["chunk_limit_s"] - 180):
            cell["pilot"]["rejected"] = "primer plus one quad needs %.0f s, over the chunk budget" % need
            save()
            cogrig.die(cell["pilot"]["rejected"], 3)
        if not rec.get("expected_leg_s"):
            rec["expected_leg_s"] = round(leg_s, 2)
        save()
        W = rec["warm_units"]
        v2, ys2, _, sdir2 = run("pilot_warm", arm(), arm(COGRIG_WARM_UNITS=2 * W), fixed=12)
        bad = v2["verdict"] == "keep" or v2["reason"] == "slower"
        cell["warm_check"] = {"verdict": v2["verdict"], "reason": v2["reason"], "theta": theta_of(v2), "warm_units": W,
                              "pass": not bad, "session": sdir2}
        save()
        print("pilot: leg %.1f s, first s %.5f; W vs 2W: %s" % (leg_s, cell["pilot"]["s"],
              "FAIL - double --warm-units (cell new --force) and repeat the pilot" if bad else "pass"))
        return 3 if bad else 0

    if a.step == "aa":
        v, ys, lines, sdir = run("aa", arm(), arm(), fixed=48, expect="identical")
        st = aa_stats(ys, cell.get("tau") or 0.0)
        st["aa"]["session"] = sdir
        for k in ("aa", "s", "s_sd", "r1", "sign_p"):
            cell[k] = st[k]
        if st["cdc"] is not None:
            cell["cdc"] = st["cdc"]
            cell["target_missed"] = st["cdc"] > cell["target"]
            cell["keep_floor"] = E.phi_of(st["cdc"])
        cell["status"] = decide_status(cell)
        save()
        print("aa: s %.5f  r1 %.2f  sign_p %.2f  cdc %s  %s" % (st["s"], st["r1"], st["sign_p"], st["cdc"],
              "pass" if st["aa"]["pass"] else "FAIL %s" % st["aa"]["flags"]))
        return 0 if st["aa"]["pass"] else 3

    if a.step == "null":
        v, ys, _, sdir = run("null", arm(), arm(COGRIG_NULL=1), fixed=16, expect="identical")
        th = theta_of(v)
        ok = v["verdict"] != "keep" and v["reason"] != "slower" and th is not None and abs(th) < E.phi_of(cell["cdc"]) / 2
        cell["null_switch"] = {"verdict": v["verdict"], "reason": v["reason"], "theta": th, "pass": ok, "session": sdir}
        cell["status"] = decide_status(cell)
        save()
        return 0 if ok else 3

    if a.step == "builds":
        if cell["recipe"]["mode"] != "build":
            cogrig.die("the builds step is for 'build' mode cells")
        variants = [kv.split("=", 1) for kv in (a.variants or "").split(",") if kv]
        if len(variants) != 6:
            cogrig.die("give the six dead-code builds: --variants v1=DIR,..,v6=DIR")
        rows = []
        for name, d in variants:
            v, ys, _, sdir = run("build_" + name, arm(), arm(build=d), fixed=12, expect="identical")
            rows.append({"variant": name, "theta": theta_of(v), "s": E.mad_sd(ys), "n": len(ys), "y": ys,
                         "identical": v["reason"] != "exactness", "session": sdir})
        tau = tau_from_builds(rows)
        d_, ph = E.delta_of(cell["cdc"]), E.phi_of(cell["cdc"])
        T = E.fixed_T(12)
        for r in rows:
            vv, rr, _, _, _ = E.decide(r["y"], T, d_, ph, tau, final=True)
            r["alarm_with_tau"] = vv == "keep" or rr == "slower"
        cell["builds"] = rows
        cell["tau"] = tau
        cell["tau_upper80"] = None      # the spec names the field but gives no formula
        ok = all(r["identical"] and not r["alarm_with_tau"] for r in rows)
        if (cell.get("aa") or {}).get("y"):
            st = aa_stats(cell["aa"]["y"], tau)
            st["aa"]["session"] = cell["aa"].get("session")
            cell["aa"] = st["aa"]
            if st["cdc"] is not None:
                cell["cdc"] = st["cdc"]
                cell["target_missed"] = st["cdc"] > cell["target"]
                cell["keep_floor"] = E.phi_of(st["cdc"])
            ok = ok and st["aa"]["pass"]
        cell["builds_pass"] = ok
        cell["status"] = decide_status(cell)
        save()
        print("builds: tau %.5f  %s" % (tau, "pass" if ok else "FAIL"))
        return 0 if ok else 3

    if a.step == "plant":
        if not a.plant_iters:
            cogrig.die("give --plant-iters N: the COGRIG_PLANT_ITERS that costs 1.0 x delta of this cell "
                       "(run one leg with a guess, read plant_ms and ms, scale)")
        d_ = E.delta_of(cell["cdc"])
        rows = []
        plan = [(1.0, None)] * 4 + [(2.0, None), (0.5, 16)]
        for i, (dose, fixed) in enumerate(plan):
            global_stamp = "%s_%d" % (stamp, i)
            sdir_name = "plant_%g_%s" % (dose, global_stamp)
            sdir = os.path.join(work, sdir_name)
            cogrig.make_session(a.cells, a.cell, sdir, "%s/cert/%s" % (a.cell, sdir_name),
                                arm(COGRIG_PLANT_ITERS=int(round(dose * a.plant_iters))), arm(), None, False, fixed)
            v = drive.drive_local(sdir, a.cells) if a.local else drive.drive_pc(sdir, a.cells, pc, a.lease)
            print(drive.summary(v))
            lines = E.read_blocks(os.path.join(sdir, "blocks.jsonl"))
            rows.append({"dose": dose, "truth": plant_truth(lines, "A"), "theta": theta_of(v), "verdict": v["verdict"],
                         "reason": v["reason"], "look": v["look"], "s": (v.get("log") or {}).get("s_session"),
                         "n": v["blocks"].get("used"), "session": sdir})
        ok, notes = plant_check(rows, d_)
        cell["plant"] = rows
        cell["plant_pass"] = ok
        cell["plant_notes"] = notes
        cell["status"] = decide_status(cell)
        save()
        print("plant: %s %s" % ("pass" if ok else "FAIL", "; ".join(notes)))
        return 0 if ok else 3

    if a.step == "pairs":
        if not (a.a and a.b):
            cogrig.die("give --a and --b (arm specs) and --pair-name")
        v, ys, _, sdir = run("pair_" + (a.pair_name or "x"), cogrig.parse_arm(a.a), cogrig.parse_arm(a.b))
        cell.setdefault("pairs", []).append({"name": a.pair_name, "verdict": v["verdict"], "reason": v["reason"],
                                            "look": v["look"], "speedup": v["speedup"], "session": sdir})
        save()
        return 0

    if a.step == "finish":
        cell["status"] = decide_status(cell)
        if a.local:
            cell["fingerprint"] = fingerprint_local()
        if cell["status"] in ("certified", "tau-provisional", "provisional"):
            cell["certified"] = now()
            cell["expires"] = (datetime.datetime.now() + datetime.timedelta(days=RULE["cert_days"])).isoformat(timespec="seconds")
        save()
        print("%s: status %s, cdc %s%s, expires %s" % (a.cell, cell["status"], cell["cdc"],
              " (target missed)" if cell.get("target_missed") else "", cell.get("expires")))
        return 0 if cell["status"] == "certified" else 3
    return 2


def fingerprint_local():
    """OS build, .NET, RAM and CPU microcode of this PC. (For a fleet PC the conductor fills it in: not automated yet.)"""
    import platform, subprocess
    fp = {"os_build": platform.version(), "dotnet": None, "kit_sha256": None, "microcode": None, "ram_mb": None,
          "cpu": platform.processor()}
    try:
        fp["dotnet"] = subprocess.run(["dotnet", "--version"], capture_output=True, text=True, timeout=30).stdout.strip() or None
    except (OSError, subprocess.TimeoutExpired):
        pass
    try:
        import idle
        fp["ram_mb"] = round(idle.free_mb()[1])
    except Exception:
        pass
    try:
        import winreg
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as k:
            fp["microcode"] = winreg.QueryValueEx(k, "Update Revision")[0].hex()
            fp["cpu"] = winreg.QueryValueEx(k, "ProcessorNameString")[0].strip()
    except Exception:
        pass
    return fp
