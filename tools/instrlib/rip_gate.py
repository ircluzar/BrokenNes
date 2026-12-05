#!/usr/bin/env python3
"""rip_gate.py -- is a ripped SNES instrument the right one, or a glitch? (docs/projects/snes-instrument-management.md, "rip gate")

    python rip_gate.py <library> --rom-dir <snes roms> --work <rip work dir> [--apply] [--plant] [--only game]

Every preset in <library>/<game>/ (and <game>/<kind>/) must pass four checks:
  HEARD  its envelope and weights make a real sound for a real time (GAIN direct 0, a decreasing GAIN from silence,
         ENVX that never leaves 0, both weights 0 = silent), the sample itself is not silence, and the game's own voices
         (in Mesen) drove ENVX above 64/2047 with it;
  SANE   the BRR decodes cleanly: whole 9-byte blocks, END only on the last block, no shift 13-15 blocks, no 16-bit
         overflow / 15-bit wrap spikes, a loop pointer on a block inside the sample, not constant / DC, not static
         (white noise) unless it is a drum, a plausible length;
  CROSS  Mesen 2 plays the same ROM with the same pad script to the same frame and keys the same SRCN in the rip's
         window, and that SRCN's BRR there has the preset's SHA-1 (the rip's brrSha1);
  KIND   melodic / drum / sfx from the sample and how the game played it.
Kept presets go to <library>/<game>/<kind>/, failures to <library>/rejected/<game>/ with "<name>.reason.txt"; nothing is deleted.
The stock SNES chip only (Mesen's S-DSP, BrokenNes's default cores): the art APU cores are not a reference.
--plant writes known-garbage controls (planted/*.bn2preset beside a real one) that MUST be rejected; their result is printed."""
import argparse, glob, json, math, os, shutil, sys
import numpy as np

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__)); sys.path.insert(0, HERE)
import bn2preset as P  # noqa: E402
import mesen_keys as M  # noqa: E402

KINDS = ("melodic", "drum", "sfx")
MUTANTS = set(filter(None, os.environ.get("RIP_GATE_MUTANT", "").split(",")))   # deliberate bugs the tests must catch
def mut(name): return name in MUTANTS

