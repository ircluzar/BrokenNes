"""cogrig estimator and rule (first cogrig-hl1, now rule.json's rule_id): quad value, Walsh averages, Hodges-Lehmann, exact signed-rank
counts, the sequential decision table, the session judge and the A/A replay. Standard library only.

Sign convention: every value is a log ratio, positive = arm B is faster.
"""
import hashlib, json, math, os, random

HERE = os.path.dirname(os.path.abspath(__file__))
with open(os.path.join(HERE, "rule.json"), encoding="utf-8") as _fh:
    RULE = json.load(_fh)


class Refused(Exception):
    """The input breaks the pre-registration (blocks outside the schedule, an unplanned look, a changed session)."""


# ---------------------------------------------------------------- basic statistics

def quad_value(order, ms):
    """order 'ABBA' or 'BAAB', ms = the 4 leg times in run order. y = mean ln A - mean ln B."""
    a = [math.log(m) for o, m in zip(order, ms) if o == "A"]
    b = [math.log(m) for o, m in zip(order, ms) if o == "B"]
    if len(a) != 2 or len(b) != 2:
        raise ValueError("a quad has two legs per arm")
    return 0.5 * (a[0] + a[1]) - 0.5 * (b[0] + b[1])


def twin_spread(order, ms):
    a = [math.log(m) for o, m in zip(order, ms) if o == "A"]
    b = [math.log(m) for o, m in zip(order, ms) if o == "B"]
    return max(abs(a[0] - a[1]), abs(b[0] - b[1]))


def walsh(ys):
    n = len(ys)
    w = [(ys[i] + ys[j]) * 0.5 for i in range(n) for j in range(i, n)]
    w.sort()
    return w


