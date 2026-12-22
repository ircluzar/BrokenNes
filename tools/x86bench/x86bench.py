"""x86bench: speed + picture-exactness bench for the x86 console (Workshop --x86boot --loadstate).

Commands (run with python -I; see README.md next to this file):
  run   one run of a state for N frames: host ms per guest frame (mean/p50/p99), guest instructions,
        peak memory, a hash of every frame's picture -> OUT/run.json (+ log, framelog, end shot)
  ab    A and B builds interleaved (A,B,A,B,... N reps) on one heavylock slot -> table + OUT/ab.json
  diff  per-frame hashes of two runs; every non-identical frame gets both shots and a diff PNG
        (pixels changed, max channel delta) -> OUT/diff.json + OUT/diff.md
  build build a repo checkout's Workshop (Release) into the bench's bin folder and print the exe
  presets  list the presets
  fleet-ab / fleet-poll / fleet-sum / stats
        N interleaved rounds of several arms on one fleet PC (the m8g scripts, generalised): the median
        ms/frame per arm with its round-to-round noise band, paired deltas, picture + sound hashes
  --arm il|interp|x64|default (run, ab, fleet-ab): the CPU back end of the run (fleetab.ARMS)

A build is an exe path (BrokenNes.Workshop.exe) or a repo checkout directory (built with dotnet into
C:\\BrokenNes-work\\x86bench\\bin\\<dirname>_<commit>[_dirty<hash>]).
Heavy runs hold a slot of C:/BrokenNes-work/heavylock.sh (claimed here, waited for, always released).
"""
import argparse
import datetime
import hashlib
import json
import os
import shutil
import statistics
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import fleetab  # noqa: E402  (next to this file; python -I does not add the script folder)

WORK = r"C:\BrokenNes-work"
BENCH = os.path.join(WORK, "x86bench")
STATES = os.path.join(BENCH, "states")
BINS = os.path.join(BENCH, "bin")
RUNS = os.path.join(BENCH, "runs")
HEAVYLOCK = "C:/BrokenNes-work/heavylock.sh"
EXE_NAME = "BrokenNes.Workshop.exe"
FRAME_MS_REAL = 1000.0 / 70   # one VGA frame of machine time (the --frametimes convention)

