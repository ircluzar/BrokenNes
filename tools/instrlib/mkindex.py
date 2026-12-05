#!/usr/bin/env python3
"""INDEX.md of the instrument library: per game, the kept presets by kind (melodic / drum / sfx) and the rejected ones with
the rip gate's reasons, then each rip window's log (what it heard, what it saved or reused).

    python mkindex.py <library> --work <rip work dir> --gate <rip_gate --json output>

2026-12-05 fix: a zoned preset the zone suggester proposed again from another sample (same zones) REUSES the file it already
wrote; the log names it by that file ("reused: <file>") instead of inventing a "<game> sound #<other srcn> (zones)" name that is
on no file. Duplicates are named by the library file they reused, with "same" / "variant" as the rip said."""
import argparse, glob, json, os, re, sys
sys.dont_write_bytecode = True

def cell(x): return str(x).replace("|", "\\|").replace("\n", " ")

def stem(p): return os.path.splitext(os.path.basename(p))[0]

def window_rows(d, heard):
    rows = []; written = set()
    dups = {x["srcn"]: x for x in d.get("duplicates") or [] if isinstance(x, dict)}
    for r in d.get("rips") or []:
        s = r["srcn"]; x = dups.get(s)
        what = f"reused {x['kind']}: {stem(x['existing_id'])}" if x else f"saved: {stem(r['id'])}"
        if not x: written.add(r["id"])
        rows.append((f"#{s}", r.get("notes_heard", ""), "drum" if r.get("drum") else f"{r.get('root')} ({r.get('root_how')})", r.get("played", ""), r.get("envelope", ""), what))
    for z in d.get("zoned") or []:
        if not isinstance(z, dict): continue
        zid = z.get("id", "")
        if zid in written or stem(zid) != z.get("name"):
            what = f"zones {z.get('zones')}: reused: {stem(zid)}"
        else:
            what = f"zones {z.get('zones')}: saved: {stem(zid)}"; written.add(zid)
        rows.append((f"#{z['srcn']} zones", z.get("notes", ""), "-", "-", "-", what))
    return rows

def main(argv=None):
    ap = argparse.ArgumentParser(); ap.add_argument("lib"); ap.add_argument("--work", required=True); ap.add_argument("--gate", required=True)
    a = ap.parse_args(argv)
    gate = json.load(open(a.gate, encoding="utf-8"))
    games = sorted({r["game"] for r in gate})
    out = ["# Instrument library (local only: never in git, never published)", "",
           "Ripped 2026-12-05 headless (`FruityHost rip <rom> --out instruments --top 8 --zones --dll <main DLL> --pad <script>`, branch instr-lib-pad), "
           "then checked by the rip gate (`tools/instrlib/rip_gate.py`, same branch): every preset must be HEARD (an envelope and sample that make a real "
           "sound for a real time; GAIN 0 / 00 00 00 = silent), SANE (the BRR decodes cleanly: END only at the end, loop on a block inside the sample, no "
           "overflow noise, not DC, not static unless a drum, plausible length; shift 13-15 and drum overflow kept only when the game itself plays those bytes) "
           "and CROSS-CHECKED (Mesen 2 plays the same ROM with the same pad to the same frame and keys the same sample bytes: SHA-1, or the hash taken at the "
           "key-on). Stock SNES chip only. Kept presets are in `<game>/<kind>/` (melodic, drum, sfx), rejected ones in `rejected/<game>/` with a `.reason.txt`. "
           "Nothing was deleted.", ""]
    tot = {}
    for g in games:
        rs = [r for r in gate if r["game"] == g and not r.get("planted")]
        kept = [r for r in rs if r["kind"]]; rej = [r for r in rs if not r["kind"]]
        tot[g] = (len(kept), len(rej))
        by = ", ".join(f"{k} {sum(1 for r in kept if r['kind'] == k)}" for k in ("melodic", "drum", "sfx"))
        out += [f"## {g}", "", f"Kept {len(kept)} ({by}), rejected {len(rej)}.", ""]
        if kept:
            out += ["| kind | preset | why this kind | Mesen (window: key-ons, pitches, ENVX max) | notes |", "|---|---|---|---|---|"]
            for r in sorted(kept, key=lambda r: (r["kind"], r["name"])):
                m = "; ".join(f"{s['window'].split('__')[-1]}: #{s['srcn']} x{s['keys']}, {s['pitches']} p, {s['env_max']}" for s in r.get("seen") or [])
                out.append("| " + " | ".join(cell(x) for x in (r["kind"], r["name"], r.get("kind_why", ""), m, "; ".join(r.get("notes") or []))) + " |")
            out.append("")
        if rej:
            out += ["| rejected | reasons |", "|---|---|"]
            for r in sorted(rej, key=lambda r: r["name"]): out.append(f"| {cell(r['name'])} | {cell('; '.join(r['why']))} |")
            out.append("")
        logs = sorted(f for f in glob.glob(os.path.join(a.work, "*.json")) if stem(f).split("__")[0].startswith(g))
        if logs:
            out += ["<details><summary>rip windows</summary>", "", "| window | frames | heard | sample | notes | root | played | envelope | result |", "|---|---|---|---|---|---|---|---|---|"]
            for f in logs:
                d = json.load(open(f, encoding="utf-8")); win = stem(f).split("__")[1]
                lg = f[:-5] + ".log"; m = re.search(r"samples heard: (.*)", open(lg, encoding="utf-8", errors="replace").read()) if os.path.isfile(lg) else None
                heard = (m.group(1).strip() if m else "")[:50]
                for row in window_rows(d, heard): out.append(f"| {win} | {d['frames']} | {cell(heard)} | " + " | ".join(cell(x) for x in row) + " |")
            out += ["", "</details>", ""]
    k = sum(v[0] for v in tot.values()); j = sum(v[1] for v in tot.values())
    out[len(out):] = ["## Totals", "", f"{k} kept, {j} rejected.", "", "| game | kept | rejected |", "|---|---|---|"] + [f"| {g} | {v[0]} | {v[1]} |" for g, v in tot.items()]
    open(os.path.join(a.lib, "INDEX.md"), "w", encoding="utf-8").write("\n".join(out) + "\n")
    for g, v in tot.items(): print(f"{g}: kept {v[0]}, rejected {v[1]}")

if __name__ == "__main__":
    main()
