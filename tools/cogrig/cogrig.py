"""cogrig: the shared timing rig of the cognitive climb (RIG-TIMING). See README.md.

    python -I tools/cogrig/cogrig.py cell new | session | chunk | verdict | drive | certify | replay | idle | selftest
"""
import argparse, datetime, hashlib, json, math, os, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import audit                   # noqa: E402
import estimator as E          # noqa: E402
import schedule as S           # noqa: E402

RULE = E.RULE
CELLS = os.environ.get("COGRIG_CELLS", "C:/BrokenNes-work/cog/cells")


def now():
    return datetime.datetime.now().isoformat(timespec="seconds")


def die(msg, rc=2):
    sys.stderr.write("cogrig: %s\n" % msg)
    sys.exit(rc)


def cell_path(cells, name):
    return os.path.join(cells, name + ".json")


def load_cell(cells, name):
    p = cell_path(cells, name)
    if not os.path.exists(p):
        die("no cell file %s (make it with: cogrig.py cell new)" % p)
    with open(p, encoding="utf-8") as fh:
        return json.load(fh), p


def save_json(path, obj):
    audit.save_json_atomic(path, obj)


# ---------------------------------------------------------------- cell new

def cmd_cell_new(a):
    presets = [p for p in a.presets.split(",") if p]
    if not presets:
        die("give --presets")
    if not 1 <= a.q <= RULE["q_max"]:
        die("--q must be 1..%d" % RULE["q_max"])
    weights = [float(w) for w in a.weights.split(",")] if a.weights else [1.0 / len(presets)] * len(presets)
    if len(weights) != len(presets) or abs(sum(weights) - 1) > 1e-6:
        die("--weights needs one weight per preset, summing to 1")
    budget = a.chunk_limit - 180
    quad_legs = 4 if a.no_quad_primer else 5
    if a.leg_s:
        need = chunk_need(a.leg_s, quad_legs)
        if need > budget:
            die("rejected: the primer plus one quad needs about %.0f s, the chunk budget is %d s "
                "(shorten the window or raise --chunk-limit)" % (need, budget), 3)
    # Without --leg-s the pilot measures the leg and applies the same check; and a chunk never starts a leg that
    # cannot end before the job's hard limit, so an over-long cell loses quads, never overruns the job.
    target = a.target if a.target else (0.02 if a.clock == "wall" and a.threaded else 0.01)
    cell = {"schema": 1, "cell": a.cell, "pc": a.pc, "cpu": a.cpu, "rule_id": RULE["rule_id"],
            "recipe": {"runner": a.runner, "runner_sha256": hashlib.sha256(a.runner.encode("utf-8")).hexdigest(),
                       "presets": presets, "weights": weights, "warm_units": a.warm_units, "timed_units": a.timed_units,
                       "clock": a.clock, "mode": a.mode, "profile": a.profile, "q": a.q, "priority": a.priority,
                       "affinity": a.affinity, "chunk_limit_s": a.chunk_limit, "budget_s": budget,
                       "expected_leg_s": a.leg_s, "min_free_mb": a.min_free_mb, "quad_primer": not a.no_quad_primer},
            "idle": {"busy_max": a.busy_max, "foreign_max": a.foreign_max, "min_free_mb": a.min_free_mb,
                     "canary_tol": a.canary_tol},
            "s": None, "s_sd": None, "r1": None, "sign_p": None, "tau": 0.0, "tau_upper80": 0.0, "canary": None,
            "cdc": target, "target": target, "target_missed": False, "keep_floor": RULE["keep_floor_frac"] * E.delta_of(target),
            "aa": None, "warm_check": None, "null_switch": None, "builds": [], "plant": [], "pairs": [],
            "sentinel": {"n": 0, "alarms": 0}, "fingerprint": None,
            "status": "none", "certified": None, "expires": None, "created": now()}
    for k in ("foreign_names", "retry_wait_s", "retries", "sample_s", "min_uptime_s"):
        v = getattr(a, k)
        if v is not None:
            cell["idle"][k] = [x for x in v.split(",") if x] if k == "foreign_names" else v
    p = cell_path(a.cells, "%s@%s" % (a.cell, a.pc))
    if os.path.exists(p) and not a.force:
        die("%s exists (a recipe change is a new cell or --force, which drops its certificate)" % p)
    save_json(p, cell)
    print(p)
    return 0


