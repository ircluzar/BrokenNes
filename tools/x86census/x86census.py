"""x86census: reads the X86_INTERPCENSUS=1 output of Workshop --x86boot (I386.InterpCensus.cs) and reports which
instructions the x86 core still interprets, by address and by reason.

  python -I x86census.py report PREFIX [--top 200] [--md OUT.md] [--name NAME]
        PREFIX.summary.txt / .addr.csv / .frames.csv -> totals, share per reason and per reason class, the top
        addresses with their reason, coverage curve (how many addresses carry 50/90/99% of the interpreted steps),
        top code pages, straight-line runs (neighbouring interpreted addresses), per-frame spread
  python -I x86census.py same PREFIX_A PREFIX_B
        determinism check: the two runs' hashes, frames.csv and address counts must be identical (rc 1 if not)
  python -I x86census.py split LOG [--summary PREFIX.summary.txt] [--probe-ns N]
        the CEILING9 timing split from an X86_TIMEPROBE=1 log (.txt of the run): interpreted share of Exec1,
        raw and probe-corrected (2 probes per Exec1 step, 2 per block run, 2 per out-of-line instruction)

Counts are exact and, with X86_JITSYNC=1, repeat from run to run. Reason classes (lane L10):
  never-hot = never_hot_counting + never_hot_new      skip-run = skip_run
  uncacheable fetch = fetch_page_edge + fetch_uncached  declined form = failed_form + prologue_decline (+ ool_in_block)
  pending = pending + queued_now                        invalidated = invalidated      gated = jit_gated
"""
import argparse, csv, re, sys

REASONS = ["skip_run", "invalidated", "failed_form", "pending", "queued_now", "never_hot_counting", "never_hot_new",
           "prologue_decline", "fetch_page_edge", "fetch_uncached", "jit_gated", "ool_in_block"]
CLASSES = [("skip-run", ["skip_run"]), ("never-hot", ["never_hot_counting", "never_hot_new"]),
           ("uncacheable fetch", ["fetch_page_edge", "fetch_uncached"]), ("declined form", ["failed_form", "prologue_decline"]),
           ("pending", ["pending", "queued_now"]), ("invalidated", ["invalidated"]), ("gated", ["jit_gated"])]
STEP = REASONS[:11]   # Exec1 steps (ool_in_block is inside compiled blocks, not an Exec1 step)


def load(prefix):
    with open(prefix + ".addr.csv", newline="") as f:
        addr = list(csv.DictReader(f))
    with open(prefix + ".frames.csv", newline="") as f:
        frames = list(csv.DictReader(f))
    with open(prefix + ".summary.txt") as f:
        summary = f.read().splitlines()
    for r in addr:
        for k in list(r):
            if k not in ("key", "kind", "lin", "mode", "top_reason", "bytes"):
                r[k] = int(r[k])
    for r in frames:
        for k in r:
            r[k] = int(r[k])
    return addr, frames, summary


def pct(a, b):
    return 100.0 * a / b if b else 0.0


def top_reason(r, pre=""):
    best = max(REASONS, key=lambda k: r[pre + k])
    return best if r[pre + best] else "-"