# ---------------------------------------------------------------- BRR
def brr_decode(brr, loop_off=None, passes=0):
    """S-DSP decode: (samples, info). passes: extra loop passes appended (loop_off = byte offset of the loop block)."""
    out = []; p1 = p2 = 0; clips = wraps = bad_shift = 0
    blocks = list(range(0, len(brr), 9))
    seq = blocks + ([b for b in blocks if b >= loop_off] * passes if loop_off is not None else [])
    for a in seq:
        h = brr[a]; sh, flt = h >> 4, (h >> 2) & 3
        if sh > 12: bad_shift += 1
        for i in range(16):
            x = brr[a + 1 + i // 2]; n = (x >> 4) if i % 2 == 0 else (x & 15)
            n = n - 16 if n >= 8 else n
            s = ((n << sh) >> 1) if sh <= 12 else (-2048 if n < 0 else 0)
            if flt == 1: s += p1 + ((-p1) >> 4)
            elif flt == 2: s += 2 * p1 + ((-3 * p1) >> 5) - p2 + (p2 >> 4)
            elif flt == 3: s += 2 * p1 + ((-13 * p1) >> 6) - p2 + ((3 * p2) >> 4)
            if s > 32767 or s < -32768: clips += 1
            s = max(-32768, min(32767, s))
            w = (s << 1) & 0xFFFF; w = (w - 0x10000 if w >= 0x8000 else w) >> 1
            if w != s: wraps += 1
            p2, p1 = p1, w; out.append(w)
    return np.array(out, dtype=np.float64), dict(clips=clips, wraps=wraps, bad_shift=bad_shift)

# ---------------------------------------------------------------- envelope (S-DSP rates, per 32 kHz sample)
RATE = [0, 2048, 1536, 1280, 1024, 768, 640, 512, 384, 320, 256, 192, 160, 128, 96, 80, 64, 48, 40, 32, 24, 20, 16,
        12, 10, 8, 6, 5, 4, 3, 2, 1]

def envelope(f, n):
    """ENVX (0..2047) over n samples after key-on with the preset's envelope fields"""
    env, mode, out = 0, "attack", np.zeros(n)
    a1adsr = f["env.adsr"]; g = f["gain.mode"] << 7 | f["gain.curve"] << 5 | f["gain.rate"]
    for t in range(n):
        if a1adsr:
            if mode == "attack": rate, step = f["env.ar"] * 2 + 1, (1024 if f["env.ar"] == 15 else 32)
            elif mode == "decay": rate, step = f["env.dr"] * 2 + 16, -(((env - 1) >> 8) + 1)
            else: rate, step = f["env.sr"], -(((env - 1) >> 8) + 1)
        elif not g & 0x80:
            env = (g & 0x7F) * 16; out[t] = env; continue
        else:
            rate = g & 31; c = (g >> 5) & 3
            step = -32 if c == 0 else (-(((env - 1) >> 8) + 1) if c == 1 else (32 if c == 2 or env < 0x600 else 8))
        if rate and (t + 1) % RATE[rate] == 0:
            env = max(0, min(0x7FF, env + step))
            if a1adsr and mode == "attack" and env >= 0x7E0: mode = "decay"
            if a1adsr and mode == "decay" and (env >> 8) == f["env.sl"]: mode = "sustain"
        out[t] = env
    return out

# ---------------------------------------------------------------- the checks
def check_heard(ins, x, length_samples, loops, drum=False):
    f = ins["fields"]; why = []
    gain = f["gain.mode"] << 7 | f["gain.curve"] << 5 | f["gain.rate"]
    adsr1 = f["env.adsr"] << 7 | f["env.dr"] << 4 | f["env.ar"]; adsr2 = f["env.sl"] << 5 | f["env.sr"]
    dur = 32000 if loops else max(1, length_samples)
    e = envelope(f, min(dur, 64000)) / 2047.0
    if mut("heard_skips_envelope"): e = np.ones(1600)
    loud = e >= 0.03
    held_ms = loud.sum() / 32.0
    if not f["env.adsr"] and not gain & 0x80 and (gain & 0x7F) == 0:
        why.append(f"silent envelope (ADSR off, GAIN direct level 0: {adsr1:02X} {adsr2:02X} {gain:02X})")
    elif e.max() < 0.05:
        why.append(f"envelope never rises above {e.max()*100:.1f}% ({adsr1:02X} {adsr2:02X} {gain:02X})")
    elif held_ms < (10 if drum else 30):
        why.append(f"envelope audible for only {held_ms:.0f} ms ({adsr1:02X} {adsr2:02X} {gain:02X})")
    if f["vol.l"] == 0 and f["vol.r"] == 0: why.append("both voice weights are 0")
    rms = math.sqrt(float(np.mean(x * x))) / 16384.0 if len(x) else 0
    if rms < 0.002 and not mut("heard_skips_rms"): why.append(f"the sample is silence (RMS {20*math.log10(rms+1e-12):.0f} dBFS)")
    return why, dict(env_peak=round(float(e.max()), 3), env_held_ms=round(held_ms), rms_db=round(20 * math.log10(rms + 1e-12), 1))

def flatness(x):
    if len(x) < 256: return 0.0
    seg = x[: 4096] if len(x) >= 4096 else np.resize(x, 4096)
    seg = seg - seg.mean()
    p = np.abs(np.fft.rfft(seg * np.hanning(len(seg)))) ** 2 + 1e-9
    return float(np.exp(np.mean(np.log(p))) / np.mean(p))

def check_sane(ins, drum_hint):
    brr = ins["brr"]; why = []; info = {}
    if not brr or len(brr) % 9: return [f"BRR is not whole 9-byte blocks ({len(brr)} bytes)"], None, info
    nb = len(brr) // 9
    ends = [i for i in range(nb) if brr[i * 9] & 1]
    if ends != [nb - 1]: why.append(f"END flag on blocks {ends[:5]} (must be only the last, {nb - 1})")
    loops = bool(brr[(nb - 1) * 9] & 2)
    loop_off = None
    if loops:
        lo = ins["fields"]["loop.addr"] - ins["origin"]
        if mut("sane_skips_loop"): lo = 0
        if lo < 0 or lo >= len(brr) or lo % 9: why.append(f"loop pointer ${ins['fields']['loop.addr']:04X} is not on a block inside the sample (${ins['origin']:04X}+{len(brr)})")
        else: loop_off = lo
    x, st = brr_decode(brr, loop_off, passes=4 if loop_off is not None else 0)
    first = x[: nb * 16]
    info.update(blocks=nb, loops=loops, ms=round(nb * 16 / 32.0, 1), **st)
    if st["bad_shift"] > max(1, nb // 20) and not mut("sane_skips_shift"): why.append(f"{st['bad_shift']} of {nb} blocks use shift 13-15 (not a sample)")
    n = len(x)
    if st["clips"] > max(4, n // 200) and not mut("sane_skips_overflow"): why.append(f"BRR overflows 16 bits {st['clips']} times in {n} samples (noise)")
    if st["wraps"] > max(4, n // 200) and not mut("sane_skips_overflow"): why.append(f"15-bit wrap spikes {st['wraps']} times in {n} samples")
    sd = float(np.std(first)) / 16384.0
    vals, cnt = np.unique(first, return_counts=True)
    if sd < 0.003 or cnt.max() > 0.95 * len(first): why.append(f"constant / DC (std {sd:.4f}, {cnt.max()} of {len(first)} samples equal)")
    fl = flatness(x); info["flatness"] = round(fl, 3)
    if fl > 0.35 and not drum_hint and not mut("sane_skips_static"): why.append(f"static: white-noise spectrum (flatness {fl:.2f}) on a pitched instrument")
    if not loops and nb < 4: why.append(f"implausibly short: {nb} blocks ({nb*16/32:.1f} ms) and no loop")
    if len(brr) > 0xE000: why.append(f"implausibly long: {len(brr)} bytes")
    return why, x, info

def check_cross(head, runs):
    """every sample of the rip (all of a zoned preset's) keyed by Mesen in one of the rip's windows with the same BRR
    SHA-1 (same SRCN, or the same bytes keyed from another slot), and sounded (ENVX above 64)"""
    rip = head["rip"]; why = []; seen = []
    fnvs = head.get("_fnv") or {}
    for s, h in zip(rip["srcn"], rip["brrSha1"]):
        found = None; other = None; f = fnvs.get(h)
        def same(m): return m["sha1"] == h or (f is not None and f in m.get("fnv", ())) or mut("cross_skips_hash")
        for run in runs:
            m = run["samples"].get(s)
            if m and same(m): found = dict(m, srcn=s, window=run.get("tag")); break
            alt = next((dict(v, srcn=k, window=run.get("tag")) for k, v in run["samples"].items() if same(v)), None)
            if alt and not found: found = alt; break
            if m: other = (m["sha1"], run.get("tag"))
        if found is None and mut("cross_any_srcn") and runs and runs[0]["samples"]:
            k, v = next(iter(runs[0]["samples"].items())); found = dict(v, srcn=k, window=runs[0].get("tag"))
        if found is None:
            why.append(f"Mesen's sample #{s} has other bytes (sha1 {other[0][:10]} vs the rip's {h[:10]}, {other[1]})" if other
                       else f"Mesen never keyed sample #{s} (or its bytes) in the rip's window{'s' if len(runs) > 1 else ''}")
            continue
        if found["env_max"] < 64 and not mut("cross_skips_envx"):
            why.append(f"the game's voices never sounded sample #{s} (Mesen ENVX max {found['env_max']}/2047)")
        seen.append({k: found.get(k) for k in ("srcn", "keys", "pitches", "env_max", "window", "grid")})
    return why, seen

def kind_of(head, sane_info, seen):
    """melodic / drum / sfx, from the sample and how the game played it (Mesen's key-ons)"""
    root = head.get("root") or {}
    drum = root.get("how") == "none"
    pitches = max([s["pitches"] or 0 for s in seen] or [0]); keys = sum(s["keys"] or 0 for s in seen)
    grids = [s["grid"] for s in seen if s.get("grid") is not None]
    loops = sane_info.get("loops"); ms = sane_info.get("ms", 0); fl = sane_info.get("flatness", 0)
    if drum or fl > 0.35: return "drum", "no pitch (the rip found none)" if drum else f"noise spectrum {fl:.2f}"
    if grids and keys >= 4 and min(grids) < 0.6 and not mut("kind_ignores_grid"):
        return "sfx", f"the game plays it off any semitone grid (grid fit {min(grids):.2f} over {keys} key-ons): a pitch-varied effect"
    if loops and pitches >= 2 or pitches >= 3: return "melodic", f"{'looped, ' if loops else ''}played at {pitches} pitches on a semitone grid"
    if not loops and ms < 600: return "drum", f"one-shot {ms:.0f} ms played at {pitches} pitch(es)"
    if loops: return "melodic", "looped tone (one pitch heard)"
    return "sfx", f"one-shot {ms:.0f} ms played at {pitches} pitch(es)"

# hardware tricks: decodes that look broken but are what the S-DSP is made to do with them. Kept only when Mesen proves
# the game itself keys and sounds these exact bytes (a glitch slot is never keyed): shift 13-15 blocks (a fixed -2048 / 0
# square: ALttP), and overflow / 15-bit-wrap noise on a no-pitch drum (FF6's filter-overflow noise loop).
TRICKS = ("use shift 13-15", "overflows 16 bits", "15-bit wrap")

def gate(path, runs):
    d = P.read(path); head = d["head"]; ins = d["ins"]
    res = dict(file=path, name=head["name"], why=[], kind=None, notes=[])
    if ins is None or head.get("console") != "SNES" or not head.get("rip"):
        res["why"].append("not a SNES rip"); return res
    drum_hint = (head.get("root") or {}).get("how") == "none"
    sane, x, info = check_sane(ins, drum_hint)
    heard, hinfo = check_heard(ins, x if x is not None else np.zeros(0), info.get("blocks", 0) * 16, info.get("loops", False), drum_hint)
    head["_fnv"] = {P.brr_sha1(ins["brr"]): M.fnv(ins["brr"])}
    cross, seen = check_cross(head, runs)
    if not cross and not mut("tricks_waived_always"):
        keep = []
        for w in sane:
            trick = any(t in w for t in TRICKS[:1]) or (drum_hint and any(t in w for t in TRICKS[1:]))
            (res["notes"] if trick else keep).append(w if not trick else "hardware trick the game really plays: " + w)
        sane = keep
    elif mut("tricks_waived_always"):
        sane = [w for w in sane if not any(t in w for t in TRICKS)]
    res.update(heard=heard, sane=sane, cross=cross, info={**info, **hinfo}, seen=seen)
    res["why"] = [f"HEARD: {w}" for w in heard] + [f"SANE: {w}" for w in sane] + [f"CROSS: {w}" for w in cross]
    if not res["why"]: res["kind"], res["kind_why"] = kind_of(head, info, seen)
    return res

# ---------------------------------------------------------------- windows (the rip runs) and the library
def windows(work):
    """the rip runs in the work dir (<rom>__<window>.json + .log 'PAD ...'): {preset file name: [(rom, frames, pad, tag)]}
    for every window that ripped it, zoned it, or heard the same sample again (a duplicate that reused it), plus
    {(rom, frames): [...]} for presets no report names"""
    by_file, by_frame = {}, {}
    for j in sorted(glob.glob(os.path.join(work, "*.json"))):
        d = json.load(open(j, encoding="utf-8")); log = j[:-5] + ".log"
        pad = open(log, encoding="utf-8", errors="replace").readline()[4:].strip() if os.path.isfile(log) else ""
        w = (d["game"], int(d["frames"]), pad, os.path.basename(j)[:-5])
        by_frame.setdefault((d["game"], int(d["frames"])), []).append(w)
        dups = {x["srcn"] for x in d.get("duplicates") or [] if isinstance(x, dict)}
        ids = [r["id"] for r in d.get("rips") or [] if r["srcn"] not in dups and r.get("id")]
        ids += [z["id"] for z in d.get("zoned") or [] if isinstance(z, dict) and z.get("id")]
        ids += [x["existing_id"] for x in d.get("duplicates") or [] if isinstance(x, dict) and x.get("existing_id")]
        for i in ids:
            lst = by_file.setdefault(os.path.basename(i), [])
            if w not in lst: lst.append(w)
    return by_file, by_frame

def same_game(title, rom):
    stem = os.path.splitext(rom)[0]
    return stem == title or stem.startswith(title + " (")

def windows_for(path, head, wins):
    by_file, by_frame = wins; rip = head.get("rip") or {}
    w = [x for x in by_file.get(os.path.basename(path), []) if same_game(rip.get("game", ""), x[0])]
    if not w:
        w = [x for (rom, fr), lst in by_frame.items() if fr == int(rip.get("frame", -1)) and same_game(rip.get("game", ""), rom) for x in lst]
    return w

def presets(lib):
    for p in sorted(glob.glob(os.path.join(lib, "**", "*.bn2preset"), recursive=True)):
        rel = os.path.relpath(p, lib).replace(os.sep, "/")
        if rel.startswith("rejected/"): continue
        yield p

def plant(lib, work):
    """known-garbage controls beside a real preset: each MUST be rejected"""
    src = next(p for p in presets(lib) if "planted" not in p and (P.read(p)["head"].get("root") or {}).get("how", "none") != "none" and "zones" not in p)
    d0 = P.read(src); game = os.path.relpath(src, lib).replace(os.sep, "/").split("/")[0]
    out = os.path.join(lib, game, "planted"); os.makedirs(out, exist_ok=True)
    rng = np.random.default_rng(1234); made = []
    def mk(tag, fn):
        d = P.read(src); fn(d); d["ins_dirty"] = 1; d["head_dirty"] = 1
        d["head"]["name"] = f"PLANTED {tag}"; p = os.path.join(out, f"PLANTED {tag}.bn2preset"); P.write(p, d); made.append(p)
    def gain0(d): d["ins"]["fields"].update({"env.adsr": 0, "env.ar": 0, "env.dr": 0, "env.sl": 0, "env.sr": 0, "gain.mode": 0, "gain.curve": 0, "gain.rate": 0})
    def noise(d):
        b = bytearray(rng.integers(0, 256, len(d["ins"]["brr"]), dtype=np.uint8).tobytes())
        for a in range(0, len(b), 9): b[a] = 0xC0 | (b[a] & 0x0C)
        b[-9] |= 1; d["ins"]["brr"] = bytes(b); d["head"]["rip"]["brrSha1"][0] = P.brr_sha1(b)
    def dc(d):
        b = bytearray(len(d["ins"]["brr"]))
        for a in range(0, len(b), 9): b[a] = 0xB0; b[a + 1:a + 9] = b"\x77" * 8
        b[-9] |= 1; d["ins"]["brr"] = bytes(b); d["head"]["rip"]["brrSha1"][0] = P.brr_sha1(b)
    def badloop(d):
        b = bytearray(d["ins"]["brr"]); b[-9] |= 3; d["ins"]["brr"] = bytes(b); d["head"]["rip"]["brrSha1"][0] = P.brr_sha1(b)
        d["ins"]["fields"]["loop.addr"] = (d["ins"]["origin"] + len(b) + 0x123) & 0xFFFF
    def wrongslot(d):                       # a clean-looking sine the game never had in this slot (a "glitch slot")
        n = len(d["ins"]["brr"]) // 9; b = bytearray()
        for i in range(n):
            b.append(0x90 | (1 if i == n - 1 else 0))
            for k in range(8):
                hi = int(7 * math.sin(2 * math.pi * (i * 16 + 2 * k) / 32)) & 15; lo = int(7 * math.sin(2 * math.pi * (i * 16 + 2 * k + 1) / 32)) & 15
                b.append(hi << 4 | lo)
        d["ins"]["brr"] = bytes(b); d["head"]["rip"]["brrSha1"][0] = P.brr_sha1(bytes(b)); d["head"]["rip"]["srcn"][0] = 250
    mk("gain0 silent", gain0); mk("overflow noise", noise); mk("dc constant", dc); mk("loop outside", badloop); mk("glitch slot", wrongslot)
    return made

def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("lib"); ap.add_argument("--rom-dir", required=True); ap.add_argument("--work", required=True)
    ap.add_argument("--apply", action="store_true"); ap.add_argument("--plant", action="store_true")
    ap.add_argument("--only", default=""); ap.add_argument("--json")
    a = ap.parse_args(argv)
    wins = windows(a.work); planted = plant(a.lib, a.work) if a.plant else []
    runs = {}; results = []
    for p in presets(a.lib):
        d = P.read(p); rip = d["head"].get("rip") or {}
        if a.only and a.only.lower() not in rip.get("game", "").lower(): continue
        ws = windows_for(p, d["head"], wins); rr = []
        for rom, frames, pad, tag in ws:
            if tag not in runs:
                runs[tag] = M.run(os.path.join(a.rom_dir, rom), frames, pad, os.path.join(a.work, "gate", "mesen", tag))
                runs[tag]["tag"] = tag
                print(f"mesen {tag}: {len(runs[tag]['kons'])} key-ons, samples {sorted(runs[tag]['samples'])}", flush=True)
            rr.append(runs[tag])
        r = gate(p, rr)
        if not ws: r["why"].append(f"CROSS: no rip window of {rip.get('game')} names this preset or its frame {rip.get('frame')}"); r["kind"] = None
        r["game"] = os.path.relpath(p, a.lib).replace(os.sep, "/").split("/")[0]; r["planted"] = p in planted
        results.append(r)
        print(("KEEP " + r["kind"] if r["kind"] else "REJECT") + f"  {r['name']}" + ("" if r["kind"] else "  <- " + "; ".join(r["why"])), flush=True)
    ctl = [r for r in results if r["planted"]]
    if ctl: print(f"CONTROL: {sum(1 for r in ctl if not r['kind'])}/{len(ctl)} planted garbage presets rejected")
    if a.apply: apply(a.lib, results)
    if a.json:
        json.dump([{k: v for k, v in r.items() if k != "file"} | {"file": os.path.relpath(r["file"], a.lib)} for r in results], open(a.json, "w", encoding="utf-8"), indent=1, default=str)
    return 1 if any(r["kind"] for r in ctl) else 0

def apply(lib, results):
    for r in results:
        src = r["file"]; base = os.path.basename(src)
        dst_dir = os.path.join(lib, r["game"], r["kind"]) if r["kind"] else os.path.join(lib, "rejected", r["game"])
        os.makedirs(dst_dir, exist_ok=True); dst = os.path.join(dst_dir, base)
        if os.path.abspath(src) != os.path.abspath(dst): shutil.move(src, dst)
        rp = dst[: -len(".bn2preset")] + ".reason.txt"
        if r["kind"]:
            if os.path.exists(rp): os.remove(rp)
        else:
            open(rp, "w", encoding="utf-8").write("\n".join(r["why"]) + "\n\n" + json.dumps(r.get("info"), default=str) + "\n")
    for d in glob.glob(os.path.join(lib, "*", "planted")):
        if not os.listdir(d): os.rmdir(d)

if __name__ == "__main__":
    sys.exit(main())