PRESETS = {
    "q2": {
        "desc": "Quake II GL demo1 timedemo, Win98 on P3 866 + GeForce FX 5200 + 256 MB (q2perf q2_demostart.bin: "
                "Enter on START.BAT + 30 frames; the timedemo draws from about +5 to +145)",
        "state": os.path.join(STATES, "q2_demostart.bin"),
        "args": ["--machine", "WIN98-P3-866", "--video", "fx5200", "--mem", "256", "--apu", "SB16_D072",
                 "--hdd", os.path.join(STATES, "q2_win98_fx5200_2gb.img"),
                 "--hdd2", os.path.join(STATES, "q2_game.n98d")],
        "env": {"X86_NONIC": "1"},
        "frames": 120,
    },
    "gf256": {
        "desc": "Quake II GL demo1 timedemo, Win98 on P166 MMX + GeForce 256 (NVIDIA 5.32) (gf256_q2_timedemo.bin: "
                "timedemo 1 + demomap demo1.dm2 typed into the console of geforce\\st_q2game2.bin, saved once the demo draws)",
        "state": os.path.join(STATES, "gf256_q2_timedemo.bin"),
        "args": ["--machine", "WIN98-P166", "--video", "geforce", "--apu", "SB16_D072",
                 "--hdd", os.path.join(STATES, "gf256_q2_c.img"),
                 "--cd", os.path.join(WORK, "x86_cds", "quake2.cue")],
        "env": {},
        "frames": 120,
    },
    # ---- trickle-down presets (docs/projects/x86-trickle-down-plan.md, Phase R, 2026-12-03)
    "sc98": {
        "desc": "StarCraft in game, Win98 on P166 MMX + S3 Trio64 (sc98\\pair\\st_sbingame2.bin; DirectDraw 640x480x8)",
        "state": os.path.join(STATES, "sc98_st_sbingame2.bin"),
        "args": ["--machine", "WIN98-P166", "--apu", "SB16_D072",
                 "--hdd", os.path.join(STATES, "hd_scpairC_256.img"), "--hdd2", os.path.join(STATES, "hd_scpairD.img"),
                 "--cd", os.path.join(WORK, "x86_cds", "starcraft_xp_cd1.iso")],
        "env": {"X86_NONIC": "1"},
        "frames": 600,
    },
    "aoe": {
        "desc": "Age of Empires in game, Win98 on P166 MMX + S3 Trio64 (aoe\\st_a23.bin; DirectDraw 640x480x8)",
        "state": os.path.join(STATES, "aoe_st_a23.bin"),
        "args": ["--machine", "WIN98-P166", "--apu", "SB16_D072",
                 "--hdd", os.path.join(STATES, "hd_aoeC.img"), "--hdd2", os.path.join(STATES, "hd_aoeD.img"),
                 "--cd", os.path.join(WORK, "x86_cds", "age_of_empires.iso")],
        "env": {"X86_NONIC": "1"},
        "frames": 600,
    },
    "voodoo": {
        "desc": "Quake II 3.05 demo1 on 3dfxgl (Glide), Win98 on P166 MMX + S3 Trio64 + 3dfx Voodoo 1 (voodoo\\disks\\st_q16.bin, the "
                "Voodoo gate's busy-card state; 640x480 16-bit)",
        "state": os.path.join(STATES, "voodoo_st_q16.bin"),
        "args": ["--machine", "WIN98-P166-VOODOO", "--hdd", os.path.join(STATES, "voodoo_hd_q2.img"),
                 "--cd", os.path.join(WORK, "x86_cds", "quake2.cue")],
        "env": {"X86_NONIC": "1"},
        "frames": 300,
    },
    "qdos": {
        "desc": "Quake 1.06 timedemo demo1 under FreeDOS, P166 MMX board (VGA mode 13h through the S3), CPU + x87 only "
                "(qdos_p166_f4500.bin: bench\\disks\\quakedos.img booted 4500 frames). Other CPU models: the qdos_386 / qdos_486 / "
                "qdos_dx4 / qdos_p2 / qdos_p3 presets (a state records its CPU model)",
        "state": os.path.join(STATES, "qdos_p166_f4500.bin"),
        "args": ["--machine", "WIN98-P166", "--hdd", os.path.join(STATES, "qdos_quakedos.img")],
        "env": {"X86_NONIC": "1"},
        "frames": 600,
    },
    "qdos_386": {
        "desc": "Quake 1.06 timedemo demo1 under FreeDOS on the 386DX + 387 (same disk as qdos; a state records its CPU model, so each model has its own state, taken inside the timedemo)",
        "state": os.path.join(STATES, "qdos_386_s30000.bin"),
        "args": ["--machine", "WIN98-P166", "--cpu", "386DX+387", "--hdd", os.path.join(STATES, "qdos_quakedos.img")],
        "env": {"X86_NONIC": "1"},
        "frames": 600,
    },
    "qdos_486": {
        "desc": "Quake 1.06 timedemo demo1 under FreeDOS on the 486DX2 (same disk as qdos; a state records its CPU model, so each model has its own state, taken inside the timedemo)",
        "state": os.path.join(STATES, "qdos_486dx2_s9000.bin"),
        "args": ["--machine", "WIN98-P166", "--cpu", "486DX2", "--hdd", os.path.join(STATES, "qdos_quakedos.img")],
        "env": {"X86_NONIC": "1"},
        "frames": 600,
    },
    "qdos_dx4": {
        "desc": "Quake 1.06 timedemo demo1 under FreeDOS on the 486DX4 (same disk as qdos; a state records its CPU model, so each model has its own state, taken inside the timedemo)",
        "state": os.path.join(STATES, "qdos_486dx4_s6000.bin"),
        "args": ["--machine", "WIN98-P166", "--cpu", "486DX4", "--hdd", os.path.join(STATES, "qdos_quakedos.img")],
        "env": {"X86_NONIC": "1"},
        "frames": 600,
    },
    "qdos_p2": {
        "desc": "Quake 1.06 timedemo demo1 under FreeDOS on the Pentium II (same disk as qdos; a state records its CPU model, so each model has its own state, taken inside the timedemo)",
        "state": os.path.join(STATES, "qdos_p2_s701.bin"),
        "args": ["--machine", "WIN98-P166", "--cpu", "P2", "--hdd", os.path.join(STATES, "qdos_quakedos.img")],
        "env": {"X86_NONIC": "1"},
        "frames": 600,
    },
    "qdos_p3": {
        "desc": "Quake 1.06 timedemo demo1 under FreeDOS on the Pentium III (same disk as qdos; a state records its CPU model, so each model has its own state, taken inside the timedemo)",
        "state": os.path.join(STATES, "qdos_p3_s301.bin"),
        "args": ["--machine", "WIN98-P166", "--cpu", "P3", "--hdd", os.path.join(STATES, "qdos_quakedos.img")],
        "env": {"X86_NONIC": "1"},
        "frames": 600,
    },
}


# ---------------------------------------------------------------- helpers

def log(msg):
    print(msg, flush=True)


def stamp():
    return datetime.datetime.now().strftime("%Y%m%d_%H%M%S")


def find_sh():
    for c in (shutil.which("sh"), r"C:\Program Files\Git\bin\sh.exe", r"C:\Program Files\Git\usr\bin\sh.exe"):
        if c and os.path.exists(c):
            return c
    raise SystemExit("x86bench: no sh found for heavylock.sh (install Git for Windows)")