def median_sorted(s):
    m = len(s)
    return s[m // 2] if m % 2 else 0.5 * (s[m // 2 - 1] + s[m // 2])


def median(v):
    return median_sorted(sorted(v))


def hodges_lehmann(ys):
    return median_sorted(walsh(ys))


def mad_sd(ys):
    """1.4826 * median absolute deviation from the median."""
    if not ys:
        return None
    m = median(ys)
    return 1.4826 * median([abs(y - m) for y in ys])


def subset_sum_counts(n):
    """c[s] = number of subsets of {1..n} whose sum is s (the exact null distribution of the signed-rank sum)."""
    top = n * (n + 1) // 2
    c = [0] * (top + 1)
    c[0] = 1
    for k in range(1, n + 1):
        for s in range(top, k - 1, -1):
            c[s] += c[s - k]
    return c


def level(n, T):
    """(count, 2**n): exact one-sided null probability that at most T Walsh averages are <= 0."""
    c = subset_sum_counts(n)
    return sum(c[:T + 1]), 2 ** n


def fixed_T(n, alpha=None):
    """Largest T whose exact one-sided level is <= alpha, for a single fixed look at n blocks. -1: none."""
    alpha = RULE["fixed_alpha_one_sided"] if alpha is None else alpha
    c = subset_sum_counts(n)
    tot, cum, T = 2 ** n, 0, -1
    for s, v in enumerate(c):
        cum += v
        if cum > alpha * tot:
            break
        T = s
    return T


def interval(ys, T, tau=0.0, c_tau=None):
    """(theta, L, U, L_raw, U_raw). T < 0 means no interval exists at this n: bounds are infinite."""
    c_tau = RULE["c_tau"] if c_tau is None else c_tau
    w = walsh(ys)
    M = len(w)
    theta = median_sorted(w)
    if T < 0 or 2 * T >= M:
        return theta, -math.inf, math.inf, -math.inf, math.inf
    lr, ur = w[T], w[M - 1 - T]
    if tau:
        e = (c_tau * tau) ** 2
        return theta, theta - math.sqrt((theta - lr) ** 2 + e), theta + math.sqrt((ur - theta) ** 2 + e), lr, ur
    return theta, lr, ur, lr, ur


def delta_of(cdc):
    return -math.log(1.0 - cdc)


def phi_of(cdc):
    return RULE["keep_floor_frac"] * delta_of(cdc)


# ---------------------------------------------------------------- the decision table

def decide(ys, T, delta, phi, tau=0.0, final=False, guard_fail=False):
    """Rows 3-7 of the rule at one look. Returns (verdict, reason, theta, L, U); verdict None = continue."""
    theta, L, U, _, _ = interval(ys, T, tau)
    if L > 0 and theta >= phi and not guard_fail:
        return "keep", "keep", theta, L, U
    if U < 0:
        return "revert", "slower", theta, L, U
    if U < delta:
        return "revert", "below_cdc", theta, L, U
    if not final:
        return None, None, theta, L, U
    return "unclear", ("real_below_floor" if L > 0 else "straddles"), theta, L, U


def plan_looks(looks=None, Ts=None, fixed=None):
    """The (n, T) pairs of a session. fixed N = one look at N with the exact 2.5% one-sided threshold."""
    if fixed:
        return [(int(fixed), fixed_T(int(fixed)))]
    looks = RULE["looks"] if looks is None else looks
    Ts = RULE["T"] if Ts is None else Ts
    return list(zip(looks, Ts))


def sequential(ys, delta, phi, tau=0.0, plan=None):
    """Run the looks over block values in completion order.
    Returns dict(verdict, reason, look, n, theta, L, U); verdict None when more blocks are needed."""
    plan = plan or plan_looks()
    out = {"verdict": None, "reason": None, "look": None, "n": 0, "theta": None, "L": None, "U": None}
    for i, (n, T) in enumerate(plan):
        if len(ys) < n:
            break
        v, r, th, L, U = decide(ys[:n], T, delta, phi, tau, final=(i == len(plan) - 1))
        out = {"verdict": v, "reason": r, "look": i, "n": n, "theta": th, "L": L, "U": U}
        if v:
            break
    return out


def decide_at(ys, n, delta, phi, tau=0.0, plan=None):
    """A look at exactly n blocks. Refused unless n is a planned look."""
    plan = plan or plan_looks()
    for i, (pn, T) in enumerate(plan):
        if pn == n:
            if len(ys) < n:
                raise Refused("look at %d blocks asked with only %d clean blocks" % (n, len(ys)))
            return decide(ys[:n], T, delta, phi, tau, final=(i == len(plan) - 1))
    raise Refused("unplanned look at n=%d (planned: %s)" % (n, [p[0] for p in plan]))


# ---------------------------------------------------------------- session judge

def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def cert_core_sha(cell):
    """Hash of the parts of a cell file a verdict depends on (the recipe, the idle limits, the certified numbers).
    Sentinel counters and notes may change without touching it."""
    core = {k: cell.get(k) for k in ("cell", "pc", "rule_id", "recipe", "idle", "cdc", "tau", "tau_upper80", "s", "canary",
                                     "status", "certified")}
    return hashlib.sha256(json.dumps(core, sort_keys=True).encode("utf-8")).hexdigest()


def read_blocks(path):
    """The lines of blocks.jsonl. A line that does not parse is tolerated only as the LAST line (the torn tail of a
    killed chunk: lines are written whole and fsynced, so only the tail can be torn). Anywhere else it raises
    Refused: a damaged file must never be judged as if it were a shorter one."""
    lines = []
    if not os.path.exists(path):
        return lines
    with open(path, encoding="utf-8", errors="replace") as fh:
        raws = [r.strip() for r in fh]
    raws = [(i, r) for i, r in enumerate(raws) if r]
    for k, (i, raw) in enumerate(raws):
        try:
            obj = json.loads(raw)
            if not isinstance(obj, dict):
                raise ValueError("not an object")
        except ValueError:
            if k == len(raws) - 1:
                break
            raise Refused("blocks.jsonl line %d does not parse and is not the last line: the file is damaged" % (i + 1))
        lines.append(obj)
    return lines


def _legs_ok(line):
    legs = line.get("legs") or []
    return len(legs) == 4 and all(l.get("rc") == 0 and isinstance(l.get("ms"), (int, float)) and l["ms"] > 0 for l in legs)


def check_session(session):
    """The session must carry the frozen rule. Raises Refused."""
    if session.get("rule_id") != RULE["rule_id"]:
        raise Refused("session rule_id %r is not %r" % (session.get("rule_id"), RULE["rule_id"]))
    if session.get("fixed"):
        want = plan_looks(fixed=session["fixed"])
        if [session["fixed"]] != session.get("looks") or [want[0][1]] != session.get("T"):
            raise Refused("fixed session does not carry the exact threshold for n=%s" % session["fixed"])
    elif session.get("looks") != RULE["looks"] or session.get("T") != RULE["T"]:
        raise Refused("session looks/T differ from rule %s: unplanned looks are refused" % RULE["rule_id"])
    d = delta_of(session["cdc"])
    if abs(session["delta"] - d) > 1e-9 or abs(session["phi"] - RULE["keep_floor_frac"] * d) > 1e-9:
        raise Refused("session delta/phi do not follow from its cdc")


def pc_of(session):
    return session["cell"].split("@")[-1] if "@" in session["cell"] else None


def audit_lines(session, lines, session_sha):
    """Who measured what, read from the blocks lines themselves. Raises Refused when a line lacks the session hash
    or the rig record, when the host is not the cell's PC, or when hosts, build hashes, rig code or the inherited
    runtime variables are mixed inside one session."""
    if not session_sha:
        raise Refused("no session hash given: a verdict needs the sha256 of session.json")
    pc = pc_of(session)
    hosts, builds, rigs, envs, pys, prios, probes, legprio = [], [], [], [], [], [], [], []

    def add(lst, v):
        if v not in lst:
            lst.append(v)
    for idx, ln in enumerate(lines):
        sh = ln.get("session_sha256")
        if not sh:
            raise Refused("blocks line %d has no session_sha256: it cannot be tied to this session.json" % idx)
        if sh != session_sha:
            raise Refused("blocks line %d was measured under another session.json (hash differs)" % idx)
        rig = ln.get("rig")
        if not isinstance(rig, dict) or not rig.get("host"):
            raise Refused("blocks line %d has no measured host (rig record missing)" % idx)
        if not pc or str(rig["host"]).upper() != pc.upper():
            raise Refused("blocks line %d was measured on %s, the cell is on %s" % (idx, rig["host"], pc))
        bs = rig.get("build_sha")
        if not isinstance(bs, dict) or not bs.get("A") or not bs.get("B"):
            raise Refused("blocks line %d has no build hashes measured on the PC" % idx)
        add(hosts, str(rig["host"]).upper())
        add(builds, {"A": bs["A"], "B": bs["B"]})
        add(rigs, rig.get("rig_sha"))
        add(envs, rig.get("dotnet_env") or {})
        add(pys, rig.get("python"))
        add(prios, rig.get("priority"))
        add(probes, rig.get("probe"))
        for l in ln.get("legs") or []:
            add(legprio, l.get("priority"))
    if len(hosts) > 1:
        raise Refused("mixed hosts in one session: %s" % ", ".join(hosts))
    if len(builds) > 1:
        raise Refused("the build hashes changed during the session (a build was replaced under the same name)")
    if len(rigs) > 1:
        raise Refused("the rig code changed during the session (rig_sha differs between lines)")
    if len(envs) > 1:
        raise Refused("the inherited DOTNET_*/COMPlus_* variables changed during the session")
    arms = {}
    for arm in ("A", "B"):
        a = session["arms"][arm]
        measured = builds[0][arm] if builds else None
        reg = a.get("exe_sha256")
        if reg and measured and reg != measured:
            raise Refused("arm %s: the build measured on the PC (sha256 %s..) is not the registered one (%s..): stale or "
                          "replaced build %s" % (arm, measured[:12], reg[:12], a["build"]))
        arms[arm] = {"build": a["build"], "exe_sha256": measured, "registered_sha256": reg, "env": a.get("env") or {}}
    return {"host": hosts[0] if hosts else None, "arms": arms, "rig_sha_chunk": rigs[0] if rigs else None,
            "dotnet_env": envs[0] if envs else None, "python_chunk": pys, "priority_chunk": prios,
            "priority_legs": legprio, "probe": probes[0] if len(probes) == 1 else (probes or None),
            "hash_registered": all(session["arms"][x].get("exe_sha256") for x in ("A", "B"))}


def assemble(session, lines, session_sha=None):
    """Validate blocks.jsonl against the schedule and build the clean blocks in completion order."""
    sched = {q["quad"]: q for q in session["schedule"]}
    planned = [q for q in session["schedule"] if not q.get("replacement")]
    n_planned = len(planned)
    seen, by_quad = set(), {}
    replaced_by = {}
    next_repl = n_planned
    for idx, ln in enumerate(lines):
        qi = ln.get("quad")
        if qi not in sched:
            raise Refused("blocks line %d: quad %r is not in the schedule" % (idx, qi))
        if qi in seen:
            raise Refused("blocks line %d: quad %d appears twice" % (idx, qi))
        seen.add(qi)
        if session_sha and ln.get("session_sha256") != session_sha:
            raise Refused("blocks line %d %s" % (idx, "has no session_sha256" if not ln.get("session_sha256") else
                                                 "was measured under another session.json (hash differs)"))
        sq = sched[qi]
        if ln.get("order") != sq["order"]:
            raise Refused("blocks line %d: order %r is not the scheduled %r" % (idx, ln.get("order"), sq["order"]))
        arms = "".join(l.get("arm", "?") for l in ln.get("legs") or [])
        if _legs_ok(ln) and arms != sq["order"]:
            raise Refused("blocks line %d: legs ran as %s, schedule says %s" % (idx, arms, sq["order"]))
        if sq.get("replacement"):
            if qi != next_repl:
                raise Refused("blocks line %d: replacement quad %d used out of order (next is %d)" % (idx, qi, next_repl))
            next_repl += 1
            tgt = ln.get("replaces")
            if tgt not in by_quad or not by_quad[tgt][1].get("dirty") or tgt in replaced_by:
                raise Refused("blocks line %d: replacement quad %d does not replace an unreplaced dirty quad" % (idx, qi))
            t = by_quad[tgt][1]
            if ln.get("block") != t.get("block") or ln.get("preset") != t.get("preset"):
                raise Refused("blocks line %d: replacement quad %d changes block or preset" % (idx, qi))
            replaced_by[tgt] = qi
        else:
            if ln.get("block") != sq["block"] or ln.get("preset") != sq["preset"]:
                raise Refused("blocks line %d: block/preset differ from the schedule" % idx)
        if not ln.get("dirty") and not _legs_ok(ln):
            raise Refused("blocks line %d: marked clean without 4 good legs" % idx)
        by_quad[qi] = (idx, ln)
    slots = {}
    for qi, (idx, ln) in by_quad.items():
        if not ln.get("dirty"):
            slots.setdefault((ln["block"], ln["preset"]), []).append((idx, ln))
    presets, weights, q = session["presets"], session["weights"], session.get("q", 1)
    nblocks = max(p["block"] for p in planned) + 1
    blocks = []
    for b in range(nblocks):
        per, done = {}, -1
        for p in presets:
            got = sorted(slots.get((b, p), []), key=lambda t: t[0])
            if len(got) < q:
                per = None
                break
            ys = [quad_value(l["order"], [x["ms"] for x in l["legs"]]) for _, l in got[:q]]
            per[p] = sum(ys) / len(ys)
            done = max(done, max(i for i, _ in got[:q]))
        if per is not None:
            blocks.append({"block": b, "y": sum(w * per[p] for w, p in zip(weights, presets)), "per_preset": per, "done_at": done})
    blocks.sort(key=lambda x: x["done_at"])
    dirty = [{"quad": ln["quad"], "reasons": ln.get("reasons", [])}
             for _, ln in sorted(by_quad.values(), key=lambda t: t[0]) if ln.get("dirty")]
    return {"blocks": blocks, "dirty": dirty, "n_planned": n_planned, "n_dirty": len(dirty), "quads_run": len(lines),
            "replaced_by": replaced_by, "next_repl": next_repl, "by_quad": by_quad}


NO_HASH = (None, "", "none", "None")


def identity(lines):
    """Per arm and preset: the set of (hash, work, units).
    Returns (nondeterministic detail or None, a_hash, b_hash, same, evidence). A runner that reports hash=none gives
    NO evidence of identity: `same` is then None and `evidence` False."""
    sets = {}
    nohash = False
    for ln in lines:
        for l in ln.get("legs") or []:
            if l.get("rc") == 0:
                if l.get("hash") in NO_HASH:
                    nohash = True
                sets.setdefault((l["arm"], ln["preset"]), set()).add((str(l.get("hash")), l.get("work"), l.get("units")))
    for (arm, preset), s in sorted(sets.items()):
        if len(s) > 1:
            return "arm %s preset %s gave %d different (hash, work, units)" % (arm, preset, len(s)), None, None, None, not nohash

    def comb(arm):
        items = sorted("%s:%s" % (p, next(iter(s))[0]) for (a, p), s in sets.items() if a == arm)
        if not items:
            return None
        return items[0].split(":", 1)[1] if len(items) == 1 else hashlib.sha256("|".join(items).encode()).hexdigest()
    a, b = comb("A"), comb("B")
    presets = {p for (_, p) in sets}
    # Only a preset that has good legs of BOTH arms can show a difference. (Until 2026-12-04 a quad that was cut
    # after its first leg - one arm only - was judged "not identical", and the session ended as `exactness`.)
    both = [p for p in presets if sets.get(("A", p)) and sets.get(("B", p))]
    same = all(sets[("A", p)] == sets[("B", p)] for p in both) if both else None
    if nohash:
        return None, a, b, None, False
    return None, a, b, same, bool(presets)


def noise_diag(quads, theta, delta):
    """Arm-blind noise diagnostics of the clean quads. quads = [(order, [ms of the 4 legs in run order])].

    They never drop a quad and never change keep / revert: they say WHY a session is unclear or weak.
      first_leg   leg 0 against leg 3 (the same arm in ABBA and BAAB): a slow first leg after the pause.
      pattern     outer legs against inner legs with the session's gain removed: a pattern locked to the quad.
      twin        the same-arm differences (leg 0 - leg 3, leg 1 - leg 2): values far outside their robust
                  spread are outlier legs or a second timing mode of the PC.
    Flags: first_leg_slow, first_leg_fast, quad_pattern, leg_outliers."""
    n = len(quads)
    out = {"quads": n, "first_leg": None, "pattern": None, "twin": None, "flags": []}
    if n < 6:
        return out
    cfg = RULE["diag"]
    T = fixed_T(n)
    lg = [[math.log(m) for m in ms] for _, ms in quads]
    d03 = [l[0] - l[3] for l in lg]
    d12 = [l[1] - l[2] for l in lg]
    sgn = [1.0 if o == "ABBA" else -1.0 for o, _ in quads]
    pat = [0.5 * (l[0] + l[3]) - 0.5 * (l[1] + l[2]) - s * theta for l, s in zip(lg, sgn)]
    floor = cfg["effect_frac_of_delta"] * delta
    th, L, U, _, _ = interval(d03, T)
    out["first_leg"] = {"theta": th, "L": L, "U": U}
    if L > 0 and th >= floor:
        out["flags"].append("first_leg_slow")
    elif U < 0 and th <= -floor:
        out["flags"].append("first_leg_fast")
    th, L, U, _, _ = interval(pat, T)
    out["pattern"] = {"theta": th, "L": L, "U": U}
    if (L > 0 or U < 0) and abs(th) >= floor:
        out["flags"].append("quad_pattern")
    m03, m12 = median(d03), median(d12)
    dev = [d - m03 for d in d03] + [d - m12 for d in d12]
    sig = 1.4826 * median([abs(x) for x in dev])
    if sig > 0:
        far = sum(1 for x in dev if abs(x) > cfg["twin_k"] * sig)
        out["twin"] = {"sigma": sig, "outliers": far, "of": len(dev), "max_sigma": max(abs(x) for x in dev) / sig}
        if far >= cfg["twin_min"]:
            out["flags"].append("leg_outliers")
    return out


def certificate_status(session, cert, cert_sha, now=None):
    """(status, provisional, note)."""
    import datetime
    if not cert:
        return "none", True, "no cell certificate"
    st = cert.get("status", "none")
    if session.get("cert_sha256") and cert_sha and session["cert_sha256"] != cert_sha:
        return st, True, "the cell file changed since the session was registered"
    if st != "certified":
        return st, True, "cell status is %s" % st
    exp = cert.get("expires")
    if exp:
        now = now or datetime.datetime.now().isoformat(timespec="seconds")
        if now > exp:
            return st, True, "certificate expired %s" % exp
    return st, False, None


def quad_starts(chunk_log, lines):
    """What chunk_log.jsonl says was started against what blocks.jsonl holds: quads started and absent (a killed
    chunk, a budget cut - or a tail that was cut off), and quads started more than once."""
    if chunk_log is None:
        return None
    have = {ln.get("quad") for ln in lines}
    cnt = {}
    for ev in chunk_log:
        if ev.get("event") == "quad_start":
            cnt[ev.get("quad")] = cnt.get(ev.get("quad"), 0) + 1
    peak = max([ev.get("total", 0) for ev in chunk_log if ev.get("event") in ("quad_done", "end")] + [0])
    return {"started": sum(cnt.values()), "started_not_recorded": sorted(q for q in cnt if q not in have),
            "started_more_than_once": {str(q): c for q, c in sorted(cnt.items()) if c > 1},
            "lines_peak_logged": peak, "lines_lost": max(0, peak - len(lines))}


def _fin(x):
    return None if x is None or (isinstance(x, float) and math.isinf(x)) else x


def coverage_text(fixed):
    if fixed:
        return "single look: exact one-sided error <= 2.5% (two-sided >= 95%)"
    return ("repeated looks: one-sided any-look error 2.40% for iid noise, at most 2.81% (1843/65536) in the worst case "
            "(noise growing over the session); two-sided >= 94.4%")


def judge(session, lines, cert=None, cert_sha=None, session_sha=None, cert_file=None, now=None, chunk_log=None,
          blocks_sha=None, judge_info=None):
    """The verdict: a pure function of session.json, blocks.jsonl and the cell certificate (chunk_log.jsonl only
    adds the report of started quads). Returns the verdict dict; 'status' is 'final' or 'continue'.
    Raises Refused when the lines cannot be tied to this session, this PC and these builds (see audit_lines)."""
    check_session(session)
    aud = audit_lines(session, lines, session_sha)
    asm = assemble(session, lines, session_sha)
    delta, phi, tau = session["delta"], session["phi"], session.get("tau", 0.0) or 0.0
    plan = list(zip(session["looks"], session["T"]))
    blocks = asm["blocks"]
    ys = [b["y"] for b in blocks]
    st, provisional, cnote = certificate_status(session, cert, cert_sha, now)
    if lines and not aud["hash_registered"]:
        provisional, cnote = True, (cnote + "; " if cnote else "") + "a build hash was not registered before the first leg"
    if aud["probe"] not in (None, "real") and (pc_of(session) or "").upper() != "FAKE":
        provisional, cnote = True, (cnote + "; " if cnote else "") + "measured with a scripted (fake) idle probe"
    qs = quad_starts(chunk_log, lines)
    if qs and qs["lines_lost"]:
        raise Refused("blocks.jsonl holds %d lines but chunk_log.jsonl recorded %d: lines were removed" % (len(lines), qs["lines_peak_logged"]))
    out = {"schema": 2, "rule_id": RULE["rule_id"], "session": session["session"], "session_sha256": session_sha,
           "cell": session["cell"], "pc": pc_of(session), "host": aud["host"],
           "status": "continue", "verdict": None, "reason": None, "infra": False, "regression": False,
           "provisional": provisional, "look": None,
           "blocks": {"clean": len(blocks), "quads_run": asm["quads_run"], "quads_dirty": asm["n_dirty"]},
           "dirty_dropped": asm["dirty"], "ratio": None, "gain": None, "speedup": None, "interval": None, "log": None,
           "ratio_all_quads": None, "per_preset": [], "guard_fail": [], "identity": None, "noise": None, "reason_detail": None,
           "mode": session["mode"], "clock": session.get("clock"), "guard": bool(session.get("guard")),
           "fixed": session.get("fixed"),
           "arms": aud["arms"], "runner": session.get("runner"),
           "audit": {"blocks_sha256": blocks_sha, "block_values": None, "rig_sha_chunk": aud["rig_sha_chunk"],
                     "python_chunk": aud["python_chunk"], "priority_chunk": aud["priority_chunk"],
                     "priority_legs": aud["priority_legs"], "priority_recipe": (session.get("recipe") or {}).get("priority"),
                     "dotnet_env": aud["dotnet_env"], "probe": aud["probe"], "quad_starts": qs,
                     "judge": judge_info},
           "certificate": {"file": cert_file, "sha256": cert_sha, "status": st, "cdc": session["cdc"], "note": cnote},
           "wall_minutes": None, "when": now}
    t0s = [l["t0"] for ln in lines for l in ln.get("legs") or [] if l.get("t0")]
    t1s = [l["t1"] for ln in lines for l in ln.get("legs") or [] if l.get("t1")]
    if t0s and t1s:
        import datetime
        try:
            out["wall_minutes"] = round((datetime.datetime.fromisoformat(max(t1s)) - datetime.datetime.fromisoformat(min(t0s))).total_seconds() / 60, 1)
        except ValueError:
            pass
    allq = [quad_value(ln["order"], [l["ms"] for l in ln["legs"]]) for ln in lines if _legs_ok(ln)]
    if allq:
        out["ratio_all_quads"] = round(math.exp(-hodges_lehmann(allq)), 6)

    def final(verdict, reason, infra=False, detail=None):
        out.update(status="final", verdict=verdict, reason=reason, infra=infra)
        if detail:
            out["reason_detail"] = detail
        return out

    # rows 1 and 2: checked after every quad (they do not depend on the timings)
    nondet, ah, bh, same, evidence = identity(lines)
    out["identity"] = {"a_hash": ah, "b_hash": bh, "same": same, "evidence": evidence}
    if nondet:
        out["identity"]["detail"] = nondet
        return final("unclear", "nondeterministic", infra=True)
    if session.get("expect") == "identical":
        if lines and not evidence:
            return final("unclear", "no_hash", infra=True,
                         detail="expect=identical but the runner reports no output hash (hash=none): nothing shows the arms are identical")
        if same is False:
            return final("revert", "exactness")
    lim = max(RULE["dirty_min"], int(math.ceil(RULE["dirty_frac"] * asm["n_planned"])))
    if asm["n_dirty"] > lim:
        return final("unclear", "rig_dirty", infra=True)

    def per_preset(n, T):
        if len(session["presets"]) < 2:
            th, L, U, _, _ = interval(ys[:n], T, tau)
            return [{"preset": session["presets"][0], "theta": th, "L": L, "U": U, "n": n}], []
        rows, fail = [], []
        for p in session["presets"]:
            th, L, U, _, _ = interval([b["per_preset"][p] for b in blocks[:n]], T, tau)
            rows.append({"preset": p, "theta": th, "L": L, "U": U, "n": n})
            if U < -delta:
                fail.append(p)
        return rows, fail

    res = None
    for i, (n, T) in enumerate(plan):
        if len(ys) < n:
            break
        rows, fail = per_preset(n, T)
        v, r, th, L, U = decide(ys[:n], T, delta, phi, tau, final=(i == len(plan) - 1), guard_fail=bool(fail))
        res = (i, n, T, v, r, th, L, U, rows, fail)
        if v:
            break
    if res is None:
        return out
    i, n, T, v, r, th, L, U, rows, fail = res
    s_sess = mad_sd(ys[:n])
    s_cert = cert.get("s") if cert else None
    out["look"] = i
    out["blocks"]["used"] = n
    out["audit"]["block_values"] = ys[:n]
    out["ratio"] = round(math.exp(-th), 6)
    out["gain"] = round(1 - math.exp(-th), 6)
    out["speedup"] = round(math.exp(th), 6)
    out["interval"] = {"ratio_lo": None if math.isinf(U) else round(math.exp(-U), 6),
                       "ratio_hi": None if math.isinf(L) else round(math.exp(-L), 6),
                       "method": "signed-rank/Walsh", "coverage": coverage_text(session.get("fixed")),
                       "includes_tau": bool(tau), "T": T}
    out["log"] = {"theta": th, "L": _fin(L), "U": _fin(U), "delta": delta, "phi": phi, "tau": tau,
                  "s_session": s_sess, "s_certified": s_cert}
    out["per_preset"] = [{k: _fin(x) for k, x in row.items()} for row in rows]
    out["guard_fail"] = fail
    out["regression"] = bool(U < 0 and th <= -phi)
    used = {b["block"] for b in blocks[:n]}
    cq = [(ln["order"], [l["ms"] for l in ln["legs"]]) for ln in lines if not ln.get("dirty") and _legs_ok(ln) and ln.get("block") in used]
    nd = noise_diag(cq, th, delta)
    for k in ("first_leg", "pattern"):
        if nd[k]:
            nd[k] = {a: _fin(b) for a, b in nd[k].items()}
    out["noise"] = nd
    if not v:
        return out
    if n >= RULE["drift_min_n"] and s_cert and s_sess is not None and s_sess > RULE["drift_factor"] * s_cert:
        return final("unclear", "rig_drift", infra=True)
    detail = None
    if nd["flags"] and v != "keep":
        detail = "noise: " + ", ".join(nd["flags"]) + (" (the session lost power to this noise; see README 'Noise the rule cannot remove')" if v == "unclear" else "")
    return final(v, r, detail=detail)


EXIT = {"keep": 0, "revert": 10, "unclear": 20}


def exit_code(v):
    """0 keep, 10 revert, 20 unclear, 30 infra, 11 more blocks needed."""
    if v.get("status") != "final":
        return 11
    return 30 if v.get("infra") else EXIT[v["verdict"]]


# ---------------------------------------------------------------- A/A replay (certification step C1)

def replay(ys, cdc, sessions=2000, tau=0.0, shift=0.0, seed=1, plan=None):
    """Rule on stored A/A block values: consecutive circular windows, fresh random signs, optional shift in
    units of delta. Returns the rates of keep / slower / below_cdc / unclear and the mean blocks used."""
    rng = random.Random(seed)
    plan = plan or plan_looks()
    nmax, N = plan[-1][0], len(ys)
    d, ph = delta_of(cdc), phi_of(cdc)
    cnt = {"keep": 0, "slower": 0, "below_cdc": 0, "unclear": 0}
    used = 0
    for k in range(sessions):
        start = k % N
        win = [(ys[(start + j) % N] * (1 if rng.random() < 0.5 else -1)) + shift * d for j in range(nmax)]
        r = sequential(win, d, ph, tau, plan)
        cnt["keep" if r["verdict"] == "keep" else r["reason"] if r["verdict"] == "revert" else "unclear"] += 1
        used += r["n"]
    out = {k: v / sessions for k, v in cnt.items()}
    out["mean_blocks"] = used / sessions
    return out


def certify_cdc(ys, tau=0.0, sessions=2000, seed=1, grid=None):
    """Smallest CDC on the grid that passes the C1 replay conditions. Returns (cdc or None, table).

    Conditions: keep with +delta >= cert_keep_at_cdc (0.93: the 3-point margin over the claimed 90% covers the
    replay's own optimism, measured at about 1 point on clean cells), keep with +2 delta >= 0.99, unclear at 0 <= 10%.
    The alarm rate at 0 (keep + slower) is reported but is NOT a condition: with fresh random signs it is below
    5% for any data whatever, so it proves nothing.

    The A/A values are replayed multiplied by cert_s_inflate (1.10): 48 blocks give the noise size only to about
    +-10%, and a draw that happens to look quiet would otherwise get a CDC one grid step too small (measured on a
    clean cell: 6-11 of 40 certificates one step low without it, 2-4 of 40 with it)."""
    k = RULE.get("cert_s_inflate", 1.0)
    ys = [y * k for y in ys]
    table, found = [], None
    for cdc in (grid or RULE["cdc_grid"]):
        r0 = replay(ys, cdc, sessions, tau, 0.0, seed)
        r1 = replay(ys, cdc, sessions, tau, 1.0, seed + 1)
        r2 = replay(ys, cdc, sessions, tau, 2.0, seed + 2)
        ok = (r1["keep"] >= RULE["cert_keep_at_cdc"] and r2["keep"] >= RULE["cert_keep_at_2cdc"]
              and r0["unclear"] <= RULE["cert_unclear_max"])
        table.append({"cdc": cdc, "alarm": r0["keep"] + r0["slower"], "keep_at_cdc": r1["keep"], "keep_at_2cdc": r2["keep"],
                      "unclear": r0["unclear"], "mean_blocks_null": r0["mean_blocks"], "pass": ok})
        if ok and found is None:
            found = cdc
    return found, table


def tau_estimates(rows):
    """rows = [{theta, s, n}] of the six dead-code builds -> (tau point estimate, tau upper 80% bound).
    se_m = s_m / sqrt(0.955 n_m).  point: sqrt(max(0, mean(theta^2) - mean(se^2))).
    upper80: sqrt(max(0, sum(theta^2) / chi2_{0.20, df=k} - mean(se^2))); for k = 6 builds the divisor is 3.0701.
    The interval uses the UPPER bound: the point estimate is 0 in a fifth of certifications of a cell whose true
    tau is 0.2%, and gave 2.9-3.5% false keeps at tau 0.4-0.7%."""
    if len(rows) != 6:
        raise ValueError("the tau bound is defined for exactly 6 builds (chi-square 20th percentile, 6 df)")
    for r in rows:
        r["se"] = r["s"] / math.sqrt(0.955 * r["n"])
    ms = sum(r["se"] ** 2 for r in rows) / len(rows)
    ss = sum(r["theta"] ** 2 for r in rows)
    return math.sqrt(max(0.0, ss / len(rows) - ms)), math.sqrt(max(0.0, ss / RULE["tau_chi2_p20_df6"] - ms))
