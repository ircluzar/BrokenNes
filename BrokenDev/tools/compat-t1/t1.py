"""Great Compatibility Catalog P3/T1: the scripted Tier-1 checker (no model calls).

Per game: boot on BrokenNes's accuracy core, find the title screen (picture change detection), press Start, play a
generic per-console input script for a few minutes, run the same script on the reference emulator (Mesen 2.1.1,
headless test runner), compare checkpoint pictures palette-blind, grade (OK / Jank / Broken / Nothing + tags), keep
checkpoint screenshots + a .bnm movie, and write the catalog record (catalog.update).

    python t1.py run --console nes [--limit N] [--only SHA1,..] [--force] [--minutes 2]
    python t1.py one --console nes --sha1 <sha1>        (one game, prints the result)
    python t1.py report --console nes                   (grade counts + failure clusters from the records)

Resume: a game whose record already has extra.t1.version == T1_VERSION is skipped (unless --force), and every game's
result is written to the catalog the moment it is graded, so an interrupted run just starts again.

Heavy-job lock: every emulator run takes one of the machine-wide slots C:\\BrokenNes-work\\heavy\\slot1..4 (mkdir is
atomic) and drops it as soon as that run ends. This driver uses one slot at a time (its runs are sequential).
Only NES is wired up so far; other consoles need their own runner (ConsoleRunCli) and Mesen/BizHawk settings.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import socket
import subprocess
import sys
import time
from collections import Counter, defaultdict

import numpy as np
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "catalog"))
import catalog  # noqa: E402

# md is graded as T1_VERSION + MD_VERSION (t1_version). md2: Genesis Start presses held START_HOLD["md"] = 40 frames (was 8):
# boot-timing differences vs Genplus-gx (S3&K, S&K+S2, Gaiares, Raiden Trad) made an 8-frame press land in frames one emulator
# reads the pad and the other does not; a 40-frame hold is read on both. Every other console keeps 8 and its version string.
MD_VERSION = "-md2"
SNES_VERSION = "-hr-tol2"   # -tol2 (2026-12-12): BN_TOL below   # snes: Mesen hi-res/interlace pictures read at their real size + boot-offset title row (release1 2026-12-12)
GB_VERSION = "-gbpf"   # gb/gbc: reference pictures also compared up to colour relabelling (PFREE, release1 2026-12-12)
GBC_VERSION = "-pb"    # gb + gbc: Mesen's pictures numbered from after its 13-frame boot as well, not only its input (mesen_t1.lua, release1 gb2)
# gg2 (release2 L1, 2026-12-13, user: "Yes, change it"): Game Gear Start presses held 40 frames as well (243/375 GG titles graded
# Jank "differs right after Start": Mesen 2.1.1 missed the 8-frame GG Start press that BrokenNes took) + the boot-offset title row
# skip (TITLE_SKIP) for gg: World Series Baseball / WSB '95 show the SEGA logo on BrokenNes while Mesen is still black at f60.
GG_VERSION = "-gg2"
# sms2 (release2, 2026-12-13, user: "Yes, turn it on"): the boot-offset title row skip (TITLE_SKIP) for sms as well
# (American Pro Football / Walter Payton Football: boot-offset title-row differences, as on the GG football carts)
SMS_VERSION = "-sms2"
START_HOLD = {"md": 40, "gg": 40}
# BNT1_MD_INPUT_TOL (release3 L7 2026-12-13; DEFAULT ON since L9 2026-12-14, user "Turn it on"; =0 turns it off; version suffix "-it1"): a Genesis title graded Jank
# "differs right after Start" is played once more on BrokenNes with its script one frame earlier (the BizHawk pictures are
# reused) and keeps that grade when it is better; the row records bnInputShift -1 and the why says so (never silent).
# Why: BrokenNes's game logic often runs ~1 frame ahead of Genplus-gx from power-on (Genplus's random 68000 start phase + the
# pending VINT it drops, L1-boot.md; BrokenNes follows ares/BlastEm), the same lead the picture window already allows for
# (refFrame = f-1), so a press on the same absolute frame can land one game frame apart: College Football's National
# Championship takes Start from BrokenNes frame 130 (the last frame of the 40-frame hold) and skips the SEGA logo, Genplus does not;
# Golden Axe polls Start every other frame in its SEGA-logo loop ($44C). A fixed -1 for every title regressed Ishido (its lead is 0),
# so it is a tolerance, like SNES's BN_TOL, not a shift. BNT1_MD_INPUT_SHIFT=N still forces a fixed shift (tests only).
MD_INPUT_TOL = os.environ.get("BNT1_MD_INPUT_TOL", "1") == "1"
MD_INPUT_LAG = int(os.environ.get("BNT1_MD_INPUT_SHIFT", "0"))


def shift_script(script, n):
    """a "f:Buttons,f:,..." script with every frame number moved by n (n > 0: later, n < 0: earlier, never below frame 0)"""
    if not script or not n:
        return script
    out = []
    for st in script.split(","):
        f, _, b = st.partition(":")
        out.append("%d:%s" % (max(0, int(f) + n), b) if f.strip().isdigit() else st)
    return ",".join(out)
T1_VERSION = "t1-4"   # (md: BrokenNes pictures mapped onto Genplus-gx's colour ladder before comparing, see MD_LADDER) t1-4: NES input latch line241 (was line240 in t1-3: Lunar Pool / Death Race / Classic Concentration poll $4016 near 240:140 and read the next step early; line241 matches Mesen's inputPolled). t1-3: input latched at the same point on both sides + NES picture window fixed
LATCH = os.environ.get("BNT1_LATCH", "line241")   # "frame" = the t1-2 behaviour (a frame of input skew vs Mesen)
HEAVY = os.environ.get("BNT1_HEAVY", r"C:\BrokenNes-work\heavy")
SLOTS = int(os.environ.get("BNT1_SLOTS", "4"))
WORKSHOP = os.environ.get("BNT1_WORKSHOP", r"C:\BrokenNes-work\cc_t1_bin\BrokenNes.Workshop.exe")
# t1-3 needs a Workshop with --input-latch: the fleet kit ships it beside the old one (kit\workshop_t13) so jobs running the old
# exe are never disturbed; a job pointed at kit\workshop picks the new one up when it is there
# t1-4 needs line241 (kit\workshop_t14, same ws.cmd host); a kit without it falls back to workshop_t13 (line240 only: BNT1_LATCH=line240)
_t14 = os.path.join(os.path.dirname(os.path.dirname(WORKSHOP)), "workshop_t14", "ws.cmd")
_t13 = os.path.join(os.path.dirname(os.path.dirname(WORKSHOP)), "workshop_t13", "ws.cmd")   # hosts the framework-dependent DLL with kit\dotnet
if os.path.basename(os.path.dirname(WORKSHOP)).lower() == "workshop" and os.path.exists(_t14):
    WORKSHOP = _t14
elif os.path.basename(os.path.dirname(WORKSHOP)).lower() == "workshop" and os.path.exists(_t13):
    WORKSHOP = _t13
MESEN = os.environ.get("BNT1_MESEN", r"T:\BrokenDev\env\emulators\mesen-2.1.1\Mesen.exe")
SCRATCH = os.environ.get("BNT1_SCRATCH", r"C:\BrokenNes-work\cc_t1_run\work")
LANE = os.environ.get("BNT1_LANE", "cc-t1")
CORES = "CPU_FIX/PPU_FIX/APU_FIX"
REF_NAME = "Mesen 2.1.1"   # (md: BizHawk 2.11.1 Genplus-gx)
PROBE_FRAMES = 1200
# BrokenNes-side frame tolerance (snes only, release1 jank9 2026-12-12): Mesen --testRunner skips drawing some SNES frames, so its
# picture at a checkpoint can be a stale one no BrokenNes frame f matches. A checkpoint row also tries BrokenNes frames f-BN_TOL..f+BN_TOL
# and keeps the best; every row records bnTol (the tolerance used) and bnOffset (which BrokenNes frame matched), never silent.
BN_TOL = 0
PROBE_STEP = 30
WIN = 2
REF_LAG = -1  # t1-3 (NES): Mesen frames counted by its PPU frame counter (BNT1_HW=1); measured on Thundercade: BrokenNes's picture
              # after f frames IS Mesen's m_<f+1>. t1-2 counted from the lua's load (late by a game-dependent 0-6 frames) with REF_LAG 3,
              # so the search window often missed the right frame and typing text / menus one frame on graded as "Jank".


# ------------------------------------------------------------------------------------------------ heavy-job slots
class Slot:
    waited = 0.0
    held = 0   # one game's runs are one sequential job: the outer Slot holds it, inner ones reuse it

    def __enter__(self):
        Slot.held += 1
        if Slot.held > 1:
            self.path = None
            return self
        os.makedirs(HEAVY, exist_ok=True)
        t0 = time.time()
        while True:
            for i in range(1, SLOTS + 1):
                p = os.path.join(HEAVY, f"slot{i}")
                try:
                    os.mkdir(p)
                except FileExistsError:
                    continue
                with open(os.path.join(p, "owner.txt"), "w") as f:
                    f.write(f"{LANE} PID {os.getpid()} {time.strftime('%Y-%m-%d %H:%M:%S')}\n")
                self.path = p
                Slot.waited += time.time() - t0
                return self
            time.sleep(30)

    def __exit__(self, *a):
        Slot.held -= 1
        if self.path:
            shutil.rmtree(self.path, ignore_errors=True)


LAUNCH_FAIL = -999     # run(): the command was never started (tool error, not a game result)
CMDLINE_MAX = 32000   # CreateProcess's own limit is 32767 characters


def direct_cmd(cmd):
    """A Workshop reached through a one-line .cmd host (`@"dotnet.exe" "Workshop.dll" %*`, kit\workshop_t13\ws.cmd) runs inside
    cmd.exe, whose command line stops at 8191 characters: a 10-minute input script (~10.6k) failed there with "The command line is
    too long." before BrokenNes started (2026-11-16 deep-Jank run, graded Broken). Run the host's own command directly instead."""
    if not cmd or not str(cmd[0]).lower().endswith((".cmd", ".bat")):
        return cmd
    try:
        line = [l.strip() for l in open(cmd[0], encoding="utf-8", errors="replace") if l.strip() and not l.strip().lower().startswith(("rem", "::", "@echo"))]
        if len(line) == 1 and line[0].endswith("%*"):
            import shlex
            head = shlex.split(line[0].lstrip("@")[:-2], posix=False)
            head = [h.strip('"') for h in head]
            if head and all(os.path.exists(h) for h in head):
                return head + list(cmd[1:])
    except OSError:
        pass
    return cmd


