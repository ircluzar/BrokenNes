"""gbtests report: failure clusters of one sweep, and the comparison with the old Workshop manifest.

  python -I report.py <sweep dir> [--manifest Workshop/Gb/gb-test-manifest.json]  ->  <sweep dir>/report.md + report.json

A cluster is a rule on the ROM path (suite + folder / name prefix), in CLUSTERS below: first match wins. It names the likely
shared cause, nothing more: a cluster is a place to start reading, not a diagnosis.
"""
import collections
import json
import os
import re
import sys

CLUSTERS = [
    # (label, regex on the collection-relative path)
    ("OAM corruption bug (DMG)",            r"^blargg/oam_bug/"),
    ("APU (channels, length, sweep, wave, DIV-APU)", r"^blargg/(dmg|cgb)_sound/|^gambatte/sound/|^same-suite/apu/|^gbmicrotest/(audio|wave)"),
    ("CGB speed switch",                    r"^gambatte/speedchange/|^age-test-roms/speed-switch/"),
    ("HDMA / GDMA (CGB)",                   r"^gambatte/dma/|^same-suite/dma/|^mealybug-tearoom-tests/dma/"),
    ("OAM DMA",                             r"^gambatte/oamdma/|oam_dma|^gbmicrotest/dma_|^gbmicrotest/400-dma"),
    ("Timer / DIV",                         r"^gambatte/(tima|div)/|/timer/|^gbmicrotest/(timer_|div_|tima)|boot_div"),
    ("Serial",                              r"^gambatte/serial/|/serial/"),
    ("HALT / EI / interrupt dispatch",      r"^gambatte/(halt|irq_precedence|lcdirq_precedence)/|^age-test-roms/halt/|^same-suite/interrupt/|^gbmicrotest/(halt|int_|is_if)|/interrupts/|halt_|ei_|di_|reti_|rapid_di_ei|intr_timing|if_ie_registers|/blargg/interrupt_time"),
    ("LCD on / display start state",        r"^gambatte/(enable_display|display_startstate|lcd_offset|ly0)/|^gbmicrotest/(lcdon_|line_153|poweron)|lcdon_|^little-things-gb/"),
    ("Mode 3 length / mid-line register writes (picture)", r"^mealybug-tearoom-tests/ppu/|^gambatte/(scx_during_m3|dmgpalette_during_m3|cgbpal_m3|bgtiledata|bgtilemap|bgen|scy|window|sprites|vram_m3|vramw_m3end)/|^age-test-roms/m3-|^cgb-acid-hell/|^gbmicrotest/(ppu_|sprite|win|800|801|802|803|500)"),
    ("OAM / VRAM access blocking",          r"^gambatte/oam_access/|^age-test-roms/(oam|vram)/|^gbmicrotest/(oam_|vram_|000-|001-|002-)|oam_|vram_"),
    ("STAT modes / STAT + LYC interrupts",  r"^gambatte/(m0|m1|m2|lyc|miscmstatirq|lywrite)|^age-test-roms/(stat|ly|lcd-align)|^gbmicrotest/(stat_|hblank_|vblank|line_|ly_|lyc|mode)|/gpu/|/ppu/|stat|^scribbltests/|^strikethrough/|^turtle-tests/"),
    ("MBC / RTC / cartridge",               r"^mooneye-test-suite/emulator-only/|^mbc3-tester/|^rtc3test/|^mealybug-tearoom-tests/mbc/|^gambatte/sram|mbc"),
    ("Post-boot state (registers, I/O, DIV phase)", r"boot_|^bully/|unused_hwio|ioregs"),
    ("CPU instructions / instruction timing", r"^blargg/(cpu_instrs|instr_timing|mem_timing|halt_bug)|/instr/|_timing|^gambatte/undef_ops/|^gbmicrotest/cpu_"),
    ("CGB compatibility-mode palette",      r"^dmg-acid2/|^cgb-acid2/"),
]


def cluster(path):
    for label, rx in CLUSTERS:
        if re.search(rx, path):
            return label
    return "other"


