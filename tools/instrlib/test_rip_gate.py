#!/usr/bin/env python3
"""Tests of rip_gate.py: every check on hand-made samples, the planted-garbage control on a real library window (Mesen, when
installed), and the deliberate bugs (rip_gate.MUTANTS) each of which some test must catch.

    python test_rip_gate.py            unit tests + mutants (+ the Mesen control when Mesen, the ROM and the rip work dir exist)
    python test_rip_gate.py --no-mutants"""
import copy, glob, hashlib, io, math, os, shutil, sys, tempfile, unittest
import numpy as np

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__)); sys.path.insert(0, HERE)
import bn2preset as P  # noqa: E402
import mesen_keys as M  # noqa: E402
import rip_gate as G  # noqa: E402

LIB = os.environ.get("RIP_GATE_LIB", r"C:/BrokenNes-work/fl-archive/instruments")
WORK = os.environ.get("RIP_GATE_WORK", r"C:/BrokenNes-work/fl-archive/_work")
ROMS = os.environ.get("RIP_GATE_ROMS", r"C:/BrokenNes-work/romstore/lib/snes")

def tone(blocks=40, period=32, amp=6, shift=9, loop=True):
    """a clean BRR sine, filter 0: loops from block 0"""
    b = bytearray()
    for i in range(blocks):
        b.append(shift << 4 | (3 if loop and i == blocks - 1 else (1 if i == blocks - 1 else 0)))
        for k in range(8):
            n = [int(round(amp * math.sin(2 * math.pi * (i * 16 + 2 * k + j) / period))) & 15 for j in (0, 1)]
            b.append(n[0] << 4 | n[1])
    return bytes(b)

ADSR = {"env.adsr": 1, "env.ar": 15, "env.dr": 7, "env.sl": 7, "env.sr": 0, "gain.mode": 0, "gain.curve": 0, "gain.rate": 0}
def ins(brr, origin=0x4000, loop=None, **f):
    fields = dict(ADSR, **{"vol.l": 127, "vol.r": 127, "tune.cents": 0, "mix.echo": 0, "mix.noise": 0, "mix.pmod": 0, "loop.addr": origin if loop is None else loop})
    fields.update({k.replace("_", "."): v for k, v in f.items()})
    return dict(console=2, kind=1, index=5, origin=origin, fields=fields, brr=brr)

def head(brr, srcn=5, pitched=True):
    return {"name": "t", "console": "SNES", "root": {"midi": 69, "how": "yin"} if pitched else {"midi": 60, "how": "none"},
            "rip": {"srcn": [srcn], "brrSha1": [P.brr_sha1(brr)], "game": "T", "frame": 100}}

def run_with(srcn, brr, env=2047, pitches=(4096, 4600, 5200, 4096)):
    return {"tag": "t", "samples": {srcn: dict(keys=len(pitches), pitches=len(set(pitches)), env_max=env, env_frames=50, sha1=P.brr_sha1(brr),
                                              fnv={M.fnv(brr)}, grid=M.grid(list(pitches)))}}

def full(i, h, runs):
    """gate() on in-memory parts (the same steps as rip_gate.gate)"""
    tmp = tempfile.mkdtemp(); p = os.path.join(tmp, "x.bn2preset")
    src = sorted(glob.glob(os.path.join(LIB, "**", "*.bn2preset"), recursive=True))
    if src:                                  # a real file as the container, so the format is the plugin's own
        d = P.read(src[0]); d["ins"] = i; d["head"] = dict(d["head"], **h); d["ins_dirty"] = d["head_dirty"] = 1
        P.write(p, d); r = G.gate(p, runs)
    else:
        raise unittest.SkipTest("no library preset to use as a container")
    shutil.rmtree(tmp); return r

class Heard(unittest.TestCase):
    def test_gain0_silent(self):
        b = tone(); r = full(ins(b, env_adsr=0, gain_mode=0, gain_curve=0, gain_rate=0), head(b), [run_with(5, b)])
        self.assertIsNone(r["kind"]); self.assertTrue(any("silent envelope" in w for w in r["heard"]), r["why"])
    def test_decreasing_gain_from_silence(self):
        b = tone(); r = full(ins(b, env_adsr=0, gain_mode=1, gain_curve=0, gain_rate=20), head(b), [run_with(5, b)])
        self.assertIsNone(r["kind"]); self.assertTrue(r["heard"], r["why"])
    def test_weights_zero(self):
        b = tone(); r = full(ins(b, vol_l=0, vol_r=0), head(b), [run_with(5, b)])
        self.assertTrue(any("weights" in w for w in r["heard"]))
    def test_silent_sample(self):
        b = bytearray(tone()); 
        for a in range(0, len(b), 9): b[a + 1:a + 9] = b"\x00" * 8
        b = bytes(b); r = full(ins(b), head(b), [run_with(5, b)])
        self.assertTrue(any("silence" in w for w in r["heard"]), r["why"])
    def test_game_never_sounded(self):
        b = tone(); r = full(ins(b), head(b), [run_with(5, b, env=10)])
        self.assertTrue(any("never sounded" in w for w in r["cross"]), r["why"])
    def test_good_tone_kept_melodic(self):
        b = tone(); r = full(ins(b), head(b), [run_with(5, b)])
        self.assertEqual(r["kind"], "melodic", r["why"])