SCRIPT_INLINE_MAX = 6000   # longer --input scripts go through "@file" (Workshop reads it; 2026-11-19, md-fix-r2)


def script_arg(cmd, out_dir):
    """A deep run's input script (45k characters for a 30-minute run) is longer than a command line may be (Flashback,
    Warsong, Minnesota Fats graded Broken on "command line 45665 characters"). Pass it as @file instead."""
    if "--input" not in cmd:
        return cmd
    i = cmd.index("--input") + 1
    if i < len(cmd) and len(cmd[i]) > SCRIPT_INLINE_MAX and not cmd[i].startswith("@"):
        path = os.path.join(out_dir, "input_script.txt")
        with open(path, "w", encoding="utf-8") as f:
            f.write(cmd[i])
        cmd = list(cmd); cmd[i] = "@" + path
    return cmd


def run(cmd, timeout, env=None, cwd=None):
    """one launch; a timeout is tried once more with 3x the time before it counts (a loaded fleet PC ran BreakThru's 1200-frame
    boot probe past 120 s and the 3-minute deep run graded it Broken "boot hung" while it plays fine)"""
    r = run_once(cmd, timeout, env, cwd)
    if r[4] and os.environ.get("BNT1_TIMEOUT_RETRY", "1") != "0":
        r2 = run_once(cmd, timeout * 3, env, cwd)
        return r2[:3] + (r[3] + r2[3], r2[4])
    return r


def run_once(cmd, timeout, env=None, cwd=None):
    t = time.time()
    cmd = direct_cmd(cmd)
    n = len(subprocess.list2cmdline(cmd))
    if n > CMDLINE_MAX:
        return LAUNCH_FAIL, "", f"t1 tool error: command line {n} characters (limit {CMDLINE_MAX}); BrokenNes not started", 0.0, False
    try:
        p = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, env=env, cwd=cwd,
                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        return p.returncode, p.stdout or "", p.stderr or "", time.time() - t, False
    except OSError as e:
        return LAUNCH_FAIL, "", f"t1 tool error: could not start {cmd[0]}: {e}", time.time() - t, False
    except subprocess.TimeoutExpired as e:
        return None, (e.stdout or b"").decode("utf-8", "replace") if isinstance(e.stdout, bytes) else (e.stdout or ""), "", time.time() - t, True


# ------------------------------------------------------------------------------------------------ pictures
def load_png(path):
    return np.asarray(Image.open(path).convert("RGB"), dtype=np.int32)


def load_ref(path):
    return load_png(path) if path.endswith(".png") else load_raw(path)


def load_raw(path):
    with open(path, "rb") as f:
        head = f.readline().split()
        w, h = int(head[0]), int(head[1])
        a = np.frombuffer(f.read(w * h * 4), dtype="<u4").reshape(h, w)
    return np.stack([(a >> 16) & 255, (a >> 8) & 255, a & 255], axis=-1).astype(np.int32)


def luma(img, w=None, h=None):
    l = (img[..., 0] * 299 + img[..., 1] * 587 + img[..., 2] * 114) // 1000
    if w is not None and (l.shape[1] != w or l.shape[0] != h):
        ys = (np.arange(h) * l.shape[0]) // h
        xs = (np.arange(w) * l.shape[1]) // w
        l = l[ys][:, xs]
    return l


RANK_CONSOLES = ("gg", "gbc", "gb")   # rank compare only where Mesen's colours differ (SMS/SNES/MD: raw brightness is stricter and right)
RANK = False   # other consoles: compare brightness RANKS (Mesen's Game Gear / GBC colour correction makes the same picture darker)


