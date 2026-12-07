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
    # Heavy-tail gate: 48 blocks cannot certify a rig with frequent outlier blocks (the replay then claims a
    # detection rate the rig does not have). SD / robust SD is 1.0 for normal noise; a block more than 5 robust
    # SDs from the median is an outlier block.
    s = E.mad_sd(ys)
    med = E.median(ys)
    tail_ratio = sd / s if s else float("inf")
    max_dev = max(abs(y - med) for y in ys) / s if s else float("inf")
    flags = {"mean_ok": abs(mean) <= RULE["cert_mean_se"] * se, "sign_p_ok": sign_p > RULE["cert_sign_p"],
             "r1_flag": abs(r1) > 0.3, "tail_ok": tail_ratio <= RULE["cert_tail_ratio"] and max_dev <= RULE["cert_tail_block_s"],
             "cdc_found": cdc is not None, "segments_ok": alarms is not None and alarms <= 1}
    rec = {"blocks": n, "mean": mean, "se": se, "y": ys, "replay_alarm": row and row["alarm"],
           "replay_keep_at_cdc": row and row["keep_at_cdc"], "replay_keep_at_2cdc": row and row["keep_at_2cdc"],
           "unclear": row and row["unclear"], "segment_alarms": alarms, "table": table, "flags": flags,
           "tail_ratio": tail_ratio, "max_block_dev_s": max_dev,
           "pass": bool(flags["mean_ok"] and flags["sign_p_ok"] and flags["tail_ok"] and flags["cdc_found"] and flags["segments_ok"])}
    return {"aa": rec, "s": s, "s_sd": sd, "r1": r1, "sign_p": sign_p, "cdc": cdc}


def tau_from_builds(rows):
    """rows = [{theta, s, n}] of the six dead-code builds -> (tau point estimate, tau upper 80% bound).
    See estimator.tau_estimates: the interval of a build-mode session uses the upper bound."""
    return E.tau_estimates(rows)


def head_leak(lines, recipe):
    """Warm-up leaking into the timed window, from the runner's head_ms (time of the first tenth of the window).
    Per leg: (head_ms - what the head would cost at the rate of the rest) / ms. -> dict or None without head_ms."""
    import legrun
    tu = int(recipe.get("timed_units") or 0)
    hu = legrun.head_units(recipe)
    vals = []
    for ln in lines:
        for l in ln.get("legs") or []:
            if l.get("rc") == 0 and l.get("head_ms") and tu > hu and l["ms"] > l["head_ms"]:
                rest_rate = (l["ms"] - l["head_ms"]) / (tu - hu)
                vals.append((l["head_ms"] - rest_rate * hu) / l["ms"])
    if not vals:
        return None
    return {"legs": len(vals), "median": E.median(vals), "sd": E.mad_sd(vals), "max": max(vals), "head_units": hu}


def warm_verdict(head, w2w_verdict, w2w_reason, cdc):
    """(pass, note) of the warm-up check C0.
    The W vs 2W session must not be keep or slower. On top of that:
      with head_ms: the median leak must be at most head_leak_frac_of_cdc x CDC of the timed window;
      without it:   W vs 2W must END as below_cdc (its whole interval under the CDC). 'unclear' no longer passes:
                    a noisy cell used to pass exactly because it was noisy."""
    if w2w_verdict == "keep" or w2w_reason == "slower":
        return False, "W vs 2W shows a difference (%s): the warm-up is too short" % (w2w_reason,)
    if head is not None:
        lim = RULE["head_leak_frac_of_cdc"] * cdc
        if head["median"] > lim:
            return False, "the first tenth of the timed window costs %.2f%% of the window more than the rest (limit %.2f%%): warm-up leaks into it" % (100 * head["median"], 100 * lim)
        return True, "head leak %.3f%% of the window (limit %.2f%%)" % (100 * head["median"], 100 * lim)
    if w2w_reason != "below_cdc":
        return False, "the runner reports no head_ms and W vs 2W ended %s, not below_cdc: no evidence that the warm-up is long enough" % w2w_reason
    return True, "no head_ms; W vs 2W below the CDC"


def plant_truth(lines, arm="A"):
    """Median over the planted arm's legs of ln(1 + plant_ms / (ms - plant_ms)). None without plant_ms."""
    vals = []
    for ln in lines:
        for l in ln.get("legs") or []:
            if l.get("arm") == arm and l.get("rc") == 0 and l.get("plant_ms"):
                vals.append(math.log(1.0 + l["plant_ms"] / (l["ms"] - l["plant_ms"])))
    return E.median(vals) if vals else None