class HeavySlot:
    """Holds one heavylock slot (claim waits until one is free; release only with our token)."""

    def __init__(self, who, wait_min=240, skip=False):
        self.who, self.wait_min, self.skip = who, wait_min, skip
        self.slot = self.token = None

    def __enter__(self):
        if self.skip:
            log("x86bench: --no-lock: running without a heavylock slot (the caller holds one)")
            return self
        sh = find_sh(); t0 = time.time(); said = False
        while True:
            r = subprocess.run([sh, HEAVYLOCK, "claim", self.who], capture_output=True, text=True)
            if r.returncode == 0 and r.stdout.split():
                self.slot, self.token = r.stdout.split()[:2]
                log(f"x86bench: holding heavylock {self.slot}")
                return self
            if time.time() - t0 > self.wait_min * 60:
                raise SystemExit(f"x86bench: no heavylock slot free after {self.wait_min} min")
            if not said:
                log("x86bench: all heavylock slots taken, waiting (checks every 30 s)"); said = True
            time.sleep(30)

    def __exit__(self, *exc):
        if self.slot:
            r = subprocess.run([find_sh(), HEAVYLOCK, "release", self.slot, self.token], capture_output=True, text=True)
            log(f"x86bench: {(r.stdout or r.stderr).strip()}")
            self.slot = None
        return False


def git(repo, *a):
    return subprocess.run(["git", "-C", repo, *a], capture_output=True, text=True, check=True).stdout.strip()


def resolve_build(spec, rebuild=False):
    """An exe path, a folder holding the exe, or a repo checkout (built into BINS). Returns (exe, info)."""
    p = os.path.abspath(spec)
    if os.path.isfile(p):
        return p, {"exe": p}
    if os.path.isfile(os.path.join(p, EXE_NAME)):
        return os.path.join(p, EXE_NAME), {"exe": os.path.join(p, EXE_NAME)}
    if not os.path.isfile(os.path.join(p, "Workshop", "BrokenNes.Workshop.csproj")):
        raise SystemExit(f"x86bench: {spec} is neither {EXE_NAME}, a folder holding it, nor a repo checkout")
    head = git(p, "rev-parse", "--short=10", "HEAD")
    dirty = git(p, "status", "--porcelain", "--untracked-files=no", "--", "Workshop", "Windows", "Core")
    tag = head
    if dirty:
        diff = subprocess.run(["git", "-C", p, "diff", "HEAD", "--", "Workshop", "Windows", "Core"], capture_output=True).stdout
        tag += "_dirty" + hashlib.sha256(diff).hexdigest()[:8]
    out = os.path.join(BINS, f"{os.path.basename(p.rstrip(os.sep))}_{tag}")
    exe = os.path.join(out, EXE_NAME)
    if rebuild or not os.path.isfile(exe):
        log(f"x86bench: building {p} ({tag}) -> {out}")
        r = subprocess.run(["dotnet", "build", os.path.join(p, "Workshop", "BrokenNes.Workshop.csproj"), "-c", "Release",
                            "-o", out, "-nologo", "-v", "q"], capture_output=True, text=True)
        if r.returncode != 0 or not os.path.isfile(exe):
            print(r.stdout[-4000:], r.stderr[-2000:])
            raise SystemExit("x86bench: build failed")
    return exe, {"exe": exe, "repo": p, "commit": head, "dirty": bool(dirty)}


def pct(sorted_vals, q):
    return sorted_vals[min(len(sorted_vals) - 1, int(q * len(sorted_vals)))]


def summarize(frames, warmup=0):
    ms = [f["ms"] for f in frames[warmup:]]
    if not ms:
        return {}
    s = sorted(ms); mean = sum(ms) / len(ms)
    ins = [f["instr"] for f in frames[warmup:] if f["instr"] > 0]
    return {"frames": len(ms), "warmup_skipped": warmup, "mean_ms": round(mean, 3), "p50_ms": round(pct(s, .5), 3),
            "p99_ms": round(pct(s, .99), 3), "min_ms": round(s[0], 3), "max_ms": round(s[-1], 3),
            "total_s": round(sum(ms) / 1000, 3), "real_time_pct": round(FRAME_MS_REAL / mean * 100, 3),
            "instr_per_frame": round(sum(ins) / len(ins)) if ins else None,
            "minstr_per_s": round(sum(ins) / (sum(ms) / 1000) / 1e6, 2) if ins and sum(ms) > 0 else None}


def read_framelog(path):
    frames, tail = [], {}
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            if line.startswith("# end"):
                t = line.split()[2:]
                tail = {t[i]: t[i + 1] for i in range(0, len(t) - 1, 2)}
            elif line.strip() and not line.startswith("#"):
                i, ms, ins, h, w, hh = line.split()
                frames.append({"i": int(i), "ms": float(ms), "instr": int(ins), "hash": h, "w": int(w), "h": int(hh)})
    return frames, tail


def setup_from(args):
    """(state, extra machine args, env, frames) from --preset and/or --state/--arg/--env."""
    pr = PRESETS.get(args.preset) if args.preset else None
    if args.preset and pr is None:
        raise SystemExit(f"x86bench: no preset {args.preset} (have {', '.join(PRESETS)})")
    state = args.state or (pr and pr["state"])
    if not state:
        raise SystemExit("x86bench: give --preset or --state")
    margs = list(pr["args"]) if pr else []
    for a in args.arg or []:
        margs += a.split(" ") if a.startswith("--") and " " in a else [a]
    env = dict(pr["env"]) if pr else {}
    for e in args.env or []:
        k, v = e.split("=", 1); env[k] = v
    if getattr(args, "arm", None):
        env.update(fleetab.arm_env(args.arm))
    frames = args.frames or (pr and pr["frames"]) or 120
    return state, margs, env, frames


