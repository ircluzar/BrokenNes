"""Golden vectors and brute-force checks for estimator.py. Run: python -I tools/cogrig/tests/test_estimator.py"""
import hashlib, itertools, math, os, random, sys
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import estimator as E
import schedule as S

FAILS = []


def check(name, cond, detail=""):
    print("%s %s %s" % ("ok  " if cond else "FAIL", name, detail))
    if not cond:
        FAILS.append(name)


def brute_level(n, T):
    """Enumerate all 2**n sign vectors on ranks 1..n: count those whose negative-rank sum is <= T."""
    c = 0
    for signs in itertools.product((0, 1), repeat=n):
        if sum(r for r, s in zip(range(1, n + 1), signs) if s) <= T:
            c += 1
    return c


def main():
    # exact levels of the rule (spec section 6), recomputed by the subset-sum recursion
    want = [(6, 0, 1, 64), (9, 2, 3, 512), (12, 7, 19, 4096), (16, 21, 429, 65536)]
    for (n, T, num, den), txt in zip(want, E.RULE["levels_one_sided"]):
        c, tot = E.level(n, T)
        check("level n=%d T=%d" % (n, T), (c, tot) == (num, den) and txt == "%d/%d" % (num, den), "%d/%d" % (c, tot))
    check("rule looks/T", E.RULE["looks"] == [6, 9, 12, 16] and E.RULE["T"] == [0, 2, 7, 21])
    tot_alpha = sum(E.level(n, T)[0] / E.level(n, T)[1] for n, T, _, _ in want)
    # The four levels add up to 0.0327: a union bound does NOT give 2.5%. The looks are nested, so the true
    # any-look crossing rate is lower; selftest.py measures it (sign-only null, limit 0.027).
    print("info sum of the four one-sided levels (union bound) = %.5f" % tot_alpha)
    # Exact any-look error over the 65,536 sign vectors. With block sizes that GROW over the session the rank of
    # block i among the first n is i for every look, so "L > 0 at look (n, T)" is "sum of the negative ranks <= T".
    # That ordering is the worst case (2026-12-04: 300 random orderings and 6 hill climbs over all 16! orderings
    # never exceeded it); sizes that SHRINK give the best case. iid noise lies between (2.40%, measured).
    plan = list(zip(E.RULE["looks"], E.RULE["T"]))

    def any_look(rank_of):
        hit = 0
        for bits in range(1 << 16):
            for n, T in plan:
                v = 0
                for i in range(n):
                    if bits >> i & 1:
                        v += rank_of(i, n)
                        if v > T:
                            break
                if v <= T:
                    hit += 1
                    break
        return hit
    worst = any_look(lambda i, n: i + 1)
    best = any_look(lambda i, n: n - i)
    check("exact any-look error, noise growing (worst case) = 1843/65536", worst == 1843 and E.RULE["any_look_worst_one_sided"] == "1843/65536", "%d/65536 = %.5f" % (worst, worst / 65536.0))
    check("exact any-look error, noise shrinking (best case) = 1168/65536", best == 1168, "%d/65536 = %.5f" % (best, best / 65536.0))
    check("worst-case any-look error is below 2.82% one-sided", worst / 65536.0 < 0.0282)
    print("info exact one-sided any-look error: worst case %.4f%%, best case %.4f%% (iid noise: 2.40%% measured)" % (100 * worst / 65536.0, 100 * best / 65536.0))
    check("coverage text states the worst case", "2.81%" in E.coverage_text(None) and "2.40%" in E.coverage_text(None))
    for n in range(1, 9):
        for T in (0, 1, 2, 5, n * (n + 1) // 2):
            check("subset-sum n=%d T=%d" % (n, T), E.level(n, T)[0] == brute_level(n, T))
    check("subset-sum n=12 T=7 brute", brute_level(12, 7) == 19)
    check("subset-sum n=16 T=21 brute", brute_level(16, 21) == 429)
    # limit 0.027 there is for iid noise; the worst case is the exact count below
    # brute force for n <= 8: the interval excludes 0 exactly when the signed-rank sum is <= T, and over all
    # sign vectors that happens exactly `level` times on each side
    rng = random.Random(7)
    for n in range(2, 9):
        mags = [rng.uniform(0.1, 3.0) for _ in range(n)]
        order = sorted(range(n), key=lambda i: mags[i])
        rank = {i: r + 1 for r, i in enumerate(order)}
        for T in (0, 1, 3):
            if 2 * T >= n * (n + 1) // 2:
                continue
            ok, cnt_lo, cnt_hi = True, 0, 0
            for signs in itertools.product((1, -1), repeat=n):
                ys = [m * s for m, s in zip(mags, signs)]
                th, L, U, _, _ = E.interval(ys, T)
                wneg = sum(rank[i] for i in range(n) if signs[i] < 0)
                wpos = sum(rank[i] for i in range(n) if signs[i] > 0)
                if (L > 0) != (wneg <= T) or (U < 0) != (wpos <= T):
                    ok = False
                cnt_lo += L > 0
                cnt_hi += U < 0
            c, tot = E.level(n, T)
            check("brute interval n=%d T=%d" % (n, T), ok and cnt_lo == c and cnt_hi == c, "%d/%d" % (cnt_lo, tot))
    # golden vectors
    ys = [0.010, 0.012, 0.008, 0.011, 0.009, 0.013]
    th, L, U, _, _ = E.interval(ys, 0)
    check("golden HL", abs(th - 0.0105) < 1e-12 and L == 0.008 and U == 0.013, "%r %r %r" % (th, L, U))
    check("golden HL odd", abs(E.hodges_lehmann([1.0, 2.0, 4.0]) - 2.25) < 1e-12, repr(E.hodges_lehmann([1.0, 2.0, 4.0])))
    check("quad ABBA", abs(E.quad_value("ABBA", [110, 100, 100, 110]) - math.log(1.1)) < 1e-12)
    check("quad BAAB", abs(E.quad_value("BAAB", [100, 110, 110, 100]) - math.log(1.1)) < 1e-12)
    check("quad linear drift cancels", abs(E.quad_value("ABBA", [math.exp(0.0), math.exp(0.1), math.exp(0.2), math.exp(0.3)])) < 1e-12)
    th, L, U, lr, ur = E.interval(ys, 0, tau=0.001)
    check("tau widens", L < lr and U > ur and abs((th - L) ** 2 - ((th - lr) ** 2 + (2.3 * 0.001) ** 2)) < 1e-15)
    d, ph = E.delta_of(0.01), E.phi_of(0.01)
    check("delta/phi", abs(d - 0.0100503358535) < 1e-12 and abs(ph - d * 2 / 3) < 1e-15)
    # decision table rows
    check("keep", E.decide([0.02] * 6, 0, d, ph)[:2] == ("keep", "keep"))
    check("slower", E.decide([-0.02] * 6, 0, d, ph)[:2] == ("revert", "slower"))
    check("below_cdc (null)", E.decide([0.001, -0.001, 0.002, -0.002, 0.0005, -0.0005], 0, d, ph)[:2] == ("revert", "below_cdc"))
    check("below_cdc (real but small)", E.decide([0.003] * 6, 0, d, ph)[:2] == ("revert", "below_cdc"))
    wide = [0.03, -0.03, 0.04, -0.02, 0.05, -0.04]
    check("continue", E.decide(wide, 0, d, ph)[0] is None)
    check("straddles", E.decide(wide, 0, d, ph, final=True)[:2] == ("unclear", "straddles"))
    rbf = [0.001, 0.002, 0.004, 0.006, 0.012, 0.03]
    check("real_below_floor", E.decide(rbf, 0, d, ph, final=True)[:2] == ("unclear", "real_below_floor"), repr(E.decide(rbf, 0, d, ph, final=True)))
    check("guard blocks keep", E.decide([0.02] * 6, 0, d, ph, guard_fail=True)[0] is None)
    try:
        E.decide_at([0.02] * 7, 7, d, ph)
        check("unplanned look refused", False)
    except E.Refused:
        check("unplanned look refused", True)
    check("planned look accepted", E.decide_at([0.02] * 7, 6, d, ph)[0] == "keep")
    for n in (6, 12, 16, 48):
        T = E.fixed_T(n)
        c, tot = E.level(n, T)
        c2, _ = E.level(n, T + 1)
        check("fixed_T n=%d" % n, c / tot <= 0.025 < c2 / tot, "T=%d level %.5f" % (T, c / tot))
    check("fixed_T n=5 none", E.fixed_T(5) == -1 and E.interval([1, 2, 3, 4, 5], -1)[1] == -math.inf)
    # schedule
    seed, sch = S.build("X/t001/m1", ["a", "b"], q=1, nblocks=16)
    seed2, sch2 = S.build("X/t001/m1", ["a", "b"], q=1, nblocks=16)
    check("schedule deterministic", sch == sch2 and seed == S.seed_of("X/t001/m1"))
    planned = [s for s in sch if not s.get("replacement")]
    check("schedule sizes", len(planned) == 32 and len(sch) - len(planned) == 8)
    check("coin = low bit of sha256(seed:i)", all((s["order"] == "BAAB") == bool(hashlib.sha256((seed + ":" + str(s["quad"])).encode()).digest()[-1] & 1) for s in sch))
    check("both orders occur", {s["order"] for s in sch} == {"ABBA", "BAAB"})
    print("FAILED: %s" % FAILS if FAILS else "all estimator tests passed")
    return 1 if FAILS else 0


if __name__ == "__main__":
    sys.exit(main())
