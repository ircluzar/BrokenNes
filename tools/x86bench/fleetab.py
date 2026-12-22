"""x86bench fleet A/B: N interleaved rounds of several arms on one fleet PC, with a noise band.

Used through x86bench.py (fleet-ab / fleet-poll / fleet-sum / stats). Generalises the m8g scripts
(C:/BrokenNes-work/x86ceiling/m8g/ab.ps1 + rab.py, later r9d/ab.ps1 + sum.ps1):
  - an arm is  tag|bin|K=V;K=V|backend   (bin: a folder under C:\\brokennes\\x86\\bin on the PC, or a full
    path to a folder or exe; env and backend optional; backend = il | interp | x64 | default, see ARMS)
  - round r runs every arm once (order rotated by r), each arm runs every game; one process at a time
  - per run: framelog, picture hash, wav hash; per arm: the median over rounds of the warm median ms/frame,
    the round-to-round spread (= noise band), and paired per-round deltas against the first arm.
The fleet modules (E:/fleet) are imported only by the commands that reach a PC; `stats` needs none.
"""
import hashlib
import json
import os
import random
import statistics
import subprocess
import sys
import zipfile

FLEET = r"E:\fleet"
PC_PWSH = r"C:\brokennes\kit\pwsh\pwsh.exe"
PC_BINS = r"C:\brokennes\x86\bin"
PC_DATA = r"C:\brokennes\x86\data"
FRAME_MS_60 = 1000.0 / 60       # the fleet reports' "real time" convention (CEILING*.md: 16.667 / ms)
MIN_FREE_GB = 6.0
MAX_OTHER = 0.5                 # a timed run is "disturbed" when the rest of the PC used more than this many cores on average during it (DIAMOND idle: median 0.08, max 0.20 over 40 runs; a scan or a build is 1+)

# --arm: which CPU back end a run uses. il = the IL block compiler (today's default); interp = the
# interpreter (ground truth); x64 = the native emitter (X86_BACKEND comes with lane L2; a build without
# it ignores the variable, so only use x64 on a build that has it: the run log must show the back end).
ARMS = {
    "default": {},
    "il": {"X86_BACKEND": "il"},
    "interp": {"X86_NOJIT": "1"},
    "x64": {"X86_BACKEND": "x64"},
}

# Games on a fleet PC (the x86 kit layout under C:\brokennes\x86\data). sc98 / aoe are the M0 states.
_SC = r"--x86boot --machine WIN98-P166 --hdd {D}\sc98\hd_scpairC_256.img --hdd2 {D}\sc98\hd_scpairD.img --cd {D}\sc98\starcraft_xp_cd1.iso --apu SB16_D072 --loadstate {D}\sc98\%s"
_AOE = r"--x86boot --machine WIN98-P166 --hdd {D}\aoe\hd_aoeC.img --hdd2 {D}\aoe\hd_aoeD.img --cd {D}\aoe\age_of_empires.iso --apu SB16_D072 --loadstate {D}\aoe\%s"
GAMES = {
    "sc98": {"args": _SC % "st_sbingame2.bin", "env": {"X86_NONIC": "1"}},
    "aoe": {"args": _AOE % "st_a23.bin", "env": {"X86_NONIC": "1"}},
    "sc98lfb": {"args": _SC % "sc_lfb_ingame.bin", "env": {"X86_NONIC": "1"}},      # the r5-r9 A/B states
    "aoelfb": {"args": _AOE % "aoe_lfb_rmpm.bin", "env": {"X86_NONIC": "1"}},
}


def log(m):
    print(m, flush=True)


def arm_env(name):
    if name not in ARMS:
        raise SystemExit(f"x86bench: --arm {name}: have {', '.join(ARMS)}")
    return dict(ARMS[name])