def side_env(env, arm):
    """env of one ab side: the common env plus that side's --arm-a / --arm-b back end."""
    e = dict(env)
    if arm:
        e.update(fleetab.arm_env(arm))
    return e


def do_run(exe, state, margs, env, frames, out, label="", shots=None, shotlist=None, timeout=None):
    """One Workshop run (the caller holds a heavy slot). Returns the run record (also written to OUT/run.json)."""
    os.makedirs(out, exist_ok=True)
    flog = os.path.join(out, "framelog.txt"); rlog = os.path.join(out, "run.log")
    cmd = [exe, "--x86boot", *margs, "--loadstate", state, "--frames", str(frames), "--frametimes", "--irqstat", "--jitstat",
           "--framelog", flog, "--shot", os.path.join(out, "end.png")]
    if shots:
        cmd += ["--frameshots", shots]
        if shotlist:
            cmd += ["--frameshotlist", ",".join(str(x) for x in shotlist)]
    full_env = dict(os.environ)
    for k in fleetab.CLEAR_ENV:      # the back end comes from --arm / --env only, never from the caller's shell
        full_env.pop(k, None)
    full_env.update(env)
    t0 = time.perf_counter()
    with open(rlog, "w", encoding="utf-8") as fh:
        rc = subprocess.run(cmd, stdout=fh, stderr=subprocess.STDOUT, env=full_env, timeout=timeout).returncode
    wall = (time.perf_counter() - t0) * 1000
    if not os.path.exists(flog):
        raise SystemExit(f"x86bench: no framelog (does {exe} have --framelog? it came in with tools/x86bench); see {rlog}")
    fr, tail = read_framelog(flog)
    text = open(rlog, encoding="utf-8", errors="replace").read()
    loadms = None
    for line in text.splitlines():
        if line.startswith("x86boot: loadstate"):
            try:
                parts = line.split(": read ")[1].split(" ms + load ")
                loadms = round(float(parts[0]) + float(parts[1].split(" ms")[0]), 1)
            except (IndexError, ValueError):
                pass
    rec = {"label": label, "exe": exe, "state": state, "frames_asked": frames, "args": margs, "env": env, "cmd": cmd,
           "backend": fleetab.backend_of_output(text, env, is_text=True),
           "rc": rc, "wall_ms": round(wall), "loadstate_ms": loadms, "when": datetime.datetime.now().isoformat(timespec="seconds"),
           "summary": summarize(fr), "summary_skip10": summarize(fr, 10) if len(fr) > 20 else None,
           "memory": {k: (int(v) if v.isdigit() else v) for k, v in tail.items()},
           "frame_hashes": [f["hash"] for f in fr], "frame_ms": [f["ms"] for f in fr], "frame_instr": [f["instr"] for f in fr],
           "frame_size": [f"{f['w']}x{f['h']}" for f in fr]}
    with open(os.path.join(out, "run.json"), "w", encoding="utf-8") as fh:
        json.dump(rec, fh, indent=1)
    return rec


def line_of(rec):
    s = rec["summary"]; m = rec.get("memory", {})
    if not s:
        return f"{rec['label']}: no frames (rc {rec['rc']})"
    ipf = s.get("instr_per_frame")
    return (f"{rec['label']:<6} mean {s['mean_ms']:9.2f} ms  p50 {s['p50_ms']:9.2f}  p99 {s['p99_ms']:9.2f}  "
            f"({s['real_time_pct']:.2f}% real time)  instr/frame {ipf if ipf is not None else '-'}  "
            f"peak {m.get('peak_ws_mb', '?')} MB  frames {s['frames']}  rc {rec['rc']}  backend {backend_word(rec)}")


def backend_word(rec):
    b = rec.get("backend") or {}
    st = b.get("status", "?")
    return f"{b.get('claim', '?')} {st.upper() if st in ('unconfirmed', 'wrong') else st}"


def backend_bad(rec):
    return (rec.get("backend") or {}).get("status") in ("unconfirmed", "wrong")


# ---------------------------------------------------------------- commands

def cmd_presets(args):
    for k, p in PRESETS.items():
        ok = os.path.exists(p["state"])
        log(f"{k}: {p['desc']}\n    state {p['state']} ({'present' if ok else 'MISSING'}), frames {p['frames']}, "
            f"env {p['env']}\n    args {' '.join(p['args'])}")


def cmd_build(args):
    exe, info = resolve_build(args.build, rebuild=args.rebuild)
    log(exe)


def cmd_run(args):
    exe, binfo = resolve_build(args.build)
    state, margs, env, frames = setup_from(args)
    out = args.out or os.path.join(RUNS, f"run_{args.preset or 'state'}_{stamp()}")
    with HeavySlot(f"x86bench run {os.path.basename(out)}", skip=args.no_lock):
        rec = do_run(exe, state, margs, env, frames, out, label=args.label or "run",
                     shots=os.path.join(out, "shots") if args.shots else None, timeout=args.timeout)
    rec["build"] = binfo
    with open(os.path.join(out, "run.json"), "w", encoding="utf-8") as fh:
        json.dump(rec, fh, indent=1)
    log(line_of(rec))
    if rec.get("summary_skip10"):
        s = rec["summary_skip10"]; log(f"       without the first 10 frames: mean {s['mean_ms']:.2f} p50 {s['p50_ms']:.2f} p99 {s['p99_ms']:.2f}")
    log(f"       back end: {rec['backend']['why']}")
    log(f"x86bench: {out}")
    if backend_bad(rec):
        log(f"x86bench: PROBLEM: back end {backend_word(rec)}: this run's numbers and hashes say nothing about {rec['backend']['claim']}")
        return 3
    return 0 if rec["rc"] == 0 else 1


