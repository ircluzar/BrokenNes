"""On-PC executor: runs quads from the session's plan and appends blocks.jsonl (one whole fsynced line per quad).

Exit codes: 0 rule satisfied or plan exhausted, 11 more chunks needed, 12 a foreign workload process was seen
(chunk ended, tell the conductor), 3 invalid session or input.
The verdict computed here is only a hint that saves a round trip; the dev-side `verdict` is the authority.
"""
import datetime, json, os, sys, time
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


def run_chunk(sdir, budget_s=None, out=sys.stdout):
    def say(msg):
        out.write("cogrig chunk: %s\n" % msg)
        out.flush()
    try:
        session, sha = load_session(sdir)
        E.check_session(session)
    except (OSError, ValueError, KeyError, E.Refused) as e:
        say("invalid session: %s" % e)
        return 3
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
    lines = E.read_blocks(bpath)
    recipe, cfg = session["recipe"], dict(RULE["idle"], **session.get("idle", {}))
    budget_s = budget_s or session.get("budget_s", 1020)
    chunk_no = 1 + max([l.get("chunk", -1) for l in lines] + [-1])
    plog = [json.loads(l) for l in open(logp, encoding="utf-8")] if os.path.exists(logp) else []
    chunk_no = max(chunk_no, 1 + max([p.get("chunk", -1) for p in plog] + [-1]))
    t_start = time.time()
    probe = idle.make_probe(cfg)

    def log(ev, **kw):
        append_line(logp, dict({"chunk": chunk_no, "when": now(), "event": ev}, **kw))

    log("start", torn_bytes=torn, lines=len(lines), budget_s=budget_s)

    def hint():
        try:
            return E.judge(session, lines, None, None, sha)
        except E.Refused as e:
            say("refused: %s" % e)
            return None

    def end(rc, reason, added):
        h = hint()
        hv = "-" if not h else (h["reason"] if h["status"] == "final" else "continue")
        log("end", rc=rc, reason=reason, quads_added=added, hint=hv, seconds=round(time.time() - t_start, 1))
        say("COGRIG-CHUNK rc=%d reason=%s quads=%d total=%d hint=%s" % (rc, reason, added, len(lines), hv))
        return rc

    h = hint()
    if h is None:
        return end(3, "refused", 0)
    if h["status"] == "final":
        return end(0, "already_decided", 0)
    walls = [p["wall_s"] for p in plog if p.get("event") == "primer_leg" and p.get("rc") == 0]
    walls += [l["wall_s"] for ln in lines for l in ln.get("legs", []) if l.get("rc") == 0 and l.get("wall_s")]

    def timeout():
        exp = recipe.get("expected_leg_s") or (E.median(walls) if walls else None)
        if not exp:
            return float(session.get("chunk_limit_s", 1200))
        return max(RULE["timeout_factor"] * exp, exp + 20.0)

    # primer: chunk 0, after a reboot, or more than 15 minutes since the last leg
    last_up = None
    last_t1 = None
    for src in (plog, lines):
        for item in src:
            if item.get("post", {}).get("uptime_s") is not None:
                last_up = item["post"]["uptime_s"]
            for l in item.get("legs", []):
                last_t1 = l.get("t1") or last_t1
            if item.get("event") == "primer_leg":
                last_t1 = item.get("t1") or last_t1
                last_up = item.get("uptime_s", last_up)
    s0 = probe.sample(0.2)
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
            leg = legrun.run_leg(session, arm, session["presets"][0], od, timeout(), probe, None, None, recipe)
            log("primer_leg", arm=arm, rc=leg["rc"], wall_s=leg["wall_s"], ms=leg["ms"], t1=leg["t1"],
                error=leg.get("error"), uptime_s=probe.sample(0.05)["uptime_s"])
            if leg["rc"] != 0:
                return leg
            walls.append(leg["wall_s"])
        return None

    if need_primer:
        bad = primer()
        if bad:
            say("primer leg failed: %s" % bad.get("error"))
            return end(11, "primer_failed", 0)
    refs = [probe.canaries() for _ in range(5)]
    ref = (E.median([r[0] for r in refs]), E.median([r[1] for r in refs]))
    log("reference", canary_ms=ref[0], mem_canary_ms=ref[1])
    added = 0
    while True:
        asm = E.assemble(session, lines, sha)
        nq = S.next_quad(session, asm)
        if nq is None:
            return end(0, "plan_exhausted", added)
        est = 4 * (E.median(walls) if walls else 0) + 2 * cfg.get("sample_s", 5) + 5
        if time.time() - t_start + est > budget_s:
            return end(11, "budget", added)
        # ---- pre-quad idle check
        waited, pre, why = 0.0, None, None
        for attempt in range(cfg.get("retries", 10) + 1):
            smp = probe.sample(None, nq["quad"])
            can = probe.canaries(nq["quad"])
            if smp["foreign_procs"]:
                log("foreign_job", procs=smp["foreign_procs"], quad=nq["quad"])
                say("foreign workload process: %s" % ", ".join(smp["foreign_procs"]))
                return end(12, "foreign_job", added)
            why = idle.pre_check(smp, can, ref, cfg, recipe.get("min_free_mb", 0))
            if not why:
                pre = dict(busy=smp["busy"], free_mb=smp["free_mb"], uptime_s=smp["uptime_s"], canary_ms=can[0],
                           mem_canary_ms=can[1], waited_s=round(waited, 1))
                break
            log("not_idle", quad=nq["quad"], attempt=attempt, why=why)
            if attempt < cfg.get("retries", 10):
                w = cfg.get("retry_wait_s", 30)
                if time.time() - t_start + w + est > budget_s:
                    return end(11, "not_idle_budget", added)
                time.sleep(w)
                waited += w
        if pre is None:
            say("not idle after %d tries: %s" % (cfg.get("retries", 10) + 1, "; ".join(why)))
            return end(11, "not_idle", added)
        # ---- the four legs
        legs, reasons = [], []
        for pos, arm in enumerate(nq["order"]):
            od = os.path.join(sdir, "legs", "q%03d_%d%s" % (nq["quad"], pos, arm))
            leg = legrun.run_leg(session, arm, nq["preset"], od, timeout(), probe, nq["quad"], pos, recipe)
            legs.append(leg)
            if leg["rc"] != 0:
                reasons.append("leg %d %s" % (pos, leg.get("error", "rc %s" % leg["rc"])))
                break
            walls.append(leg["wall_s"])
            if leg["foreign_cpu"] is not None and leg["foreign_cpu"] > cfg["foreign_max"]:
                reasons.append("foreign_cpu %.3f leg %d" % (leg["foreign_cpu"], pos))
        # ---- post-quad sample
        smp = probe.sample(None, nq["quad"])
        can = probe.canaries(nq["quad"])
        post = dict(busy=smp["busy"], free_mb=smp["free_mb"], uptime_s=smp["uptime_s"], canary_ms=can[0], mem_canary_ms=can[1])
        tol = cfg["canary_tol"]
        if smp["busy"] > cfg["busy_max"]:
            reasons.append("post busy %.3f" % smp["busy"])
        for i, nm in ((0, "cpu"), (1, "mem")):
            if abs(can[i] / ref[i] - 1) > tol:
                reasons.append("post %s canary %.3f vs reference %.3f" % (nm, can[i], ref[i]))
            elif abs(can[i] / (pre["canary_ms"], pre["mem_canary_ms"])[i] - 1) > tol:
                reasons.append("%s canary moved %.3f -> %.3f" % (nm, (pre["canary_ms"], pre["mem_canary_ms"])[i], can[i]))
        rebooted = smp["uptime_s"] < pre["uptime_s"]
        if rebooted:
            reasons.append("boot_changed")
        ok4 = len(legs) == 4 and all(l["rc"] == 0 for l in legs)
        line = {"quad": nq["quad"], "block": nq["block"], "preset": nq["preset"], "order": nq["order"], "chunk": chunk_no,
                "boot_id": smp["boot_id"], "session_sha256": sha, "legs": legs, "pre": pre, "post": post,
                "twin_spread": round(E.twin_spread(nq["order"], [l["ms"] for l in legs]), 6) if ok4 else None,
                "dirty": bool(reasons), "reasons": reasons,
                "y": E.quad_value(nq["order"], [l["ms"] for l in legs]) if ok4 else None}
        if nq.get("replaces") is not None:
            line["replaces"] = nq["replaces"]
        append_line(bpath, line)
        lines.append(line)
        added += 1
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
                return end(11, "primer_failed", added)
            refs = [probe.canaries() for _ in range(5)]
            ref = (E.median([r[0] for r in refs]), E.median([r[1] for r in refs]))