# ---------------------------------------------------------------- session

def parse_arm(spec):
    build, env = None, {}
    for part in spec.split(";"):
        if part.startswith("build="):
            build = part[6:]
        elif part.startswith("env="):
            for kv in part[4:].split(","):
                if kv:
                    k, _, v = kv.partition("=")
                    env[k] = v
        elif part:
            die("bad arm part %r (use build=DIR[;env=K=V,K=V])" % part)
    if not build:
        die("an arm needs build=")
    return {"build": build, "exe_sha256": build_sha(build), "env": env}


def build_sha(build):
    """sha256 of the build as it is on THIS PC (audit.build_sha), or None when the path is not here. For a fleet
    session `drive --pc` fills it from the PC before the first leg; the chunk checks it again where the legs run."""
    return audit.build_sha(build)


def chunk_need(leg_s, quad_legs=5):
    """Seconds a chunk needs for the two chunk primer legs and one quad."""
    return 2 * leg_s + quad_legs * leg_s + 2 * RULE["idle"]["sample_s"] + 30


def make_session(cells, cell_name, sdir, session_id, arm_a, arm_b, expect=None, guard=False, fixed=None,
                 recipe_over=None):
    cell, cpath = load_cell(cells, cell_name)
    rec = dict(cell["recipe"], **(recipe_over or {}))
    if os.path.exists(os.path.join(sdir, "session.json")):
        die("%s already holds a session: a second measurement is a new session (new folder)" % sdir)
    mode = rec["mode"]
    if mode == "switch" and arm_a["build"] != arm_b["build"]:
        die("cell mode is 'switch' (one exe, two environments) but the arms name two builds; use a 'build' mode cell")
    nblocks = fixed or RULE["looks"][-1]
    seed, sched = S.build(session_id, rec["presets"], rec["q"], nblocks)
    plan = E.plan_looks(fixed=fixed)
    cdc = cell["cdc"]
    session = {"schema": 1, "rule_id": RULE["rule_id"], "session": session_id, "cell": cell_name,
               "cert_sha256": E.cert_core_sha(cell), "mode": mode, "clock": rec["clock"],
               "arms": {"A": arm_a, "B": arm_b}, "runner": rec["runner"],
               "presets": rec["presets"], "weights": rec["weights"], "q": rec["q"], "seed": seed, "schedule": sched,
               "looks": [p[0] for p in plan], "T": [p[1] for p in plan],
               "cdc": cdc, "delta": E.delta_of(cdc), "phi": E.phi_of(cdc),
               # build mode: the UPPER 80% bound of the build-layout term goes into the interval, not the point estimate
               "tau": (cell.get("tau_upper80") or 0.0) if mode == "build" else 0.0,
               "canary_ref": cell.get("canary"),
               "expect": expect, "guard": bool(guard), "fixed": fixed,
               "chunk_limit_s": rec["chunk_limit_s"], "budget_s": rec.get("budget_s", rec["chunk_limit_s"] - 180),
               "recipe": rec, "idle": cell["idle"], "created": now()}
    os.makedirs(sdir, exist_ok=True)
    sp = os.path.join(sdir, "session.json")
    save_json(sp, session)
    return sp, E.sha256_file(sp)


def cmd_session(a):
    t = os.path.abspath(a.ticket)
    name = a.name or "m1"
    sdir = os.path.join(t, "rig" if not a.name else "rig-" + a.name)
    parts = t.replace("\\", "/").rstrip("/").split("/")
    sid = a.id or "%s/%s/%s" % (parts[-2], parts[-1], name)
    sp, sha = make_session(a.cells, a.cell, sdir, sid, parse_arm(a.a), parse_arm(a.b), a.expect, a.guard, a.fixed)
    print("%s\nsha256 %s" % (sp, sha))
    return 0