def parse_arms(specs, default_backend="default"):
    """['tag|bin|K=V;K=V|backend', ...] -> [{tag, exe, env, backend, bin}]"""
    out = []
    for s in specs:
        f = (s.split("|") + ["", "", ""])[:4]
        tag, b, envs, be = f[0], f[1], f[2], f[3] or default_backend
        if not tag or not b:
            raise SystemExit(f"x86bench: arm '{s}': need tag|bin[|K=V;K=V[|backend]]")
        env = arm_env(be)
        for kv in [x for x in envs.split(";") if x]:
            k, v = kv.split("=", 1); env[k] = v
        exe = b if ":" in b else PC_BINS + "\\" + b
        if not exe.lower().endswith(".exe"):
            exe += r"\BrokenNes.Workshop.exe"
        out.append({"tag": tag, "exe": exe, "env": env, "backend": be, "bin": b})
    if len({a["tag"] for a in out}) != len(out):
        raise SystemExit("x86bench: arm tags must be unique")
    return out


# ---------------------------------------------------------------- the fleet side

def _fleet():
    sys.path.insert(0, FLEET)
    import fleet
    import jobs
    return fleet, jobs


def _box(pc):
    fleet, jobs = _fleet()
    if pc.upper() in ("PEARL", "STONE"):
        raise SystemExit("x86bench: never PEARL or STONE")
    bs = fleet.boxes([pc])
    if pc not in bs:
        raise SystemExit(f"x86bench: no fleet PC {pc}")
    return fleet, jobs, bs[pc]


def pc_state(pc):
    """(others, free GB, load %) : emulator / build processes running there, free space on C:, CPU load."""
    fleet, jobs, b = _box(pc)
    rc, out, err = fleet.run(b, fleet.enc(
        "@(Get-Process BrokenNes*, dotnet, MSBuild, VBCSCompiler -EA 0).Count; "
        "[math]::Round((Get-PSDrive C).Free / 1GB, 1); (Get-CimInstance Win32_Processor | Measure-Object LoadPercentage -Average).Average"), 90)
    v = out.split()
    if rc != 0 or len(v) < 3:
        raise SystemExit(f"x86bench: {pc} did not answer: rc {rc} {out} {err[-200:]}")
    return int(v[0]), float(v[1].replace(",", ".")), float(v[2].replace(",", "."))


def start(pc, name, arms, games, reps, frames, pcdir, timed=True, keep_wav=False, limit_h=12, force=False):
    fleet, jobs, b = _box(pc)
    others, free, load = pc_state(pc)
    log(f"x86bench: {pc}: {others} emulator/build process(es), {free} GB free, CPU load {load:.0f}%")
    if free < MIN_FREE_GB:
        raise SystemExit(f"x86bench: {pc} has under {MIN_FREE_GB} GB free: stop and report")
    if timed and others and not force:
        raise SystemExit(f"x86bench: {pc} is busy ({others} process(es)): a timed run must be alone (--untimed for exactness-only runs)")
    out = pcdir + "\\" + name
    spec = {"out": out, "reps": reps, "frames": frames, "keepWav": bool(keep_wav), "timed": bool(timed), "pc": pc,
            "clearEnv": sorted({k for a in ARMS.values() for k in a}),
            "arms": [{"tag": a["tag"], "exe": a["exe"], "env": a["env"], "backend": a["backend"], "bin": a["bin"]} for a in arms],
            "games": [{"name": g, "args": GAMES[g]["args"].replace("{D}", PC_DATA), "env": GAMES[g]["env"]} for g in games]}
    exes = sorted({a["exe"] for a in arms})
    rc, o, e = fleet.run(b, fleet.enc("; ".join("Test-Path '%s'" % x for x in exes)), 60)
    if "False" in o or rc != 0:
        raise SystemExit(f"x86bench: a build is missing on {pc}: {dict(zip(exes, o.split()))}")
    import tempfile
    tmp = os.path.join(tempfile.mkdtemp(prefix="x86bench_"), name)
    os.makedirs(tmp)
    with open(os.path.join(tmp, "spec.json"), "w", encoding="ascii") as fh:
        json.dump(spec, fh, indent=1)
    import shutil
    shutil.copy(os.path.join(os.path.dirname(os.path.abspath(__file__)), "fleet_ab.ps1"), tmp)
    r = jobs.put(tmp, out, names=[pc])
    shutil.rmtree(os.path.dirname(tmp), ignore_errors=True)
    if r.get(pc) != "put":
        raise SystemExit(f"x86bench: could not send the spec: {r}")
    ok = jobs.job(b, name, r"%s -NoProfile -File %s\fleet_ab.ps1 -Spec %s\spec.json" % (PC_PWSH, out, out), limit=int(limit_h * 3600), low=False)
    log(f"x86bench: job {name} on {pc}: {'started' if ok else 'COULD NOT START'} -> {out}")
    return 0 if ok else 1


