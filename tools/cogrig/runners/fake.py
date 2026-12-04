"""Synthetic runner for the self-test: prints one COGRIG v1 line from environment settings, no real work.

  COGRIG_FAKE_BASE_MS   time of the timed window without gain (default 1000)
  COGRIG_FAKE_GAIN      this arm is faster by this fraction (0.01 = 1%)
  COGRIG_FAKE_SD        per-leg noise, SD in log units (default 0)
  COGRIG_FAKE_SEED      noise seed (mixed with the session id and the leg's folder name: every leg differs, a rerun repeats)
  COGRIG_FAKE_SLEEP     seconds to sleep (to give a test time to kill the chunk)
  COGRIG_FAKE_HASH      the hash to report (default 'feedbeef')
  COGRIG_FAKE_NONDET    1 = a different hash every leg
  COGRIG_FAKE_FAIL      exit 1 when this text is in the output folder name
  COGRIG_FAKE_PLANT_MS_PER_ITER  with COGRIG_PLANT=1 and COGRIG_PLANT_ITERS (as plant/CogPlant.cs): planted work, reported as plant_ms
  COGRIG_FAKE_HEAD_EXCESS  warm-up leak: this fraction of the window is added to its first COGRIG_HEAD_UNITS units
  COGRIG_FAKE_NO_HEAD   1 = do not report head_ms
  COGRIG_FAKE_FIRST_SLOW  this fraction is added to the first process of each quad (the quad primer leg when the
                        recipe has one, else leg 0): the slow first leg after the pause of the idle check
"""
import hashlib, math, os, random, sys, time


def main():
    e = os.environ
    out = e.get("COGRIG_OUT", "")
    preset = e.get("COGRIG_PRESET", sys.argv[1] if len(sys.argv) > 1 else "fake")
    if e.get("COGRIG_FAKE_FAIL") and e["COGRIG_FAKE_FAIL"] in os.path.basename(out):
        sys.stderr.write("fake runner: asked to fail\n")
        return 1
    if e.get("COGRIG_FAKE_SLEEP"):
        time.sleep(float(e["COGRIG_FAKE_SLEEP"]))
    rng = random.Random(hashlib.sha256((e.get("COGRIG_FAKE_SEED", "0") + "|" + e.get("COGRIG_SESSION", "") + "|" + os.path.basename(out)).encode()).hexdigest())
    ms = float(e.get("COGRIG_FAKE_BASE_MS", "1000")) * (1.0 - float(e.get("COGRIG_FAKE_GAIN", "0")))
    plant = None
    if e.get("COGRIG_FAKE_PLANT_MS_PER_ITER") and e.get("COGRIG_PLANT") == "1" and int(e.get("COGRIG_PLANT_ITERS", "0")):
        plant = float(e["COGRIG_FAKE_PLANT_MS_PER_ITER"]) * int(e["COGRIG_PLANT_ITERS"])
        ms += plant
    ms *= math.exp(rng.gauss(0.0, float(e.get("COGRIG_FAKE_SD", "0"))))
    qpos, qprimer = e.get("COGRIG_QUAD_POS", ""), e.get("COGRIG_QUAD_PRIMER", "0")
    if e.get("COGRIG_FAKE_FIRST_SLOW") and (qpos == "p" or (qpos == "0" and qprimer == "0")):
        ms *= 1.0 + float(e["COGRIG_FAKE_FIRST_SLOW"])
    tu = int(e.get("COGRIG_TIMED_UNITS", "0") or 0)
    hu = int(e.get("COGRIG_HEAD_UNITS", "0") or 0)
    head = None
    if tu > 0 and 0 < hu < tu and e.get("COGRIG_FAKE_NO_HEAD") != "1":
        leak = ms * float(e.get("COGRIG_FAKE_HEAD_EXCESS", "0"))
        head = ms * hu / tu + leak
        ms += leak
    h = e.get("COGRIG_FAKE_HASH", "feedbeef")
    if e.get("COGRIG_FAKE_NONDET") == "1":
        h = hashlib.sha256((e.get("COGRIG_SESSION", "") + out).encode()).hexdigest()[:16]
    units = int(e.get("COGRIG_TIMED_UNITS", "0") or 0)
    line = "COGRIG v1 key=%s ms=%.6f clock=cpu units=%d hash=%s work=%d cpu_ms=%.3f" % (preset, ms, units, h, units * 1000, ms)
    if plant is not None:
        line += " plant_ms=%.6f" % plant
    if head is not None:
        line += " head_ms=%.6f" % head
    print("fake runner noise line that must be ignored")
    print(line)
    return 0


if __name__ == "__main__":
    sys.exit(main())
