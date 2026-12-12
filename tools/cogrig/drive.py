"""Dev side: run a session to its verdict, chunk by chunk.

--local   chunks run on this PC (the caller already holds a coglock heavy slot; none is claimed here).
--pc PC   chunks run as fleet jobs on one exclusively leased PC (a 'timed' lease, checked and renewed each chunk).
          Its pure parts (the verified pull-back, the job numbering, the infra reasons, the watcher's answer, the
          SSH retry) are tested by selftest.py; the rest was first proven on QUARTZ (cell x86-sc98@QUARTZ, 2026-12-04).

While a chunk runs on the PC the driver holds ONE SSH session open (a sleeping loop that ends when the job's .rc
file appears) and starts nothing else there: every SSH command is a new powershell.exe on the PC (the fleet's SSH
shell), which the idle check would count as a foreign workload and as busy time in a 5 s load sample.
"""
import hashlib, json, os, shutil, subprocess, sys, tempfile, time
import audit
import estimator as E

HERE = os.path.dirname(os.path.abspath(__file__))
LEASE = "C:/BrokenNes-work/cog/lease.py"
FLEET = "E:/fleet"
REMOTE_TOOL = r"C:\brokennes\cog\cogrig"
REMOTE_RIG = r"C:\brokennes\cog\rig"
REMOTE_PY = r"C:\brokennes\kit\py\python.exe"
NOT_IDLE = ("not_idle", "not_idle_budget")


def load_cert(session, cells_dir):
    p = os.path.join(cells_dir, session["cell"] + ".json")
    if not os.path.exists(p):
        return None, None, p
    with open(p, encoding="utf-8") as fh:
        cell = json.load(fh)
    return cell, E.cert_core_sha(cell), p


def read_log(sdir):
    p = os.path.join(sdir, "chunk_log.jsonl")
    if not os.path.exists(p):
        return None
    out = []
    with open(p, encoding="utf-8", errors="replace") as fh:
        for raw in fh:
            try:
                out.append(json.loads(raw))
            except ValueError:
                pass
    return out


def judge_info():
    """Who computed the verdict (the dev side): recorded next to what the chunks recorded on the PC."""
    import socket
    return {"host": (os.environ.get("COMPUTERNAME") or socket.gethostname() or "?").upper(), "rig_sha": audit.rig_sha(),
            "python": audit.python_version(), "priority": audit.priority_class()}


def write_verdict(sdir, cells_dir, out=None, override=None, now=None, detail=None):
    """Compute the verdict from the files and write verdict.json through a temporary file and os.replace (a reader
    never sees a torn verdict). override = reason of a driver-level infra result; detail = what led to it."""
    import datetime
    sp = os.path.join(sdir, "session.json")
    with open(sp, encoding="utf-8") as fh:
        session = json.load(fh)
    sha = E.sha256_file(sp)
    shap = os.path.join(sdir, "session.sha256")
    if os.path.exists(shap) and open(shap).read().strip() != sha:
        raise E.Refused("session.json changed after its first leg (session.sha256 differs)")
    bp = os.path.join(sdir, "blocks.jsonl")
    lines = E.read_blocks(bp)
    if lines and read_log(sdir) is None:
        # The chunk log is what shows lines cut from the end of blocks.jsonl; without it the lines cannot be trusted.
        raise E.Refused("blocks.jsonl holds %d lines but chunk_log.jsonl is missing: no verdict without the chunk log" % len(lines))
    cert, csha, cfile = load_cert(session, cells_dir)
    v = E.judge(session, lines, cert, csha, sha, cfile if cert else None,
                now or datetime.datetime.now().isoformat(timespec="seconds"), chunk_log=read_log(sdir),
                blocks_sha=E.sha256_file(bp) if os.path.exists(bp) else None, judge_info=judge_info())
    if override and v["status"] != "final":
        v.update(status="final", verdict="unclear", reason=override, infra=True, reason_detail=detail)
    audit.save_json_atomic(out or os.path.join(sdir, "verdict.json"), v)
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
    s += "  host %s" % v.get("host")
    if v.get("reason_detail"):
        s += "\n  detail: %s" % v["reason_detail"]
    return s


def last_end(sdir):
    """The last 'end' event of chunk_log.jsonl: (reason, why list)."""
    ends = [e for e in (read_log(sdir) or []) if e.get("event") == "end"]
    if not ends:
        return None, None
    return ends[-1].get("reason"), ends[-1].get("why")


