"""Seeded plan of a session: preset order per block, the ABBA/BAAB coin per quad, replacement quads."""
import hashlib, json, math, os

HERE = os.path.dirname(os.path.abspath(__file__))
with open(os.path.join(HERE, "rule.json"), encoding="utf-8") as _fh:
    RULE = json.load(_fh)


def seed_of(session_id):
    return hashlib.sha256(session_id.encode("utf-8")).hexdigest()


def coin(seed, i):
    """Order of quad i: the low bit of sha256(seed + ':' + str(i))."""
    return "BAAB" if hashlib.sha256((seed + ":" + str(i)).encode("ascii")).digest()[-1] & 1 else "ABBA"


def preset_order(seed, block, presets):
    """Deterministic shuffle of the presets for one block."""
    return sorted(presets, key=lambda p: hashlib.sha256(("%s:p:%d:%s" % (seed, block, p)).encode("utf-8")).hexdigest())


def n_replacements(n_planned):
    return max(RULE["replacement_min"], int(math.ceil(RULE["replacement_frac"] * n_planned)))


def build(session_id, presets, q=1, nblocks=16):
    """-> (seed, schedule). Planned quads first (block by block), then the replacement quads (block/preset unset)."""
    seed = seed_of(session_id)
    out, i = [], 0
    for b in range(nblocks):
        for p in preset_order(seed, b, presets):
            for _ in range(q):
                out.append({"quad": i, "block": b, "preset": p, "order": coin(seed, i)})
                i += 1
    for _ in range(n_replacements(i)):
        out.append({"quad": i, "block": None, "preset": None, "order": coin(seed, i), "replacement": True})
        i += 1
    return seed, out


def next_quad(session, asm):
    """The next quad to run given the assembled lines (estimator.assemble), or None when the plan is exhausted.
    Planned quads in order first; then every unreplaced dirty quad gets the next replacement quad."""
    done = asm["by_quad"]
    for sq in session["schedule"]:
        if sq.get("replacement"):
            break
        if sq["quad"] not in done:
            return dict(sq)
    by_id = {sq["quad"]: sq for sq in session["schedule"] if sq.get("replacement")}
    nxt = asm["next_repl"]
    if nxt not in by_id:
        return None
    pending = [ln for _, ln in sorted(done.values(), key=lambda t: t[0])
               if ln.get("dirty") and ln["quad"] not in asm["replaced_by"]]
    if not pending:
        return None
    t = pending[0]
    return {"quad": nxt, "block": t["block"], "preset": t["preset"], "order": by_id[nxt]["order"],
            "replacement": True, "replaces": t["quad"]}