class Sane(unittest.TestCase):
    def test_overflow_noise(self):
        rng = np.random.default_rng(7); b = bytearray(rng.integers(0, 256, 9 * 60, dtype=np.uint8).tobytes())
        for a in range(0, len(b), 9): b[a] = 0xC8
        b[-9] |= 1; b = bytes(b); r = full(ins(b), head(b), [run_with(5, b)])
        self.assertIsNone(r["kind"]); self.assertTrue(any("overflow" in w or "wrap" in w or "static" in w for w in r["sane"]), r["why"])
    def test_dc(self):
        b = bytearray(9 * 40)
        for a in range(0, len(b), 9): b[a] = 0xB0; b[a + 1:a + 9] = b"\x77" * 8
        b[-9] |= 1; b = bytes(b); r = full(ins(b), head(b), [run_with(5, b)])
        self.assertTrue(any("constant" in w for w in r["sane"]), r["why"])
    def test_loop_outside(self):
        b = tone(); r = full(ins(b, loop=0x4000 + len(b) + 9), head(b), [run_with(5, b)])
        self.assertTrue(any("loop pointer" in w for w in r["sane"]), r["why"])
    def test_loop_off_block(self):
        b = tone(); r = full(ins(b, loop=0x4000 + 4), head(b), [run_with(5, b)])
        self.assertTrue(any("loop pointer" in w for w in r["sane"]), r["why"])
    def test_end_mid_sample(self):
        b = bytearray(tone()); b[9 * 5] |= 1; b = bytes(b); r = full(ins(b), head(b), [run_with(5, b)])
        self.assertTrue(any("END flag" in w for w in r["sane"]), r["why"])
    def test_too_short(self):
        b = tone(blocks=2, loop=False); r = full(ins(b), head(b), [run_with(5, b)])
        self.assertTrue(any("short" in w for w in r["sane"]), r["why"])
    def test_static_on_pitched_rejected_but_drum_kept(self):
        rng = np.random.default_rng(3); x = rng.normal(0, 3000, 16 * 200)
        b = bytearray()
        for i in range(200):
            b.append(0x80 | (1 if i == 199 else 0))
            for k in range(8):
                n = [int(np.clip(round(x[i * 16 + 2 * k + j] / 256), -8, 7)) & 15 for j in (0, 1)]; b.append(n[0] << 4 | n[1])
        b = bytes(b)
        r = full(ins(b), head(b), [run_with(5, b)]); self.assertTrue(any("static" in w for w in r["sane"]), r["why"])
        r = full(ins(b), head(b, pitched=False), [run_with(5, b)]); self.assertEqual(r["kind"], "drum", r["why"])
    def test_shift13_kept_only_when_the_game_plays_it(self):
        b = bytearray(tone())
        for a in range(0, len(b), 18): b[a] = 0xD0 | (b[a] & 3)
        b = bytes(b)
        r = full(ins(b), head(b), [run_with(5, b)]); self.assertTrue(r["kind"], r["why"]); self.assertTrue(r["notes"])
        r = full(ins(b), head(b), [run_with(5, tone())]); self.assertIsNone(r["kind"])
        self.assertTrue(any("shift 13-15" in w for w in r["sane"]), r["why"])

class Cross(unittest.TestCase):
    def test_never_keyed(self):
        b = tone(); r = full(ins(b), head(b, srcn=9), [run_with(5, tone(period=20))])
        self.assertTrue(any("never keyed" in w for w in r["cross"]), r["why"])
    def test_other_bytes(self):
        b = tone(); r = full(ins(b), head(b), [run_with(5, tone(period=20))])
        self.assertTrue(any("other bytes" in w for w in r["cross"]), r["why"])
    def test_same_bytes_other_slot_ok(self):
        b = tone(); r = full(ins(b), head(b, srcn=9), [run_with(5, b)])
        self.assertEqual(r["cross"], [])
    def test_hash_at_keyon_ok(self):          # the sample was replaced after it was keyed: the key-on hash still proves it
        b = tone(); run = run_with(5, tone(period=20)); run["samples"][5]["fnv"] = {M.fnv(b)}
        r = full(ins(b), head(b), [run]); self.assertEqual(r["cross"], [])
    def test_no_window(self):
        b = tone(); r = full(ins(b), head(b), []); self.assertIsNone(r["kind"])