def infra_reason(reasons):
    """The driver-level infra reason for three chunks in a row that added nothing: it names the cause."""
    last = [r for r in reasons[-3:] if r]
    if last and all(r in NOT_IDLE for r in last):
        return "rig_not_idle"
    if last and all(r == "primer_failed" for r in last):
        return "rig_primer_failed"
    return "rig_chunk_fail"


class ChunkTrail:
    """Counts chunks that added nothing and remembers why each ended."""

    def __init__(self):
        self.fails, self.reasons, self.whys = 0, [], []

    def note(self, sdir, added):
        reason, why = last_end(sdir)
        self.reasons.append(reason)
        self.whys.append(why)
        self.fails = self.fails + 1 if not added else 0

    def detail(self):
        return "chunks ended: %s; last cause: %s" % (", ".join(str(r) for r in self.reasons[-3:]),
                                                     "; ".join(self.whys[-1]) if self.whys and self.whys[-1] else "-")


def finish(sdir, cells_dir):
    v = write_verdict(sdir, cells_dir)
    if v["status"] != "final":
        v = write_verdict(sdir, cells_dir, override="rig_plan_exhausted",
                          detail="the plan and its replacement quads ran out before a planned look decided")
    return v


def drive_local(sdir, cells_dir, budget_s=None, max_chunks=200, log=print):
    import idle
    with open(os.path.join(sdir, "session.json"), encoding="utf-8") as fh:
        session = json.load(fh)
    pc, host = E.pc_of(session), idle.host_name()
    if not pc or pc.upper() != host:
        raise E.Refused("this PC is %s, the session's cell %s is on %s: a session is measured on its cell's PC only" % (host, session["cell"], pc))
    trail = ChunkTrail()
    bp = os.path.join(sdir, "blocks.jsonl")
    for _ in range(max_chunks):
        before = len(E.read_blocks(bp))
        cmd = [sys.executable, "-I", os.path.join(HERE, "cogrig.py"), "chunk", "--session", sdir]
        if budget_s:
            cmd += ["--budget-s", str(budget_s)]
        rc = subprocess.run(cmd).returncode
        after = len(E.read_blocks(bp))
        if rc == 0:
            break
        if rc == 3:
            raise SystemExit("cogrig drive: chunk refused the session (rc 3; see its output and chunk_log.jsonl)")
        if rc == 13:
            raise SystemExit("cogrig drive: another chunk of this session is running (chunk.lock); nothing started")
        trail.note(sdir, after - before)
        if rc == 12:
            return write_verdict(sdir, cells_dir, override="foreign_job", detail=trail.detail())
        if trail.fails >= 3:
            return write_verdict(sdir, cells_dir, override=infra_reason(trail.reasons), detail=trail.detail())
    return finish(sdir, cells_dir)


# ---------------------------------------------------------------- fleet (untested on a PC, see the module docstring)

def lease_mode(leases, pc, token):
    """The mode ('timed' / 'shared') of the live lease on `pc` held with `token` in a leases.json dict, or None."""
    for l in ((leases.get("pcs") or {}).get(pc.upper()) or {}).get("leases") or []:
        if l.get("token") == token:
            return l.get("mode")
    return None


def check_lease(pc, token, lease_py=None, hours=8):
    """Renew the lease and require it to be a TIMED (exclusive) one: a timing session on a shared PC is refused."""
    lease_py = lease_py or os.environ.get("COGRIG_LEASE_PY") or LEASE
    r = subprocess.run([sys.executable, "-I", lease_py, "renew", pc, token, "--hours", str(hours)], capture_output=True, text=True)
    if r.returncode != 0:
        raise SystemExit("cogrig drive: lease on %s is not held with this token: %s" % (pc, (r.stdout + r.stderr).strip()))
    try:
        with open(os.path.join(os.path.dirname(os.path.abspath(lease_py)), "leases.json"), encoding="utf-8") as fh:
            mode = lease_mode(json.load(fh), pc, token)
    except (OSError, ValueError) as e:
        raise SystemExit("cogrig drive: cannot read the lease file beside %s: %s" % (lease_py, e))
    if mode != "timed":
        raise SystemExit("cogrig drive: the lease on %s is '%s', a timing session needs a 'timed' (exclusive) lease" % (pc, mode))


TRANSIENT_RC = (255, 124)          # ssh: connection failed / lost; fleet.run: timeout


