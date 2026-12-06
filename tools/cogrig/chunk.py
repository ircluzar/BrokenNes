"""On-PC executor: runs quads from the session's plan and appends blocks.jsonl (one whole fsynced line per quad).

Exit codes: 0 rule satisfied or plan exhausted, 11 more chunks needed, 12 a foreign workload process stayed active
through every retry (chunk ended, tell the conductor), 13 another chunk of this session is running (lock held),
3 invalid: bad session, wrong host, stale build, lines lost from blocks.jsonl.
The verdict computed here is only a hint that saves a round trip; the dev-side `verdict` is the authority.

Every block line carries a `rig` record written HERE, where the legs run: the measured host (COMPUTERNAME), the
sha256 of both builds as they are on this PC, the rig code version, the Python version, this process's priority
class and the inherited DOTNET_*/COMPlus_* variables. estimator.judge refuses lines without it.
"""
import datetime, json, os, sys, time
import audit
import estimator as E
import idle
import legrun
import schedule as S

RULE = E.RULE


def now():
    return datetime.datetime.now().isoformat(timespec="seconds")


def append_line(path, obj):
    data = (json.dumps(obj, separators=(",", ":")) + "\n").encode("utf-8")
    with open(path, "ab") as fh:
        fh.write(data)
        fh.flush()
        os.fsync(fh.fileno())


def drop_torn_tail(path):
    """A chunk killed inside a write can leave a partial last line. Keep only whole lines."""
    if not os.path.exists(path):
        return 0
    with open(path, "rb") as fh:
        raw = fh.read()
    good, pos = 0, 0
    for part in raw.split(b"\n"):
        end = pos + len(part) + 1
        if part.strip():
            try:
                json.loads(part.decode("utf-8"))
            except ValueError:
                break
            if end > len(raw):          # no newline after the last line: torn
                break
        good = min(end, len(raw))
        pos = end
    if good < len(raw):
        with open(path, "r+b") as fh:
            fh.truncate(good)
        return len(raw) - good
    return 0


def load_session(sdir):
    sp = os.path.join(sdir, "session.json")
    with open(sp, encoding="utf-8") as fh:
        session = json.load(fh)
    return session, E.sha256_file(sp)


def read_log(path):
    """chunk_log.jsonl events; a torn last line is ignored."""
    out = []
    if os.path.exists(path):
        with open(path, encoding="utf-8", errors="replace") as fh:
            for raw in fh:
                try:
                    out.append(json.loads(raw))
                except ValueError:
                    pass
    return out


def run_chunk(sdir, budget_s=None, out=sys.stdout, max_quads=None):
    def say(msg):
        out.write("cogrig chunk: %s\n" % msg)
        out.flush()
    try:
        session, sha = load_session(sdir)
        E.check_session(session)
    except (OSError, ValueError, KeyError, E.Refused) as e:
        say("invalid session: %s" % e)
        return 3
    cfg = dict(RULE["idle"], **session.get("idle", {}))
    probe = idle.make_probe(cfg)
    s0 = probe.sample(0.2)
    lock = audit.ChunkLock(sdir, time.time() - s0["uptime_s"])
    held = lock.acquire()
    if held:
        say("another chunk of this session is running: %s" % held)
        return 13
    try:
        return _run(sdir, session, sha, cfg, probe, s0, budget_s, say, max_quads)
    finally:
        lock.release()


