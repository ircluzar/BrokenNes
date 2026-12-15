"""X86_TIMEPROBE warm-window profile with the probe's own cost taken out.
usage: python -I tpcorr.py SHORT.txt LONG.txt FRAMES_SHORT FRAMES_LONG PLAIN_WARM_MS [NS_PER_STAMP]
SHORT/LONG: Workshop --x86boot stdout of the same game/state run with X86_TIMEPROBE=1 for FRAMES_SHORT and FRAMES_LONG frames.
The difference is the warm window. Every timed interval is corrected by one stamp (the interval holds about one
Stopwatch.GetTimestamp latency); NS_PER_STAMP defaults to 16 (dev PC, from (probe - plain) / stamps, x86-prof2 2026-12-14)."""
import re, sys
def rd(p):
    t = open(p, encoding="utf-8", errors="replace").read(); g = lambda r: [float(x) for x in re.search(r, t).groups()]
    cpu, ex1, dev, bat = g(r"cpu batches .*?\) (\d+) ms \(Exec1 (\d+) ms\), between batches (\d+) ms, batches (\d+)")
    ooln, oolms = g(r"out-of-line instructions (\d+), (\d+) ms")
    jr, jms, steps = g(r"compiled block runs (\d+), (\d+) ms .*Exec1 steps (\d+)")
    card, rend = g(r"sound card .*? (\d+) ms, VGA/S3 render (\d+) ms")
    isteps, ims = g(r"steps without a compiled block (\d+), (\d+) ms")
    pg = g(r"\n  page: (\d+) steps, (\d+) ms")
    return dict(cpu=cpu, dev=dev, bat=bat, ooln=ooln, oolms=oolms, jr=jr, jms=jms, isteps=isteps, ims=ims, card=card, rend=rend, pgn=pg[0], pgms=pg[1])
a, b = rd(sys.argv[1]), rd(sys.argv[2]); n = int(sys.argv[4]) - int(sys.argv[3]); plain = float(sys.argv[5])
ns = float(sys.argv[6]) if len(sys.argv) > 6 else 16.0; d = {k: b[k] - a[k] for k in a}; c = ns / 1e6
blocks = d["jms"] - d["jr"] * c - d["ooln"] * 2 * c; interp = d["ims"] - d["isteps"] * c; page = d["pgms"] - d["pgn"] * c
other = d["dev"] - d["bat"] * 2 * c
rows = [("compiled blocks (ool incl.)", blocks), ("  of it out-of-line", d["oolms"] - d["ooln"] * c), ("interpreted steps", interp), ("  of it fetch-page misses", page),
        ("devices between batches", other), ("  of it sound card", d["card"]), ("  picture (render)", d["rend"])]
tot = blocks + interp + other
print(f"warm window {n} frames, plain warm {plain:.2f} ms/frame, corrected sum {tot / n:.2f} ms/frame ({ns:.0f} ns/stamp)")
for k, v in rows: print(f"  {k:30s} {v / n:6.2f} ms/frame {100 * v / tot:5.1f}%")
print(f"  interpreted steps/frame {d['isteps'] / n:,.0f} ({interp * 1e6 / max(1, d['isteps']):.0f} ns each), block runs/frame {d['jr'] / n:,.0f}")