# ---------------------------------------------------------------- chunk / verdict / drive

def cmd_chunk(a):
    import chunk
    return chunk.run_chunk(a.session, a.budget_s, max_quads=a.max_quads)


def cmd_buildsha(a):
    print("COGRIG-BUILDSHA %s" % (audit.build_sha(a.build) or "none"))
    return 0


def cmd_rigsha(a):
    print("COGRIG-RIGSHA %s" % audit.rig_sha())
    return 0


def cmd_pack(a):
    print("COGRIG-PACK " + json.dumps(audit.pack(a.session), separators=(",", ":"), sort_keys=True))
    return 0


def tsv_verdict(path, cdc, out):
    """Old data: rows 'block arm ms'. Each block's value is mean ln A - mean ln B. One fixed look, always provisional."""
    blocks = {}
    with open(path, encoding="utf-8") as fh:
        for raw in fh:
            p = raw.split()
            if len(p) < 3 or raw.lstrip().startswith("#"):
                continue
            try:
                ms = float(p[2])
            except ValueError:
                continue
            blocks.setdefault(p[0], {}).setdefault(p[1].upper(), []).append(math.log(ms))
    ys = []
    for b, arms in blocks.items():
        if not arms.get("A") or not arms.get("B"):
            die("tsv block %s lacks an arm" % b)
        ys.append(sum(arms["A"]) / len(arms["A"]) - sum(arms["B"]) / len(arms["B"]))
    n = len(ys)
    T = E.fixed_T(n)
    d, ph = E.delta_of(cdc), E.phi_of(cdc)
    v, r, th, L, U = E.decide(ys, T, d, ph, final=True)

    def fin(x):
        return None if math.isinf(x) else x
    res = {"schema": 1, "rule_id": RULE["rule_id"], "session": "tsv:" + os.path.basename(path), "status": "final",
           "verdict": v, "reason": r, "infra": False, "provisional": True, "fixed": n, "blocks": {"clean": n, "used": n},
           "ratio": round(math.exp(-th), 6), "gain": round(1 - math.exp(-th), 6), "speedup": round(math.exp(th), 6),
           "interval": {"ratio_lo": None if math.isinf(U) else round(math.exp(-U), 6),
                        "ratio_hi": None if math.isinf(L) else round(math.exp(-L), 6), "method": "signed-rank/Walsh",
                        "coverage": "single look, >= 95% two-sided", "includes_tau": False, "T": T},
           "log": {"theta": th, "L": fin(L), "U": fin(U), "delta": d, "phi": ph, "tau": 0.0, "s_session": E.mad_sd(ys)},
           "certificate": {"status": "none", "cdc": cdc, "note": "tsv input: order was not randomised by the rig"},
           "regression": bool(U < 0 and th <= -ph), "when": now()}
    if out:
        save_json(out, res)
    return res


def cmd_verdict(a):
    import drive
    if a.tsv:
        v = tsv_verdict(a.tsv, a.cdc, a.out)
        print("cogrig verdict (tsv, provisional): %s (%s) ratio B/A %.4f [%s, %s] n=%d" % (
            v["verdict"].upper(), v["reason"], v["ratio"], v["interval"]["ratio_lo"], v["interval"]["ratio_hi"], v["fixed"]))
        return E.exit_code(v)
    if not a.session:
        die("give --session DIR or --tsv FILE")
    try:
        v = drive.write_verdict(a.session, a.cells, a.out)
    except (E.Refused, audit.PullError) as e:
        die("refused: %s" % e)
    print(drive.summary(v))
    return E.exit_code(v)