def _run(sdir, session, sha, cfg, probe, s0, budget_s, say, max_quads=None):
    shap = os.path.join(sdir, "session.sha256")
    if os.path.exists(shap):
        if open(shap).read().strip() != sha:
            say("session.json changed after its first leg (hash differs from session.sha256): refused")
            return 3
    else:
        with open(shap, "w") as fh:
            fh.write(sha + "\n")
    bpath = os.path.join(sdir, "blocks.jsonl")
    logp = os.path.join(sdir, "chunk_log.jsonl")
    torn = drop_torn_tail(bpath)
    try:
        lines = E.read_blocks(bpath)
    except E.Refused as e:
        say("refused: %s" % e)
        return 3
    recipe = session["recipe"]
    budget_s = budget_s or session.get("budget_s", 1020)
    if lines and not os.path.exists(logp):
        say("blocks.jsonl holds %d lines but chunk_log.jsonl is missing: refused" % len(lines))
        return 3
    plog = read_log(logp)
    chunk_no = 1 + max([l.get("chunk", -1) for l in lines] + [p.get("chunk", -1) for p in plog] + [-1])
    t_start = time.time()
    hard = t_start + float(session.get("chunk_limit_s", 1200)) - RULE["hard_margin_s"]

    def log(ev, **kw):
        append_line(logp, dict({"chunk": chunk_no, "when": now(), "event": ev}, **kw))

    # ---- identity: the host, the builds, the rig code, the priority, the inherited runtime variables
    host = probe.host()
    pc = E.pc_of(session)
    want_pri = recipe.get("priority") or "normal"
    pri_before, pri_now = audit.set_priority(want_pri)
    bsha = {}
    for arm in ("A", "B"):
        b = session["arms"][arm]["build"]
        bsha[arm] = bsha["A"] if arm == "B" and b == session["arms"]["A"]["build"] else audit.build_sha(b)
    rig = {"host": host, "probe": probe.kind, "rig_sha": audit.rig_sha(), "python": audit.python_version(),
           "priority": pri_now, "dotnet_env": audit.dotnet_env(), "build_sha": bsha}
    log("start", torn_bytes=torn, lines=len(lines), budget_s=budget_s, pid=os.getpid(), priority_before=pri_before,
        cell_pc=pc, **rig)
    if not pc or host != pc.upper():
        say("this PC is %s, the session's cell is on %s: refused" % (host, pc))
        log("end", rc=3, reason="host_mismatch", total=len(lines))
        return 3
    for arm in ("A", "B"):
        reg = session["arms"][arm].get("exe_sha256")
        if not bsha[arm]:
            say("arm %s: build %s is not on this PC: refused" % (arm, session["arms"][arm]["build"]))
            log("end", rc=3, reason="build_missing", total=len(lines))
            return 3
        if reg and reg != bsha[arm]:
            say("arm %s: build %s has sha256 %s.. on this PC, the session registered %s..: stale or replaced build, refused"
                % (arm, session["arms"][arm]["build"], bsha[arm][:12], reg[:12]))
            log("end", rc=3, reason="build_hash_mismatch", total=len(lines))
            return 3
    peak = max([p.get("total", 0) for p in plog if p.get("event") in ("quad_done", "end")] + [0])
    if len(lines) < peak:
        say("blocks.jsonl holds %d lines but this folder's chunk_log.jsonl recorded %d: lines were removed, refused" % (len(lines), peak))
        log("end", rc=3, reason="lines_lost", total=peak)
        return 3

    def hint():
        try:
            return E.judge(session, lines, None, None, sha)
        except E.Refused as e:
            say("refused: %s" % e)
            return None

    def end(rc, reason, added, why=None):
        h = hint()
        hv = "-" if not h else (h["reason"] if h["status"] == "final" else "continue")
        log("end", rc=rc, reason=reason, quads_added=added, total=len(lines), hint=hv, why=why,
            seconds=round(time.time() - t_start, 1))
        say("COGRIG-CHUNK rc=%d reason=%s quads=%d total=%d hint=%s" % (rc, reason, added, len(lines), hv))
        return rc

    h = hint()
    if h is None:
        return end(3, "refused", 0)
    if h["status"] == "final":
        return end(0, "already_decided", 0)
    walls = [p["wall_s"] for p in plog if p.get("event") == "primer_leg" and p.get("rc") == 0]
    walls += [l["wall_s"] for ln in lines for l in ln.get("legs", []) if l.get("rc") == 0 and l.get("wall_s")]

    def expected():
        return recipe.get("expected_leg_s") or (E.median(walls) if walls else None)

    def timeout():
        exp = expected()
        if not exp:
            return float(session.get("chunk_limit_s", 1200))
        return max(RULE["timeout_factor"] * exp, exp + 20.0)

    def leg_timeout():
        """The leg's timeout, cut at the job's hard limit. None: not even a normal leg fits any more."""
        left = hard - time.time()
        exp = expected()
        if left <= 0 or (exp and left < 1.25 * exp):
            return None
        return max(1.0, min(timeout(), left))

    # primer: chunk 0, after a reboot, or more than 15 minutes since the last leg
    last_up = None
    last_t1 = None
    for src in (plog, lines):
        for item in src:
            if (item.get("post") or {}).get("uptime_s") is not None:
                last_up = item["post"]["uptime_s"]
            for l in item.get("legs", []):
                last_t1 = l.get("t1") or last_t1
            if item.get("event") == "primer_leg":
                last_t1 = item.get("t1") or last_t1
                last_up = item.get("uptime_s", last_up)
    need_primer = chunk_no == 0 or not walls
    if last_up is not None and s0["uptime_s"] < last_up:
        need_primer = True
        log("reboot_seen", uptime_s=s0["uptime_s"], last_uptime_s=last_up)
    if last_t1:
        gap = (datetime.datetime.now() - datetime.datetime.fromisoformat(last_t1)).total_seconds()
        if gap > cfg.get("primer_gap_s", 900):
            need_primer = True

    def primer():
        for arm in ("A", "B"):
            od = os.path.join(sdir, "legs", "primer_c%d_%s" % (chunk_no, arm))
            leg = legrun.run_leg(session, arm, session["presets"][0], od, leg_timeout() or 1.0, probe, None, None, recipe)
            log("primer_leg", arm=arm, rc=leg["rc"], wall_s=leg["wall_s"], ms=leg["ms"], t1=leg["t1"],
                error=leg.get("error"), priority=leg.get("priority"), uptime_s=probe.sample(0.05)["uptime_s"])
            if leg["rc"] != 0:
                return leg
            walls.append(leg["wall_s"])
        return None

    if need_primer:
        bad = primer()
        if bad:
            say("primer leg failed: %s" % bad.get("error"))
            return end(11, "primer_failed", 0, [str(bad.get("error"))])

    # ---- the canary reference: guarded by a passing load sample, and one per SESSION
    retries, wait_s, tol = cfg.get("retries", 10), cfg.get("retry_wait_s", 30), cfg["canary_tol"]
    mtol = cfg.get("mem_canary_tol", tol)
    first = [p for p in plog if p.get("event") == "reference" and p.get("session_ref")]
    sess_ref = (first[0]["canary_ms"], first[0]["mem_canary_ms"]) if first else None
    cell_ref = session.get("canary_ref")
    cell_ref = (cell_ref["canary_ms"], cell_ref["mem_canary_ms"]) if cell_ref else None
    quad_legs = 5 if recipe.get("quad_primer") else 4

    def quad_est():
        return quad_legs * (E.median(walls) if walls else 0) + 2 * cfg.get("sample_s", 5) + cfg.get("settle_s", 10) + 12

    def reference(added):
        """-> (reference, None) or (None, rc of the chunk). The reference is measured only after a passing load
        sample; it must agree with the session's first reference and with the cell's certified canaries."""
        why = []
        for attempt in range(retries + 1):
            smp = probe.sample(None, "ref")
            why = idle.pre_check(smp, None, None, cfg, recipe.get("min_free_mb", 0))
            got = None
            if not why:
                refs = [probe.canaries() for _ in range(5)]
                got = (E.median([r[0] for r in refs]), E.median([r[1] for r in refs]))
                for nm, base in (("session's first", sess_ref), ("cell's certified", cell_ref)):
                    for i, cn in ((0, "cpu"), (1, "mem")):
                        lim = mtol if i == 1 else tol
                        if base and abs(got[i] / base[i] - 1) > lim:
                            why.append("%s canary reference %.3f ms vs the %s %.3f" % (cn, got[i], nm, base[i]))
                if not why:
                    return got, None
            log("not_idle", stage="reference", attempt=attempt, why=why, canary=got)
            if attempt < retries:
                if time.time() - t_start + wait_s + quad_est() > budget_s:
                    return None, end(11, "not_idle_budget", added, why)
                time.sleep(wait_s)
        if any(w.startswith("foreign workload") for w in why):
            return None, end(12, "foreign_job", added, why)
        return None, end(11, "not_idle", added, why)

    got, rc = reference(0)
    if got is None:
        return rc
    if sess_ref is None:
        sess_ref = got
        log("reference", session_ref=True, canary_ms=got[0], mem_canary_ms=got[1], mem_locked=idle.MEM_LOCKED)
    else:
        log("reference_check", canary_ms=got[0], mem_canary_ms=got[1], session_canary_ms=sess_ref[0],
            session_mem_canary_ms=sess_ref[1])
    # cpu: the session's first reference; mem: this chunk's own reference (its level is per process, see rule.json
    # mem_canary_note); the chunk's reference itself agreed with the session's first within mem_canary_tol above
    ref = (sess_ref[0], got[1])
    added = 0
    while True:
        asm = E.assemble(session, lines, sha)
        nq = S.next_quad(session, asm)
        if nq is None:
            return end(0, "plan_exhausted", added)
        est = quad_est()
        if time.time() - t_start + est > budget_s or time.time() + est > hard or (max_quads and added >= max_quads):
            return end(11, "budget", added)
        # ---- pre-quad idle check (an active foreign workload process is a not-idle reason and is retried)
        waited, pre, why = 0.0, None, None
        for attempt in range(retries + 1):
            smp = probe.sample(None, nq["quad"])
            can = probe.canaries(nq["quad"])
            why = idle.pre_check(smp, can, ref, cfg, recipe.get("min_free_mb", 0))
            if not why:
                pre = dict(busy=smp["busy"], free_mb=smp["free_mb"], uptime_s=smp["uptime_s"], canary_ms=can[0],
                           mem_canary_ms=can[1], ref_canary_ms=ref[0], ref_mem_canary_ms=ref[1], waited_s=round(waited, 1))
                break
            log("not_idle", quad=nq["quad"], attempt=attempt, why=why)
            if attempt < retries:
                if time.time() - t_start + wait_s + est > budget_s:
                    return end(11, "not_idle_budget", added, why)
                time.sleep(wait_s)
                waited += wait_s
        if pre is None:
            say("not idle after %d tries: %s" % (retries + 1, "; ".join(why)))
            if any(w.startswith("foreign workload") for w in why):
                return end(12, "foreign_job", added, why)
            return end(11, "not_idle", added, why)
        # ---- the legs. quad_start is fsynced first: a quad that was started and is missing from blocks.jsonl is visible.
        log("quad_start", quad=nq["quad"], order=nq["order"], preset=nq["preset"])
        legs, reasons, qprimer = [], [], None
        if recipe.get("quad_primer"):
            # One discarded leg of the quad's first arm, right after the pause of the idle check. The slow first
            # process after a pause lands on it, and every measured leg then follows a leg of each arm equally often.
            to = leg_timeout()
            if to is None:
                log("quad_abandoned", quad=nq["quad"], why="job limit")
                return end(11, "job_limit", added)
            od = os.path.join(sdir, "legs", "q%03d_p%s" % (nq["quad"], nq["order"][0]))
            pl = legrun.run_leg(session, nq["order"][0], nq["preset"], od, to, probe, nq["quad"], "p", recipe)
            qprimer = {"arm": nq["order"][0], "rc": pl["rc"], "ms": pl["ms"], "wall_s": pl["wall_s"], "foreign_cpu": pl["foreign_cpu"]}
            if pl["rc"] != 0:
                reasons.append("quad primer %s" % pl.get("error", "rc %s" % pl["rc"]))
            else:
                walls.append(pl["wall_s"])
        for pos, arm in enumerate(nq["order"]):
            if reasons:
                break
            to = leg_timeout()
            if to is None:
                log("quad_abandoned", quad=nq["quad"], why="job limit", legs_done=pos)
                return end(11, "job_limit", added)
            od = os.path.join(sdir, "legs", "q%03d_%d%s" % (nq["quad"], pos, arm))
            leg = legrun.run_leg(session, arm, nq["preset"], od, to, probe, nq["quad"], pos, recipe)
            legs.append(leg)
            if leg["rc"] != 0:
                reasons.append("leg %d %s" % (pos, leg.get("error", "rc %s" % leg["rc"])))
                break
            walls.append(leg["wall_s"])
            if leg["foreign_cpu"] is None:
                reasons.append("foreign_cpu unknown leg %d (no job object and no cpu_ms from the runner)" % pos)
            elif leg["foreign_cpu"] > cfg["foreign_max"]:
                reasons.append("foreign_cpu %.3f leg %d" % (leg["foreign_cpu"], pos))
            if leg.get("priority") is not None and leg["priority"] != want_pri:
                reasons.append("leg %d ran at priority %s, the recipe says %s" % (pos, leg["priority"], want_pri))
        # ---- post-quad sample (after the settle time: see Probe.settle)
        probe.settle()
        smp = probe.sample(None, nq["quad"])
        can = probe.canaries(nq["quad"])
        post = dict(busy=smp["busy"], free_mb=smp["free_mb"], uptime_s=smp["uptime_s"], canary_ms=can[0], mem_canary_ms=can[1])
        if smp["busy"] > cfg["busy_max"]:
            reasons.append("post busy %.3f" % smp["busy"])
        for i, nm in ((0, "cpu"), (1, "mem")):
            if abs(can[i] / ref[i] - 1) > (tol, mtol)[i]:
                reasons.append("post %s canary %.3f vs reference %.3f" % (nm, can[i], ref[i]))
            elif abs(can[i] / (pre["canary_ms"], pre["mem_canary_ms"])[i] - 1) > (tol, mtol)[i]:
                reasons.append("%s canary moved %.3f -> %.3f" % (nm, (pre["canary_ms"], pre["mem_canary_ms"])[i], can[i]))
        rebooted = smp["uptime_s"] < pre["uptime_s"]
        if rebooted:
            reasons.append("boot_changed")
        ok4 = len(legs) == 4 and all(l["rc"] == 0 for l in legs)
        line = {"quad": nq["quad"], "block": nq["block"], "preset": nq["preset"], "order": nq["order"], "chunk": chunk_no,
                "boot_id": smp["boot_id"], "session_sha256": sha, "rig": rig, "primer": qprimer, "legs": legs,
                "pre": pre, "post": post,
                "twin_spread": round(E.twin_spread(nq["order"], [l["ms"] for l in legs]), 6) if ok4 else None,
                "dirty": bool(reasons), "reasons": reasons,
                "y": E.quad_value(nq["order"], [l["ms"] for l in legs]) if ok4 else None}
        if nq.get("replaces") is not None:
            line["replaces"] = nq["replaces"]
        append_line(bpath, line)
        lines.append(line)
        added += 1
        log("quad_done", quad=nq["quad"], total=len(lines), dirty=bool(reasons))
        say("quad %d block %s %s %s %s y=%s" % (nq["quad"], nq["block"], nq["preset"], nq["order"],
                                               "DIRTY " + "; ".join(reasons) if reasons else "clean",
                                               "%.5f" % line["y"] if line["y"] is not None else "-"))
        h = hint()
        if h is None:
            return end(3, "refused", added)
        if h["status"] == "final":
            return end(0, "decided", added)
        if rebooted:
            bad = primer()
            if bad:
                return end(11, "primer_failed", added, [str(bad.get("error"))])
            got, rc = reference(added)
            if got is None:
                return rc
            log("reference_check", canary_ms=got[0], mem_canary_ms=got[1], session_canary_ms=sess_ref[0],
                session_mem_canary_ms=sess_ref[1], after="reboot")
