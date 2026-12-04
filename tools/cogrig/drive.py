"""Dev side: run a session to its verdict, chunk by chunk.

--local   chunks run on this PC (the caller already holds a coglock heavy slot; none is claimed here).
--pc PC   chunks run as fleet jobs on one exclusively leased PC (lease token checked and renewed each chunk).
          NOT YET RUN ON A REAL PC (written 2026-12-04 from E:/fleet/jobs.py; the first fleet session must prove it).
"""
import hashlib, json, os, subprocess, sys, time
import estimator as E

HERE = os.path.dirname(os.path.abspath(__file__))
LEASE = "C:/BrokenNes-work/cog/lease.py"
FLEET = "E:/fleet"
REMOTE_TOOL = r"C:\brokennes\cog\cogrig"
REMOTE_RIG = r"C:\brokennes\cog\rig"
REMOTE_PY = r"C:\brokennes\kit\py\python.exe"


def load_cert(session, cells_dir):
    p = os.path.join(cells_dir, session["cell"] + ".json")
    if not os.path.exists(p):
        return None, None, p
    with open(p, encoding="utf-8") as fh:
        cell = json.load(fh)
    return cell, E.cert_core_sha(cell), p


def write_verdict(sdir, cells_dir, out=None, override=None, now=None):
    """Compute the verdict from the files and write verdict.json. override = (verdict, reason) for a driver-level infra result."""
    import datetime
    sp = os.path.join(sdir, "session.json")
    with open(sp, encoding="utf-8") as fh:
        session = json.load(fh)
    sha = E.sha256_file(sp)
    shap = os.path.join(sdir, "session.sha256")
    if os.path.exists(shap) and open(shap).read().strip() != sha:
        raise E.Refused("session.json changed after its first leg (session.sha256 differs)")
    lines = E.read_blocks(os.path.join(sdir, "blocks.jsonl"))
    cert, csha, cfile = load_cert(session, cells_dir)
    v = E.judge(session, lines, cert, csha, sha, cfile if cert else None,
                now or datetime.datetime.now().isoformat(timespec="seconds"))
    if override and v["status"] != "final":
        v.update(status="final", verdict="unclear", reason=override, infra=True)
    with open(out or os.path.join(sdir, "verdict.json"), "w", encoding="utf-8") as fh:
        json.dump(v, fh, indent=1)
    return v


def summary(v):
    if v["status"] != "final":
        return "cogrig verdict: MORE BLOCKS NEEDED (%d clean blocks)" % v["blocks"]["clean"]
    s = "cogrig verdict: %s (%s)%s%s" % (v["verdict"].upper(), v["reason"], " INFRA" if v["infra"] else "",
                                        " PROVISIONAL" if v["provisional"] else "")
    if v.get("ratio") is not None:
        iv = v["interval"]
        s += "  ratio B/A %.4f [%s, %s]  gain %+.2f%%  look %d  blocks %d  dirty %d" % (
            v["ratio"], iv["ratio_lo"], iv["ratio_hi"], 100 * v["gain"], v["look"], v["blocks"].get("used", 0), v["blocks"]["quads_dirty"])
    return s


def drive_local(sdir, cells_dir, budget_s=None, max_chunks=200, log=print):
    fails = 0
    for _ in range(max_chunks):
        before = len(E.read_blocks(os.path.join(sdir, "blocks.jsonl")))
        cmd = [sys.executable, "-I", os.path.join(HERE, "cogrig.py"), "chunk", "--session", sdir]
        if budget_s:
            cmd += ["--budget-s", str(budget_s)]
        rc = subprocess.run(cmd).returncode
        after = len(E.read_blocks(os.path.join(sdir, "blocks.jsonl")))
        if rc == 0:
            break
        if rc == 3:
            raise SystemExit("cogrig drive: chunk refused the session (rc 3)")
        if rc == 12:
            return write_verdict(sdir, cells_dir, override="foreign_job")
        fails = fails + 1 if after == before else 0
        if fails >= 3:
            return write_verdict(sdir, cells_dir, override="rig_chunk_fail")
    v = write_verdict(sdir, cells_dir)
    if v["status"] != "final":
        v = write_verdict(sdir, cells_dir, override="rig_plan_exhausted")
    return v


# ---------------------------------------------------------------- fleet (untested, see the module docstring)

def _manifest(folder):
    m = {}
    for root, dirs, files in os.walk(folder):
        dirs[:] = [d for d in dirs if d != "__pycache__"]
        for f in files:
            p = os.path.join(root, f)
            m[os.path.relpath(p, folder).replace("\\", "/")] = E.sha256_file(p)
    return m