def poll(pc, name, pcdir):
    fleet, jobs, b = _box(pc)
    rc, tail = jobs.poll(b, name, 3)
    r = fleet.run(b, fleet.enc(r"$f = '%s\%s\results.tsv'; if (Test-Path $f) { $l = @(Get-Content $f | ? { $_ -notmatch '^#' }); $l.Count; $l | select -Last 1; (Get-Content $f | select -Last 1) }" % (pcdir, name)), 60)[1].splitlines()
    done = int(r[0]) if r and r[0].isdigit() else 0
    alldone = bool(r) and r[-1].startswith("# ALLDONE")
    log(f"x86bench: {name} on {pc}: job rc {'running' if rc is None else rc}, {done} run(s) done{', ALLDONE' if alldone else ''}"
        + (f"; last: {r[1]}" if len(r) > 1 else "") + (f"; log: {tail.strip()[-300:]}" if tail.strip() else ""))
    return 0 if alldone else (2 if rc is None else 1)


def fetch(pc, name, pcdir, dest):
    """framelogs + outputs + results.tsv + spec.json of a run -> dest (a zip made on the PC, removed after)."""
    fleet, jobs, b = _box(pc)
    src = pcdir + "\\" + name
    z = r"C:\fleet\x86bench_%s.zip" % name
    rc, o, e = fleet.run(b, fleet.enc(r"Remove-Item '%s' -Force -EA 0; Compress-Archive -Path '%s\*.fl','%s\*.txt','%s\results.tsv','%s\spec.json' -DestinationPath '%s' -CompressionLevel Fastest; (Get-Item '%s').Length" % (z, src, src, src, src, z, z)), 600)
    if rc != 0:
        raise SystemExit(f"x86bench: zip on {pc} failed: {o} {e[-300:]}")
    os.makedirs(dest, exist_ok=True)
    lz = os.path.join(dest, "_fetch.zip")
    p = subprocess.run([fleet.SCP, *fleet.OPTS, "-q", "%s@%s:%s" % (b["user"], b["ip"], z.replace("\\", "/")), lz], capture_output=True, text=True, timeout=900)
    if p.returncode != 0:
        raise SystemExit(f"x86bench: copy from {pc} failed: {p.stderr[-300:]}")
    with zipfile.ZipFile(lz) as zf:
        zf.extractall(dest)
    os.remove(lz)
    fleet.run(b, fleet.enc("Remove-Item '%s' -Force" % z), 60)
    log(f"x86bench: fetched {name} from {pc} -> {dest}")


# ---------------------------------------------------------------- statistics (no fleet needed)

def read_fl(path):
    ms, hs, ins, tail = [], [], 0, {}
    with open(path, encoding="utf-8", errors="replace") as fh:
        for line in fh:
            if line.startswith("# end"):
                t = line.split()[2:]
                tail = {t[i]: t[i + 1] for i in range(0, len(t) - 1, 2)}
            elif line.strip() and not line.startswith("#"):
                p = line.split()
                ms.append(float(p[1])); ins += int(p[2]); hs.append(p[3])
    return ms, hs, ins, tail