def plant_check(rows, delta, s_cert=None):
    """rows = [{dose, truth, theta, verdict, look, s, n}]. Returns (pass, notes).
    Accuracy is judged per dose on the mean theta of its sessions, with tolerance
    max(0.25 delta, 15% of truth, 2.5 standard errors): the spec's fixed tolerance alone is about one standard
    error of a 6-block session at s = 0.6 delta, so it would fail a correct rig about one time in three.
    The standard error uses the cell's certified s (48 A/A blocks) when given: the MAD of one 6-block session is
    too noisy and failed a perfect rig about one time in five."""
    def se_of(group):
        v = [(s_cert or r["s"] or 0.0) ** 2 / (0.955 * r["n"]) for r in group if r.get("n")]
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


def loosened(cell):
    """Idle limits of the cell that are looser than the rule's: such a cell is never certified."""
    idl, base, out = cell.get("idle") or {}, RULE["idle"], []
    for k in ("busy_max", "foreign_max", "canary_tol", "mem_canary_tol"):
        if k in base and idl.get(k, base[k]) > base[k] * (1 + 1e-9):
            out.append("%s %s > %s" % (k, idl[k], base[k]))
    if "foreign_names" in idl and not set(n.lower() for n in base["foreign_names"]) <= set(n.lower() for n in idl["foreign_names"]):
        out.append("foreign_names shortened")
    if idl.get("min_uptime_s", base["min_uptime_s"]) < base["min_uptime_s"]:
        out.append("min_uptime_s lowered")
    return out


def decide_status(cell):
    """certified / tau-provisional / provisional / none from the recorded steps."""
    if loosened(cell):
        return "none"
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


# ---------------------------------------------------------------- sessions of a step: made once, adopted on a re-run

def same_session(old, sid, cell_name, arm_a, arm_b, expect, fixed, rec):
    """Reasons an existing session.json is NOT the session this step would make now (empty list: adopt it).
    Compared: the id, the cell, both arms (build and environment), the plan (fixed, expect, mode) and the timed
    window. Build hashes are not compared here: the drive and the chunk check them where the legs run."""
    why = []
    if old.get("session") != sid:
        why.append("session id %r, wanted %r" % (old.get("session"), sid))
    if old.get("cell") != cell_name:
        why.append("cell %r" % old.get("cell"))
    if old.get("rule_id") != RULE["rule_id"]:
        why.append("rule %r" % old.get("rule_id"))
    for nm, want in (("A", arm_a), ("B", arm_b)):
        got = (old.get("arms") or {}).get(nm) or {}
        if got.get("build") != want["build"] or (got.get("env") or {}) != (want.get("env") or {}):
            why.append("arm %s is %s %s, wanted %s %s" % (nm, got.get("build"), got.get("env"), want["build"], want.get("env")))
    if old.get("fixed") != fixed or old.get("expect") != expect or old.get("mode") != rec["mode"]:
        why.append("plan differs (fixed %r expect %r mode %r)" % (old.get("fixed"), old.get("expect"), old.get("mode")))
    orec = old.get("recipe") or {}
    for k in ("runner", "presets", "weights", "q", "warm_units", "timed_units", "clock", "profile", "priority", "affinity", "quad_primer"):
        if orec.get(k) != rec.get(k):
            why.append("recipe %s is %r, the cell says %r" % (k, orec.get(k), rec.get(k)))
    return why