def check_lease(pc, token):
    r = subprocess.run([sys.executable, "-I", LEASE, "renew", pc, token], capture_output=True, text=True)
    if r.returncode != 0:
        raise SystemExit("cogrig drive: lease on %s is not held with this token: %s" % (pc, (r.stdout + r.stderr).strip()))


def drive_pc(sdir, cells_dir, pc, token, log=print):
    if pc.upper() in ("PEARL", "STONE"):
        raise SystemExit("cogrig drive: %s is never used" % pc)
    sys.path.insert(0, FLEET)
    from fleet import boxes, enc, push, run          # noqa: E402  (the fleet stick's own tooling)
    from jobs import job, poll                       # noqa: E402
    with open(os.path.join(sdir, "session.json"), encoding="utf-8") as fh:
        session = json.load(fh)
    if not session["cell"].endswith("@" + pc):
        raise SystemExit("cogrig drive: session cell %s is not on %s" % (session["cell"], pc))
    box = boxes([pc])[pc]
    check_lease(pc, token)
    tag = hashlib.sha256(session["session"].encode()).hexdigest()[:12]
    rdir = REMOTE_RIG + "\\" + tag
    # push the tool when its manifest differs, and the session file
    man = _manifest(HERE)
    msha = hashlib.sha256(json.dumps(man, sort_keys=True).encode()).hexdigest()
    rc, out, err = run(box, enc(r"New-Item -ItemType Directory '%s','%s' -Force | Out-Null; if (Test-Path '%s\manifest.sha') { Get-Content '%s\manifest.sha' } else { 'none' }"
                                % (REMOTE_TOOL, rdir, REMOTE_TOOL, REMOTE_TOOL)), 60)
    if rc:
        raise SystemExit("cogrig drive: cannot reach %s: %s" % (pc, err))
    if out.strip().splitlines()[-1:] != [msha]:
        for item in os.listdir(HERE):
            if item != "__pycache__":
                prc, perr = push(box, os.path.join(HERE, item), REMOTE_TOOL.replace("\\", "/") + "/")
                if prc:
                    raise SystemExit("cogrig drive: push failed: %s" % perr)
        run(box, enc("Set-Content '%s\\manifest.sha' '%s'; 'x'" % (REMOTE_TOOL, msha)), 60)
    prc, perr = push(box, os.path.join(sdir, "session.json"), rdir.replace("\\", "/") + "/session.json")
    if prc:
        raise SystemExit("cogrig drive: session push failed: %s" % perr)
    limit = int(session.get("chunk_limit_s", 1200))
    fails, n = 0, 0
    bpath = os.path.join(sdir, "blocks.jsonl")
    while True:
        check_lease(pc, token)
        before = len(E.read_blocks(bpath))
        jid = "cog_%s_c%03d" % (tag, n)
        cmd = "%s -I %s\\cogrig.py chunk --session %s --budget-s %d" % (REMOTE_PY, REMOTE_TOOL, rdir, int(session.get("budget_s", limit - 180)))
        # low=False: the fleet's default BelowNormal priority would add noise to a timed run
        if not job(box, jid, cmd, cwd=rdir, env=None, limit=limit, low=False):
            raise SystemExit("cogrig drive: job %s did not start on %s" % (jid, pc))
        t0, rc = time.time(), None
        while rc is None and time.time() - t0 < limit + 120:
            time.sleep(20)
            rc, tail = poll(box, jid, 2)
        prc, text, perr = run(box, enc("Get-Content -Raw '%s\\blocks.jsonl' -ErrorAction SilentlyContinue" % rdir), 120)
        if text.strip():
            with open(bpath + ".tmp", "w", encoding="utf-8", newline="\n") as fh:
                fh.write(text.replace("\r\n", "\n").strip() + "\n")
            os.replace(bpath + ".tmp", bpath)
        after = len(E.read_blocks(bpath))
        log("cogrig drive: %s chunk %d rc=%s lines %d -> %d" % (pc, n, rc, before, after))
        n += 1
        if rc == 0:
            break
        if rc == 3:
            raise SystemExit("cogrig drive: chunk refused the session on %s" % pc)
        if rc == 12:
            return write_verdict(sdir, cells_dir, override="foreign_job")
        fails = fails + 1 if after == before else 0
        if fails >= 3:
            return write_verdict(sdir, cells_dir, override="rig_chunk_fail")
    v = write_verdict(sdir, cells_dir)
    if v["status"] != "final":
        v = write_verdict(sdir, cells_dir, override="rig_plan_exhausted")
    return v