class Kind(unittest.TestCase):
    def test_offgrid_is_sfx(self):
        b = tone(); r = full(ins(b), head(b), [run_with(5, b, pitches=(4096, 4170, 4333, 4500, 4777, 4901))])
        self.assertEqual(r["kind"], "sfx", r.get("kind_why"))
    def test_short_oneshot_is_drum(self):
        b = tone(blocks=120, loop=False); r = full(ins(b), head(b), [run_with(5, b, pitches=(4096, 4096))])
        self.assertEqual(r["kind"], "drum", r.get("kind_why"))
    def test_envelope_sim(self):
        e = G.envelope(ADSR, 3200); self.assertGreater(e.max(), 2000)
        e = G.envelope(dict(ADSR, **{"env.adsr": 0, "gain.mode": 1, "gain.curve": 2, "gain.rate": 31}), 3200); self.assertGreater(e.max(), 2000)

class Format(unittest.TestCase):
    def test_roundtrip_and_root(self):
        src = sorted(glob.glob(os.path.join(LIB, "**", "*.bn2preset"), recursive=True))
        if not src: self.skipTest("no library")
        p = next(s for s in src if (P.read(s)["head"].get("root") or {}).get("how", "none") != "none")
        tmp = tempfile.mkdtemp(); q = os.path.join(tmp, "a.bn2preset")
        d = P.read(p); P.write(q, d); self.assertEqual(open(q, "rb").read(), open(p, "rb").read())
        d = P.read(p); old = d["head"]["root"]["midi"]; P.set_root(d, old - 1, "test"); P.write(q, d); e = P.read(q)
        self.assertEqual(e["ins"]["fields"]["tune.cents"], int(round((60 - (old - 1)) * 100)))
        self.assertAlmostEqual(e["head"]["root"]["midi"], round(old - 1, 2))
        shutil.rmtree(tmp)

class MesenControl(unittest.TestCase):
    """the planted garbage on a real window: Mesen 2 plays Chrono Trigger's title; 5 of 5 controls rejected, the real presets kept"""
    def test_control(self):
        game = os.path.join(LIB, "Chrono Trigger")
        if not (os.path.isfile(M.MESEN) and os.path.isdir(game) and glob.glob(os.path.join(WORK, "Chrono Trigger*title.json"))):
            self.skipTest("needs Mesen, the library and the rip work dir")
        tmp = tempfile.mkdtemp(); lib = os.path.join(tmp, "lib"); shutil.copytree(game, os.path.join(lib, "Chrono Trigger"))
        for f in glob.glob(os.path.join(lib, "**", "*.bn2preset"), recursive=True):
            if "title" not in str(P.read(f)["head"]["rip"]["frame"]) and P.read(f)["head"]["rip"]["frame"] != 1800: os.remove(f)
        out = io.StringIO(); old = sys.stdout; sys.stdout = out
        try: rc = G.main([lib, "--rom-dir", ROMS, "--work", WORK, "--plant", "--apply"])
        finally: sys.stdout = old
        text = out.getvalue()
        self.assertIn("CONTROL: 5/5", text, text); self.assertEqual(rc, 0)
        rej = glob.glob(os.path.join(lib, "rejected", "Chrono Trigger", "PLANTED*.bn2preset"))
        self.assertEqual(len(rej), 5); self.assertEqual(len(glob.glob(os.path.join(lib, "rejected", "Chrono Trigger", "PLANTED*.reason.txt"))), 5)
        kept = glob.glob(os.path.join(lib, "Chrono Trigger", "*", "*.bn2preset")); self.assertGreaterEqual(len(kept), 3, text)
        shutil.rmtree(tmp)

UNIT = [Heard, Sane, Cross, Kind, Format]
MUTANT_LIST = ["heard_skips_envelope", "heard_skips_rms", "sane_skips_loop", "sane_skips_overflow", "sane_skips_static", "sane_skips_shift",
               "cross_skips_hash", "cross_any_srcn", "cross_skips_envx", "tricks_waived_always", "kind_ignores_grid"]

def suite(classes):
    s = unittest.TestSuite()
    for c in classes: s.addTests(unittest.defaultTestLoader.loadTestsFromTestCase(c))
    return s

if __name__ == "__main__":
    r = unittest.TextTestRunner(verbosity=1).run(suite(UNIT + [MesenControl]))
    ok = r.wasSuccessful()
    if "--no-mutants" not in sys.argv:
        for m in MUTANT_LIST:
            G.MUTANTS.clear(); G.MUTANTS.add(m)
            rr = unittest.TextTestRunner(stream=io.StringIO()).run(suite(UNIT))
            caught = len(rr.failures) + len(rr.errors)
            print(f"mutant {m}: {'caught by ' + str(caught) + ' test(s)' if caught else 'NOT CAUGHT'}")
            ok &= caught > 0
        G.MUTANTS.clear()
    sys.exit(0 if ok else 1)