def first_diff(ha, hb):
    n = min(len(ha), len(hb))
    d = [i for i in range(n) if ha[i] != hb[i]]
    return d


def cmd_ab(args):
    a_exe, a_info = resolve_build(args.a)
    b_exe, b_info = resolve_build(args.b)
    state, margs, env, frames = setup_from(args)
    out = args.out or os.path.join(RUNS, f"ab_{args.preset or 'state'}_{stamp()}")
    os.makedirs(out, exist_ok=True)
    recs = {"A": [], "B": []}
    order = ["A", "B"] if not args.b_first else ["B", "A"]
    with HeavySlot(f"x86bench ab {os.path.basename(out)}", skip=args.no_lock):
        for rep in range(1, args.reps + 1):
            for side in order:
                exe = a_exe if side == "A" else b_exe
                r = do_run(exe, state, margs, side_env(env, args.arm_a if side == "A" else args.arm_b), frames,
                           os.path.join(out, f"{side.lower()}{rep}"), label=f"{side}{rep}", timeout=args.timeout)
                recs[side].append(r); log(line_of(r))
    res = {"a": a_info, "b": b_info, "state": state, "args": margs, "env": env, "frames": frames, "reps": args.reps, "runs": {},
           "arm": args.arm, "arm_a": args.arm_a, "arm_b": args.arm_b, "problems": []}
    # the back end each side really ran, from its runs' own output: an arm that is not confirmed there is not timed
    badside = {}
    for side in ("A", "B"):
        rs = recs[side]; bad = [r for r in rs if backend_bad(r)]
        res["backend_" + side.lower()] = [r["backend"] for r in rs]
        log(f"{side} back end: {backend_word(rs[0])} in {len(rs) - len(bad)} of {len(rs)} run(s): {rs[0]['backend']['why']}")
        if bad:
            badside[side] = True
            res["problems"].append(f"side {side}: back end {backend_word(bad[0])} in {len(bad)} of {len(rs)} run(s) (timings excluded): {bad[0]['backend']['why']}")
    log("")
    log(f"{'side':<5} {'mean ms (per rep)':<40} {'median mean':>12} {'median p50':>11} {'median p99':>11} {'real time':>10} {'peak MB':>8}")
    med = {}
    for side in ("A", "B"):
        rs = recs[side]; sm = [r["summary"] for r in rs if r["summary"]]
        if not sm:
            log(f"{side}: no frames"); continue
        mm = statistics.median([s["mean_ms"] for s in sm]); med[side] = mm
        m50 = statistics.median([s["p50_ms"] for s in sm]); m99 = statistics.median([s["p99_ms"] for s in sm])
        peak = max(int(r["memory"].get("peak_ws_mb", 0)) for r in rs)
        log(f"{side:<5} {' '.join('%.1f' % s['mean_ms'] for s in sm):<40} {mm:12.2f} {m50:11.2f} {m99:11.2f} {FRAME_MS_REAL / mm * 100:9.2f}% {peak:8d}")
        res["runs"][side] = {"dirs": [os.path.join(out, f"{side.lower()}{i + 1}") for i in range(len(rs))],
                             "mean_ms": [s["mean_ms"] for s in sm], "p50_ms": [s["p50_ms"] for s in sm], "p99_ms": [s["p99_ms"] for s in sm],
                             "median_mean_ms": mm, "median_p50_ms": m50, "median_p99_ms": m99, "peak_ws_mb": peak,
                             "instr_per_frame": sm[0].get("instr_per_frame")}
    if badside:
        log("timings of side " + " and ".join(sorted(badside)) + " are EXCLUDED (back end not confirmed): no speed-up and no delta is given")
    if "A" in med and "B" in med and not badside:
        sp = med["A"] / med["B"]; res["speedup_b_over_a"] = round(sp, 4)
        log(f"B vs A: {sp:.3f}x speed (B takes {(med['B'] / med['A'] - 1) * 100:+.1f}% time per frame)")
    # N and noise band: the round-to-round spread of each side's per-run median (frames 10+), and the paired per-round deltas
    wm = {s_: [statistics.median(r["frame_ms"][10:] or r["frame_ms"]) for r in recs[s_] if r["frame_ms"]] for s_ in ("A", "B")}
    for side in ("A", "B"):
        if wm[side]:
            bd = fleetab._band(wm[side]); res["runs"].setdefault(side, {})["warm_median"] = bd
            log(f"{side}: N={bd['n']} median of per-run medians {bd['median']:.3f} ms, range {bd['min']:.3f}..{bd['max']:.3f}, "
                f"noise band +-{bd['band_pct']:.2f}% (spread {bd['spread_pct']:.2f}%)")
    if wm["A"] and len(wm["A"]) == len(wm["B"]) and not badside:
        ds = [(b / a - 1) * 100 for a, b in zip(wm["A"], wm["B"])]; md = statistics.median(ds); lo, hi = fleetab._boot_ci(ds)
        inside = abs(md) <= res["runs"]["A"]["warm_median"]["band_pct"]
        under, gl = fleetab.gate_line(md, hi, inside)
        res["delta_b_vs_a"] = {"n": len(ds), "median_pct": md, "min_pct": min(ds), "max_pct": max(ds), "ci95_pct": [lo, hi], "inside_a_band": inside,
                               "gate_pct": fleetab.GATE_PCT, "under_gate": under, "m1_gate": gl}
        log(f"B vs A paired per-round delta: median {md:+.2f}% (range {min(ds):+.2f}..{max(ds):+.2f}, 95% CI of the median {lo:+.2f}..{hi:+.2f}, "
            f"N={len(ds)}): {'INSIDE' if inside else 'OUTSIDE'} A's noise band; under {fleetab.GATE_PCT:g}%: {'yes' if under else 'NO'}; "
            f"M1 gate (band AND under {fleetab.GATE_PCT:g}%, read with the interval): {gl}")
    # exactness: every run against A1 (A reps against each other = determinism; B against A = the change)
    ref = recs["A"][0]["frame_hashes"]; ex = {}
    for side in ("A", "B"):
        for r in recs[side]:
            d = first_diff(ref, r["frame_hashes"])
            n = len(r["frame_hashes"])
            if n != len(ref) and not d:   # a short (crashed / stopped) run is not "identical"
                d = [min(n, len(ref))]
            ex[r["label"]] = {"differing_frames": len(d), "first": d[0] if d else None, "of": min(len(ref), n),
                              "frames": n, "frames_a1": len(ref)}
    res["exactness_vs_A1"] = ex
    for k, v in ex.items():
        if k != "A1":
            log(f"frames vs A1: {k}: {'identical' if v['differing_frames'] == 0 else '%d of %d differ, first %s' % (v['differing_frames'], v['of'], v['first'])}"
                + ("" if v["frames"] == v["frames_a1"] else f" (frame count {v['frames']} vs A1 {v['frames_a1']})"))
    if badside:
        log("  (side " + " and ".join(sorted(badside)) + ": back end not confirmed, so 'identical' above is NOT evidence about the back end that side names)")
    bd = ex.get("B1", {}).get("differing_frames")
    if bd:
        log(f"x86bench: B's pictures differ from A's: list them with\n  python -I tools/x86bench/x86bench.py diff {os.path.join(out, 'a1')} {os.path.join(out, 'b1')}")
    log("problems: " + ("none" if not res["problems"] else ""))
    for pr in res["problems"]:
        log("  - " + pr)
    with open(os.path.join(out, "ab.json"), "w", encoding="utf-8") as fh:
        json.dump(res, fh, indent=1)
    log(f"x86bench: {os.path.join(out, 'ab.json')}")
    return 3 if res["problems"] else 0