def cmd_drive(a):
    import drive
    if a.local == bool(a.pc):
        die("give --local or --pc PC --lease TOKEN")
    if a.pc and not a.lease:
        die("--pc needs --lease TOKEN (the conductor claims it with lease.py)")
    try:
        v = drive.drive_local(a.session, a.cells, a.budget_s) if a.local else drive.drive_pc(a.session, a.cells, a.pc, a.lease)
    except (E.Refused, audit.PullError) as e:
        die("refused: %s" % e)
    print(drive.summary(v))
    return E.exit_code(v)


def cmd_certify(a):
    import certify
    return certify.main(a)


def tau_of(cell):
    return (cell.get("tau_upper80") or 0.0) if cell["recipe"]["mode"] == "build" else 0.0


def cmd_replay(a):
    cell, _ = load_cell(a.cells, a.cell)
    ys = (cell.get("aa") or {}).get("y")
    if not ys:
        die("cell %s has no stored A/A blocks (run certify --step aa)" % a.cell)
    if a.shift_cdc is not None:
        r = E.replay(ys, a.cdc or cell["cdc"], 2000, tau_of(cell), a.shift_cdc)
        print(json.dumps(r, indent=1))
        return 0
    cdc, table = E.certify_cdc(ys, tau_of(cell))
    print(json.dumps({"cdc": cdc, "table": table}, indent=1))
    return 0


def cmd_idle(a):
    import idle
    cfg = dict(RULE["idle"])
    if a.survey:
        idle.survey(a.survey, cfg)
        return 0
    p = idle.RealProbe(cfg)
    s = p.sample()
    c = p.canaries()
    s.update(canary_ms=c[0], mem_canary_ms=c[1], ncpu=idle.ncpu(),
             host=p.host(), priority=audit.priority_class(), ok=not idle.pre_check(s, None, None, dict(cfg), 0))
    print(json.dumps(s, indent=1))
    return 0 if s["ok"] else 1


def cmd_selftest(a):
    import selftest
    return selftest.main(a)