def open_session(cells, cell_name, sdir, sid, arm_a, arm_b, expect=None, fixed=None, recipe_over=None, log=print):
    """Make the session of a certification step, or ADOPT the folder when an interrupted run of the same step
    (same --stamp) left it there. -> the verdict already in the folder when the session is finished, else None."""
    import cogrig
    sp = os.path.join(sdir, "session.json")
    if not os.path.exists(sp):
        cogrig.make_session(cells, cell_name, sdir, sid, arm_a, arm_b, expect, False, fixed, recipe_over)
        return None
    with open(sp, encoding="utf-8") as fh:
        old = json.load(fh)
    cell, _ = cogrig.load_cell(cells, cell_name)
    why = same_session(old, sid, cell_name, arm_a, arm_b, expect, fixed, dict(cell["recipe"], **(recipe_over or {})))
    if why:
        cogrig.die("%s holds another session than this step would make (%s): use a new --stamp" % (sdir, "; ".join(why)))
    vp = os.path.join(sdir, "verdict.json")
    if os.path.exists(vp):
        try:
            with open(vp, encoding="utf-8") as fh:
                v = json.load(fh)
        except ValueError:
            v = None
        if v and v.get("status") == "final" and not v.get("infra") and v.get("session_sha256") == E.sha256_file(sp):
            log("certify: %s is finished (%s): its verdict is used, nothing is run again" % (sdir, v.get("reason")))
            return v
    n = len(E.read_blocks(os.path.join(sdir, "blocks.jsonl")))
    log("certify: adopting the interrupted session %s (%d lines so far)" % (sdir, n))
    return None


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

    print("certify %s: stamp %s (an interrupted step is resumed by the same command with --stamp %s)" % (a.step, stamp, stamp))

    def run(name, arm_a, arm_b, fixed=None, expect=None, recipe_over=None):
        sdir = os.path.join(work, "%s_%s" % (name, stamp))
        v = open_session(a.cells, a.cell, sdir, "%s/cert/%s_%s" % (a.cell, name, stamp), arm_a, arm_b, expect, fixed, recipe_over)
        if v is None:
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
        if len(ys) < 8:
            cogrig.die("pilot: the A/A session ended with %d of 8 blocks (%s / %s%s): nothing recorded; fix the cause and "
                       "repeat with a new --stamp" % (len(ys), v["verdict"], v["reason"],
                                                      "; dirty: %s" % v["dirty_dropped"][:3] if v.get("dirty_dropped") else ""), 30)
        legs = [l["wall_s"] for ln in lines for l in ln["legs"] if l.get("rc") == 0]
        leg_s = E.median(legs)
        rec = cell["recipe"]
        denv = dict((v.get("audit") or {}).get("dotnet_env") or {}, **{k: x for k, x in base_env.items() if k.upper().startswith(("DOTNET_", "COMPLUS_"))})
        head = head_leak(lines, rec)
        cell["pilot"] = {"leg_s": leg_s, "s": E.mad_sd(ys), "blocks": len(ys), "session": sdir, "head": head,
                         "noise": v.get("noise"), "dotnet_env": denv,
                         "tiered_compilation": denv.get("DOTNET_TieredCompilation", denv.get("COMPlus_TieredCompilation",
                                                        "0 (profile quiet)" if rec.get("profile") == "quiet" else "unset (runtime default: on)"))}
        need = cogrig.chunk_need(leg_s, 5 if rec.get("quad_primer") else 4)
        if need > rec.get("budget_s", rec["chunk_limit_s"] - 180):
            cell["pilot"]["rejected"] = "primer plus one quad needs %.0f s, over the chunk budget" % need
            save()
            cogrig.die(cell["pilot"]["rejected"], 3)
        if not rec.get("expected_leg_s"):
            rec["expected_leg_s"] = round(leg_s, 2)
        save()
        W = rec["warm_units"]
        v2, ys2, _, sdir2 = run("pilot_warm", arm(), arm(COGRIG_WARM_UNITS=2 * W), fixed=12)
        okw, note = warm_verdict(head, v2["verdict"], v2["reason"], cell["target"])
        bad = not okw
        cell["warm_check"] = {"verdict": v2["verdict"], "reason": v2["reason"], "theta": theta_of(v2), "warm_units": W,
                              "head": head, "note": note, "pass": okw, "session": sdir2}
        save()
        flags = (cell["pilot"]["noise"] or {}).get("flags") or []
        print("pilot: leg %.1f s, first s %.5f; tiered compilation: %s; noise flags: %s; warm-up: %s (%s)" % (
              leg_s, cell["pilot"]["s"], cell["pilot"]["tiered_compilation"], flags or "none",
              "FAIL - double --warm-units (cell new --force) and repeat the pilot" if bad else "pass", note))
        return 3 if bad else 0

    if a.step == "aa":
        v, ys, lines, sdir = run("aa", arm(), arm(), fixed=48, expect="identical")
        st = aa_stats(ys, cogrig.tau_of(cell))
        st["aa"]["session"] = sdir
        cell["aa_attempts"] = cell.get("aa_attempts", 0) + 1      # a C1 that is repeated until it passes is visible
        for k in ("aa", "s", "s_sd", "r1", "sign_p"):
            cell[k] = st[k]
        refs = [e for e in (drive.read_log(sdir) or []) if e.get("event") in ("reference", "reference_check")
                and e.get("canary_ms") and e.get("mem_canary_ms")]
        if refs:
            # the certified canaries: every later session's reference must agree with them within canary_tol /
            # mem_canary_tol. They are the MEDIAN of every chunk reference of the 48-block A/A (one per chunk process),
            # not the first one: the A/A's own spread is the state the cell was certified in. (nes-bench@ZIRCON
            # 2026-12-07: the memory canary climbed 2.398 -> 2.46 ms in the first 3 h of the A/A and stayed there for
            # 11 h; anchored on the first sample the certificate refused the very PC state it was measured in.)
            cell["canary"] = {"canary_ms": E.median([e["canary_ms"] for e in refs]),
                              "mem_canary_ms": E.median([e["mem_canary_ms"] for e in refs]),
                              "n": len(refs), "first": {"canary_ms": refs[0]["canary_ms"], "mem_canary_ms": refs[0]["mem_canary_ms"]},
                              "session": sdir}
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
        # Two true nulls. Default: the same build with COGRIG_NULL=1 (a switch the build reads and ignores).
        # --null-build DIR: a second build of the same source plus one method nothing calls (the cross-build null):
        # its bytes differ, its behaviour must not. That one session runs in build mode whatever the cell's mode.
        nb = getattr(a, "null_build", None)
        if nb:
            v, ys, _, sdir = run("nullx", arm(), arm(build=nb), fixed=16, expect="identical", recipe_over={"mode": "build"})
        else:
            v, ys, _, sdir = run("null", arm(), arm(COGRIG_NULL=1), fixed=16, expect="identical")
        th = theta_of(v)
        ok = v["verdict"] != "keep" and v["reason"] != "slower" and th is not None and abs(th) < E.phi_of(cell["cdc"]) / 2
        iv = v.get("log") or {}
        cell["null_switch"] = {"kind": "cross_build" if nb else "env_switch", "build_b": nb, "verdict": v["verdict"], "reason": v["reason"],
                               "theta": th, "L": iv.get("L"), "U": iv.get("U"), "s_session": iv.get("s_session"),
                               "blocks": len(ys), "pass": ok, "session": sdir}
        print("null (%s): theta %s [%s, %s], limit |theta| < %.5f: %s" % (cell["null_switch"]["kind"], th, iv.get("L"), iv.get("U"),
              E.phi_of(cell["cdc"]) / 2, "pass" if ok else "FAIL"))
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
        tau, tau_u = tau_from_builds(rows)
        d_, ph = E.delta_of(cell["cdc"]), E.phi_of(cell["cdc"])
        T = E.fixed_T(12)
        for r in rows:
            vv, rr, _, _, _ = E.decide(r["y"], T, d_, ph, tau_u, final=True)
            r["alarm_with_tau"] = vv == "keep" or rr == "slower"
        cell["builds"] = rows
        cell["tau"] = tau
        cell["tau_upper80"] = tau_u     # this one goes into every build-mode interval of the cell
        ok = all(r["identical"] and not r["alarm_with_tau"] for r in rows)
        if (cell.get("aa") or {}).get("y"):
            st = aa_stats(cell["aa"]["y"], tau_u)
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
        print("builds: tau %.5f  upper80 %.5f (used)  cdc %s  %s" % (tau, tau_u, cell["cdc"], "pass" if ok else "FAIL"))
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
            v = open_session(a.cells, a.cell, sdir, "%s/cert/%s" % (a.cell, sdir_name),
                             arm(COGRIG_PLANT=1, COGRIG_PLANT_ITERS=int(round(dose * a.plant_iters))), arm(), None, fixed)
            if v is None:
                v = drive.drive_local(sdir, a.cells) if a.local else drive.drive_pc(sdir, a.cells, pc, a.lease)
            print(drive.summary(v))
            if v["infra"]:
                cogrig.die("certify plant: infra result %s in %s; nothing recorded (repeat with the same --stamp to go on)" % (v["reason"], sdir), 30)
            lines = E.read_blocks(os.path.join(sdir, "blocks.jsonl"))
            rows.append({"dose": dose, "truth": plant_truth(lines, "A"), "theta": theta_of(v), "verdict": v["verdict"],
                         "reason": v["reason"], "look": v["look"], "s": (v.get("log") or {}).get("s_session"),
                         "n": v["blocks"].get("used"), "session": sdir})
        ok, notes = plant_check(rows, d_, cell.get("s"))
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
        pa, pb = cogrig.parse_arm(a.a), cogrig.parse_arm(a.b)
        # a known pair of two builds runs in build mode whatever the cell's mode (the cell's tau bound applies)
        over = {"mode": "build"} if pa["build"] != pb["build"] else None
        v, ys, _, sdir = run("pair_" + (a.pair_name or "x"), pa, pb, recipe_over=over)
        iv = v.get("interval") or {}
        rec = {"name": a.pair_name, "a": pa["build"], "b": pb["build"], "verdict": v["verdict"], "reason": v["reason"],
               "look": v["look"], "speedup": v["speedup"], "ratio": v.get("ratio"), "ratio_lo": iv.get("ratio_lo"),
               "ratio_hi": iv.get("ratio_hi"), "blocks": len(ys), "identical": (v.get("identity") or {}).get("same"), "session": sdir}
        cell["pairs"] = [p for p in cell.get("pairs") or [] if p.get("session") != sdir] + [rec]
        print("pair %s: speedup %s (ratio B/A %s [%s, %s]), %s / %s, look %s, outputs identical: %s" % (
              a.pair_name, v["speedup"], v.get("ratio"), iv.get("ratio_lo"), iv.get("ratio_hi"), v["verdict"], v["reason"], v["look"], rec["identical"]))
        save()
        return 0

    if a.step == "finish":
        cell["status"] = decide_status(cell)
        if loosened(cell):
            print("%s has loosened idle limits (%s): it is never certified" % (a.cell, "; ".join(loosened(cell))))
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