def _expect(args):
    ex = {}
    for e in args.expect or []:
        g, h = e.split("=", 1); ex[g] = h
    return ex


def cmd_fleet_ab(args):
    games = args.games.split(",")
    for g in games:
        if g not in fleetab.GAMES:
            raise SystemExit(f"x86bench: no fleet game {g} (have {', '.join(fleetab.GAMES)})")
    arms = fleetab.parse_arms(args.arms, args.arm or "default")
    return fleetab.start(args.pc, args.name, arms, games, args.reps, args.frames, args.pcdir, timed=not args.untimed,
                         keep_wav=args.keep_wav, limit_h=args.limit_hours, force=args.force)


def cmd_fleet_poll(args):
    return fleetab.poll(args.pc, args.name, args.pcdir)


def cmd_fleet_sum(args):
    dest = args.out or os.path.join(RUNS, f"fleet_{args.pc}_{args.name}")
    fleetab.fetch(args.pc, args.name, args.pcdir, dest)
    res = fleetab.stats(dest, warm=args.warm, expect=_expect(args), max_other=args.max_other, gate=args.gate_pct)
    log(f"x86bench: {os.path.join(dest, 'ab.json')}")
    return 0 if res["complete"] and not res["problems"] else 3


def cmd_stats(args):
    res = fleetab.stats(args.dir, warm=args.warm, expect=_expect(args), max_other=args.max_other, gate=args.gate_pct)
    return 0 if res["complete"] and not res["problems"] else 3


def load_run(p):
    j = os.path.join(p, "run.json") if os.path.isdir(p) else p
    with open(j, encoding="utf-8") as fh:
        r = json.load(fh)
    r["_dir"] = os.path.dirname(os.path.abspath(j))
    return r