def retry_ssh(call, tries=6, wait_s=20.0, sleep=time.sleep, log=None):
    """call() -> (rc, out, err). A transient SSH failure (rc 255: no connection, connection lost; rc 124: the call
    timed out) is retried up to `tries` times with a growing pause; any other rc is returned at once."""
    rc, out, err = call()
    k = 1
    while rc in TRANSIENT_RC and k < tries:
        if log:
            log("cogrig drive: SSH failure (rc %s: %s); try %d of %d in %.0f s" % (rc, (err or out or "").strip()[-120:], k + 1, tries, wait_s * k))
        sleep(wait_s * k)
        rc, out, err = call()
        k += 1
    return rc, out, err


def watch_script(jid, max_s):
    """PowerShell for the ONE SSH session held while job `jid` runs: sleep until its .rc file is there (or max_s)."""
    return (r"$rc='C:\fleet\jobs\%s.rc'; $t=[Diagnostics.Stopwatch]::StartNew(); "
            r"while (-not (Test-Path $rc) -and $t.Elapsed.TotalSeconds -lt %d) { Start-Sleep -Seconds 5 }; "
            r"if (Test-Path $rc) { Start-Sleep -Milliseconds 300; 'COGRIG-JOB ' + (Get-Content $rc -Raw).Trim() } else { 'COGRIG-JOB RUN' }; "
            r"'COGRIG-BOOT ' + (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToFileTimeUtc()") % (jid, int(max_s))


def parse_watch(out):
    """The watcher's answer -> (rc int, or None while the job runs / when nothing was said; boot id or None)."""
    rc, boot = None, None
    for ln in (out or "").splitlines():
        p = ln.split()
        if len(p) == 2 and p[0] == "COGRIG-JOB" and p[1].lstrip("-").isdigit():
            rc = int(p[1])
        elif len(p) == 2 and p[0] == "COGRIG-BOOT":
            boot = p[1]
    return rc, boot


def next_job_number(names):
    """names = [(job id, finished?)] of this session's jobs on the PC -> (next number, id of a job still running or None)."""
    top, running = -1, None
    for jid, done in names:
        try:
            k = int(jid.rsplit("_c", 1)[1])
        except (IndexError, ValueError):
            continue
        top = max(top, k)
        if not done:
            running = jid
    return top + 1, running


def new_pull_tmp(sdir):
    """A private folder for one pull. A shared '.pull_tmp' let a second drive of the same session (one that waits on
    a still-running chunk) rmtree the folder while the first was copying out of it: FileNotFoundError in adopt_pull."""
    return tempfile.mkdtemp(prefix=".pull_tmp_", dir=sdir)


def adopt_pull(tmp, sdir, manifest):
    """Check a pulled copy of the PC's session folder against the PC's own manifest, then take it over.
    Raises audit.PullError / E.Refused: nothing is copied unless every file matches and no line is lost."""
    audit.verify_pack(tmp, manifest)
    if audit.sha256_file(os.path.join(tmp, "session.json")) != audit.sha256_file(os.path.join(sdir, "session.json")):
        raise audit.PullError("the PC's session.json differs from the local one")
    new = E.read_blocks(os.path.join(tmp, "blocks.jsonl"))
    old = E.read_blocks(os.path.join(sdir, "blocks.jsonl"))
    if len(new) < len(old) or new[:len(old)] != old:
        raise audit.PullError("the PC's blocks.jsonl (%d lines) does not extend the local one (%d lines)" % (len(new), len(old)))
    for rel in sorted(manifest):
        if rel == "session.json":
            continue
        dst = os.path.join(sdir, rel)
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        shutil.copyfile(os.path.join(tmp, rel), dst + ".tmp")
        os.replace(dst + ".tmp", dst)
    return len(new)