def main(argv=None):
    ap = argparse.ArgumentParser(prog="cogrig.py", description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--cells", default=CELLS, help="folder of the cell files (default %s)" % CELLS)
    sub = ap.add_subparsers(dest="cmd", required=True)

    pc = sub.add_parser("cell").add_subparsers(dest="sub", required=True)
    p = pc.add_parser("new")
    p.add_argument("cell"); p.add_argument("--pc", required=True); p.add_argument("--runner", required=True)
    p.add_argument("--presets", required=True); p.add_argument("--weights")
    p.add_argument("--clock", choices=("cpu", "wall"), required=True)
    p.add_argument("--warm-units", type=int, required=True); p.add_argument("--timed-units", type=int, required=True)
    p.add_argument("--mode", choices=("switch", "build"), default="switch")
    p.add_argument("--profile", choices=("ship", "quiet"), default="ship")
    p.add_argument("--min-free-mb", type=int, required=True)
    p.add_argument("--q", type=int, default=1); p.add_argument("--chunk-limit", type=int, default=1200)
    p.add_argument("--leg-s", type=float, help="expected seconds per leg (checked against the chunk budget)")
    p.add_argument("--target", type=float, help="target CDC (default 0.01; 0.02 with --threaded)")
    p.add_argument("--threaded", action="store_true"); p.add_argument("--cpu")
    p.add_argument("--priority", choices=("normal", "high"), default="normal"); p.add_argument("--affinity", type=int)
    p.add_argument("--busy-max", type=float, default=RULE["idle"]["busy_max"])
    p.add_argument("--foreign-max", type=float, default=RULE["idle"]["foreign_max"])
    p.add_argument("--canary-tol", type=float, default=RULE["idle"]["canary_tol"])
    p.add_argument("--foreign-names", dest="foreign_names", help="comma list of workload process names ('' = none)")
    p.add_argument("--retry-wait-s", dest="retry_wait_s", type=float); p.add_argument("--retries", type=int)
    p.add_argument("--sample-s", dest="sample_s", type=float); p.add_argument("--min-uptime-s", dest="min_uptime_s", type=float)
    p.add_argument("--force", action="store_true")
    p.add_argument("--no-quad-primer", dest="no_quad_primer", action="store_true",
                   help="no discarded leg before each quad (only for a cell whose pilot shows no first-leg effect)")
    p.set_defaults(fn=cmd_cell_new)

    p = sub.add_parser("session")
    p.add_argument("--cell", required=True); p.add_argument("--ticket", required=True)
    p.add_argument("--a", required=True); p.add_argument("--b", required=True)
    p.add_argument("--expect", choices=("identical", "different")); p.add_argument("--guard", action="store_true")
    p.add_argument("--fixed", type=int); p.add_argument("--name"); p.add_argument("--id")
    p.set_defaults(fn=cmd_session)

    p = sub.add_parser("chunk"); p.add_argument("--session", required=True); p.add_argument("--budget-s", type=int)
    p.add_argument("--max-quads", type=int, help="stop after this many quads (it can only end a chunk earlier)")
    p.set_defaults(fn=cmd_chunk)
    p = sub.add_parser("buildsha", help="sha256 of a build as it is on this PC"); p.add_argument("build")
    p.set_defaults(fn=cmd_buildsha)
    p = sub.add_parser("rigsha", help="version (manifest sha256) of this rig code"); p.set_defaults(fn=cmd_rigsha)
    p = sub.add_parser("pack", help="manifest (sha256, bytes, lines) of a session folder, for the verified pull-back")
    p.add_argument("--session", required=True); p.set_defaults(fn=cmd_pack)
    p = sub.add_parser("verdict"); p.add_argument("--session"); p.add_argument("--out"); p.add_argument("--tsv")
    p.add_argument("--cdc", type=float, default=0.01, help="CDC for --tsv input")
    p.set_defaults(fn=cmd_verdict)
    p = sub.add_parser("drive"); p.add_argument("--session", required=True); p.add_argument("--pc"); p.add_argument("--lease")
    p.add_argument("--local", action="store_true"); p.add_argument("--budget-s", type=int)
    p.set_defaults(fn=cmd_drive)
    p = sub.add_parser("certify"); p.add_argument("--cell", required=True)
    p.add_argument("--step", required=True, choices=("pilot", "aa", "null", "builds", "plant", "pairs", "finish"))
    p.add_argument("--lease"); p.add_argument("--local", action="store_true")
    p.add_argument("--build", help="the base build (path on the PC)"); p.add_argument("--env", help="K=V,K=V for both arms")
    p.add_argument("--variants", help="builds step: comma list name=DIR of the dead-code builds")
    p.add_argument("--plant-iters", type=int, help="plant step: COGRIG_PLANT_ITERS that costs 1.0 x delta")
    p.add_argument("--null-build", dest="null_build", help="null step: a second build with one dead method (the cross-build null) instead of COGRIG_NULL=1")
    p.add_argument("--a"); p.add_argument("--b"); p.add_argument("--pair-name")
    p.add_argument("--stamp", help="name suffix of the certification sessions (default: the time)")
    p.add_argument("--work", help="folder for the certification sessions (default <cells>/<cell>.cert)")
    p.set_defaults(fn=cmd_certify)
    p = sub.add_parser("replay"); p.add_argument("--cell", required=True); p.add_argument("--shift-cdc", type=float)
    p.add_argument("--cdc", type=float)
    p.set_defaults(fn=cmd_replay)
    p = sub.add_parser("idle"); p.add_argument("--survey", type=int)
    p.set_defaults(fn=cmd_idle)
    p = sub.add_parser("selftest"); p.add_argument("--quick", action="store_true"); p.add_argument("--full", action="store_true")
    p.add_argument("--only", help="exact | cross | sim | null | tau | cert | unit | e2e (comma list)"); p.add_argument("--out")
    p.add_argument("--seed", type=int, default=20261204)
    p.set_defaults(fn=cmd_selftest)
    a = ap.parse_args(argv)
    return a.fn(a) or 0


if __name__ == "__main__":
    sys.exit(main())