def report(a):
    addr, frames, summary = load(a.prefix)
    name = a.name or a.prefix.replace("\\", "/").split("/")[-1]
    out = []
    P = out.append
    P(f"## {name}")
    P("")
    P("```")
    out.extend(summary)
    P("```")
    tot = {k: sum(r[k] for r in addr) for k in REASONS}
    wtot = {k: sum(r["w_" + k] for r in addr) for k in REASONS}
    interp = sum(tot[k] for k in STEP); winterp = sum(wtot[k] for k in STEP)
    steps = sum(r["exec1_steps"] for r in frames); retired = sum(r["retired_in_blocks"] for r in frames)
    warm0 = next((int(m.group(1)) for l in summary for m in [re.search(r"warm window from frame (\d+)", l)] if m), 600)
    wf = [r for r in frames if r["frame"] >= warm0]
    wret = sum(r["retired_in_blocks"] for r in wf)
    P("")
    P(f"Frames {len(frames)}; instructions = interpreted Exec1 steps + instructions retired in blocks. "
      f"Whole run: interpreted {interp:,} of {interp + retired:,} = **{pct(interp, interp + retired):.2f}%**; "
      f"warm (frames {warm0}+): {winterp:,} of {winterp + wret:,} = **{pct(winterp, winterp + wret):.2f}%**. "
      f"Out-of-line inside blocks: {tot['ool_in_block']:,} ({pct(tot['ool_in_block'], interp + retired):.2f}% of instructions).")
    P("")
    P("| reason class | steps (whole run) | share of interpreted | per frame | warm steps | warm share | warm per frame |")
    P("|---|---|---|---|---|---|---|")
    nf = max(1, len(frames)); nwf = max(1, len(wf))
    for cname, ks in CLASSES:
        t = sum(tot[k] for k in ks); w = sum(wtot[k] for k in ks)
        P(f"| {cname} | {t:,} | {pct(t, interp):.2f}% | {t / nf:,.0f} | {w:,} | {pct(w, winterp):.2f}% | {w / nwf:,.0f} |")
    P(f"| (all interpreted Exec1 steps) | {interp:,} | 100% | {interp / nf:,.0f} | {winterp:,} | 100% | {winterp / nwf:,.0f} |")
    P("")
    P("| reason | steps | share | warm steps | warm share | addresses with it as top reason |")
    P("|---|---|---|---|---|---|")
    for k in REASONS:
        n = sum(1 for r in addr if r["top_reason"] == k)
        P(f"| {k} | {tot[k]:,} | {pct(tot[k], interp):.2f}% | {wtot[k]:,} | {pct(wtot[k], winterp):.2f}% | {n:,} |")
    # coverage curve (warm window, Exec1-interpreted steps)
    ws = sorted(((sum(r["w_" + k] for k in STEP), r) for r in addr), key=lambda x: -x[0])
    ws = [x for x in ws if x[0] > 0]
    P("")
    cum = 0; marks = [50, 75, 90, 95, 99]; got = {}
    for i, (n, r) in enumerate(ws):
        cum += n
        for m in marks:
            if m not in got and cum >= winterp * m / 100.0:
                got[m] = i + 1
    P(f"Coverage curve (warm window): {len(ws):,} addresses interpreted; " + ", ".join(f"{m}% of the steps in the top {got.get(m, len(ws)):,}" for m in marks) + ".")
    topn = sum(n for n, _ in ws[:a.top])
    P(f"The top {a.top} addresses carry {pct(topn, winterp):.2f}% of the warm interpreted steps.")
    # frames spread
    if wf:
        v = sorted(r["interp_steps"] for r in wf)
        P(f"Interpreted steps per frame (warm): median {v[len(v) // 2]:,}, min {v[0]:,}, p90 {v[int(len(v) * 0.9)]:,}, max {v[-1]:,}; "
          f"distinct addresses per frame median {sorted(r['addresses'] for r in wf)[len(wf) // 2]:,}; new addresses in the warm window {sum(r['new_addresses'] for r in wf):,}.")
    # pages
    pages = {}
    for n, r in ws:
        if r["kind"] != "phys":
            continue
        p = pages.setdefault(r["key"][:5], [0, 0, {}])
        p[0] += n; p[1] += 1
        for k in STEP:
            p[2][k] = p[2].get(k, 0) + r["w_" + k]
    P("")
    P(f"Top 20 code pages (warm, of {len(pages):,} pages with interpreted steps):")
    P("")
    P("| page (phys) | steps | share | addresses | main reason |")
    P("|---|---|---|---|---|")
    for pg, (n, c, d) in sorted(pages.items(), key=lambda x: -x[1][0])[:20]:
        P(f"| {pg}000 | {n:,} | {pct(n, winterp):.2f}% | {c} | {max(d, key=d.get)} |")
    # straight-line runs: neighbouring interpreted addresses (gap <= 15 bytes) on one page
    runs = []
    cur = None
    for n, r in sorted(((n, r) for n, r in ws if r["kind"] == "phys"), key=lambda x: x[1]["key"]):
        pa = int(r["key"], 16)
        if cur and pa - cur[1] <= 15 and (pa >> 12) == (cur[0] >> 12):
            cur[1] = pa; cur[2] += n; cur[3] += 1; cur[4] = max(cur[4], n); cur[5] = min(cur[5], n)
            for k in STEP:
                cur[6][k] += r["w_" + k]
        else:
            if cur:
                runs.append(cur)
            cur = [pa, pa, n, 1, n, n, {k: r["w_" + k] for k in STEP}]
    if cur:
        runs.append(cur)
    big = [x for x in runs if x[3] >= 4]
    P("")
    P(f"Straight-line runs (neighbouring interpreted addresses, gap <= 15 bytes, same page; warm): {len(runs):,} runs, {len(big):,} with 4+ instructions carrying "
      f"{pct(sum(x[2] for x in big), winterp):.2f}% of the warm interpreted steps. Top 15:")
    P("")
    P("| first..last (phys) | instructions | steps | share | max / min per address | main reason |")
    P("|---|---|---|---|---|---|")
    for x in sorted(runs, key=lambda x: -x[2])[:15]:
        P(f"| {x[0]:08X}..{x[1]:08X} | {x[3]} | {x[2]:,} | {pct(x[2], winterp):.2f}% | {x[4]:,} / {x[5]:,} | {max(x[6], key=x[6].get)} |")
    P("")
    P(f"Top {a.top} interpreted addresses (warm window; whole-run count beside it):")
    P("")
    P("| # | phys | lin | mode | warm steps | cum % | whole run | reason (warm) | reason mix (warm) | frames seen | first | bytes |")
    P("|---|---|---|---|---|---|---|---|---|---|---|---|")
    cum = 0
    for i, (n, r) in enumerate(ws[:a.top]):
        cum += n
        mix = " ".join(f"{k}={r['w_' + k]}" for k in REASONS if r["w_" + k])
        P(f"| {i + 1} | {r['key']}{'' if r['kind'] == 'phys' else ' (lin)'} | {r['lin']} | {r['mode']} | {n:,} | {pct(cum, winterp):.1f} | {r['interp_total']:,} | {top_reason(r, 'w_')} | {mix} | {r['frames_seen']} | {r['first_frame']} | {r['bytes']} |")
    ool = sorted((r for r in addr if r["w_ool_in_block"]), key=lambda r: -r["w_ool_in_block"])
    P("")
    P(f"Out-of-line instructions inside compiled blocks (warm): {wtot['ool_in_block']:,} at {len(ool):,} addresses. Top 30 by first opcode bytes:")
    ops = {}
    for r in ool:
        b = r["bytes"]; i = 0
        while b[i:i + 2] in ("26", "2E", "36", "3E", "64", "65", "66", "67", "F0", "F2", "F3") and i < 8:
            i += 2
        k = b[:i + (4 if b[i:i + 2] in ("0F", "D8", "D9", "DA", "DB", "DC", "DD", "DE", "DF", "FF", "F7", "F6", "80", "81", "83", "C1", "D1", "D3") else 2)]
        ops[k] = ops.get(k, 0) + r["w_ool_in_block"]
    P("")
    P(" ".join(f"{k}={v:,}" for k, v in sorted(ops.items(), key=lambda x: -x[1])[:30]))
    text = "\n".join(out) + "\n"
    if a.md:
        with open(a.md, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
        print(f"x86census: wrote {a.md} ({len(ws)} warm addresses, interpreted {pct(winterp, winterp + wret):.2f}% warm)")
    else:
        sys.stdout.write(text)
    return 0


def same(a):
    def key(prefix):
        addr, frames, summary = load(prefix)
        h = next((l.split("hash ")[1].split()[0] for l in summary if "hash " in l), "?")
        fr = open(prefix + ".frames.csv").read()
        ad = sorted((r["key"], r["kind"], tuple(r[k] for k in REASONS), tuple(r["w_" + k] for k in REASONS), r["first_frame"], r["last_frame"], r["frames_seen"]) for r in addr)
        return h, fr, ad
    ha, fa, aa = key(a.a); hb, fb, ab = key(a.b)
    ok = ha == hb and fa == fb and aa == ab
    print(f"x86census same: hash {ha} vs {hb}; frames.csv {'same' if fa == fb else 'DIFFERENT'}; address counts {'same' if aa == ab else 'DIFFERENT'} ({len(aa)} / {len(ab)}) -> {'IDENTICAL' if ok else 'DIFFERENT'}")
    return 0 if ok else 1


def split(a):
    t = open(a.log, errors="replace").read()
    def g(rx, cast=float):
        m = re.search(rx, t)
        return cast(m.group(1)) if m else None
    exec1 = g(r"\(Exec1 (\d+) ms\)"); cpu = g(r"\) (\d+) ms \(Exec1"); between = g(r"between batches (\d+) ms")
    ool = g(r"out-of-line instructions (\d+)", int); oolms = g(r"out-of-line instructions \d+, (\d+) ms")
    runs = g(r"compiled block runs (\d+)", int); jitms = g(r"compiled block runs \d+, (\d+) ms"); steps = g(r"Exec1 steps (\d+)", int)
    probe = a.probe_ns or g(r"probe cost ([\d.]+) ns")
    print(f"timeprobe split of {a.log}")
    print(f"  Exec1 {exec1:.0f} ms raw; blocks {jitms:.0f} ms ({runs:,} runs); out-of-line {oolms:.0f} ms ({ool:,}); Exec1 steps {steps:,}; probe {probe} ns")
    icen = []; interp_ms = None; interp_n = None
    if a.summary:   # an X86_INTERPCENSUS=1 X86_TIMEPROBE=1 run: its summary.txt has the interpreted time (the log's own line reads 0 then)
        ts = open(a.summary).read()
        m = re.search(r"interpcensus: timed: Exec1 \d+ ms, interpreted steps (\d+) ms", ts); interp_ms = float(m.group(1)) if m else None
        m = re.search(r"interpreted steps (\d+), out-of-line", ts); interp_n = int(m.group(1)) if m else None
        m = re.search(r"interpcensus: Exec1 steps (\d+)", ts); steps = int(m.group(1)) if m and not steps else steps
        icen = re.findall(r"interpcensus: timed reason +(\d+) (\S+) +([\d.]+) ms raw, +([\d.]+) ns/step raw", ts)
    else:
        m = re.search(r"timeprobe: steps without a compiled block (\d+), (\d+) ms", t)
        if m:
            interp_n, interp_ms = int(m.group(1)), float(m.group(2))
        w = re.search(r"timeprobe: by decline path[^\n]*", t)
        if w:
            print("  " + w.group(0))
    if interp_ms is None or probe is None:
        print("  (no interpreted-step time found: give the census summary.txt of an X86_INTERPCENSUS=1 X86_TIMEPROBE=1 run, or a TIMEPROBE log)")
        return 1
    # probe correction: 2 GetTimestamp per Exec1 step, per block run and per out-of-line instruction lie inside Exec1; one probe's cost (about half
    # of each pair) lies inside each timed span
    exec1_c = exec1 - probe * 2 * (steps + runs + ool) / 1e6 if steps else None
    interp_c = interp_ms - probe * interp_n / 1e6
    print(f"  interpreted steps: {interp_n:,}, {interp_ms:.0f} ms raw = {pct(interp_ms, exec1):.1f}% of raw Exec1")
    if exec1_c:
        print(f"  probe-corrected: Exec1 ~{exec1_c:.0f} ms, interpreted ~{interp_c:.0f} ms = {pct(interp_c, exec1_c):.1f}% of corrected Exec1 (CEILING9: SC ~24%, AoE ~36%)")
    for i, k, ms, ns in icen:
        print(f"    reason {k:20s} {float(ms):9.1f} ms raw  {float(ns):7.1f} ns/step raw  {max(0.0, float(ns) - probe):7.1f} ns/step less one probe  = {pct(max(0.0, float(ms) - probe * float(ms) / max(float(ns), 1e-9)), exec1_c or exec1):5.2f}% of corrected Exec1")
    return 0


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    s = p.add_subparsers(dest="cmd", required=True)
    r = s.add_parser("report"); r.add_argument("prefix"); r.add_argument("--top", type=int, default=200); r.add_argument("--md"); r.add_argument("--name"); r.set_defaults(fn=report)
    r = s.add_parser("same"); r.add_argument("a"); r.add_argument("b"); r.set_defaults(fn=same)
    r = s.add_parser("split"); r.add_argument("log"); r.add_argument("--probe-ns", type=float); r.add_argument("--summary"); r.set_defaults(fn=split)
    a = p.parse_args()
    sys.exit(a.fn(a))


if __name__ == "__main__":
    main()