def shots_for(run, frames, dest, no_lock, timeout):
    """PNGs of these frames: from the run's own shots folder when it has them, else by running the same command again."""
    have = os.path.join(run["_dir"], "shots")
    need = [f for f in frames if not os.path.exists(os.path.join(have, f"f{f:05d}.png"))]
    if not need:
        return have
    os.makedirs(dest, exist_ok=True)
    log(f"x86bench: re-running {run['label'] or run['_dir']} for {len(need)} shot(s)")
    with HeavySlot(f"x86bench diff shots {os.path.basename(run['_dir'])}", skip=no_lock):
        rec = do_run(run["exe"], run["state"], run["args"], run["env"], max(frames) + 1, os.path.join(dest, "rerun"),
                     label="rerun", shots=dest, shotlist=need, timeout=timeout)
    if rec["frame_hashes"][:len(run["frame_hashes"])] != run["frame_hashes"][:len(rec["frame_hashes"])]:
        log("x86bench: WARNING: the re-run's frames do not match the original run's hashes (the run is not deterministic)")
    for f in frames:
        src = os.path.join(have, f"f{f:05d}.png")
        if os.path.exists(src) and not os.path.exists(os.path.join(dest, f"f{f:05d}.png")):
            shutil.copy(src, dest)
    return dest