def run_record(path, warm):
    ms, hs, ins, tail = read_fl(path)
    w = sorted(ms[warm:]) if len(ms) > warm else []
    rec = {"frames": len(ms), "pic": hashlib.md5("".join(hs).encode("ascii")).hexdigest()[:10], "instr": ins, "tail": tail}
    if len(ms) >= 1000:   # work drift: guest instructions per frame, last tenth against the first (a heavier scene is not a slowdown)
        with open(path, encoding="utf-8", errors="replace") as fh:
            iv = [int(x.split()[2]) for x in fh if x.strip() and not x.startswith("#")]
        k = len(iv) // 10; a, b = sum(iv[warm:warm + k]), sum(iv[-k:])
        rec["instr_drift_pct"] = (b / a - 1) * 100 if a else 0.0
    if w:
        n = len(w); wm = ms[warm:]
        rec.update({"warm_median_ms": w[n // 2], "warm_mean_ms": sum(w) / n, "p99_ms": w[min(n - 1, int(.99 * n))], "max_ms": w[-1],
                    "total_ms": sum(ms), "over_50ms": sum(1 for x in wm if x > 50), "over_33ms": sum(1 for x in wm if x > 33.333),
                    "deciles_ms": [round(statistics.median(wm[i * n // 10:(i + 1) * n // 10]), 4) for i in range(10)] if n >= 100 else []})
    return rec


def _band(vals):
    """median, min, max, spread % (full range / median), half-band %, MAD % of a list of per-round values."""
    med = statistics.median(vals)
    mad = statistics.median([abs(v - med) for v in vals])
    return {"n": len(vals), "median": med, "mean": sum(vals) / len(vals), "min": min(vals), "max": max(vals),
            "spread_pct": (max(vals) - min(vals)) / med * 100, "band_pct": (max(vals) - min(vals)) / 2 / med * 100,
            "low_pct": (min(vals) - med) / med * 100, "high_pct": (max(vals) - med) / med * 100, "mad_pct": mad / med * 100,
            "sd_pct": (statistics.stdev(vals) / med * 100) if len(vals) > 1 else 0.0}


def _boot_ci(vals, seed=1, n=4000):
    """95% bootstrap interval of the median (fixed seed, so a report can be reproduced)."""
    if len(vals) < 3:
        return (min(vals), max(vals))
    r = random.Random(seed); k = len(vals)
    meds = sorted(statistics.median([vals[r.randrange(k)] for _ in range(k)]) for _ in range(n))
    return (meds[int(.025 * n)], meds[int(.975 * n) - 1])


def stats(d, warm=100, expect=None, quiet=False, max_other=MAX_OTHER):
    """Summary of a fetched run folder -> dict (also written to d/ab.json and d/ab.md)."""
    spec = json.load(open(os.path.join(d, "spec.json"), encoding="utf-8")) if os.path.exists(os.path.join(d, "spec.json")) else {}
    rows, alldone = [], False
    for line in open(os.path.join(d, "results.tsv"), encoding="utf-8", errors="replace"):
        if line.startswith("# ALLDONE"):
            alldone = True
        if line.startswith("#") or not line.strip():
            continue
        name, game, arm, rep, rc, oth, load, wav, st, wall, own, ocpu = (line.rstrip("\r\n").split("\t") + [""] * 12)[:12]
        fl = os.path.join(d, name + ".fl")
        rec = run_record(fl, warm) if os.path.exists(fl) else {"frames": 0, "pic": "-"}
        rec.update({"name": name, "game": game, "arm": arm, "rep": int(rep), "rc": int(rc), "others": int(oth or 0),
                    "load": float((load or "0").replace(",", ".")), "wav": wav, "start_utc": st,
                    "wall_s": float(wall) if wall else None, "own_cpu_s": float(own) if own else None,
                    "other_cores": (float(ocpu) / float(wall)) if wall and ocpu and float(wall) > 0 else None})
        rows.append(rec)
    games = [g["name"] for g in spec.get("games", [])] or sorted({r["game"] for r in rows})
    arms = [a["tag"] for a in spec.get("arms", [])] or sorted({r["arm"] for r in rows})
    frames = spec.get("frames")
    res = {"dir": d, "pc": spec.get("pc"), "frames": frames, "reps": spec.get("reps"), "warm_skip": warm, "timed": spec.get("timed", True),
           "complete": alldone, "arms": spec.get("arms"), "games": {}, "problems": []}
    L = []
    L.append(f"x86bench fleet A/B: {d}")
    L.append(f"PC {spec.get('pc')}  frames {frames}  rounds {spec.get('reps')}  warm = frames {warm}+  ms = median host ms per guest frame of one run; "
             f"RT = {FRAME_MS_60:.3f} / ms" + ("" if alldone else "  ** INCOMPLETE (no ALLDONE) **"))
    for a in spec.get("arms", []):
        L.append(f"  arm {a['tag']}: {a['exe']}  backend {a.get('backend', 'default')}  env {a['env'] or '{}'}")
    bad = [r for r in rows if r["rc"] != 0 or (frames and r["frames"] != frames)]
    busy = [r for r in rows if r["others"] > 0]
    for r in bad:
        res["problems"].append(f"{r['name']}: rc {r['rc']}, {r['frames']} frames")
    if busy and spec.get("timed", True):
        res["problems"].append("another emulator/build process was running before: " + ", ".join(r["name"] for r in busy) + " (their timings are excluded)")
    timed = spec.get("timed", True)
    dist = [r for r in rows if timed and r.get("other_cores") is not None and r["other_cores"] > max_other]
    if dist:
        res["problems"].append(f"disturbed (the rest of the PC used over {max_other} core during the run; timings excluded): "
                               + ", ".join("%s %.2f" % (r["name"], r["other_cores"]) for r in dist))
    res["max_other_cores"] = max_other
    oc = [r["other_cores"] for r in rows if r.get("other_cores") is not None]
    if oc:
        L.append(f"rest of the PC during the runs: median {statistics.median(oc):.3f} core, max {max(oc):.3f} (limit {max_other})")
    for g in games:
        G = res["games"][g] = {"arms": {}, "delta_vs_" + arms[0]: {}}
        L.append("")
        L.append(f"== {g} ==")
        L.append(f"{'arm':<10} {'N':>2} {'median ms':>10} {'RT %':>7} {'min':>8} {'max':>8} {'spread %':>9} {'band +-%':>9} {'MAD %':>6}  {'mean-ms med':>11}  pic/wav")
        per = {}
        for a in arms:
            rs = sorted([r for r in rows if r["game"] == g and r["arm"] == a], key=lambda r: r["rep"])
            ok = [r for r in rs if r["rc"] == 0 and "warm_median_ms" in r and not (r["others"] > 0 and timed) and r not in dist
                  and not (frames and r["frames"] != frames)]
            hs = sorted({(r["pic"], r["wav"]) for r in rs if r["frames"]})
            entry = {"runs": [{k: r.get(k) for k in ("name", "rep", "rc", "frames", "warm_median_ms", "warm_mean_ms", "p99_ms", "max_ms", "over_50ms",
                                                    "over_33ms", "total_ms", "pic", "wav", "others", "load", "deciles_ms", "tail", "instr",
                                                    "wall_s", "own_cpu_s", "other_cores", "instr_drift_pct", "start_utc")} for r in rs],
                     "hashes": ["%s/%s" % h for h in hs]}
            if len(hs) > 1:
                res["problems"].append(f"{g}.{a}: runs of one arm differ: {entry['hashes']}")
            if ok:
                bd = _band([r["warm_median_ms"] for r in ok]); bm = _band([r["warm_mean_ms"] for r in ok])
                entry.update({"warm_median": bd, "warm_mean": bm, "rt_pct": FRAME_MS_60 / bd["median"] * 100})
                per[a] = {r["rep"]: r["warm_median_ms"] for r in ok}
                L.append(f"{a:<10} {bd['n']:>2} {bd['median']:>10.3f} {FRAME_MS_60 / bd['median'] * 100:>7.1f} {bd['min']:>8.3f} {bd['max']:>8.3f} "
                         f"{bd['spread_pct']:>9.2f} {bd['band_pct']:>9.2f} {bd['mad_pct']:>6.2f}  {bm['median']:>11.3f}  {' '.join(entry['hashes'])}")
            else:
                L.append(f"{a:<10}  no usable run")
            G["arms"][a] = entry
        ref = arms[0]
        if ref in per:
            rb = G["arms"][ref]["warm_median"]
            for a in arms[1:]:
                if a not in per:
                    continue
                common = sorted(set(per[ref]) & set(per[a]))
                ds = [(per[a][k] / per[ref][k] - 1) * 100 for k in common]
                if not ds:
                    continue
                md = statistics.median(ds); lo, hi = _boot_ci(ds)
                inside = abs(md) <= rb["band_pct"]
                same = G["arms"][a]["hashes"] == G["arms"][ref]["hashes"]
                G["delta_vs_" + ref][a] = {"n": len(ds), "median_pct": md, "min_pct": min(ds), "max_pct": max(ds), "ci95_pct": [lo, hi],
                                           "per_round_pct": [round(x, 3) for x in ds], "inside_ref_band": inside, "hashes_equal_ref": same,
                                           "ratio_of_medians_pct": (G["arms"][a]["warm_median"]["median"] / rb["median"] - 1) * 100}
                L.append(f"{a} vs {ref}: paired per-round delta median {md:+.2f}% (range {min(ds):+.2f}..{max(ds):+.2f}, 95% CI of the median "
                         f"{lo:+.2f}..{hi:+.2f}, N={len(ds)}); {'INSIDE' if inside else 'OUTSIDE'} {ref}'s noise band (+-{rb['band_pct']:.2f}%); "
                         f"hashes {'identical' if same else 'DIFFER'}")
        if expect and g in expect:
            for a in arms:
                h = G["arms"][a]["hashes"]
                if h and h != [expect[g]]:
                    res["problems"].append(f"{g}.{a}: hash {h} is not the expected {expect[g]}")
            L.append(f"expected {expect[g]}: " + ", ".join(f"{a} {'ok' if G['arms'][a]['hashes'] == [expect[g]] else 'NO'}" for a in arms))
    if frames and frames >= 6000:     # a soak: spikes, drift over the run, memory at the end
        L.append("")
        L.append("== soak view (per run) ==")
        L.append(f"{'run':<22} {'rc':>3} {'frames':>6} {'median':>8} {'mean':>8} {'p99':>8} {'max':>8} {'>33ms':>6} {'>50ms':>6} {'first 10%':>9} {'last 10%':>9} {'drift %':>8} {'instr dr %':>10} {'other':>6}  memory")
        for r in rows:
            if "warm_median_ms" not in r:
                L.append(f"{r['name']:<22} {r['rc']:>3} {r['frames']:>6}  no frames"); continue
            dc = r.get("deciles_ms") or [0, 0]
            drift = (dc[-1] / dc[0] - 1) * 100 if dc[0] else 0
            t = r.get("tail", {})
            L.append(f"{r['name']:<22} {r['rc']:>3} {r['frames']:>6} {r['warm_median_ms']:>8.3f} {r['warm_mean_ms']:>8.3f} {r['p99_ms']:>8.3f} {r['max_ms']:>8.2f} "
                     f"{r['over_33ms']:>6} {r['over_50ms']:>6} {dc[0]:>9.3f} {dc[-1]:>9.3f} {drift:>+8.2f} {r.get('instr_drift_pct', 0):>+10.2f} {(r.get('other_cores') if r.get('other_cores') is not None else -1):>6.2f}  peak_ws {t.get('peak_ws_mb', '?')} MB private {t.get('private_mb', '?')} gc_heap {t.get('gc_heap_mb', '?')} gc {t.get('gc012', '?')}")
    L.append("")
    L.append("problems: " + ("none" if not res["problems"] else ""))
    for p in res["problems"]:
        L.append("  - " + p)
    L.append("drift % = median ms of the last tenth against the first; instr dr % = the same for guest instructions per frame.") if frames and frames >= 6000 else None
    L.append("noise band = half the range of the per-round warm medians of one arm, as % of its median (spread % = the full range).")
    res["text"] = "\n".join(L)
    with open(os.path.join(d, "ab.json"), "w", encoding="utf-8") as fh:
        json.dump(res, fh, indent=1)
    with open(os.path.join(d, "ab.md"), "w", encoding="utf-8") as fh:
        fh.write("```\n" + res["text"] + "\n```\n")
    if not quiet:
        log(res["text"])
    return res