def main():
    d = sys.argv[1]
    manifest = sys.argv[sys.argv.index("--manifest") + 1] if "--manifest" in sys.argv else None
    roms = [json.loads(l) for l in open(os.path.join(d, "roms.jsonl"), encoding="utf-8")]
    cases = [json.loads(l) for l in open(os.path.join(d, "results.jsonl"), encoding="utf-8")]
    summary = json.load(open(os.path.join(d, "summary.json"), encoding="utf-8"))
    out = ["# gbtests report: " + os.path.basename(os.path.normpath(d)), ""]
    out.append(f"ROM files {summary['rom_files']}, excluded by rule {summary['excluded']}, **denominator N = {summary['denominator']}**, "
               f"**pass {summary['pass']}**, fail {summary['fail']}, timeout {summary['timeout']}, crash {summary['crash']}. "
               f"Cases (ROM x model x sub-test): {summary['cases_pass']} of {summary['cases']} pass. Controls: {summary['controls']} planted, "
               f"{'all gave the planted answer' if summary['controls_ok'] else 'AT LEAST ONE WRONG'}.")
    out += ["", open(os.path.join(d, "summary.md"), encoding="utf-8").read()]

    # ---- per model
    pm = collections.Counter()
    for c in cases:
        if c["suite"] != "control" and c["verdict"] != "excluded":
            pm[(c["suite"], c["model"], c["verdict"])] += 1
    out += ["## Cases per suite and model", "", "| suite | model | pass | fail | timeout | crash |", "|---|---|---:|---:|---:|---:|"]
    for s, m in sorted({(k[0], k[1]) for k in pm}):
        out.append(f"| {s} | {m} | {pm[(s, m, 'pass')]} | {pm[(s, m, 'fail')]} | {pm[(s, m, 'timeout')]} | {pm[(s, m, 'crash')]} |")

    # ---- exclusions by reason
    ex = collections.Counter((r["suite"], r.get("reason", "")) for r in roms if r["verdict"] == "excluded")
    out += ["", "## Excluded by rule", "", "| suite | ROMs | reason |", "|---|---:|---|"]
    for (s, why), n in sorted(ex.items(), key=lambda kv: (kv[0][0], -kv[1])):
        out.append(f"| {s} | {n} | {why} |")

    # ---- clusters
    cl = collections.defaultdict(lambda: {"in": 0, "pass": 0, "bad": [], "by_suite": collections.Counter()})
    for r in roms:
        if r["verdict"] == "excluded":
            continue
        c = cl[cluster(r["rom"])]
        c["in"] += 1
        if r["verdict"] == "pass":
            c["pass"] += 1
        else:
            c["bad"].append(r)
            c["by_suite"][r["suite"]] += 1
    out += ["", "## Failing clusters (ROMs not passing, grouped by likely shared cause)", "",
            "| cluster | in | pass | not passing | by suite |", "|---|---:|---:|---:|---|"]
    order = sorted(cl.items(), key=lambda kv: -len(kv[1]["bad"]))
    for label, c in order:
        out.append(f"| {label} | {c['in']} | {c['pass']} | {len(c['bad'])} | {', '.join(f'{s} {n}' for s, n in c['by_suite'].most_common())} |")

    # ---- gambatte by folder (each folder = one subsystem)
    gf = collections.defaultdict(lambda: [0, 0])
    for r in roms:
        if r["suite"] == "gambatte" and r["verdict"] != "excluded":
            parts = r["rom"].split("/")
            f = parts[1] if len(parts) > 2 else "(root)"
            gf[f][0] += 1
            gf[f][1] += r["verdict"] == "pass"
    out += ["", "## gambatte by folder", "", "| folder | in | pass | not passing |", "|---|---:|---:|---:|"]
    for f, (n, p) in sorted(gf.items(), key=lambda kv: -(kv[1][0] - kv[1][1])):
        out.append(f"| {f} | {n} | {p} | {n - p} |")

    # ---- models: does a ROM fail on one model only
    one = collections.Counter()
    for r in roms:
        if r["verdict"] in ("excluded", "pass"):
            continue
        bad = sorted({c["model"] for c in r["cases"] if c["verdict"] != "pass"})
        allm = sorted({c["model"] for c in r["cases"]})
        one[("both models run, " if len(allm) == 2 else "only " + allm[0] + " run, ") + "not passing on " + "+".join(bad)] += 1
    out += ["", "## Not-passing ROMs by model", ""] + [f"- {k}: {v}" for k, v in one.most_common()]

    # ---- examples per cluster
    out += ["", "## Examples (first 12 per cluster)"]
    for label, c in order:
        if not c["bad"]:
            continue
        out += ["", f"### {label} ({len(c['bad'])})", ""]
        for r in c["bad"][:12]:
            ev = "; ".join(f"{x['model']}{'/' + x['sub'] if x.get('sub') else ''}: {x['verdict']}: {x['evidence'][:110]}" for x in r["cases"] if x["verdict"] != "pass")
            out.append(f"- `{r['rom']}`: {ev}")

    # ---- the old manifest
    rep = {"summary": summary, "clusters": {k: {"in": v["in"], "pass": v["pass"], "not_passing": len(v["bad"])} for k, v in cl.items()}}
    if manifest:
        m = json.load(open(manifest, encoding="utf-8"))
        by = {r["rom"]: r for r in roms}
        tot = collections.Counter()
        rows = []
        for s in m["suites"]:
            c = collections.Counter()
            for rel in s["roms"]:
                r = by.get(rel)
                v = r["verdict"] if r else "missing"
                if r and v != "excluded":
                    # the manifest ran ONE model per ROM: its own verdict is the case of that model
                    want = s.get("model") or ("cgb" if rel.endswith(".gbc") else "dmg")
                    one_model = [x for x in r["cases"] if x["model"] == want]
                    c["old-model pass" if one_model and all(x["verdict"] == "pass" for x in one_model) else "old-model not pass"] += 1
                c[v] += 1
            tot.update(c)
            rows.append(f"| {s['id']} | {s.get('model') or 'by extension'} | {len(s['roms'])} | {c['old-model pass']} | {c['pass']} | {c['fail'] + c['timeout'] + c['crash']} | {c['excluded']} |")
        n = sum(len(s["roms"]) for s in m["suites"])
        out += ["", "## The old manifest (Workshop/Gb/gb-test-manifest.json)", "",
                f"The manifest lists {n} ROMs, each run on ONE model. 'old-model pass' = this sweep's case on that same model; 'pass' = this sweep's ROM verdict (every applicable model).", "",
                "| manifest suite | model | ROMs | old-model pass | pass (all models) | not passing | excluded by rule now |", "|---|---|---:|---:|---:|---:|---:|"] + rows
        out.append(f"| **total** | | {n} | {tot['old-model pass']} | {tot['pass']} | {tot['fail'] + tot['timeout'] + tot['crash']} | {tot['excluded']} |")
        rep["manifest"] = {"roms": n, "old_model_pass": tot["old-model pass"], "pass_all_models": tot["pass"], "excluded_now": tot["excluded"]}

    open(os.path.join(d, "report.md"), "w", encoding="utf-8").write("\n".join(out) + "\n")
    json.dump(rep, open(os.path.join(d, "report.json"), "w", encoding="utf-8"), indent=1)
    print("\n".join(out[:6]))


if __name__ == "__main__":
    main()