def drive_pc(sdir, cells_dir, pc, token, log=print):
    if pc.upper() in ("PEARL", "STONE"):
        raise SystemExit("cogrig drive: %s is never used" % pc)
    sys.path.insert(0, FLEET)
    from fleet import boxes, enc, push, run          # noqa: E402  (the fleet stick's own tooling)
    from jobs import job, poll                       # noqa: E402
    from pull import pull                            # noqa: E402
    sp = os.path.join(sdir, "session.json")
    with open(sp, encoding="utf-8") as fh:
        session = json.load(fh)
    if (E.pc_of(session) or "").upper() != pc.upper():
        raise SystemExit("cogrig drive: session cell %s is not on %s" % (session["cell"], pc))
    box = boxes([pc])[pc]
    check_lease(pc, token)
    tag = hashlib.sha256(session["session"].encode()).hexdigest()[:12]
    rdir = REMOTE_RIG + "\\" + tag

    def remote(ps, timeout=120):
        rc, out, err = retry_ssh(lambda: run(box, enc(ps), timeout), log=log)
        if rc:
            raise SystemExit("cogrig drive: command failed on %s (rc %s): %s" % (pc, rc, (err or out)[-300:]))
        return out

    def spush(src, dst):
        rc, _, err = retry_ssh(lambda: (lambda r: (r[0], "", r[1]))(push(box, src, dst)), log=log)
        return rc, err

    def tool(args, timeout=300):
        return remote("& '%s' -I '%s\\cogrig.py' %s" % (REMOTE_PY, REMOTE_TOOL, args), timeout)

    # the measured identity of the PC, before anything is pushed
    name = remote("$env:COMPUTERNAME").strip().splitlines()[-1].strip().upper()
    if name != pc.upper():
        raise SystemExit("cogrig drive: the box called %s answers as %s" % (pc, name))
    # push the tool when its manifest differs
    msha = audit.rig_sha()
    # A session is measured by ONE rig code (the judge refuses mixed rig_sha lines). When this drive's rig differs
    # from the rig of the lines already measured (e.g. main moved while the session was interrupted), pushing it
    # would make the next line void the whole session: refuse before anything is pushed or run.
    done = E.read_blocks(os.path.join(sdir, "blocks.jsonl")) if os.path.exists(os.path.join(sdir, "blocks.jsonl")) else []
    seen = sorted({(l.get("rig") or {}).get("rig_sha") for l in done} - {None})
    if seen and seen != [msha]:
        raise SystemExit("cogrig drive: %s was measured with rig %s.., this checkout's rig is %s..: drive it from a "
                         "checkout of that rig code, or start a new session (a new --stamp)"
                         % (sdir, ",".join(x[:12] for x in seen), msha[:12]))
    out = remote(r"New-Item -ItemType Directory '%s','%s' -Force | Out-Null; if (Test-Path '%s\manifest.sha') { Get-Content '%s\manifest.sha' } else { 'none' }"
                 % (REMOTE_TOOL, rdir, REMOTE_TOOL, REMOTE_TOOL), 60)
    if out.strip().splitlines()[-1:] != [msha]:
        # a clean copy: a file that left the rig here must not stay in the PC's copy (it would change the rig_sha there)
        remote("if (Test-Path '%s') { Remove-Item '%s' -Recurse -Force }; New-Item -ItemType Directory '%s' -Force | Out-Null; 'x'"
               % (REMOTE_TOOL, REMOTE_TOOL, REMOTE_TOOL), 120)
        for item in os.listdir(HERE):
            if item != "__pycache__":
                prc, perr = spush(os.path.join(HERE, item), REMOTE_TOOL.replace("\\", "/") + "/")
                if prc:
                    raise SystemExit("cogrig drive: push failed: %s" % perr)
        remote("Set-Content '%s\\manifest.sha' '%s'; 'x'" % (REMOTE_TOOL, msha), 60)
        got = tool("rigsha").strip().splitlines()[-1].split()[-1]
        if got != msha:
            raise SystemExit("cogrig drive: the rig code on %s has sha %s.., pushed %s.." % (pc, got[:12], msha[:12]))
    # the build hashes come from the PC, before the first leg
    bp = os.path.join(sdir, "blocks.jsonl")
    fresh = not os.path.exists(bp) and not os.path.exists(os.path.join(sdir, "session.sha256"))
    changed = False
    for arm in ("A", "B"):
        a = session["arms"][arm]
        got = tool("buildsha \"%s\"" % a["build"]).strip().splitlines()[-1].split()[-1]
        if got in ("none", ""):
            raise SystemExit("cogrig drive: arm %s build %s is not on %s" % (arm, a["build"], pc))
        if not a.get("exe_sha256"):
            if not fresh:
                raise SystemExit("cogrig drive: the session has legs but no registered build hash for arm %s" % arm)
            a["exe_sha256"] = got
            changed = True
        elif a["exe_sha256"] != got:
            raise SystemExit("cogrig drive: arm %s build %s on %s has sha256 %s.., the session registered %s..: stale build"
                             % (arm, a["build"], pc, got[:12], a["exe_sha256"][:12]))
    if changed:
        audit.save_json_atomic(sp, session)
        log("cogrig drive: build hashes filled in from %s; session sha256 is now %s" % (pc, E.sha256_file(sp)))
    prc, perr = spush(sp, rdir.replace("\\", "/") + "/session.json")
    if prc:
        raise SystemExit("cogrig drive: session push failed: %s" % perr)
    limit = int(session.get("chunk_limit_s", 1200))
    trail = ChunkTrail()

    def wait(jid, boot0):
        """-> the job's rc, 'reboot' when the PC restarted under it, or None after the limit.
        One SSH session sleeps on the PC until the job's .rc file appears: no polling, so no powershell.exe starts
        while quads run (see the module docstring). The boot id and the CIM call come only after the job has ended.
        A lost connection is the one case that starts a second session (logged: it can cost one idle sample)."""
        t0 = time.time()
        while True:
            left = limit + 120 - (time.time() - t0)
            if left <= 0:
                return None
            rc, out, err = run(box, enc(watch_script(jid, left)), int(left) + 90)
            jrc, boot = parse_watch(out)
            if boot0 and boot and boot != boot0:
                return "reboot"
            if jrc is not None:
                poll(box, jid, 1)          # the job has ended: this only ends and deletes its scheduled task
                return jrc
            if rc in TRANSIENT_RC or boot is None:
                log("cogrig drive: the watching SSH session on %s ended (rc %s: %s); a new one in 60 s" % (pc, rc, (err or "").strip()[-120:]))
                time.sleep(60)

    def pull_back():
        man = json.loads(tool("pack --session \"%s\"" % rdir).strip().splitlines()[-1].split(" ", 1)[1])
        prc, msg, tmp = 1, "", None
        for k in range(4):                         # a failed transfer is repeated; a pulled copy that does not verify is not
            if tmp:
                shutil.rmtree(tmp, ignore_errors=True)
            tmp = new_pull_tmp(sdir)
            prc, msg = pull(box, rdir, tmp)
            if not prc:
                break
            log("cogrig drive: pull from %s failed (rc %s: %s); try %d of 4" % (pc, prc, msg, k + 2))
            time.sleep(20 * (k + 1))
        try:
            if prc:
                raise audit.PullError("pull from %s failed (rc %s): %s" % (pc, prc, msg))
            return adopt_pull(tmp, sdir, man)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    while True:
        check_lease(pc, token)
        before = len(E.read_blocks(bp))
        # a chunk of this session may still be running from an earlier drive: wait for it, never start a second
        out = remote(r"Get-ChildItem 'C:\fleet\jobs\cog_%s_c*.cmd' -ErrorAction SilentlyContinue | ForEach-Object { $_.BaseName + ' ' + (Test-Path ($_.FullName -replace '\.cmd$','.rc')) }; "
                     r"'COGRIG-BOOT ' + (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToFileTimeUtc()" % tag, 60)
        names = [(p.split()[0], p.split()[1] == "True") for p in out.splitlines() if p.startswith("cog_") and len(p.split()) == 2]
        boot0 = parse_watch(out)[1]
        n, running = next_job_number(names)
        if running:
            jid = running
            log("cogrig drive: job %s of this session is still on %s: waiting for it" % (jid, pc))
        else:
            jid = "cog_%s_c%03d" % (tag, n)
            cmd = "%s -I %s\\cogrig.py chunk --session %s --budget-s %d" % (REMOTE_PY, REMOTE_TOOL, rdir, int(session.get("budget_s", limit - 180)))
            # low=False keeps jobs.py from setting BelowNormal; the chunk then sets its own priority class and logs it
            # (a scheduled task starts at BelowNormal by default), and every leg gets an explicit priority flag.
            if not job(box, jid, cmd, cwd=rdir, env=None, limit=limit, low=False):
                raise SystemExit("cogrig drive: job %s did not start on %s" % (jid, pc))
        rc = wait(jid, boot0)
        after = pull_back()
        log("cogrig drive: %s job %s rc=%s lines %d -> %d" % (pc, jid, rc, before, after))
        if rc == 0:
            break
        if rc == 3:
            raise SystemExit("cogrig drive: chunk refused the session on %s (see chunk_log.jsonl)" % pc)
        if rc == 13:
            raise SystemExit("cogrig drive: another chunk of this session holds the lock on %s" % pc)
        trail.note(sdir, after - before)
        if rc in ("reboot", None):
            trail.reasons[-1] = "pc_rebooted" if rc == "reboot" else "job_lost"
        if rc == 12:
            return write_verdict(sdir, cells_dir, override="foreign_job", detail=trail.detail())
        if trail.fails >= 3:
            return write_verdict(sdir, cells_dir, override=infra_reason(trail.reasons), detail=trail.detail())
    return finish(sdir, cells_dir)