def ranks(l):
    u, inv = np.unique(l, return_inverse=True)
    return (inv.reshape(l.shape) * (255 // max(1, len(u) - 1))).astype(np.int32) if len(u) > 1 else np.zeros_like(l)


# Genesis colour: BrokenNes outputs the measured (non-linear) DAC ladder 0,49,87,119,146,174,206,255 per 3-bit level; BizHawk's
# Genplus-gx outputs the linear 0,34,...,238. Same picture, different brightness: ~0.05-0.08 on picdiff's edge term, which made
# whole title screens "close, not same" (Streets of Rage, Mortal Kombat, Earthworm Jim...). Map BrokenNes's MD pictures onto the
# reference ladder before comparing them with BizHawk's.
# Shadow/highlight (SEGA-01, 2026-11-19): both emulators output 15 levels, BrokenNes its measured ladder (MdVdpRender.Levels15),
# Genplus-gx 17*k (shadow = level/2, highlight = 119 + level/2). The old 8-level map pushed every shadowed pixel onto a neighbour
# (Marsupilami's whole menu scored 0.13 "differs"), so map all 15 levels.
MD_LADDER = False
_MD_BN = np.array([0, 49, 87, 119, 146, 174, 206, 255])
_MD_GP = np.array([0, 34, 68, 102, 136, 170, 204, 238])
_MD_BN15 = np.array([0, 27, 49, 71, 87, 103, 119, 130, 146, 157, 174, 190, 206, 228, 255])
_MD_GP15 = np.arange(15) * 17


def to_ref_ladder(img):
    if not MD_LADDER or img is None:
        return img
    return _MD_GP15[np.abs(img[..., None] - _MD_BN15).argmin(-1)].astype(np.int32)


PFREE_CONSOLES = ("gb", "gbc")
TITLE_SKIP = False   # gb, gbc, snes: see grade_compare (boot / hi-res title offsets vs Mesen)
PFREE = False   # Game Boy: Mesen 2.1.1 colourises DMG games (CGB compatibility / SGB palettes) and its GBC colours differ, so one
                # shade of BrokenNes can be several colours there and brightness ranks swap (Super Mario Land: whole run 0.39
                # "different"; release1 measure 2026-12-12: ~90 of the 104 GB Broken were this). Also accept "same picture up
                # to any colour relabelling": the share of pixels that break the majority colour mapping, the worse direction.


def _colour_ids(img):
    k = (img[..., 0].astype(np.int64) << 16) | (img[..., 1].astype(np.int64) << 8) | img[..., 2].astype(np.int64)
    return np.unique(k, return_inverse=True)[1].reshape(k.shape)


def pfree(a, b):
    h, w = min(a.shape[0], b.shape[0]), min(a.shape[1], b.shape[1])
    x, y = _colour_ids(a[:h, :w]), _colour_ids(b[:h, :w])

    def one(x, y):
        j = np.zeros((x.max() + 1, y.max() + 1), np.int64)
        np.add.at(j, (x.ravel(), y.ravel()), 1)
        return 1 - j.max(1).sum() / x.size
    return round(float(max(one(x, y), one(y, x))), 4)


def halve_wider(a, b):
    """a picture twice as wide (or high) as the other (SNES hi-res 512 vs 256, interlace 448 vs 224): take every other column/row"""
    if a.shape[1] == 2 * b.shape[1]:
        a = a[:, ::2]
    elif b.shape[1] == 2 * a.shape[1]:
        b = b[:, ::2]
    if a.shape[0] >= 2 * b.shape[0] - 32 and b.shape[0] > 100:
        a = a[::2]
    elif b.shape[0] >= 2 * a.shape[0] - 32 and a.shape[0] > 100:
        b = b[::2]
    # then the centre of the taller one (Mesen's hi-res buffer is 239 lines with the 224-line picture 7 lines down)
    if b.shape[0] > a.shape[0] and b.shape[1] == a.shape[1]:
        y = (b.shape[0] - a.shape[0]) // 2
        b = b[y:y + a.shape[0]]
    elif a.shape[0] > b.shape[0] and b.shape[1] == a.shape[1]:
        y = (a.shape[0] - b.shape[0]) // 2
        a = a[y:y + b.shape[0]]
    return a, b


def picdiff(a, b, ref=False):
    """(ref: a = BrokenNes, b = the reference emulator) BrokenDev/mcp/Reference.cs PicDiff.Grid, ported: palette-blind (brightness cells + edge overlap). 0 same, <=0.02 same up
    to palette, <=0.12 close, else different."""
    if ref:
        a, b = halve_wider(a, b)
    d = _picdiff(a, b)
    if ref and PFREE and d > 0.02 and a.shape == b.shape:
        d = min(d, pfree(a, b))
    return d


def _picdiff(a, b):
    h, w = min(a.shape[0], b.shape[0]), min(a.shape[1], b.shape[1])
    la, lb = luma(a, w, h), luma(b, w, h)
    if RANK:
        la, lb = ranks(la), ranks(lb)
    pixel = float(np.mean(np.abs(la - lb) > 42))

    def edges(l):
        e = np.zeros(l.shape, bool)
        e[:-1, :-1] = (np.abs(l[:-1, :-1] - l[:-1, 1:]) > 24) | (np.abs(l[:-1, :-1] - l[1:, :-1]) > 24)
        return e
    ea, eb = edges(la), edges(lb)
    either = int(np.sum(ea | eb))
    edg = 0.0 if either == 0 else 1 - float(np.sum(ea & eb)) / either
    return round((pixel + edg) / 2, 4)


def blank(img):
    return int(np.ptp(luma(img))) <= 8


def colours(img):
    return len(np.unique(img.reshape(-1, 3), axis=0))


# ------------------------------------------------------------------------------------------------ input scripts
SCRIPT_INLINE = 4000   # longer scripts go through a file: "--input @FILE" (Workshop) / BNT1_INPUT_FILE (the reference luas).
                       # Every 40-minute deep run (2026-11-18, 2585 titles) failed with "command line 55k characters" before this.


def script_file(script, out_dir):
    """the script as a file in out_dir when it is too long for a command line / environment variable, else None"""
    if not script or len(script) <= SCRIPT_INLINE:
        return None
    os.makedirs(out_dir, exist_ok=True)
    fn = os.path.join(out_dir, "input.txt")
    with open(fn, "w", encoding="ascii") as f:
        f.write(script)
    return fn


def input_args(script, out_dir):
    fn = script_file(script, out_dir)
    return ["--input", "@" + fn] if fn else ["--input", script]


def script_env(script, out_dir):
    fn = script_file(script, out_dir)
    return dict(BNT1_INPUT="", BNT1_INPUT_FILE=fn) if fn else dict(BNT1_INPUT=script or "", BNT1_INPUT_FILE="")


T2_PREFIX_MIN = float(os.environ.get("BNT1_T2PREFIX_MIN", "10"))   # deep runs (>= 10 minutes) replay the title's Haiku T2 movie first, then the generic script


def t2_movie_steps(path):
    """a T2 .bnm (BrokenNes movie, power-on start) -> ([(frame, "Right+A"), ...], last frame); None when unusable"""
    try:
        lines = open(path, encoding="utf-8", errors="replace").read().splitlines()
    except OSError:
        return None
    hdr = dict(l.split(" ", 1) for l in lines if l and not l.startswith(("#", "i ", "k ")) and " " in l)
    if hdr.get("start", "power-on").strip() != "power-on":
        return None    # a movie from a savestate cannot be replayed from power-on
    steps = []
    for l in lines:
        if l.startswith("i "):
            parts = l.split()
            if len(parts) >= 3:
                steps.append((int(parts[1]), "" if parts[2] == "-" else parts[2]))
    try:
        frames = int(hdr.get("frames", "0"))
    except ValueError:
        frames = 0
    if not steps or frames < 60:
        return None
    return steps, frames


def t1_version(console):
    return T1_VERSION + MD_VERSION + ("-is%d" % MD_INPUT_LAG if MD_INPUT_LAG else "") + ("-it1" if MD_INPUT_TOL else "") if console == "md" else T1_VERSION + GB_VERSION + GBC_VERSION if console in ("gb", "gbc") else T1_VERSION + SNES_VERSION if console == "snes" else T1_VERSION + GG_VERSION if console == "gg" else T1_VERSION + SMS_VERSION if console == "sms" else T1_VERSION


def generic_script(start, minutes, prefix=None, hold=8):
    """Start twice (some titles need a second press after a fade, or a menu confirm), then a walk-right/jump/fire loop with a
    little of everything (menus react to A/Start/Down). Frame numbers are absolute; a step holds its buttons until the next."""
    if prefix:   # the T2 movie up to its end, then the play loop straight away (no Start presses: they would pause the game)
        s = [st for st in prefix if st[0] < start] + [(start, "")]
        f = start + 30
    else:
        s = [(start, "Start"), (start + hold, ""), (start + 240, "Start"), (start + 240 + hold, ""), (start + 420, "A"), (start + 428, "")]
        f = start + 480
    end = f + int(minutes * 3600)
    loop = [(120, "Right"), (20, "Right+A"), (50, "Right"), (16, "Right+B"), (40, "Right"), (24, "A"), (30, ""),
            (60, "Left"), (12, "B"), (30, "Down"), (30, "Up"), (20, "Right+A"), (8, "")]
    i = 0
    while f < end:
        d, b = loop[i % len(loop)]
        s.append((f, b))
        f += d
        i += 1
    s.append((end, ""))
    return ",".join(f"{a}:{b}" for a, b in s), end


def plan_script(rec, title, minutes, res, console=None):
    """-> (start, script, end frame, checkpoints). A deep run of a title with a Haiku T2 movie replays the movie from power-on and
    then plays the generic loop from the movie's end (res["input"] = "t2+generic-v1 ..."); otherwise the generic script from
    the title screen. With a movie, checkpoints also fall inside it (every 600 frames), and "start" is the movie's end, so the
    grade's early window (start + 470) demands that the movie itself plays the same on both emulators."""
    mv = rec.get("t2movie") or ((rec.get("extra") or {}).get("t2") or {}).get("tas")
    got = t2_movie_steps(mv) if (mv and minutes >= T2_PREFIX_MIN and os.environ.get("BNT1_T2PREFIX", "1") != "0") else None
    if got:
        steps, mframes = got
        start = mframes
        script, end = generic_script(start, minutes, prefix=steps)
        cps = sorted(set(list(range(60, start, 600)) + [start, start + 120, start + 300, start + 470]
                         + list(range(start + 480 + 1200, end, 1200)) + [end]))
        res["input"] = "t2+generic-v1 movie %d frames, %d changes" % (mframes, len(steps))
        res["t2movie"] = os.path.basename(mv)
        return start, script, end, cps
    start = (title if title is not None else 600) + 30
    hold = START_HOLD.get(console, 8)
    script, end = generic_script(start, minutes, hold=hold)
    cps = sorted(set([max(1, start - 30), start + 120, start + 300, start + 470] + list(range(start + 480 + 1200, end, 1200)) + [end]))
    res["input"] = "generic-v1 start@%d" % start + ("" if hold == 8 else " hold%d" % hold)
    return start, script, end, cps


# ------------------------------------------------------------------------------------------------ the NES runner
def nes_romtest(rom, frames, png_at, out_dir, script=None, latch=None):
    os.makedirs(out_dir, exist_ok=True)
    rep = os.path.join(out_dir, "romtest.json")
    cmd = [WORKSHOP, "--romtest", "--rom", rom, "--cpu", "FIX", "--ppu", "FIX", "--apu", "FIX", "--frames", str(frames),
           "--power-on-ram", "zeros", "--png-at", ",".join(map(str, sorted(set(png_at)))), "--png-dir", out_dir, "--json", "--out", rep]
    if script:
        cmd += input_args(script, out_dir)
    if latch:
        cmd += ["--input-latch", latch]
    with Slot():
        code, out, err, secs, to = run(cmd, timeout=max(120, frames // 40))
    j = None
    if os.path.exists(rep):
        try:
            with open(rep, encoding="utf-8-sig") as f:
                j = json.load(f)
        except Exception:
            j = None
    pngs = {}
    for n in os.listdir(out_dir):
        if n.endswith(".png") and "_f" in n:
            try:
                pngs[int(n.rsplit("_f", 1)[1][:-4])] = os.path.join(out_dir, n)
            except ValueError:
                pass
    return dict(code=code, out=out, err=err, secs=round(secs, 1), timeout=to, report=j, pngs=pngs)


def nes_record(rom, frames, script, out, png_at, png_dir):
    """The scripted run on BrokenNes: --movie record writes the .bnm and the checkpoint pictures in one run."""
    os.makedirs(png_dir, exist_ok=True)
    cmd = [WORKSHOP, "--movie", "record", "--rom", rom, "--frames", str(frames)] + input_args(script, png_dir) + ["--cores", "FIX/FIX/FIX",
           "--power-on", "zeros", "--build", T1_VERSION, "--png-at", ",".join(map(str, sorted(set(png_at)))), "--png-dir", png_dir, "--out", out]
    with Slot():
        code, o, e, secs, to = run(cmd, timeout=max(180, frames // 30))
    pngs = {}
    for n in os.listdir(png_dir):
        if n.startswith("f") and n.endswith(".png"):
            pngs[int(n[1:-4])] = os.path.join(png_dir, n)
    return dict(code=code, out=o, err=e, secs=round(secs, 1), timeout=to, pngs=pngs, ok=code == 0 and os.path.exists(out))


MESEN_SETTINGS = {
    "Version": "2.1.1", "ConfigUpgrade": 5, "Audio": {"EnableAudio": False},
    "Nes": {"Port1": {"Type": "NesController"}, "Port2": {"Type": "NesController"}, "RamPowerOnState": "AllZeros",
            "AutoConfigureInput": False},   # Mesen's game DB would plug in a Four Score / Zapper (NWC, Spot): false Jank (nes-fix r3)
    "Preferences": {"SingleInstance": False, "AutomaticallyCheckForUpdates": False, "PauseWhenInBackground": False,
                    "PauseWhenInMenusAndConfig": False, "EnableAutoSaveState": False},
    "Debug": {"ScriptWindow": {"AllowIoOsAccess": True, "AllowNetworkAccess": False}},
}


def mesen_run(rom, script, shots, out_dir, frames, console="nes"):
    home = os.path.join(SCRATCH, "_mesen_home")
    os.makedirs(home, exist_ok=True)
    exe = os.path.join(home, "Mesen.exe")
    if not os.path.exists(exe) or os.path.getsize(exe) != os.path.getsize(MESEN):
        shutil.copy2(MESEN, exe)
    with open(os.path.join(home, "settings.json"), "w") as f:
        json.dump(dict(MESEN_SETTINGS, **MESEN_EXTRA.get(console, {})), f, indent=1)
    for d in ("Saves", "SaveStates", "RecentGames"):   # every game boots clean (no battery save from an earlier run)
        shutil.rmtree(os.path.join(home, d), ignore_errors=True)
    os.makedirs(out_dir, exist_ok=True)
    env = dict(os.environ, BNT1_MAP=MESEN_MAP.get(console, ""), BNT1_HW="1" if REF_LAG == -1 else "", BNT1_BOOT=str(MESEN_BOOT.get(console, 0)), **script_env(script, out_dir), BNT1_SHOTS=",".join(str(max(0, f - REF_LAG)) for f in shots), BNT1_WIN=str(WIN), BNT1_OUT=out_dir)
    secs_limit = frames // 20 + 60   # a loaded machine can drop Mesen's test runner to ~60 fps
    cmd = [exe, rom, "--luaScriptsToLoad", os.path.join(HERE, "mesen_t1.lua"), "--testRunner", f"--timeout={secs_limit}"]
    with Slot():
        code, o, e, secs, to = run(cmd, timeout=secs_limit + 30, env=env, cwd=home)
    pics = {}
    for n in os.listdir(out_dir):
        if n.startswith("m_") and n.endswith(".raw"):
            pics[int(n[2:-4])] = os.path.join(out_dir, n)
    return dict(code=code, secs=round(secs, 1), timeout=to, pics=pics)


def fit_ref(ref, img):
    """Mesen's picture can be bigger than BrokenNes's for the same frame (Game Gear: the SMS-sized 256x192 buffer with the
    160x144 screen in its centre): crop the reference's centre to BrokenNes's size."""
    if img is None or ref.shape[:2] == img.shape[:2] or ref.shape[0] < img.shape[0] or ref.shape[1] < img.shape[1]:
        return ref
    # SNES hi-res / interlace (release1 2026-12-12): Mesen hands a 512-wide (and 448/478-high) picture for a hi-res frame where
    # BrokenNes's is 256x224; cropping the centre compared a zoomed-in quarter (Doom, Judge Dredd, Batman Forever, Blues Brothers
    # graded Broken on their legal screens). Halve a doubled axis first, then crop.
    if ref.shape[1] >= 2 * img.shape[1] or ref.shape[0] >= 2 * img.shape[0] - 32:
        return ref   # picdiff halves it (halve_wider)
    y = (ref.shape[0] - img.shape[0]) // 2
    x = (ref.shape[1] - img.shape[1]) // 2
    return ref[y:y + img.shape[0], x:x + img.shape[1]]


BIZHAWK = os.environ.get("BNT1_BIZHAWK", r"T:\BrokenDev\env\emulators\bizhawk-2.11.1\EmuHawk.exe")
BIZHAWK_CFG = os.environ.get("BNT1_BIZHAWK_CFG", os.path.join(HERE, "bizhawk_config_md.json"))   # its paths say C:\BHSCRATCH


def smd_to_md(rom, out_dir):
    """A Super Magic Drive dump (512-byte header with $AA $BB at 8-9, then 16 KB blocks split odd/even) named .bin: BizHawk
    reads .bin as a plain image and showed nothing (Sub-Terrania, Mega Turrican, Bubba N Stix, D&D graded Broken against a
    blank reference). BrokenNes de-interleaves it (SegaRomFormat.IsInterleavedSmd); give the reference the same bytes."""
    try:
        data = open(rom, "rb").read()
    except OSError:
        return rom
    if not (len(data) > 0x200 and (len(data) - 0x200) % 0x4000 == 0 and data[8] == 0xAA and data[9] == 0xBB):
        return rom
    out = bytearray(len(data) - 0x200)
    for b in range((len(data) - 0x200) // 0x4000):
        src = data[0x200 + b * 0x4000: 0x200 + (b + 1) * 0x4000]
        out[b * 0x4000 + 1: (b + 1) * 0x4000: 2] = src[:0x2000]
        out[b * 0x4000: (b + 1) * 0x4000: 2] = src[0x2000:]
    os.makedirs(out_dir, exist_ok=True)
    path = os.path.join(out_dir, "deinterleaved.md")
    with open(path, "wb") as f:
        f.write(out)
    return path


# Reference save memory (release3 L9, 2026-12-14, user "Yes, both"): BizHawk's Genplus-gx maps no battery RAM for a header-less cart
# unless its game database says sram=1 (it then exposes the SRAM and loads/saves the .SaveRAM). Header-less carts that probe $200001
# for battery RAM and refuse to start without it get an entry in BizHawk's own user database (gamedb/gamedb_user.txt, read through
# "#includeuser" in gamedb.txt), which bizhawk_run() appends when missing. BrokenNes maps the RAM for these carts already
# (MdCartridge.SramHeaderless). Key = the ROM's MD5 (BizHawk's gamedb key), as BizHawk's own gamedb_sega_md.txt lists it.
#   HardBall III (U) [!]: probes $20FFFF at f40 ($01C972); without RAM it prints "First time initialization complete. Press RESET"
#   and waits forever (L8-titlediff.md), so every reference checkpoint from f540 on was that message.
REF_GAMEDB_USER = [
    ("6263D2270F97CC7E16BB380F1AF28C0F", "HardBall III (U) [!] (bnt1 L9: battery RAM at $200001)", "sram=1"),
    #   Test Drive II - The Duel (U) [!]: Accolade's WriteByte ($21A6) writes $200001 and retries up to 100000 times until it reads
    #   back; with no RAM the reference spins there from f17 to f70 (BizHawk PC trace, L9), so it ran ~54 frames behind BrokenNes
    #   (and upstream Genplus-gx, which maps 64 KB at $200000 for every header-less ROM <= 2 MB, as BrokenNes does).
    ("6995FAA82BBB2FF6A985A1505D1092D8", "Test Drive II - The Duel (U) [!] (bnt1 L9: battery RAM at $200001)", "sram=1"),
]


def bizhawk_gamedb_user():
    """Make sure BizHawk's gamedb_user.txt holds REF_GAMEDB_USER (append-only, never rewrites other lines). Returns the list of
    MD5s it had to add."""
    path = os.path.join(os.path.dirname(BIZHAWK), "gamedb", "gamedb_user.txt")
    try:
        have = open(path, encoding="utf-8", errors="replace").read() if os.path.exists(path) else ""
    except OSError:
        return []
    add = [e for e in REF_GAMEDB_USER if e[0].upper() not in have.upper()]
    if add:
        try:
            with open(path, "a", encoding="utf-8", newline="") as f:
                if have and not have.endswith("\n"):
                    f.write("\r\n")
                for md5, name, opt in add:
                    f.write("%s\t\t%s\tGEN\t\t%s\r\n" % (md5, name, opt))
        except OSError:
            return []
    return [e[0] for e in add]


def bizhawk_run(rom, script, shots, out_dir, frames):
    rom = smd_to_md(rom, out_dir)
    bizhawk_gamedb_user()
    home = os.path.join(SCRATCH, "_bizhawk_home")
    shutil.rmtree(os.path.join(home, "bizhawk", "SaveRAM"), ignore_errors=True)
    os.makedirs(home, exist_ok=True)
    cfg = open(BIZHAWK_CFG, encoding="utf-8").read().replace(json.dumps("C:" + chr(92) + "BHSCRATCH")[1:-1], json.dumps(home)[1:-1])
    with open(os.path.join(home, "config.ini"), "w", encoding="utf-8") as f:
        f.write(cfg)
    os.makedirs(out_dir, exist_ok=True)
    env = dict(os.environ, **script_env(script, out_dir), BNT1_SHOTS=",".join(str(max(0, f - REF_LAG)) for f in shots), BNT1_WIN=str(WIN), BNT1_OUT=out_dir)
    secs_limit = frames // 15 + 90
    cmd = [BIZHAWK, "--config=" + os.path.join(home, "config.ini"), "--chromeless", "--lua=" + os.path.join(HERE, "bizhawk_t1.lua"), rom]
    with Slot():
        code, o, e, secs, to = run(cmd, timeout=secs_limit, env=env, cwd=os.path.dirname(BIZHAWK))
    pics = {}
    for n in os.listdir(out_dir):
        if n.startswith("m_") and n.endswith(".png"):
            pics[int(n[2:-4])] = os.path.join(out_dir, n)
    if os.path.exists(os.path.join(out_dir, "error.txt")):
        e = open(os.path.join(out_dir, "error.txt")).read()
    return dict(code=code, secs=round(secs, 1), timeout=to, pics=pics, err=(e or "")[-300:])


def best_match(img, ref_pics, f):
    best = None
    for k in range(f - REF_LAG - WIN, f - REF_LAG + WIN + 1):
        p = ref_pics.get(k)
        if p is None:
            continue
        s = picdiff(to_ref_ladder(img), fit_ref(load_ref(p), img), ref=True)
        if best is None or s < best[0]:
            best = (s, k)
    return best


def find_title(pngs):
    """The title: the first non-blank picture that then holds still (or nearly) for two samples. Fallback: the first
    non-blank picture + 120 frames. None when the picture stays blank."""
    fr = sorted(pngs)
    imgs = {f: load_png(pngs[f]) for f in fr}
    nb = [f for f in fr if not blank(imgs[f])]
    if not nb:
        return None, "blank"
    for i, f in enumerate(fr):
        if blank(imgs[f]) or i + 2 >= len(fr):
            continue
        if picdiff(imgs[f], imgs[fr[i + 1]]) <= 0.03 and picdiff(imgs[f], imgs[fr[i + 2]]) <= 0.03:
            return f, "stable"
    return min(nb[0] + 120, fr[-1]), "first-picture"


def check_nes(rec, minutes, keep_dir):
    rom = rec.get("path") or rec["file"]["path"]
    sha = rec["sha1"]
    work = os.path.join(SCRATCH, sha)
    shutil.rmtree(work, ignore_errors=True)
    os.makedirs(work)
    res = dict(version=T1_VERSION, at=catalog.now())
    # pass 1: boot with no input, a picture every 30 frames -> where the title settles
    p1 = nes_romtest(rom, PROBE_FRAMES, range(PROBE_STEP, PROBE_FRAMES + 1, PROBE_STEP), os.path.join(work, "probe"))
    res["probe"] = dict(exit=p1["code"], secs=p1["secs"], timeout=p1["timeout"])
    if launch_failed(p1):
        res["probe"]["error"] = (p1["err"] + p1["out"]).strip()[-600:]
        return tool_error(res, "boot probe", p1)
    rep = p1["report"] or {}
    mapper = (rec.get("dump") or {}).get("mapper")
    res["mapper"] = mapper
    errtxt = (p1["err"] + p1["out"] + json.dumps(rep))[-4000:]
    if p1["timeout"]:
        return grade_result(res, "Broken", ["crash", "timing"], "the boot hung (no frames for minutes)")
    if p1["code"] == 3:
        # --romtest refuses the core request (exit 3) before it says why the cart did not load: probe once on the default cores
        with Slot():
            c3, o3, e3, _, _ = run([WORKSHOP, "--romtest", "--rom", rom, "--frames", "1", "--json", "--out", os.path.join(work, "why.json")], 120)
        errtxt += o3 + e3
        try:
            with open(os.path.join(work, "why.json"), encoding="utf-8-sig") as f:
                errtxt += json.dumps(json.load(f))
        except Exception:
            pass
    if isinstance(rep, dict) and rep.get("CrashInfo"):
        return grade_result(res, "Broken", ["crash"], f"CPU crash during boot (frame {rep.get('CrashFrame')}): {str(rep['CrashInfo'])[:200]}")
    if p1["code"] not in (0, 1) or not p1["pngs"]:
        res["probe"]["error"] = errtxt[-600:]
        low = errtxt.lower()
        if "mapper" in low and ("not supported" in low or "unsupported" in low):
            return grade_result(res, "Nothing", ["mapper"], f"unsupported board (mapper {mapper})")
        crash = rep.get("CrashInfo") if isinstance(rep, dict) else None
        return grade_result(res, "Broken", ["crash"], f"romtest exit {p1['code']}: {(crash or p1['err'] or '').strip()[:200]}")
    title, how = find_title(p1["pngs"])
    res["title"] = dict(frame=title, how=how)
    start, script, end, cps = plan_script(rec, title, minutes, res)
    res["frames"] = end
    res["start"] = start
    # pass 2: the script on BrokenNes (movie + checkpoint pictures), then the same script on the reference
    os.makedirs(keep_dir, exist_ok=True)
    bnm = os.path.join(keep_dir, "t1.bnm")
    p2 = nes_record(rom, end + 1, script, bnm, cps, os.path.join(work, "bn"))
    res["bn"] = dict(exit=p2["code"], secs=p2["secs"], timeout=p2["timeout"])
    res["tas"] = bnm if p2["ok"] else None
    if not p2["ok"]:
        res["bn"]["error"] = (p2["err"] + p2["out"]).strip()[-400:]
    if LATCH in ("line240", "line241") and p2["ok"]:
        # the graded pictures: the same script with the pad latched where Mesen latches it (the .bnm keeps frame-start input)
        pl = nes_romtest(rom, end + 1, cps, os.path.join(work, "bnl"), script, LATCH)
        if pl["code"] in (0, 1) and pl["pngs"]:
            p2["pngs"] = pl["pngs"]
            res["bn"]["latch"] = LATCH
    m = mesen_run(rom, script, cps, os.path.join(work, "ref"), end)
    res["ref"] = dict(exit=m["code"], secs=m["secs"], timeout=m["timeout"], pictures=len(m["pics"]))
    # checkpoint screenshots (BrokenNes + reference, as PNG) and scores
    cmp = compare_rows(cps, p2["pngs"], m["pics"], keep_dir)
    res["checkpoints"] = cmp
    out = grade_compare(res, p2, cmp, title)
    for r in cmp:
        r.pop("bnHash", None)
    shutil.rmtree(work, ignore_errors=True)
    return out


# ------------------------------------------------------------------------------------------------ other consoles (--console-run)
# t1-5: Mesen 2.1.1 runs ~13 frames of its own CGB boot before a GBC game starts (no firmware); BrokenNes starts at the game.
# Without this the deep-run review graded GBC "slower than Mesen" (Woody Woodpecker Racing +5 -> +21): every LCDC write is a
# constant 13-14 frames later on Mesen, and the input reached Mesen's game 13 frames early.
# gb too (release1 gb2): Mesen 2.1.1's default model (Auto) plays a DMG cart in Color compatibility mode, with the same ~13-frame boot
# (Link's Awakening, Donkey Kong Land graded Jank "title close but not the same" at f30-f180, OK with the offset applied)
MESEN_BOOT = {"gbc": 13, "gb": 13}
MESEN_CONSOLES = ("snes", "gb", "gbc", "sms", "gg")
# BrokenNes SMS/GG pads: A=button 1, B=button 2, Start=the Game Gear Start, Select=the SMS Pause; Mesen names them one/two/pause
MESEN_MAP = {"sms": "a=one,b=two,select=pause,start=", "gg": "a=one,b=two,start=pause,select="}   # Mesen 2.1.1 plays these; md needs another reference (not wired)
MESEN_EXTRA = {
    "snes": {"Snes": {"Port1": {"Type": "SnesController"}, "RamPowerOnState": "AllZeros"}},
    "gb": {},   # (a "Gameboy" block with Model Gameboy/Auto makes Mesen 2.1.1 exit -1 at once; its default plays .gb)
    "gbc": {"Gameboy": {"Model": "GameboyColor", "RamPowerOnState": "AllZeros"}},
    "sms": {"Sms": {"Port1": {"Type": "SmsController"}, "RamPowerOnState": "AllZeros"}},
    "gg": {"Sms": {"Port1": {"Type": "SmsController"}, "RamPowerOnState": "AllZeros"}},   # gg2: Port1 named (without it Mesen's GG pad took no input at all)
}


def con_run(rom, console, frames, png_at, out_dir, script=None):
    os.makedirs(out_dir, exist_ok=True)
    cmd = [WORKSHOP, "--console-run", "--rom", rom, "--console", console, "--frames", str(frames),
           "--png-at", ",".join(map(str, sorted(set(png_at)))), "--out", out_dir, "--tag", "t"]
    if script:
        cmd += input_args(script, out_dir)
    with Slot():
        code, out, err, secs, to = run(cmd, timeout=max(180, frames // 20))
    pngs = {}
    for n in os.listdir(out_dir):
        if n.startswith("t_") and n.endswith(".png") and "_f" in n:
            try:
                pngs[int(n.rsplit("_f", 1)[1][:-4])] = os.path.join(out_dir, n)
            except ValueError:
                pass
    return dict(code=code, out=out, err=err, secs=round(secs, 1), timeout=to, pngs=pngs)


def check_console(rec, console, minutes, keep_dir):
    global REF_LAG, WIN, RANK, MD_LADDER, PFREE, TITLE_SKIP, BN_TOL
    REF_LAG, WIN, RANK = 4, 6, console in RANK_CONSOLES
    BN_TOL = 2 if console == "snes" else 0
    PFREE = console in PFREE_CONSOLES
    TITLE_SKIP = console in ("gb", "gbc", "snes", "gg", "sms")
    if console in ("snes", "gb", "gbc"):
        # 2026-11-19 offset probe (no input, a picture every 5 frames): Mesen's SNES picture is BrokenNes's f+6..f+7 on Super Mad
        # Champ and f+0..f-5 on NHL '94, Game Boy f+2 (Popeye 2): the old window f-10..f+2 missed the +side, and pictures in a fade
        # graded "close but not the same" (deep-run review). Search f-12..f+8.
        REF_LAG, WIN = 2, 10
    MD_LADDER = console == "md"   # SNES pictures sit ~6 frames lower on Mesen's counter, Game Boy ~3: search f-10..f+2
    rom = rec.get("path") or rec["file"]["path"]
    work = os.path.join(SCRATCH, rec["sha1"])
    shutil.rmtree(work, ignore_errors=True)
    os.makedirs(work)
    res = dict(version=t1_version(console), at=catalog.now(), console=console)
    p1 = con_run(rom, console, PROBE_FRAMES, range(PROBE_STEP, PROBE_FRAMES + 1, PROBE_STEP), os.path.join(work, "probe"))
    res["probe"] = dict(exit=p1["code"], secs=p1["secs"], timeout=p1["timeout"])
    if launch_failed(p1):
        res["probe"]["error"] = (p1["err"] + p1["out"]).strip()[-600:]
        return tool_error(res, "boot probe", p1)
    if p1["timeout"]:
        return grade_result(res, "Broken", ["crash", "timing"], "the boot hung (no frames for minutes)")
    if p1["code"] != 0 or not p1["pngs"]:
        txt = (p1["err"] + p1["out"]).strip()
        res["probe"]["error"] = txt[-600:]
        low = txt.lower()
        if "unknown rom" in low or "not supported" in low or "unsupported" in low:
            return grade_result(res, "Nothing", ["mapper"], f"BrokenNes does not load this cart: {txt.splitlines()[-1][:200] if txt else ''}")
        return grade_result(res, "Broken", ["crash"], f"console-run exit {p1['code']}: {txt[-200:]}")
    title, how = find_title(p1["pngs"])
    res["title"] = dict(frame=title, how=how)
    start, script, end, cps = plan_script(rec, title, minutes, res, console)
    res.update(frames=end, start=start, tas=None)
    os.makedirs(keep_dir, exist_ok=True)
    bn_at = sorted({f + d for f in cps for d in range(-BN_TOL, BN_TOL + 1) if 0 < f + d <= end})
    p2 = con_run(rom, console, end + 1, bn_at, os.path.join(work, "bn"), shift_script(script, MD_INPUT_LAG) if console == "md" else script)
    p2["ok"] = p2["code"] == 0 and not p2["timeout"]
    res["bn"] = dict(exit=p2["code"], secs=p2["secs"], timeout=p2["timeout"])
    if not p2["ok"]:
        res["bn"]["error"] = (p2["err"] + p2["out"]).strip()[-400:]
    if console in MESEN_CONSOLES:
        m = mesen_run(rom, script, cps, os.path.join(work, "ref"), end, console)
    elif console == "md":
        m = bizhawk_run(rom, script, cps, os.path.join(work, "ref"), end)
    else:
        m = dict(code=None, secs=0, timeout=False, pics={})
    res["ref"] = dict(exit=m["code"], secs=m["secs"], timeout=m["timeout"], pictures=len(m["pics"]))
    if console == "md":
        try:
            md5 = hashlib.md5(open(rom, "rb").read()).hexdigest().upper()
        except OSError:
            md5 = ""
        opt = [e[2] for e in REF_GAMEDB_USER if e[0] == md5]
        if opt:
            res["ref"]["gamedbUser"] = opt[0]   # the reference ran with a BizHawk gamedb_user.txt option (never silent)
    cmp = compare_rows(cps, p2["pngs"], m["pics"], keep_dir)
    res["checkpoints"] = cmp
    out = grade_compare(res, p2, cmp, title)
    if console == "md" and MD_INPUT_TOL and p2["ok"] and out.get("grade") == "Jank" and out.get("tags") == ["timing", "input"]:
        # see MD_INPUT_TOL: the same BizHawk pictures, BrokenNes played with its script one frame earlier
        first = dict(grade=out["grade"], tags=out["tags"], why=out["why"], summary=out.get("summary"))
        p3 = con_run(rom, console, end + 1, bn_at, os.path.join(work, "bn_m1"), shift_script(script, MD_INPUT_LAG - 1))
        p3["ok"] = p3["code"] == 0 and not p3["timeout"]
        if p3["ok"]:
            kd2 = keep_dir + "_m1"
            os.makedirs(kd2, exist_ok=True)
            cmp2 = compare_rows(cps, p3["pngs"], m["pics"], kd2)
            res2 = grade_compare(dict(res, checkpoints=cmp2), p3, cmp2, title)
            rank = {"OK": 0, "Jank": 1, "Broken": 2, "Nothing": 3}
            if rank.get(res2["grade"], 9) < rank.get(first["grade"], 9):
                for r in cmp2:
                    r["bnInputShift"] = -1
                for fn in os.listdir(kd2):
                    shutil.copy2(os.path.join(kd2, fn), os.path.join(keep_dir, fn))
                res2["inputTolerance"] = dict(shift=-1, firstGrade=first)
                res2["why"] = res2["why"] + " (BrokenNes input one frame earlier, the +-1 Genesis input tolerance; same input: " + first["grade"] + ")"
                res2["checkpoints"] = cmp2
                out = res2
                cmp = cmp2
            else:
                res["inputTolerance"] = dict(shift=-1, triedGrade=res2["grade"])
            shutil.rmtree(kd2, ignore_errors=True)
    for r in cmp:
        r.pop("bnHash", None)
    shutil.rmtree(work, ignore_errors=True)
    return out


def compare_rows(cps, bn_pngs, ref_pics, keep_dir):
    cmp = []
    for f in cps:
        bp = bn_pngs.get(f)
        bimg = load_png(bp) if bp else None
        row = dict(frame=f, bn=None, ref=None, score=None, refFrame=None, bnBlank=None, refBlank=None)
        if bimg is not None:
            shutil.copy2(bp, os.path.join(keep_dir, f"bn_f{f:05d}.png"))
            row["bn"] = f"bn_f{f:05d}.png"
            row["bnBlank"] = blank(bimg)
            row["bnHash"] = hash(bimg.tobytes())
        bm = best_match(bimg, ref_pics, f) if bimg is not None else None
        rk = bm[1] if bm else (f if f in ref_pics else None)
        if rk is not None and rk in ref_pics:
            rimg = fit_ref(load_ref(ref_pics[rk]), bimg)
            Image.fromarray(rimg.astype(np.uint8)).save(os.path.join(keep_dir, f"ref_f{f:05d}.png"))
            row["ref"] = f"ref_f{f:05d}.png"
            row["refBlank"] = blank(rimg)
        if bm:
            row["score"], row["refFrame"] = bm
        if BN_TOL and bimg is not None and ref_pics:
            row["bnTol"], row["bnOffset"] = BN_TOL, 0
            if bm is None or bm[0] > 0.03:
                for d in sorted(range(-BN_TOL, BN_TOL + 1), key=abs):
                    op = bn_pngs.get(f + d) if d else None
                    if op is None:
                        continue
                    oimg = load_png(op)
                    obm = best_match(oimg, ref_pics, f + d)
                    if obm and (row["score"] is None or obm[0] < row["score"]):
                        row["score"], row["refFrame"], row["bnOffset"] = obm[0], obm[1], d
                        shutil.copy2(op, os.path.join(keep_dir, f"bn_f{f:05d}.png"))
                        rimg = fit_ref(load_ref(ref_pics[obm[1]]), oimg)
                        Image.fromarray(rimg.astype(np.uint8)).save(os.path.join(keep_dir, f"ref_f{f:05d}.png"))
                        row["ref"], row["refBlank"], row["bnBlank"] = f"ref_f{f:05d}.png", blank(rimg), blank(oimg)
                        row["bnHash"] = hash(oimg.tobytes())
            if row["bnOffset"]:
                print(f"    t1 tolerance: checkpoint f{f} matched BrokenNes f{f + row['bnOffset']} (bnOffset {row['bnOffset']:+d}, "
                      f"tol +-{BN_TOL}) score {row['score']}", flush=True)
        cmp.append(row)
    return cmp


def check_any(rec, console, minutes, keep_dir):
    res = check_nes(rec, minutes, keep_dir) if console == "nes" else check_console(rec, console, minutes, keep_dir)
    res["minutes"] = minutes
    return res


def grade_result(res, grade, tags, why):
    res.update(grade=grade, tags=tags, why=why)
    return res


def launch_failed(p):
    """BrokenNes never ran: not started at all, or exited non-zero in under a second (Windows' "The command line is too long.",
    a missing exe / runtime, or a silent exit in under a second). A real crash runs frames first and says why."""
    if p.get("timeout"):
        return False
    txt = ((p.get("err") or "") + (p.get("out") or "")).lower()
    if p.get("code") in (0, None):
        return False
    return (p.get("code") == LAUNCH_FAIL or "command line is too long" in txt or "t1 tool error" in txt
            or "is not recognized as an internal" in txt or "you must install or update .net" in txt
            or ((p.get("secs") or 0) < 1 and not txt.strip()))


def tool_error(res, where, p):
    txt = ((p.get("err") or "") + (p.get("out") or "")).strip()
    res["version"] = T1_VERSION + "-error"
    return grade_result(res, "Not tested", [], f"T1 tool error ({where}: BrokenNes did not start, exit {p.get('code')} in {p.get('secs')} s): {txt[-200:]}")


def grade_compare(res, p2, cmp, title):
    if launch_failed(p2):
        return tool_error(res, "input script", p2)
    if p2["timeout"]:
        return grade_result(res, "Broken", ["crash", "timing"], "hung during the input script")
    if not p2["ok"]:
        crash = res["bn"].get("error", "")[:240]
        return grade_result(res, "Broken", ["crash"], f"crashed during the input script (exit {p2['code']}): {crash}")
    have_ref = [r for r in cmp if r["score"] is not None]
    bn_rows = [r for r in cmp if r["bn"]]
    all_blank = all(r["bnBlank"] for r in bn_rows)
    ref_blank = all(r["refBlank"] for r in cmp if r["ref"]) if any(r["ref"] for r in cmp) else None
    if not have_ref:
        # no reference pictures: grade on BrokenNes alone, never OK
        if all_blank:
            return grade_result(res, "Nothing", ["picture"], "blank picture at every checkpoint (no reference run)")
        return grade_result(res, "Not tested", [], f"no reference pictures (Mesen exit {res['ref']['exit']}); BrokenNes boots")
    if all_blank:
        if ref_blank:
            return grade_result(res, "Not tested", [], "blank on BrokenNes AND the reference: the generic script does not reach a picture")
        return grade_result(res, "Nothing", ["picture"], "blank picture at every checkpoint; the reference shows a picture")
    if ref_blank and res.get("console") == "gg":
        # gg2 (release2 L1): Mesen 2.1.1 stays black for the whole run on a few GG carts (World Series Baseball, WSB '95) while
        # BrokenNes shows the logos, title and game: no reference to grade against, so not a BrokenNes defect
        return grade_result(res, "Not tested", ["reference"], "the reference stays blank at every checkpoint; BrokenNes shows a picture")
    scores = [r["score"] for r in have_ref]
    title_row = have_ref[0]
    worst = max(scores)
    first_bad = next((r for r in have_ref if r["score"] > 0.12), None)
    first_off = next((r for r in have_ref if r["score"] > 0.03), None)
    distinct_bn = len({r["bnHash"] for r in bn_rows})
    res["summary"] = dict(titleScore=title_row["score"], worst=worst, mean=round(sum(scores) / len(scores), 4),
                          same=sum(s <= 0.03 for s in scores), close=sum(0.03 < s <= 0.12 for s in scores),
                          different=sum(s > 0.12 for s in scores), n=len(scores), bnDistinct=distinct_bn)
    shifted = [r for r in cmp if r.get("bnOffset")]
    if shifted:
        res["summary"]["bnShifted"] = [[r["frame"], r["bnOffset"]] for r in shifted]
    if worst <= 0.03:
        tol = f" ({len(shifted)} within the +-{shifted[0]['bnTol']}-frame tolerance)" if shifted else ""
        return grade_result(res, "OK", [], f"matches the reference at all {len(scores)} checkpoints (worst {worst}){tol}")
    if distinct_bn <= 1:
        return grade_result(res, "Broken", ["crash"], "the BrokenNes picture freezes; the reference keeps going")
    if TITLE_SKIP and title_row["score"] > 0.12:
        # Game Boy + SNES (release1 2026-12-12): BrokenNes starts at the game, Mesen first runs its own boot, so the first checkpoint
        # often catches the reference still blank, and a 1-frame title offset scores 0.12-0.3 on fading text. When the
        # reference is blank there, or a later checkpoint before Start+470 is the same picture, the title row is the offset,
        # not a defect: grade from the next row instead.
        nxt = [r for r in have_ref[1:] if r["frame"] <= res["start"] + 470]
        if title_row.get("refBlank") and not title_row.get("bnBlank") or any(r["score"] <= 0.03 for r in nxt):
            res["titleSkipped"] = title_row["frame"]
            have_ref = have_ref[1:]
            title_row = have_ref[0] if have_ref else title_row
            if have_ref and max(r["score"] for r in have_ref) <= 0.03:
                return grade_result(res, "OK", [], f"matches the reference at every checkpoint after the boot offset at frame {res['titleSkipped']}")
    # snes-regress (2026-12-13): after a title-row skip the next row is often already after Start (Ballz 3D 840 > start 720,
    # Battle Grand Prix 570 > 450, 2020 Super Baseball 480 > 360); a difference there is the post-Start check below (Jank),
    # not "title screen differs" (Broken). The SPC700 clock change (7a91b371) moved these title rows by a frame or two,
    # which triggered the skip and turned three Jank games Broken with the same pictures.
    # Only when the two runs are seen agreeing (a later row <= 0.03) or the reference does show pictures later: a reference
    # that stays blank (Michael Andretti's Indy Car Challenge) keeps the title-differs grade.
    post_start = (res.get("titleSkipped") is not None and title_row["frame"] > res["start"]
                  and (any(r["score"] <= 0.03 for r in have_ref) or any(r.get("refBlank") is False for r in have_ref)))
    if title_row["score"] > 0.12 and not post_start:
        tag = "picture" if any(not r["bnBlank"] for r in bn_rows) else "crash"
        return grade_result(res, "Broken", [tag, "timing"] if tag == "picture" else [tag],
                            f"title screen differs from the reference (score {title_row['score']} at frame {title_row['frame']})")
    # boot, title and the first ~8 s after Start (two Start presses + an A) are where the two emulators must agree; after that the
    # generic script plays blind and the two runs can part on any lag frame / sub-frame poll difference (1942, 720...), so a later
    # divergence is recorded (extra.t1.playDiverges) but is not by itself a defect
    early = [r for r in have_ref if r["frame"] <= res["start"] + 470]
    late = [r for r in have_ref if r["frame"] > res["start"] + 470]
    e_bad = next((r for r in early if r["score"] > 0.12), None)
    e_off = next((r for r in early if r["score"] > 0.03), None)
    if e_bad:
        return grade_result(res, "Jank", ["timing", "input"],
                            f"same title, then differs right after Start at frame {e_bad['frame']} (score {e_bad['score']}): menu/intro timing or input")
    if e_off:
        return grade_result(res, "Jank", ["picture"],
                            f"title/menu close to the reference but not the same at frame {e_off['frame']} (score {e_off['score']}): palette/scroll/sprite detail")
    l_off = next((r for r in late if r["score"] > 0.03), None)
    res["playDiverges"] = l_off["frame"] if l_off else None
    gone = [r for r in late if r["bnBlank"] and r["refBlank"] is False]
    if len(gone) >= 2 and gone[-1] is late[-1]:
        return grade_result(res, "Jank", ["picture"],
                            f"boot and title match; in play the picture goes blank from frame {gone[0]['frame']} while the reference shows one")
    if l_off and l_off["score"] <= 0.12 and all(r["score"] <= 0.12 for r in late):
        return grade_result(res, "OK", [], f"boot, title and menus match; play close to the reference (worst {worst}, from frame {l_off['frame']})")
    return grade_result(res, "OK", [], f"boot, title and menus match the reference; blind play parts from it at frame {l_off['frame']} (not frame-locked)")


# ------------------------------------------------------------------------------------------------ catalog
def write_record(console, rec, res, keep_dir, version):
    if str(res.get("version", "")).endswith("-error"):
        # a tool error says nothing about the game: never replace a grade (or any tier) with it. The record keeps its grade,
        # tier, tags and earlier extra.t1; the failed run goes to extra.t1Error. Only a record never graded gets it as extra.t1.
        if rec.get("grade", "Not tested") != "Not tested" or int(rec.get("tier") or 0) > 0:
            catalog.update(console, rec["sha1"], {"extra": {"t1Error": res}},
                           append_notes=f"T1 tool error (grade kept: {rec.get('grade')} T{rec.get('tier')}): {res['why'][:240]}")
        else:
            catalog.update(console, rec["sha1"], {"extra": {"t1": res}, "brokennesVersion": version},
                           append_notes=f"T1 tool error (Not tested): {res['why'][:240]}")
        return
    changes = {
        "grade": res["grade"], "tier": max(1, int(rec.get("tier") or 0)) if res["grade"] != "Not tested" else max(1, int(rec.get("tier") or 0)),
        "tags": sorted(set(res["tags"])), "screenshots": keep_dir, "core": CORES if console == "nes" else "default", "brokennesVersion": version,
        "extra": {"t1": res},
    }
    if res.get("tas"):
        changes["tas"] = res["tas"]
    s = res.get("summary")
    if s:
        changes["reference"] = {"emulator": "BizHawk 2.11.1 Genplus-gx" if console == "md" else REF_NAME, "frames": res.get("frames"), "diff": s["worst"], "mean": s["mean"],
                                "verdict": "match" if s["worst"] <= 0.03 else "close" if s["worst"] <= 0.12 else "differs",
                                "checkpoints": s["n"]}
    catalog.update(console, rec["sha1"], changes, append_notes=f"T1 {res['grade']}: {res['why']}")


def git_version():
    if os.environ.get("BNT1_VERSION"):
        return os.environ["BNT1_VERSION"]
    try:
        return subprocess.run(["git", "-C", HERE, "rev-parse", "--short", "HEAD"], capture_output=True, text=True).stdout.strip()
    except Exception:
        return ""


def keep_dir_for(console, sha):
    return os.path.join(catalog.root(), "screenshots", console, sha, "t1")


def cmd_run(a):
    recs = sorted(catalog.load_index(a.console), key=lambda r: r["title"].lower())
    if a.only:
        want = set(a.only.split(","))
        recs = [r for r in recs if r["sha1"] in want or r["title"] in want]
    version = git_version()
    log = os.path.join(SCRATCH, f"t1-{a.console}.jsonl")
    os.makedirs(SCRATCH, exist_ok=True)
    n = 0
    for rec in recs:
        if a.limit and n >= a.limit:
            break
        if rec.get("revisionOf"):
            continue
        rec = catalog.get(a.console, rec["sha1"]) or rec
        if not a.force and ((rec.get("extra") or {}).get("t1") or {}).get("version") == t1_version(a.console):
            continue
        n += 1
        t = time.time()
        kd = keep_dir_for(a.console, rec["sha1"])
        try:
            with Slot():
                res = check_any(rec, a.console, a.minutes, kd)
        except Exception as e:  # a driver bug must not stop the sweep; recorded, not graded
            res = dict(version=T1_VERSION + "-error", grade="Not tested", tags=[], why=f"T1 driver error: {type(e).__name__}: {e}")
        res["seconds"] = round(time.time() - t, 1)
        res["slotWait"] = round(Slot.waited, 1); Slot.waited = 0.0
        try:
            write_record(a.console, rec, res, kd, version)
        except Exception as e:
            print(f"  catalog write failed: {e}", flush=True)
        with open(log, "a", encoding="utf-8") as f:
            f.write(json.dumps({"sha1": rec["sha1"], "title": rec["title"], "grade": res["grade"], "tags": res["tags"],
                                "why": res["why"], "mapper": res.get("mapper"), "seconds": res["seconds"]}) + "\n")
        print(f"[{n}] {rec['title']}: {res['grade']} {res['tags']} - {res['why']} ({res['seconds']}s)", flush=True)


def cmd_one(a):
    rec = catalog.get(a.console, a.sha1)
    kd = keep_dir_for(a.console, a.sha1) if a.write else os.path.join(SCRATCH, "_one", a.sha1)
    t = time.time()
    res = check_any(rec, a.console, a.minutes, kd)
    res["seconds"] = round(time.time() - t, 1); res["slotWait"] = round(Slot.waited, 1)
    print(json.dumps(res, indent=1, default=str))
    if a.write:
        write_record(a.console, rec, res, kd, git_version())


def cmd_report(a):
    recs = list(catalog.iter_records(a.console))
    t1 = [r for r in recs if ((r.get("extra") or {}).get("t1") or {}).get("version", "").startswith("t1-")]
    print(f"{len(t1)} / {len(recs)} records have a T1 result")
    print("grades:", dict(Counter(r["grade"] for r in t1)))
    by_mapper = defaultdict(Counter)
    sym = Counter()
    for r in t1:
        x = r["extra"]["t1"]
        m = x.get("mapper") if x.get("mapper") is not None else (r.get("dump") or {}).get("mapper")
        by_mapper[m][r["grade"]] += 1
        key = r["grade"] + " " + "+".join(sorted(x.get("tags") or []))
        why = x.get("why", "")
        sym[(key, why.split(":")[0].split("(")[0].strip()[:60])] += 1
    print("\nby mapper (non-OK):")
    for m, c in sorted(by_mapper.items(), key=lambda kv: -sum(v for g, v in kv[1].items() if g != "OK")):
        bad = sum(v for g, v in c.items() if g != "OK")
        if bad:
            print(f"  mapper {m}: {dict(c)}")
    print("\nsymptom clusters:")
    for (k, w), c in sym.most_common(25):
        print(f"  {c:4d}  {k:28s} {w}")


# ------------------------------------------------------------------------------------------------ fleet (E:\fleet PCs)
# export (here): records + ROMs of a shard -> a folder pushed to a PC; work (PC): no catalog, results to out\<sha1>\;
# ingest (here): results -> catalog records, identical in form to `run` (a record that already has T1_VERSION is skipped).
def unpack_rom(src, dest, want_sha1=None):
    """the ROM (out of a .zip / .7z when it is one: the inner file that matches the dump's sha1, its own name kept, since Sega
    consoles read the region from it) -> dest; returns its file name"""
    import hashlib, zipfile
    os.makedirs(dest, exist_ok=True)
    src = src.split("#")[0]
    low = src.lower()
    if low.endswith(".zip") or low.endswith(".7z"):
        tmp = dest + "_x"
        shutil.rmtree(tmp, ignore_errors=True)
        if low.endswith(".zip"):
            with zipfile.ZipFile(src) as z:
                z.extractall(tmp)
        else:
            sz = os.environ.get("SEVENZIP", os.path.join(os.environ.get("ProgramFiles", "C:/Program Files"), "7-Zip", "7z.exe"))
            subprocess.run([sz, "x", "-y", "-o" + tmp, src], capture_output=True, check=True)
        files = [os.path.join(r, f) for r, _, fs in os.walk(tmp) for f in fs]
        pick = None
        if want_sha1:
            for f in files:
                if hashlib.sha1(open(f, "rb").read()).hexdigest() == want_sha1.lower():
                    pick = f
                    break
        pick = pick or max(files, key=os.path.getsize)
        name = os.path.basename(pick)
        shutil.move(pick, os.path.join(dest, name))
        shutil.rmtree(tmp, ignore_errors=True)
        return name
    name = os.path.basename(src)
    shutil.copy2(src, os.path.join(dest, name))
    return name


def cmd_export(a):
    shas = [l.strip() for l in open(a.list, encoding="utf-8") if l.strip()]
    os.makedirs(os.path.join(a.out, "roms"), exist_ok=True)
    recs = []
    for sha in shas:
        rec = catalog.get(a.console, sha)
        src = rec.get("path") or rec["file"]["path"]
        if not os.path.exists(src.split("#")[0]):
            print("missing ROM, skipped:", rec["title"], src)
            continue
        name = unpack_rom(src, os.path.join(a.out, "roms", sha), (rec.get("dump") or {}).get("fileSha1"))
        rec = dict(rec, path=os.path.join("roms", sha, name))
        rec.pop("file", None)
        t2 = ((rec.get("extra") or {}).get("t2") or {}).get("tas")
        if t2 and os.path.exists(t2):
            shutil.copy2(t2, os.path.join(a.out, "roms", sha, "t2.bnm"))
            rec["t2movie"] = os.path.join("roms", sha, "t2.bnm")
        recs.append(rec)
    with open(os.path.join(a.out, "shard.json"), "w", encoding="utf-8") as f:
        json.dump(dict(console=a.console, records=recs), f)
    print(f"exported {len(recs)} records to {a.out}")


def cmd_work(a):
    base = os.path.abspath(a.shard)
    sh = json.load(open(os.path.join(base, "shard.json"), encoding="utf-8"))
    out = os.path.join(base, "out")
    recs = list(enumerate(sh["records"]))
    if a.reverse:   # a second worker on the same shard from the other end (they meet in the middle; a result file is the claim)
        recs = recs[::-1]
    if a.start:     # more workers: start at this fraction of the shard (0.5 = the middle), forward, wrapping round
        k = int(len(recs) * a.start)
        recs = recs[k:] + recs[:k]
    for i, rec in recs:
        kd = os.path.join(out, rec["sha1"])
        if os.path.exists(os.path.join(kd, "result.json")):
            continue
        rec = dict(rec, path=os.path.join(base, rec["path"]))
        if rec.get("t2movie"):
            rec["t2movie"] = os.path.join(base, rec["t2movie"])
        t = time.time()
        try:
            res = check_any(rec, sh["console"], a.minutes, kd)
        except Exception as e:
            res = dict(version=T1_VERSION + "-error", grade="Not tested", tags=[], why=f"T1 driver error: {type(e).__name__}: {e}")
        res["seconds"] = round(time.time() - t, 1)
        res["slotWait"] = round(Slot.waited, 1); Slot.waited = 0.0
        res["fleetHost"] = socket.gethostname()
        os.makedirs(kd, exist_ok=True)
        with open(os.path.join(kd, "result.json"), "w", encoding="utf-8") as f:
            json.dump(res, f, default=str)
        print(f"[{i + 1}/{len(sh['records'])}] {rec['title']}: {res['grade']} {res['tags']} - {res['why']} ({res['seconds']}s)", flush=True)


def deep_add(console, rec, res, src, counts):
    """--deep-add: non-destructive ingest of a deep (long-script) T1 run. The result goes under extra.t1deep with a note and the
    screenshots are copied to a sibling t1deep folder; the record's own T1 result is untouched. The grade is lowered to Broken ONLY
    for a Broken+crash result with bn_*.png screenshots that is not a launch/tool error, and only when the record is below tier 2
    and not already Broken or Nothing. Tier-2+ records are never changed."""
    sha = rec["sha1"]
    kd = os.path.join(os.path.dirname(keep_dir_for(console, sha)), "t1deep")
    os.makedirs(kd, exist_ok=True)
    # one deep run per folder: the 3/10/20-minute runs' pictures used to pile up here, so a review saw another run's frames
    # beside this result (Jurassic Park: "blank at every checkpoint" next to a 20-minute run's gameplay pictures)
    if any(f.startswith(("bn_", "ref_")) for f in os.listdir(src)):
        for fn in os.listdir(kd):
            if fn.startswith(("bn_", "ref_")) and fn.endswith(".png") or fn == "t1.bnm":
                os.remove(os.path.join(kd, fn))
    for fn in os.listdir(src):
        if fn != "result.json":
            shutil.copy2(os.path.join(src, fn), os.path.join(kd, fn))
    if res.get("tas"):
        res["tas"] = os.path.join(kd, "t1.bnm")
    why = str(res.get("why") or "")
    is_err = (str(res.get("version", "")).endswith("-error") or "t1 tool error" in why.lower() or "launch" in why.lower()
              and "failed" in why.lower())
    has_shots = any(f.startswith("bn_") and f.endswith(".png") for f in os.listdir(src))
    changes = {"extra": {"t1deep": res}}
    grade = rec.get("grade", "Not tested")
    tier = int(rec.get("tier") or 0)
    crash = res.get("grade") == "Broken" and "crash" in (res.get("tags") or []) and has_shots and not is_err
    if tier >= 2:
        key, note = "noted", f"T1 deep {res.get('grade')} {res.get('tags')}: {why[:200]} (T2+ record, NOT changed)"
    elif crash and grade not in ("Broken", "Nothing"):
        changes["grade"] = "Broken"
        changes["tags"] = sorted(set(rec.get("tags") or []) | set(res.get("tags") or []))
        key, note = "lowered", f"T1 deep Broken (crash proven by screenshots, was {grade} T{tier}): {why[:240]}"
    else:
        key, note = "noted", f"T1 deep {res.get('grade')} {res.get('tags')}: {why[:240]} (grade kept: {grade} T{tier})"
    if is_err:
        key = "noted"
    catalog.update(console, sha, changes, append_notes=note)
    counts[key] = counts.get(key, 0) + 1


def cmd_ingest(a):
    version = git_version()
    n = skipped = 0
    dcounts = {}
    for sha in sorted(os.listdir(a.results)):
        rj = os.path.join(a.results, sha, "result.json")
        if not os.path.exists(rj):
            continue
        rec = catalog.get(a.console, sha)
        if rec is None:
            print("no record", sha); continue
        if getattr(a, "deep_add", False):
            deep_add(a.console, rec, json.load(open(rj, encoding="utf-8")), os.path.join(a.results, sha), dcounts)
            continue
        if not a.force and ((rec.get("extra") or {}).get("t1") or {}).get("version") == t1_version(a.console):
            skipped += 1; continue
        res = json.load(open(rj, encoding="utf-8"))
        kd = keep_dir_for(a.console, sha)
        os.makedirs(kd, exist_ok=True)
        for fn in os.listdir(os.path.join(a.results, sha)):
            if fn != "result.json":
                shutil.copy2(os.path.join(a.results, sha, fn), os.path.join(kd, fn))
        if res.get("tas"):
            res["tas"] = os.path.join(kd, "t1.bnm")
        write_record(a.console, rec, res, kd, version)
        log = os.path.join(SCRATCH, f"t1-{a.console}.jsonl")
        os.makedirs(SCRATCH, exist_ok=True)
        with open(log, "a", encoding="utf-8") as f:
            f.write(json.dumps({"sha1": sha, "title": rec["title"], "grade": res["grade"], "tags": res["tags"], "why": res["why"],
                                "mapper": res.get("mapper"), "seconds": res.get("seconds"), "host": res.get("fleetHost")}) + "\n")
        n += 1
    if getattr(a, "deep_add", False):
        print(f"deep-add ingested {dcounts}")
        return
    print(f"ingested {n}, skipped {skipped} (already T1 {T1_VERSION})")


def cmd_regrade(a):
    """re-score the kept checkpoint pictures (bn_/ref_ PNGs in the record's screenshots folder) with the current picdiff and grade again;
    no emulator runs. For records graded by an older comparison."""
    global RANK, MD_LADDER, PFREE, TITLE_SKIP
    RANK = a.console in RANK_CONSOLES
    PFREE = a.console in PFREE_CONSOLES
    TITLE_SKIP = a.console in ("gb", "gbc", "snes", "gg", "sms")
    MD_LADDER = a.console == "md"
    n = seen = 0
    # (a list first: catalog.iter_records yields inside `with open(...)`, so the record file is still open and cannot be replaced)
    for rec in list(catalog.iter_records(a.console)):
        seen += 1
        if seen % 50 == 0:
            print(f"  {seen} records, {n} changed", flush=True)
        t1 = (rec.get("extra") or {}).get("t1") or {}
        if not t1.get("version", "").startswith("t1-") or not t1.get("checkpoints"):
            continue
        kd = rec.get("screenshots") or keep_dir_for(a.console, rec["sha1"])
        cmp = t1["checkpoints"]
        for r in cmp:
            if r.get("bn") and r.get("ref") and os.path.exists(os.path.join(kd, r["bn"])) and os.path.exists(os.path.join(kd, r["ref"])):
                bimg = load_png(os.path.join(kd, r["bn"]))
                r["score"] = picdiff(to_ref_ladder(bimg), load_png(os.path.join(kd, r["ref"])), ref=True)
                r["bnHash"] = hash(bimg.tobytes())
            elif r.get("bn") and os.path.exists(os.path.join(kd, r["bn"])):
                r["bnHash"] = hash(load_png(os.path.join(kd, r["bn"])).tobytes())
        bn = t1.get("bn") or {}
        p2 = dict(timeout=bn.get("timeout"), ok=bn.get("exit") == 0 and not bn.get("timeout"), code=bn.get("exit"))
        old = (t1.get("grade"), t1.get("why"))
        for k in ("summary", "playDiverges"):
            t1.pop(k, None)
        res = grade_compare(t1, p2, cmp, (t1.get("title") or {}).get("frame"))
        for r in cmp:
            r.pop("bnHash", None)
        res["regraded"] = catalog.now()
        if (res["grade"], res["why"]) != old:
            for k in range(6):
                try:
                    write_record(a.console, rec, res, kd, git_version())
                    n += 1
                    break
                except PermissionError as e:
                    if k == 5:
                        print("  skipped (locked):", rec["sha1"], e)
                    time.sleep(3)
    print(f"regraded {a.console}: {n} records changed")


def main():
    p = argparse.ArgumentParser()
    sp = p.add_subparsers(dest="cmd", required=True)
    for name, args in (("export", ("list", "out")), ("work", ("shard",)), ("ingest", ("results",))):
        q = sp.add_parser(name)
        q.add_argument("--reverse", action="store_true")
        q.add_argument("--start", type=float, default=0.0)
        q.add_argument("--console", default="nes")
        q.add_argument("--minutes", type=float, default=1.0)
        q.add_argument("--force", action="store_true")
        if name == "ingest":
            q.add_argument("--deep-add", action="store_true", dest="deep_add")
        for x in args:
            q.add_argument("--" + x, required=True)
    for name in ("run", "one", "report", "regrade"):
        q = sp.add_parser(name)
        q.add_argument("--console", default="nes")
        q.add_argument("--minutes", type=float, default=1.0)
        if name == "run":
            q.add_argument("--limit", type=int, default=0)
            q.add_argument("--only", default="")
            q.add_argument("--force", action="store_true")
        if name == "one":
            q.add_argument("--sha1", required=True)
            q.add_argument("--write", action="store_true")
    a = p.parse_args()
    if a.console not in ("nes", "md") + MESEN_CONSOLES and a.cmd not in ("report", "ingest", "export", "regrade"):
        sys.exit("T1 is wired up for nes, " + ", ".join(MESEN_CONSOLES) + " (md needs a reference emulator)")
    {"run": cmd_run, "one": cmd_one, "report": cmd_report, "export": cmd_export, "work": cmd_work, "ingest": cmd_ingest, "regrade": cmd_regrade}[a.cmd](a)


if __name__ == "__main__":
    main()