def cmd_diff(args):
    try:
        from PIL import Image, ImageChops
    except ImportError:
        raise SystemExit("x86bench diff needs Pillow (python -m pip install pillow)")
    ra, rb = load_run(args.run_a), load_run(args.run_b)
    ha, hb = ra["frame_hashes"], rb["frame_hashes"]
    d = first_diff(ha, hb)
    out = args.out or os.path.join(RUNS, f"diff_{stamp()}")
    os.makedirs(out, exist_ok=True)
    res = {"a": ra["_dir"], "b": rb["_dir"], "frames_compared": min(len(ha), len(hb)), "frames_a": len(ha), "frames_b": len(hb),
           "differing": len(d), "first": d[0] if d else None, "frames": []}
    if not d:
        log(f"x86bench: all {res['frames_compared']} frames identical" + ("" if len(ha) == len(hb) else f" (A has {len(ha)}, B {len(hb)})"))
        if len(ha) != len(hb):
            log("x86bench: the frame counts differ, so the runs are not identical")
    else:
        pick = d if args.max_shots <= 0 or len(d) <= args.max_shots else d[:args.max_shots]
        log(f"x86bench: {len(d)} of {res['frames_compared']} frames differ (first {d[0]}); pictures for {len(pick)}")
        sa = shots_for(ra, pick, os.path.join(out, "a_shots"), args.no_lock, args.timeout)
        sb = shots_for(rb, pick, os.path.join(out, "b_shots"), args.no_lock, args.timeout)
        rows = []
        for f in pick:
            ia = Image.open(os.path.join(sa, f"f{f:05d}.png")).convert("RGB")
            ib = Image.open(os.path.join(sb, f"f{f:05d}.png")).convert("RGB")
            item = {"frame": f, "a_png": os.path.join(sa, f"f{f:05d}.png"), "b_png": os.path.join(sb, f"f{f:05d}.png")}
            if ia.size != ib.size:
                item.update({"size_a": ia.size, "size_b": ib.size, "pixels_changed": None, "max_delta": None})
            else:
                df = ImageChops.difference(ia, ib)
                mx = max(hi for lo, hi in df.getextrema())
                # per-pixel max channel delta (not luma: convert("L") rounds a 1-step change in R or B to 0)
                r_, g_, b_ = df.split()
                dmax = ImageChops.lighter(ImageChops.lighter(r_, g_), b_)
                changed = sum(dmax.histogram()[1:])
                # the diff picture: unchanged pixels as a dim copy of A, changed ones bright red (scaled by delta)
                base = Image.eval(ia.convert("L"), lambda v: v // 4).convert("RGB")
                red = Image.new("RGB", ia.size, (255, 0, 0))
                amp = Image.eval(dmax, lambda v: 0 if v == 0 else min(255, 96 + v * 16))
                vis = Image.composite(red, base, amp)
                dp = os.path.join(out, f"diff_f{f:05d}.png"); vis.save(dp)
                item.update({"pixels_changed": changed, "pixels_total": ia.size[0] * ia.size[1], "max_delta": mx, "diff_png": dp})
            rows.append(item)
            log(f"  frame {f:5d}: {item['pixels_changed']} pixels changed, max channel delta {item['max_delta']}")
        res["frames"] = rows
        if len(pick) < len(d):
            res["not_pictured"] = d[len(pick):]
    with open(os.path.join(out, "diff.json"), "w", encoding="utf-8") as fh:
        json.dump(res, fh, indent=1)
    with open(os.path.join(out, "diff.md"), "w", encoding="utf-8") as fh:
        fh.write(f"# x86bench diff\n\nA: {res['a']}\nB: {res['b']}\n\n{res['differing']} of {res['frames_compared']} frames differ"
                 f"{'' if not d else f', first {d[0]}'}.\n\n")
        if res["frames"]:
            fh.write("| frame | pixels changed | max channel delta | diff |\n|---|---|---|---|\n")
            for r in res["frames"]:
                fh.write(f"| {r['frame']} | {r['pixels_changed']} | {r['max_delta']} | {os.path.basename(r.get('diff_png') or '-')} |\n")
    log(f"x86bench: {out}")
    return 0 if not d and len(ha) == len(hb) else 3


def main(argv=None):
    ap = argparse.ArgumentParser(prog="x86bench", description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)

    def common(p):
        p.add_argument("--preset", help="q2 or gf256 (see 'presets')")
        p.add_argument("--state", help="a savestate (instead of / overriding the preset's)")
        p.add_argument("--arg", action="append", help="extra Workshop args, e.g. --arg \"--mem 128\" (repeatable)")
        p.add_argument("--env", action="append", help="NAME=VALUE for the run (repeatable), e.g. X86_NVNORASTER=1")
        p.add_argument("--frames", type=int, help="frames to run (preset default 120)")
        p.add_argument("--out", help="output folder (default C:\\BrokenNes-work\\x86bench\\runs\\...)")
        p.add_argument("--no-lock", action="store_true", help="do not claim a heavylock slot (the caller holds one)")
        p.add_argument("--timeout", type=int, default=None, help="seconds per Workshop run")
        p.add_argument("--arm", choices=list(fleetab.ARMS), help="CPU back end of the run(s): il, interp, x64 (default: the build's own)")

    p = sub.add_parser("presets"); p.set_defaults(fn=cmd_presets)
    p = sub.add_parser("build"); p.add_argument("build"); p.add_argument("--rebuild", action="store_true"); p.set_defaults(fn=cmd_build)
    p = sub.add_parser("run"); p.add_argument("build", help="exe, folder with the exe, or repo checkout"); common(p)
    p.add_argument("--label"); p.add_argument("--shots", action="store_true", help="also a PNG of every frame (OUT/shots)")
    p.set_defaults(fn=cmd_run)
    p = sub.add_parser("ab"); p.add_argument("a"); p.add_argument("b"); common(p)
    p.add_argument("--reps", type=int, default=3); p.add_argument("--b-first", action="store_true")
    p.add_argument("--arm-a", choices=list(fleetab.ARMS), help="back end of side A only (e.g. --arm-a il --arm-b x64 on one build)")
    p.add_argument("--arm-b", choices=list(fleetab.ARMS), help="back end of side B only")
    p.set_defaults(fn=cmd_ab)
    p = sub.add_parser("diff"); p.add_argument("run_a"); p.add_argument("run_b")
    p.add_argument("--out"); p.add_argument("--no-lock", action="store_true"); p.add_argument("--timeout", type=int, default=None)
    p.add_argument("--max-shots", type=int, default=50, help="picture at most this many differing frames (0 = all)")
    p.set_defaults(fn=cmd_diff)

    def fl(p):
        p.add_argument("pc", help="fleet PC name (never PEARL / STONE)"); p.add_argument("name", help="job and folder name")
        p.add_argument("--pcdir", default=r"C:\brokennes\x86\x64s\bench", help="folder on the PC that holds the run folders")

    p = sub.add_parser("fleet-ab", help="start N interleaved rounds on a fleet PC (claim its lease first)"); fl(p)
    p.add_argument("--arms", nargs="+", required=True, metavar="tag|bin|K=V;K=V|backend", help="the first arm is the reference")
    p.add_argument("--arm", choices=list(fleetab.ARMS), help="back end of every arm that names none")
    p.add_argument("--games", default="sc98,aoe"); p.add_argument("--reps", type=int, default=10); p.add_argument("--frames", type=int, default=2000)
    p.add_argument("--untimed", action="store_true", help="exactness only: may share the PC (timings are then not usable)")
    p.add_argument("--force", action="store_true", help="start a timed run although other emulator/build processes run (they are recorded per run)")
    p.add_argument("--keep-wav", action="store_true"); p.add_argument("--limit-hours", type=float, default=12)
    p.set_defaults(fn=cmd_fleet_ab)
    p = sub.add_parser("fleet-poll", help="exit 0 = all done, 2 = running, 1 = ended early"); fl(p); p.set_defaults(fn=cmd_fleet_poll)
    p = sub.add_parser("fleet-sum", help="fetch the framelogs and print the table with N and the noise band"); fl(p)
    p.add_argument("--out"); p.add_argument("--warm", type=int, default=100, help="frames skipped at the start of each run (default 100)")
    p.add_argument("--expect", action="append", metavar="game=pic/wav", help="hashes every arm must give")
    p.add_argument("--max-other", type=float, default=fleetab.MAX_OTHER, help="cores the rest of the PC may use during a timed run")
    p.add_argument("--gate-pct", type=float, default=fleetab.GATE_PCT, help="the 'under N%%' slowdown test printed next to INSIDE/OUTSIDE (default 1)")
    p.set_defaults(fn=cmd_fleet_sum)
    p = sub.add_parser("stats", help="the same table again from a fetched folder"); p.add_argument("dir")
    p.add_argument("--warm", type=int, default=100); p.add_argument("--expect", action="append", metavar="game=pic/wav")
    p.add_argument("--max-other", type=float, default=fleetab.MAX_OTHER); p.add_argument("--gate-pct", type=float, default=fleetab.GATE_PCT)
    p.set_defaults(fn=cmd_stats)
    a = ap.parse_args(argv)
    return a.fn(a) or 0


if __name__ == "__main__":
    sys.exit(main())
