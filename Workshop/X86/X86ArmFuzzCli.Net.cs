// T1-tests: THE STANDARD TEST NET of the x64 megasprint. One command, one verdict line.
//
//   BrokenNes.Workshop.exe --x86net quick|full [--sw "K=V;K=V"] [--arms il,x64,x64sw] [--only GEN,GEN] [--first S] [--scale F]
//                          [--jobs J] [--cap SEC] [--pc16 DIR] [--nolink] [--nopc16] [--nomem] [--nobg] [--kill "K=V;K=V"] [--refcache DIR] [--work DIR] [--out FILE]
//
// It runs EVERY program generator the sprint has against the interpreter, on the il arm, the x64 arm and (with --sw) the x64 arm with
// that switch list, each on a FRESH CPU per program and on a CPU that keeps its HISTORY (256 programs per CPU), split over the cores
// (one single-threaded child process per worker; shards of 256 programs), and prints one line: "x86net: VERDICT PASS|FAIL ...".
//
// GENERATORS (X86ArmFuzzCli.*.cs; the switch each one sets is in Gens below):
//   stock     the random-block generator of lane L9
//   flow      lane L6's flow templates          flowfar  ... with the far-page routines (remap loop, stale block, late edge)
//   flowlim   ... under a CS with a limit       reach    lane S3-reach's templates
//   revs3     the review of S3's 18 templates   revs3t16 its template 16 alone (code page remapped, then MOV CR3)
//   revs3t17  its template 17 alone (first MMX instruction after x87 state changes)
//   revs3t7   its template 7 at 60% (the flags routine on boundary operands)
//   flags     lane S2-flags' templates          revs2    the review of S2's templates (stretches entered in the middle)
//   revs1     the review of S1's templates (spin loops, long stretches, SMC, segment / paging changes, CLI / STI / HLT)
//   mix       flow + reach + revs3 + revs2 + revs1 (without the long stretches) in one program
//   f16       NETGAP: 16-bit protected-mode code and the traffic between 16- and 32-bit code (X86ArmFuzzCli.F16.cs says what it does not cover)
//   mem       NETGAP: lane MEM's 135 directed tests (--x64memtest), in two halves
//   link      the directed programs of --x86link test (lane S4-link, its review, lane B1-dos): a separate tool, run as a leg
//   pc16      the directed 16-bit floppies of lane S6-hard (UAT/pc16/d16.bin, d16pte.bin, d16wj.bin) through --x86boot: end states against
//             the interpreter's and against the recorded ones
//
// LEVELS: quick = 6 to 9 minutes on a fleet PC (4 threads, by the seeds); full = every generator on every arm, fresh and with history.
// --scale F multiplies the program counts. --first S moves the seed range (default 1: the same programs every time).
//
// VERDICT: PASS only when every leg compared every program equal, no child failed, no x64 leg ran without native code, and under
// 1% of a leg's programs hit the time cap. A leg that could not run (no pc16 images, --x86link missing) is a SKIP and is named.
//
// --kill "K=V": the PLANTED-ERROR mode. The switches are set on every arm but the interpreter (a planted error of a back end);
// the legs run in seed order and the run stops at the first shard that differs: "x86net: KILL K=V: CAUGHT by <leg> seed <n>".
// With no difference: "SURVIVED". Exit 0 = caught, 1 = survived, 2 = not caught, but a leg was INVALID (NETGAP: an INVALID leg is "not judged", never a catch). (The table of every lane's planted errors: tools/x64sprint/t1.)
//
// NET200 (the net taken into the join x64-w3; reports/NET200.md):
//   --sw best     = the join's BEST switch list (NetBest below). With no --sw and no --arms the standard command of a join runs:
//                   quick = arms x64, x64sw(BEST); full = arms x64, x64sw(BEST), il. (--sw none: no switch list; --arms x64: the x64 arm alone.)
//   link legs     LinkGen 10 (tab-cs / tab-ring / tab-seg / tab-fp, cslim / cslimhot): 40 seeds quick, 100 full. With a switch list that has
//                 X86_X64LINK the leg also runs with X86_X64LINK=every, and at full with X86_X64DENY=flow-chain,flow-chain-dyn and with
//                 X86_X64CHAIN=1; with X86_X64CHAIN it also runs under X86_X64ARENA=2 + X86_X64FULL=flush (the flush list: 2 MB, never 1).
//                 An INVALID link line (a program that ran no native block, no step re-dispatched) is a FAIL; a hung arm is killed and is a FAIL.
//   pinned legs   pinw3a / pinw3b: the reviewers' templates (REVS1=31 + the review of S3's own programs) on the seed bases that bite under the
//                 join's planted errors (8710001, 8500001); their seeds do not move with --first.
//   il legs       template 2 of the generator t1 is LEFT OUT (X86_ARMFUZZ_T1SKIP=2) and said so in the output: see NetIlSkipWhy.
//   NETGAP        link set-ups poison / af / bf / alias, the legs mem/* (--x64memtest; --nomem leaves them out), bgflush a standard leg (--nobg leaves it out).
//   bgflush       stock/x64sw-bgflush: the switch list + the flush list with the BACKGROUND compiler (the one leg that does not compile on the CPU's thread).
//   overdue child the parent kills a child whose result file stops growing (cap + 20 s) and counts that program as capped on the arm alone = FAIL.
//
// On a tree without REFFIX 2affd3e0 the il legs (and x64 legs whose regions fall back to il) show the known byte SHL / SAL / SHR by
// 16 or 24 difference; the net reports it as it is (--arms x64 leaves the il legs out; X86_JITSHB=1 in --sw is the fix of lane L2).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    /// <summary>Pin: the leg's first seed whatever --first says (0 = --first), run as ONE shard (the history of the run that found the seeds).
    /// IlEnv: switches for the il legs of this generator only; those legs are then compared with an interpreter run of their own (same switches).</summary>
    private sealed record NetGen(string Name, (string k, string v)[] Env, int Quick, int Full, bool QuickFresh, int QuickIl, string What, int Pin = 0, (string k, string v)[]? IlEnv = null);

    /// <summary>The join's BEST switch list. Join W7: BEST7 = BEST6 + PICSAME, REFILL, FORMS2, POPF, PIT, SEGLOAD (every join brings this up to its own BEST; the golden suite runs --arms x64 only, so run "--x86net quick" by hand at each join).</summary>
    internal const string NetBest = "X86_X64CHAIN=2;X86_X64LIVESEG=1;X86_X64REACH=1;X86_X64LINK=all;X86_X64DOS=lim,skip,sr,shd;X86_X64SEGPART=1;X86_X64GATE=1;X86_TIER=1;X86_X64RUNFAST=1;X86_M7CPG=1;X86_JITEDGE=1;X86_X64ABAFIX=1;X86_PICSAME=1;X86_X64REFILL=1;X86_X64FORMS2=1;X86_X64POPF=1;X86_X64PIT=1;X86_X64SEGLOAD=1";
    /// <summary>The flush list: a 2 MB arena (at 1 MB the link test's validity depends on where the flushes fall: W3A 9.3 item 6).</summary>
    internal const string NetFlush = "X86_X64ARENA=2;X86_X64FULL=flush;X86_X64FLUSHGAP=0";
    private const string NetBgArm = "x64sw-bgflush", NetBgCounter = "an arena flush ran on a COMPILER THREAD";   // (the text RunArm puts in ArmRun.Err)
    private const string NetIlSkipWhy = "template 2 of generator t1 is LEFT OUT of the il legs (X86_ARMFUZZ_T1SKIP=2; they are compared with an interpreter run of their own): it clears a PTE's dirty bit WITHOUT a TLB flush and then stores; the IL compiler's store keeps its cached translation (as a real 386's TLB would), the interpreter and x64 read the PTE again. A difference between our two references on a case no sane guest relies on (T1-tests 0.B item 1), not a tested il result";

    /// <summary>Every template switch a generator may set (all of them are cleared for a child, then the generator's own are set).</summary>
    private static readonly string[] NetTemplateKeys =
    {
        "X86_ARMFUZZ_FLOW", "X86_ARMFUZZ_FLOWPCT", "X86_ARMFUZZ_FLOWONLY", "X86_ARMFUZZ_FLOWLIM", "X86_ARMFUZZ_FLOWFAR", "X86_ARMFUZZ_REACH", "X86_ARMFUZZ_REACHPCT", "X86_ARMFUZZ_REACHONLY",
        "X86_ARMFUZZ_REVS3", "X86_ARMFUZZ_REVS3PCT", "X86_ARMFUZZ_REVS3ONLY", "X86_ARMFUZZ_FLAGS", "X86_ARMFUZZ_FLAGSPCT", "X86_ARMFUZZ_REVS1", "REVS1", "X86_ARMFUZZ_REVS2", "X86_REVGEN", "X86_ARMFUZZ_T1", "X86_ARMFUZZ_T1PCT", "X86_ARMFUZZ_T1ONLY", "X86_ARMFUZZ_T1SKIP", "X86_ARMFUZZ_BG", "X86_ARMFUZZ_BGWAIT", "X86_ARMFUZZ_F16",
        "X86_ARMFUZZ_REVRUN", "X86_ARMFUZZ_REVRUNPCT", "X86_ARMFUZZ_REVRUNONLY", "X86_ARMFUZZ_REVB2", "X86_ARMFUZZ_REVB2PCT", "X86_ARMFUZZ_REVB2ONLY", "X86_ARMFUZZ_CLK", "X86_ARMFUZZ_REVCLK", "X86_ARMFUZZ_CLKT", "X86_ARMFUZZ_CLKTPCT", "X86_ARMFUZZ_CLKTONLY",   // (join W6: the templates of join 5 and of lane CLK)
        "X86_ARMFUZZ_FORMS", "X86_ARMFUZZ_FORMSPCT", "X86_ARMFUZZ_FORMSONLY", "X86_ARMFUZZ_PIT", "X86_ARMFUZZ_PITPCT", "X86_ARMFUZZ_PITONLY", "X86_ARMFUZZ_CPU", "X86_ARMFUZZ_SUM", "X86_REVSHORT",   // (join W7)
        "X86_ARMFUZZ_TAPSEED", "X86_ARMFUZZ_TAPAT", "X86_ARMFUZZ_TAPFINE", "X86_ARMFUZZ_TAPMEM", "X86_ARMFUZZ_TAPFINEAT",
    };

    // Program counts per leg: Quick / Full for the x64 arms; QuickFresh: the quick level also runs it on fresh CPUs; QuickIl: the il arm's count
    // at the quick level (0 = not run), on a CPU with history only. At the full level the il arm runs Full / 8 programs, fresh and with
    // history: IL compiling costs 0.2 to 0.6 s a program here (hot = 2 compiles everything), the x64 arm 0.02 to 0.03 s.
    private static readonly NetGen[] NetGens =
    {
        new("stock", Array.Empty<(string, string)>(), 1024, 8192, true, 256, "the random-block generator"),
        new("flow", new[] { ("X86_ARMFUZZ_FLOW", "1") }, 512, 4096, false, 64, "lane L6 flow templates"),
        new("flowfar", new[] { ("X86_ARMFUZZ_FLOW", "1"), ("X86_ARMFUZZ_FLOWFAR", "2") }, 512, 2048, true, 0, "L6 far-page routines (remap, stale block, late edge)"),
        new("flowlim", new[] { ("X86_ARMFUZZ_FLOW", "1"), ("X86_ARMFUZZ_FLOWLIM", "1") }, 256, 2048, false, 0, "L6 templates under a CS limit"),
        new("reach", new[] { ("X86_ARMFUZZ_REACH", "1") }, 512, 4096, false, 64, "lane S3-reach templates"),
        new("revs3", new[] { ("X86_ARMFUZZ_REVS3", "1") }, 512, 4096, true, 48, "review of S3: 18 templates"),
        new("revs3t16", new[] { ("X86_ARMFUZZ_REVS3", "1"), ("X86_ARMFUZZ_REVS3ONLY", "16") }, 128, 768, false, 0, "review of S3: code page remapped + MOV CR3"),
        new("revs3t17", new[] { ("X86_ARMFUZZ_REVS3", "1"), ("X86_ARMFUZZ_REVS3ONLY", "17") }, 256, 1024, false, 0, "review of S3: first MMX instruction after x87 state changes"),
        new("revs3t7", new[] { ("X86_ARMFUZZ_REVS3", "1"), ("X86_ARMFUZZ_REVS3ONLY", "7"), ("X86_ARMFUZZ_REVS3PCT", "60") }, 256, 4096, false, 0, "review of S3: flags routine on boundary operands"),
        new("flags", new[] { ("X86_ARMFUZZ_FLAGS", "1") }, 512, 4096, false, 48, "lane S2-flags templates"),
        new("revs2", new[] { ("X86_ARMFUZZ_REVS2", "1") }, 512, 4096, false, 48, "review of S2: stretches entered in the middle"),
        new("revs1", new[] { ("X86_ARMFUZZ_REVS1", "31") }, 512, 2048, false, 0, "review of S1: spin, long stretches, SMC, segments / paging, CLI / STI / HLT"),
        new("t1", new[] { ("X86_ARMFUZZ_T1", "1") }, 512, 4096, false, 64, "T1-tests: POP ESP, segment reload in a stretch, PTE dirty / read-only, past the end of RAM, x87 ties and m32int; NET200: LOOPE / LOOPNE, live-segment limit, a second CS base, ring 3 and back", 0, new[] { ("X86_ARMFUZZ_T1SKIP", "2") }),
        new("t1far", new[] { ("X86_ARMFUZZ_T1", "1"), ("X86_ARMFUZZ_T1ONLY", "11"), ("X86_ARMFUZZ_T1PCT", "8") }, 256, 2048, false, 0, "NET200: far JMP / CALL / RETF / IRETD to a code segment with another base (the Ip collision of the RESUME=2 defect in 1 of 2)"),
        new("t1ring", new[] { ("X86_ARMFUZZ_T1", "1"), ("X86_ARMFUZZ_T1ONLY", "12"), ("X86_ARMFUZZ_T1PCT", "20") }, 256, 2048, false, 0, "NET200: IRETD to ring 3, code there, INT back to ring 0 (a supervisor page touched from ring 3 in the last round)"),
        new("pinw3a", new[] { ("REVS1", "31"), ("X86_ARMFUZZ_REVS3", "v1") }, 384, 2000, false, 0, "the reviewers' templates as the join ran them, seeds 8710001.. (X86_X64W3MUT=5 bites at 8710353)", 8710001),
        new("pinw3b", new[] { ("REVS1", "31"), ("X86_ARMFUZZ_REVS3", "v1") }, 128, 2000, false, 0, "the same, seeds 8500001.. (X86_X64W3MUT=3 bites here)", 8500001),
        new("mix", new[] { ("X86_ARMFUZZ_FLOW", "1"), ("X86_ARMFUZZ_REACH", "1"), ("X86_ARMFUZZ_REVS3", "1"), ("X86_ARMFUZZ_REVS2", "1"), ("X86_ARMFUZZ_REVS1", "29") }, 512, 4096, true, 96, "flow + reach + revs3 + revs2 + revs1 in one program"),
        new("forms", new[] { ("X86_ARMFUZZ_FORMS", "3") }, 512, 4096, false, 0, "join W7, lane FORMS7: STI, PAUSE, POPF, slow memory"),
        new("formsring", new[] { ("X86_ARMFUZZ_FORMS", "3"), ("X86_ARMFUZZ_FORMSONLY", "4") }, 256, 2048, false, 0, "join W7: its ring-3 template alone, with POPFD (X86_X64FORMSMUT=11, 12 show only here)"),
        new("forms386", new[] { ("X86_ARMFUZZ_FORMS", "1"), ("X86_ARMFUZZ_REVB2", "2"), ("X86_ARMFUZZ_CLK", "1"), ("X86_ARMFUZZ_CLKT", "1"), ("X86_ARMFUZZ_REVB2ONLY", "8"), ("X86_ARMFUZZ_CPU", "386") }, 256, 2048, false, 0, "join W7: an i386, SIB bytes without an index (X86_X64FORMSMUT=22)"),
        new("formsclk", new[] { ("X86_ARMFUZZ_FORMS", "3"), ("X86_ARMFUZZ_CLK", "1"), ("X86_ARMFUZZ_CLKT", "1"), ("X86_ARMFUZZ_REVB2", "1") }, 256, 2048, false, 0, "join W7: the same with a device that shows the clock"),
        new("pit", new[] { ("X86_ARMFUZZ_PIT", "1") }, 256, 2048, false, 0, "join W7, lane FORMS7: the timer's ports (X86_X64PIT)"),
        new("pitring", new[] { ("X86_ARMFUZZ_PIT", "1"), ("X86_ARMFUZZ_PITONLY", "4") }, 384, 2048, false, 0, "join W7: its ring-3 template alone (X86_X64FORMSMUT=32 shows only here)"),
        new("f16", new[] { ("X86_ARMFUZZ_F16", "1"), ("X86_X64C16", "1") }, 384, 4096, false, 48, "NETGAP: 16-bit protected-mode code, 16 <-> 32-bit far calls, call gates, rings 0 and 3, LDT, both stack sizes (arm x64: 16-bit regions native; x64sw: chaining declines them to il)"),
    };

    private sealed class NetLeg
    {
        public string Id = "", Gen = "", Arm = "", Kind = "fuzz"; public bool Fresh; public int Programs, First = 1, Killed; public string Ref = "interp"; public bool Invalid;
        public int Equal, Different, Missing, Capped, CapAlone; public List<int> CapSeeds = new(); public string Note = "", Fail = "", Skip = ""; public List<int> BadSeeds = new(); public double Secs; public string Ends = "";
        public bool Ok => Fail.Length == 0 && Skip.Length == 0; public string NotJudged = "";   // NETGAP: --kill mode: why this leg says nothing about the planted error (its run was INVALID)
    }

    private static (string k, string? v)[] NetParseEnv(string? s, string opt) =>
        (s ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(kv => { int q = kv.IndexOf('='); if (q <= 0) throw new ArgumentException(opt + ": K=V;K=V"); return (kv[..q], (string?)kv[(q + 1)..]); }).ToArray();

    public static int RunNet(string[] args)
    {
        string level = args.Length > 1 ? args[1].ToLowerInvariant() : "";
        if (level == "list") { foreach (var g in NetGens) Console.WriteLine($"{g.Name,-9} quick {g.Quick,4} (il {g.QuickIl,3}) full {g.Full,5} (il {g.Full / 8,4})  {string.Join(" ", g.Env.Select(e => e.k + "=" + e.v)),-70} {g.What}"); Console.WriteLine("link      --x86link test, LinkGen 10 (S4-link, its review, the join's tab-cs / tab-ring / tab-seg / tab-fp, B1-dos's cslim): 40 seeds quick, 100 full; set-ups hist, every, flush, chain1, bg, poison, af, bf, alias (+ fresh, deny at full)\nmem       --x64memtest (lane MEM's directed tests), two halves; bgflush: stock under the background compiler with a 2 MB arena\npc16      UAT/pc16 floppies through --x86boot (S6-hard)"); return 0; }
        if (level is not ("quick" or "full")) { Console.WriteLine("--x86net quick|full|list [--sw \"K=V;K=V\"] [--arms il,x64,x64sw] [--only GEN,..] [--first S] [--scale F] [--jobs J] [--cap SEC] [--pc16 DIR] [--nolink] [--nopc16] [--nomem] [--nobg] [--kill \"K=V\" [--killall]] [--work DIR] [--out FILE]"); return 2; }
        bool full = level == "full";
        // NET200: --sw best = the join's BEST; no --sw and no --arms = the standard command of a join (BEST as the switch-list arm; il at full only)
        string? swArg = Arg(args, "--sw"); bool stdCmd = swArg == null && Arg(args, "--arms") == null;
        if (stdCmd || string.Equals(swArg, "best", StringComparison.OrdinalIgnoreCase)) swArg = NetBest; else if (string.Equals(swArg, "none", StringComparison.OrdinalIgnoreCase)) swArg = null;
        var sw = NetParseEnv(swArg, "--sw"); var kill = NetParseEnv(Arg(args, "--kill"), "--kill"); bool killMode = kill.Length > 0;
        // --killall (with --kill): do not stop at the first program that differs; run the whole level and COUNT the catching programs and legs (how solid a catch is)
        bool killAll = killMode && args.Contains("--killall");
        var armSet = (Arg(args, "--arms") ?? (sw.Length > 0 ? (full ? "x64,x64sw,il" : "x64,x64sw") : (full ? "x64,il" : "x64"))).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var a in armSet) if (a is not ("il" or "x64" or "x64sw")) throw new ArgumentException("--arms: il, x64, x64sw");
        if (armSet.Contains("x64sw") && sw.Length == 0) throw new ArgumentException("--arms x64sw needs --sw");
        var only = Arg(args, "--only")?.Split(',');
        int jobs = int.Parse(Arg(args, "--jobs") ?? Environment.ProcessorCount.ToString()), first = int.Parse(Arg(args, "--first") ?? "1"), capSec = int.Parse(Arg(args, "--cap") ?? "30");
        double scale = double.Parse(Arg(args, "--scale") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        string dir = Path.Combine(Arg(args, "--work") ?? Path.GetTempPath(), $"x86net_{Environment.ProcessId}"); Directory.CreateDirectory(dir);
        var report = new StringBuilder(); var sayLock = new object();
        void Say(string s) { lock (sayLock) { Console.WriteLine(s); report.AppendLine(s); } }
        string swText = string.Join(";", sw.Select(e => e.k + "=" + e.v)), killText = string.Join(";", kill.Select(e => e.k + "=" + e.v));
        var swAll = Stopwatch.StartNew();
        if (armSet.Contains("il") && (only == null || only.Contains("t1"))) Say("x86net: NOTE " + NetIlSkipWhy);
        Say($"x86net: level {level}, generator v{GenVersion}, arms {string.Join(",", armSet)}{(sw.Length > 0 ? " (x64sw = x64 + " + swText + ")" : "")}, seeds from {first}, scale {scale}, {jobs} workers, time cap {capSec} s per program{(killMode ? ", PLANTED ERROR " + killText : "")}");

        // refuse here, loudly, before any work: an arm this build cannot run
        foreach (string a in armSet.Select(a => a == "x64sw" ? "x64" : a).Distinct())
        {
            string pf = Path.Combine(dir, "probe.txt");
            var probe = X86Arms.RunChild(a, new[] { "--x86armfuzz", "--child", "--arm", a, "--seeds", "0", "--armout", pf }, 2, true);
            if (probe.Rc == X86Arms.RcRefused) { Say(probe.Out.Trim()); Say($"x86net: VERDICT REFUSED level {level}: arm {a} cannot run in this build; nothing was compared"); try { Directory.Delete(dir, true); } catch { } return X86Arms.RcRefused; }
        }

        // ---------------- the fuzz legs: (generator, arm, fresh / history), in shards of 256 programs; the interpreter once per generator
        var cfg = new Cfg(new[] { "x64", "interp" }, 2, true, 2, dir, jobs, 256, false, capSec, null);
        var legs = new List<NetLeg>(); var tasks = new List<(int order, Action run)>(); var cts = new CancellationTokenSource();
        var runs = new ConcurrentDictionary<string, ArmRun>();   // "gen|armkey" -> its lines
        string? refCache = Arg(args, "--refcache"); int cacheHits = 0; if (refCache != null) Directory.CreateDirectory(refCache);
        var exeInfo = new FileInfo(typeof(NesEmulator.X86.I386).Assembly.Location is { Length: > 0 } al ? al : Environment.ProcessPath!);
        string exeStamp = $"{exeInfo.Length:X}{exeInfo.LastWriteTimeUtc.Ticks:X}";
        // An x64 child whose native arena fills up compiles its later regions on the IL back end: not an x64 result. The mix generator fills the
        // default 64 MB inside one shard, so the net gives its children 256 MB and makes a full arena a failure (X86_ARMFUZZ_NOARENAFULL, lane S2).
        // A switch list that sets the arena or its policy itself (X86_X64ARENA, X86_X64FULL: lane S6-hard's flush tests) is left alone.
        bool arenaGiven = sw.Concat(kill).Any(e => e.k is "X86_X64ARENA" or "X86_X64FULL");
        (string, string?)[] GenEnv(NetGen g, (string k, string? v)[] extra) => NetTemplateKeys.Select(k => (k, (string?)null)).Concat(g.Env.Select(e => (e.k, (string?)e.v))).Concat(arenaGiven ? Array.Empty<(string, string?)>() : new[] { ("X86_ARMFUZZ_NOARENAFULL", (string?)"1"), ("X86_X64ARENA", "256") }).Concat(extra.Select(e => (e.k, e.v))).ToArray();
        void AddRun(NetGen g, string key, string arm, bool fresh, (string k, string? v)[] extra, int n)
        {
            var ar = runs.GetOrAdd(g.Name + "|" + key, _ => new ArmRun());
            int gi = Array.IndexOf(NetGens, g);
            int gFirst = g.Pin != 0 ? g.Pin : first, step = g.Pin != 0 ? 1000 : 256;   // (a pinned generator: shards of 1000 from its base, as the run that found its seeds)
            for (int f = 0, si = 0; f < n; f += step, si++)
            {
                int ff = gFirst + f, nn = Math.Min(step, n - f), order = si;
                // (order: shard by shard, a generator's interpreter shard right before its arms' shards, so that the planted-error mode can compare early)
                tasks.Add((order * 4096 + gi * 8 + (arm == "interp" ? 0 : 1), () =>
                {
                    // --refcache DIR: the interpreter's lines of a shard are kept in DIR and read back by later runs of THIS exe (same file, size and
                    // time) with the same generator, seeds and passes. The interpreter keeps no compiled code, so its lines do not depend on anything else.
                    string? cf = arm == "interp" && refCache != null ? Path.Combine(refCache, $"ref_{exeStamp}_{g.Name}{(key == "interp" ? "" : "_" + key)}_{ff}_{nn}.txt") : null;
                    ArmRun r;
                    if (cf != null && File.Exists(cf))
                    {
                        r = new ArmRun(); Interlocked.Increment(ref cacheHits);
                        foreach (var l in File.ReadAllLines(cf)) { if (l.StartsWith("#capped ")) r.Capped.Add(int.Parse(l.Split(' ')[1])); else if (l.StartsWith('#')) r.Stats.Add(l); else { int sp = l.IndexOf(' '); if (sp > 0) r.Lines[int.Parse(l[..sp])] = l; } }
                    }
                    else
                    {
                        r = RunArm(cfg with { Shard = nn }, arm, ff, nn, null, GenEnv(g, extra), 1, $"{g.Name}_{key}", fresh);
                        if (cf != null && r.Err.Length == 0 && r.Lines.Count == nn)
                        {
                            string tmp = cf + "." + Environment.ProcessId + ".tmp";
                            File.WriteAllLines(tmp, r.Lines.OrderBy(kv => kv.Key).Select(kv => kv.Value).Concat(r.Stats).Concat(r.Capped.Select(c => $"#capped {c} (cached)")));
                            try { File.Move(tmp, cf, false); } catch { try { File.Delete(tmp); } catch { } }
                        }
                    }
                    lock (ar) { foreach (var kv in r.Lines) ar.Lines[kv.Key] = kv.Value; ar.Stats.AddRange(r.Stats); ar.Capped.AddRange(r.Capped); ar.Killed.AddRange(r.Killed); ar.Notes.AddRange(r.Notes); ar.Err += r.Err; ar.Inval += r.Inval; ar.FlushLeft += r.FlushLeft; }
                }));
            }
        }
        var genCount = new Dictionary<string, int>(); int pinNote = 0;
        foreach (var g in NetGens)
        {
            if (only != null && !only.Contains(g.Name)) continue;
            int nX = Math.Max(16, (int)((full ? g.Full : g.Quick) * scale)), nIl = g.Pin != 0 ? 0 : full ? Math.Max(16, (int)(g.Full / 8 * scale)) : g.QuickIl == 0 ? 0 : Math.Max(16, (int)(g.QuickIl * scale)); genCount[g.Name] = nX; bool any = false, anyIlOwn = false;
            if (g.Pin != 0) nX = full ? g.Full : g.Quick;   // (pinned: the counts are part of the pin)
            var ilOwn = (g.IlEnv ?? Array.Empty<(string k, string v)>()).Select(e => (e.k, (string?)e.v)).ToArray();
            foreach (string a in armSet)
            {
                int n = a == "il" ? nIl : g.Name == "f16" && a == "x64sw" && !full && sw.Any(e => e.k == "X86_X64CHAIN") ? Math.Max(16, nX / 4) : nX;   // (NETGAP: under chaining the 16-bit regions run on il, whose compile time is 8 times the native one: 115 s for 384 programs)
                if (n == 0) continue;
                if (g.Pin != 0 && a != "x64sw") { if (pinNote++ == 0) Console.WriteLine($"x86net: NOTE the pinned generators (pinw3a, pinw3b) run on the switch-list arm x64sw only: their seeds are the ones the join's planted errors (X86_X64W3MUT 3 and 5, which need the join's switches) bite on; arm {a} has no leg of them"); continue; }
                foreach (bool fresh in new[] { false, true })
                {
                    if (fresh && !full && (!g.QuickFresh || a == "il")) continue;
                    if (fresh && killMode && !full) continue;   // (a planted error is looked for with history first: the quick kill level is the history legs)
                    string key = a + (fresh ? "-fresh" : "-hist");
                    var extra = (a == "x64sw" ? sw : Array.Empty<(string, string?)>()).Concat(a == "il" ? ilOwn : Array.Empty<(string, string?)>()).Concat(kill).ToArray();
                    AddRun(g, key, a == "x64sw" ? "x64" : a, fresh, extra, n);
                    bool own = a == "il" && ilOwn.Length > 0;
                    legs.Add(new NetLeg { Id = $"{g.Name}/{key}", Gen = g.Name, Arm = key, Fresh = fresh, Programs = n, Ref = own ? "interp-il" : "interp", First = g.Pin != 0 ? g.Pin : first }); if (own) anyIlOwn = true; else any = true;
                }
            }
            if (any) AddRun(g, "interp", "interp", false, Array.Empty<(string, string?)>(), armSet.Any(a => a != "il") ? nX : nIl);
            if (anyIlOwn) AddRun(g, "interp-il", "interp", false, ilOwn, nIl);
        }

        // NET200: one leg with the BACKGROUND compiler (X86_JITSYNC unset: every other leg compiles on the CPU's thread) under the flush list. It is
        // the only place where an arena flush can come due on a compiler thread (lane S6's "must be 0" counter; planted error X86_X64HARDMUT=6):
        // RunArm fails a child that prints the lane's line for it. Results are compared as everywhere: compiled code must equal the interpreter
        // whenever it arrives.
        // A STANDARD LEG since NETGAP (it was opt-in, --bg; --nobg leaves it out). It used to see the planted error in half of the runs: the arena was full only when the
        // background compiler happened to have delivered enough before the programs were over. Now every second program waits for the compiler between
        // its passes (X86_ARMFUZZ_BGWAIT), so the 2 MB fill in every run, and the leg says so itself: a healthy build must report flushes that a
        // compiler thread saw due and LEFT ALONE; none = the situation was never there = INVALID. In --kill mode only the compiler-thread COUNTER counts as a catch.
        if (!args.Contains("--nobg") && armSet.Contains("x64sw") && sw.Any(e => e.k == "X86_X64CHAIN") && !arenaGiven && genCount.TryGetValue("stock", out int nStock))
        {
            int n = Math.Min(nStock, 512);
            var extra = sw.Concat(NetParseEnv(NetFlush, "flush")).Append(("X86_JITSYNC", (string?)null)).Append(("X86_ARMFUZZ_BG", (string?)"1")).Append(("X86_ARMFUZZ_BGWAIT", "1")).Append(("X86_JITPRIONORMAL", "1")).Concat(kill).ToArray();
            AddRun(NetGens[0], "x64sw-bgflush", "x64", false, extra, n);
            legs.Add(new NetLeg { Id = "stock/x64sw-bgflush", Gen = "stock", Arm = "x64sw-bgflush", Programs = n, First = first });
        }

        // ---------------- the link leg(s) and the 16-bit floppies: other tools of this exe, one process (or one pair) each
        var procEnvAll = sw.Concat(kill).ToArray();
        (int rc, string o, double secs) Self(IEnumerable<string> a, IEnumerable<(string k, string? v)> env, int limitSec)
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = dir };
            foreach (var x in a) psi.ArgumentList.Add(x);
            foreach (string k in psi.Environment.Keys.Where(k => k.StartsWith("X86_", StringComparison.OrdinalIgnoreCase)).ToList()) psi.Environment.Remove(k);
            psi.Environment["X86_NONIC"] = "1";
            foreach (var (k, v) in env) if (v == null) psi.Environment.Remove(k); else psi.Environment[k] = v;
            var t = Stopwatch.StartNew(); using var p = Process.Start(psi)!;
            var eo = p.StandardError.ReadToEndAsync(); var so = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(limitSec * 1000)) { try { p.Kill(true); } catch { } p.WaitForExit(); return (-9, "(time limit of " + limitSec + " s: killed)", t.Elapsed.TotalSeconds); }
            p.WaitForExit();
            return (p.ExitCode, (so.Wait(20000) ? so.Result : "") + (eo.Wait(20000) ? eo.Result : ""), t.Elapsed.TotalSeconds);
        }
        if (!args.Contains("--nolink") && (only == null || only.Contains("link")) && armSet.Any(a => a != "il"))
        {
            // NET200: the link test (LinkGen 10) at 40 seeds (quick) / 100 (full), in the join's set-ups. Each set-up is one pair of processes (interpreter, x64).
            bool swLink = sw.Any(e => e.k == "X86_X64LINK"), swChain = sw.Any(e => e.k == "X86_X64CHAIN"), swArena = sw.Concat(kill).Any(e => e.k is "X86_X64ARENA" or "X86_X64FULL");
            int seeds = Math.Max(2, (int)((full ? 100 : 40) * scale));
            // (join W6: X86_X64ARENA=1024 under every set-up that does not name its own arena: 40 seeds of the 84 programs fill the default 64 MB, and from
            // there on every region is IL code: reports/PEFIX.md section 3)
            foreach (string a in armSet.Where(a => a != "il"))
            {
                var setups = new List<(string tag, (string k, string? v)[] more, bool fresh)> { ("hist", Array.Empty<(string, string?)>(), false) };
                if (full) setups.Add(("fresh", Array.Empty<(string, string?)>(), true));
                if (a == "x64sw" && swLink) setups.Add(("every", new[] { ("X86_X64LINK", (string?)"every") }, false));
                if (a == "x64sw" && swChain && !swArena) setups.Add(("flush", NetParseEnv(NetFlush, "flush"), false));
                if (a == "x64sw" && swLink) setups.Add(("chain1", new[] { ("X86_X64CHAIN", (string?)"1") }, false));   // (NET200: at quick too: with CHAIN=2 the cross-page JMP never reaches the core's edge, so X86_X64LINK=all's "fall" page guard runs only here: planted error fall-page)
                if (a == "x64sw" && swLink && full) setups.Add(("deny", new[] { ("X86_X64DENY", (string?)"flow-chain,flow-chain-dyn") }, false));
                setups.Add(("bg", new[] { ("X86_ARMFUZZ_BG", (string?)"1"), ("X86_ARMFUZZ_BGWAIT", "1"), ("X86_JITPRIONORMAL", "1") }, false));   // (join W6, REV-HUNT200: h-aba / h-aba16 with the BACKGROUND compiler: a compiler that reads guest RAM; planted errors X86_JITPUBMUT=shd, cost)
                // NETGAP: the same two programs with every region compiled while its code bytes in RAM and the CPU's live state hold OTHER values: what the "bg" set-up
                // sees when the host's timing is right, this one sees in every run (planted errors X86_JITPUBMUT=shd, cost)
                setups.Add(("poison", new[] { ("X86_ARMFUZZ_BG", (string?)"1"), ("X86_JITPUBPOISON", "3") }, false));
                // NETGAP: the page-end programs under the other two limit masks (X86_ACCFIXMASK; the default 12F is in "hist"): X86_JITEDGEMUT=3 shows under BF only, 4 under AF only
                if (a == "x64sw" || full) { setups.Add(("af", new[] { ("X86_ACCFIXMASK", (string?)"AF") }, false)); setups.Add(("bf", new[] { ("X86_ACCFIXMASK", (string?)"BF") }, false)); }
                // NETGAP: the fetch-page programs with many seeds: X86_X64ABAMUT=5 (the slow exits do not note the linear side) shows in 4% of rvpf-alias's seeds only
                if (a == "x64sw" && sw.Any(e => e.k == "X86_X64SEGLOAD")) setups.Add(("seg", new[] { ("X86_REVSHORT", (string?)"1") }, false));   // join W7: the segment-load programs with short batches
                if (a == "x64sw" && swChain) setups.Add(("alias", Array.Empty<(string, string?)>(), false));
                foreach (var (tag, more, fresh) in setups)
                {
                    string? onlyProgs = tag is "bg" or "poison" ? "h-aba,h-aba16" : tag is "af" or "bf" ? X86LinkCli.PageEndPrograms : tag == "alias" ? "rvpf-alias,pf-find,pf-aba" : tag == "seg" ? X86LinkCli.SegPrograms : null;
                    int nseeds = tag == "alias" ? Math.Max(1000, seeds * 10) : tag == "bg" ? Math.Max(200, seeds * 2) : seeds;   // (join W6: the bg leg runs two programs only: at 40 seeds on a loaded machine they were over before the background compiler had delivered its first region = INVALID, no native block ran)
                    var leg = new NetLeg { Id = $"link/{a}-{tag}", Gen = "link", Arm = a, Kind = "link", Fresh = fresh, Programs = nseeds };
                    legs.Add(leg);
                    tasks.Add((1, () =>
                    {
                        var la = new List<string> { "--x86link", "test", "--arm", "interp,x64", "--seeds", nseeds.ToString(), "--first", first.ToString(), "--stall", tag is "bg" or "poison" ? "120" : "30" }; if (fresh) la.Add("--fresh"); if (onlyProgs != null) { la.Add("--only"); la.Add(onlyProgs); }
                        var (rc, o, secs) = Self(la, new[] { ("X86_X64ARENA", (string?)"1024"), ("X86_JITEDGE", "1"), ("X86_X64ABAFIX", "1") }.Concat(a == "x64sw" ? sw : Array.Empty<(string, string?)>()).Concat(more).Concat(kill), full ? 3600 : 600);
                        var lines = o.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                        leg.Secs = secs; leg.Note = lines.LastOrDefault(l => l.StartsWith("x86link: ARMS")) ?? lines.LastOrDefault(l => l.StartsWith("x86link")) ?? lines.LastOrDefault() ?? "";
                        if (leg.Note.Length > 260) leg.Note = leg.Note[..260];
                        if (rc == 0) { leg.Equal = 1; return; }
                        // (a link line that is INVALID is a FAIL: a program that ran no native block, or the table resume that was not exercised, tested nothing)
                        string? inv = lines.FirstOrDefault(l => l.Contains("*** INVALID"));
                        var dm = System.Text.RegularExpressions.Regex.Match(o, @"(\d+) of (\d+) lines DIFFER");
                        leg.Fail = rc == X86Arms.RcInvalid || (inv != null && !dm.Success) ? "INVALID link test: " + (inv ?? "rc 65") : rc == 3 ? "an arm HUNG and was killed by the parent" : rc == -9 ? $"time limit: the whole leg was killed by the parent after {secs:F0} s" : dm.Success ? $"{dm.Groups[1].Value} of {dm.Groups[2].Value} lines differ" : $"rc {rc}";
                        if (leg.Fail.StartsWith("INVALID")) { leg.Invalid = true; if (leg.Fail.Length > 300) leg.Fail = leg.Fail[..300]; }
                        leg.Different = dm.Success ? int.Parse(dm.Groups[1].Value) : 1;
                        if (killMode && leg.Invalid) { leg.NotJudged = leg.Fail; leg.Fail = ""; leg.Different = 0; return; }   // NETGAP: an INVALID leg proves nothing about a planted error
                        if (killMode && !killAll) cts.Cancel();
                    }));
                }
            }
        }
        // NETGAP: lane MEM's directed tests (--x64memtest = tools/x64memtest: 135 programs, batch lengths by seed) as a leg. Nothing else in the net sees X86_M7CPGMUT 46 and
        // 47 (a write tag on a page that has just become a code page). In two halves, side by side.
        if (!args.Contains("--nomem") && (only == null || only.Contains("mem")))
            foreach (string a in armSet.Where(a => a != "il"))
                for (int part = 0; part < 2; part++)
                {
                    int pt = part; var leg = new NetLeg { Id = $"mem/{a}-{pt + 1}of2", Gen = "mem", Arm = a, Kind = "mem", Programs = 0 }; legs.Add(leg);
                    tasks.Add((1, () =>
                    {
                        var (rc, o, secs) = Self(new[] { "--x64memtest", $"seed={first - 1}", $"part={pt}/2" }, new[] { ("X86_BACKEND", (string?)"x64"), ("X86_X64COUNT", "1"), ("X86_JITSYNC", "1"), ("X86_JITHOT", "16") }.Concat(a == "x64sw" ? sw : Array.Empty<(string, string?)>()).Concat(kill), 600);
                        var lines = o.Split('\n').Select(x => x.Trim()).ToArray(); var bad = lines.Where(l => l.StartsWith("FAIL ")).ToList();
                        leg.Secs = secs; leg.Note = lines.LastOrDefault(l => l.StartsWith("x64 mem self-test: ") && l.Contains(" passed, ")) ?? "(no result line)"; if (leg.Note.Length > 120) leg.Note = leg.Note[..120];
                        if (rc == 0 && System.Text.RegularExpressions.Regex.IsMatch(leg.Note, @"^x64 mem self-test: ([1-9]\d*) of \1 passed, 0 FAILED")) { leg.Equal = 1; return; }
                        var real = bad.Where(l => !l.Contains("did not reach what it is for")).ToList(); leg.Different = Math.Max(1, real.Count);
                        leg.Fail = rc == -9 ? $"time limit: killed by the parent after {secs:F0} s" : real.Count > 0 ? $"{real.Count} directed tests failed, first: {(real[0].Length > 200 ? real[0][..200] : real[0])}" : bad.Count > 0 ? $"INVALID: {bad.Count} directed tests did not reach what they are for, first: {(bad[0].Length > 200 ? bad[0][..200] : bad[0])}" : $"rc {rc}: {string.Join(" | ", lines.Where(l => l.Length > 0).TakeLast(2).Select(l => l.Length > 200 ? l[..200] : l))}";
                        leg.Invalid = leg.Fail.StartsWith("INVALID") || rc == 90;
                        if (killMode && leg.Invalid) { leg.NotJudged = leg.Fail; leg.Fail = ""; leg.Different = 0; return; }
                        if (killMode && !killAll) cts.Cancel();
                    }));
                }
        // join W7: lane SEGLOAD's directed test (registers, record, TLB slots with all tags, page tables): the only catcher of X86_X64SEGLDMUT 2, 3, 6, 14-16, 19, 20, 44, 50
        if ((only == null || only.Contains("segld")) && armSet.Contains("x64sw") && sw.Any(e => e.k == "X86_X64SEGLOAD"))
        {
            var leg = new NetLeg { Id = "segld/x64sw", Gen = "segld", Arm = "x64sw", Kind = "mem", Programs = 0 }; legs.Add(leg);
            tasks.Add((1, () =>
            {
                var (rc, o, secs) = Self(new[] { "--x86link", "segldtest", full ? "5000000" : "1000000", first.ToString() }, sw.Concat(kill), 600);
                var lines = o.Split('\n').Select(x => x.Trim()).ToArray(); leg.Secs = secs; leg.Note = lines.LastOrDefault(l => l.StartsWith("x86link: VERDICT")) ?? "(no result line)";
                if (rc == 0 && leg.Note.Contains("VERDICT PASS")) { leg.Equal = 1; return; }
                leg.Different = 1; string why = lines.FirstOrDefault(l => l.StartsWith("x64 segload self-test: ")) ?? lines.LastOrDefault(l => l.Length > 0) ?? ""; if (why.Length > 200) why = why[..200];
                leg.Fail = rc == -9 ? $"time limit: killed by the parent after {secs:F0} s" : (rc == 90 ? "INVALID: " : $"rc {rc}: ") + why; leg.Invalid = rc == 90;
                if (killMode && leg.Invalid) { leg.NotJudged = leg.Fail; leg.Fail = ""; leg.Different = 0; return; }
                if (killMode && !killAll) cts.Cancel();
            }));
        }
        string? pc16 = Arg(args, "--pc16");
        if (pc16 == null) for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && pc16 == null; d = d.Parent) { if (File.Exists(Path.Combine(d.FullName, "pc16", "d16.bin"))) pc16 = Path.Combine(d.FullName, "pc16"); else if (File.Exists(Path.Combine(d.FullName, "UAT", "pc16", "d16.bin"))) pc16 = Path.Combine(d.FullName, "UAT", "pc16"); }
        var pcState = new ConcurrentDictionary<string, string>();
        var pcRuns = new List<(string img, string arm, (string k, string? v)[] env)>();
        if (!args.Contains("--nopc16") && (only == null || only.Contains("pc16")))
        {
            foreach (var (img, baseEnv, gold) in new[] { ("d16", Array.Empty<(string, string?)>(), "EA29225D6039FA16"), ("d16pte", new[] { ("X86_PTEDCACHE", (string?)"1") }, "148AC442CB42270A"),
                ("d16wj", Array.Empty<(string, string?)>(), "FDC9C653F2A5D804") })   // (d16wj, REV-NET200 issue 4: a folded CMP + JZ that wraps past FFFF, segment base 20080h; written by tools/x64sprint/net200/mk16w.py)
            {
                var arms = new List<(string arm, (string k, string? v)[] env)> { ("interp", new[] { ("X86_NOJIT", (string?)"1") }) };
                (string, string?)[] J(string be, params (string, string?)[] more) => new[] { ("X86_BACKEND", (string?)be), ("X86_JITSYNC", "1"), ("X86_JITHOT", "2") }.Concat(more).ToArray();
                if (armSet.Contains("il")) arms.Add(("il", J("il").Concat(kill).ToArray()));
                if (armSet.Contains("x64")) { arms.Add(("x64", J("x64").Concat(kill).ToArray())); arms.Add(("x64-c16", J("x64", ("X86_X64C16", "1")).Concat(kill).ToArray())); }
                if (armSet.Contains("x64sw")) { arms.Add(("x64sw", J("x64").Concat(sw).Concat(kill).ToArray())); arms.Add(("x64sw-c16", J("x64", ("X86_X64C16", "1")).Concat(sw).Concat(kill).ToArray())); }
                foreach (var (arm, env) in arms)
                {
                    if (!full && (img is "d16pte" or "d16wj") && (arm is "il" or "x64" or "x64sw")) continue;   // (quick: 16-bit code on the IL back end costs 30 s a run; d16 has it)
                    var leg = new NetLeg { Id = $"pc16/{img}-{arm}", Gen = "pc16", Arm = arm, Kind = "pc16", Programs = 1 };
                    legs.Add(leg);
                    if (pc16 == null) { leg.Skip = "no pc16 images (UAT/pc16/d16.bin; --pc16 DIR)"; continue; }
                    tasks.Add((0, () =>
                    {
                        string tag = $"{img}_{arm}", disk = Path.Combine(dir, tag + ".img"), st = Path.Combine(dir, tag + ".bin");
                        var b = File.ReadAllBytes(Path.Combine(pc16, img + ".bin")); var padded = new byte[Math.Max(1474560, b.Length)]; b.CopyTo(padded, 0); File.WriteAllBytes(disk, padded);
                        var (rc, o, secs) = Self(new[] { "--x86boot", "--floppy", disk, "--frames", "900", "--savestate", st }, baseEnv.Concat(env).Append(("X86_BACKENDSTAT", "1")), 300);   // (NET200: 300 s, was 900: the slowest of these legs takes 60 s on a busy 4-core PC, and a planted error that hangs the floppy must give its verdict inside the kill table's own limit)
                        leg.Secs = secs;
                        string sha = File.Exists(st) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(st)))[..16] : "(no state)";
                        try { File.Delete(disk); File.Delete(st); } catch { }
                        pcState[tag] = sha; leg.Note = "state " + sha;
                        if (rc == -9) { leg.Fail = $"time limit of 300 s: killed by the parent"; leg.Killed = 1; }
                        else if (rc != 0) leg.Fail = $"rc {rc}";
                        else if (sha != gold) leg.Fail = $"end state {sha}, recorded {gold}";
                        if (leg.Fail.Length > 0) { leg.Different = 1; if (killMode && !killAll) cts.Cancel(); } else leg.Equal = 1;
                    }));
                }
            }
        }

        // ---------------- run: one worker per core; the fuzz shards in seed order (the planted-error mode stops at the first shard that differs)
        var doneShards = new ConcurrentDictionary<string, int>(); string? killHit = null;
        void CheckKill()
        {   // (called after every task in the planted-error mode: any seed that both the leg and the interpreter have, and that differs)
            foreach (var leg in legs.Where(l => l.Kind == "fuzz"))
            {
                if (!runs.TryGetValue(leg.Gen + "|" + leg.Arm, out var ra) || !runs.TryGetValue(leg.Gen + "|" + leg.Ref, out var rb)) continue;
                KeyValuePair<int, string>[] la; lock (ra) la = ra.Lines.ToArray();
                string err; lock (ra) err = ra.Inval.Length > 0 ? "" : ra.Err;   // (NETGAP: a child whose run is INVALID for its arm is not a catch; a program that differs still is)
                if (leg.Arm == NetBgArm) { if (err.Contains(NetBgCounter)) { killHit ??= $"{leg.Id}: {NetBgCounter}"; cts.Cancel(); return; } continue; }   // (REV-NET200 issue 1)
                lock (rb) foreach (var kv in la) if (rb.Lines.TryGetValue(kv.Key, out var lb) && lb != kv.Value && !IsCap(lb)) { killHit ??= $"{leg.Id} seed {kv.Key}{(IsCap(kv.Value) ? (ra.Killed.Contains(kv.Key) ? " (the arm never came back: its child was killed by the parent)" : " (the arm hit the time cap alone)") : "")}"; cts.Cancel(); return; }
                if (err.Length > 0) { killHit ??= $"{leg.Id}: a child failed: {err.Trim()}"; cts.Cancel(); return; }
            }
        }
        var ordered = tasks.OrderBy(t => t.order).ToList();
        try
        {
            Parallel.ForEach(ordered, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, jobs), CancellationToken = cts.Token }, t => { if (cts.IsCancellationRequested) return; t.run(); if (killMode && !killAll) CheckKill(); });
        }
        catch (OperationCanceledException) { }

        if (refCache != null) Say($"x86net: interpreter reference: {cacheHits} shards read from --refcache {refCache} (written by this exe: {exeInfo.Name} {exeInfo.Length} bytes, {exeInfo.LastWriteTimeUtc:u})");
        // ---------------- compare and judge
        long totalPrograms = 0, totalDiff = 0, totalMissing = 0, totalCapped = 0, totalCapAlone = 0, totalKilled = 0; int invalid = 0;
        foreach (var leg in legs.Where(l => l.Kind == "fuzz"))
        {
            var ra = runs[leg.Gen + "|" + leg.Arm]; var rb = runs[leg.Gen + "|" + leg.Ref]; string arm = leg.Arm.StartsWith("il") ? "il" : "x64";
            leg.Killed = ra.Killed.Count;
            for (int s = leg.First; s < leg.First + leg.Programs; s++)
            {
                bool ha = ra.Lines.TryGetValue(s, out var la), hb = rb.Lines.TryGetValue(s, out var lb);
                if (IsCap(lb)) { leg.Capped++; continue; }   // (the interpreter itself hit the cap: nothing to compare with)
                // (fix pass, review T1: the arm hit the time cap and the interpreter FINISHED the same program = the arm hangs or crawls where the
                //  reference does not. That is a difference, in the verdict as in the planted-error mode; it is never "just capped".)
                if (IsCap(la)) { leg.Capped++; if (hb) { leg.CapAlone++; leg.CapSeeds.Add(s); } continue; }
                if (!ha || !hb) { leg.Missing++; continue; }
                if (la == lb) leg.Equal++; else { leg.Different++; leg.BadSeeds.Add(s); }
            }
            if (cts.IsCancellationRequested) { leg.Missing = 0; }   // (a stopped run: what was not run is not "missing")
            if (killMode && ra.Inval.Length > 0) leg.NotJudged = "INVALID: " + ra.Inval.Trim();
            string? invalidWhy = null; string note = ra.Stats.Count > 0 ? ArmNote(arm, ra, out invalidWhy) : "(no counters)";
            // NET200: the bgflush leg compiles in the BACKGROUND, so whether a region is ready while its program still runs is the host's timing: on a busy
            // PC none may ever be entered. That leg's own test (no flush on a compiler thread, results equal whenever code arrives) needs the COMPILES, not
            // the entries: "compiled but never entered" is said in the leg's line and is not a failure there. No region compiled at all still is.
            if (leg.Arm == "x64sw-bgflush" && invalidWhy != null && invalidWhy.StartsWith("x64 regions were compiled but none was ever entered")) { note += "  NOTE (background compiler): " + invalidWhy + ": not a failure of this leg"; invalidWhy = null; }
            var ends = new Dictionary<string, long>();
            foreach (var l in ra.Stats) { var tk = l.Split(' '); int i = Array.IndexOf(tk, "ends"); if (i >= 0 && i + 1 < tk.Length) foreach (var e in tk[i + 1].Split(',')) { var kv = e.Split(':'); if (kv.Length == 2) ends[kv[0]] = ends.GetValueOrDefault(kv[0]) + long.Parse(kv[1]); } }
            long endsAll = Math.Max(1, ends.Values.Sum());
            long late = ends.Where(e => e.Key.EndsWith("@last")).Sum(e => e.Value);
            leg.Ends = $"ran to the end {100.0 * (ends.GetValueOrDefault("done") + late) / endsAll:F0}% (main's HLT {100.0 * ends.GetValueOrDefault("done") / endsAll:F0}%, stopped in the last round {100.0 * late / endsAll:F0}%)" + string.Concat(ends.Where(e => e.Key != "done" && !e.Key.EndsWith("@last")).OrderByDescending(e => e.Value).Take(3).Select(e => $" {e.Key} {100.0 * e.Value / endsAll:F0}%"));
            leg.Secs = ra.Stats.Sum(l => { var tk = l.Split(' '); int i = Array.IndexOf(tk, "secs"); return i >= 0 ? double.Parse(tk[i + 1], System.Globalization.CultureInfo.InvariantCulture) : 0; });
            leg.Note = note;
            if (!cts.IsCancellationRequested)
            {
                // NETGAP: the bgflush leg's own proof that its situation was there (not in the planted-error mode: error 6 is the code that does not count it)
                if (leg.Arm == NetBgArm && !killMode) { note = leg.Note = $"flushes a compiler thread saw due and left to the CPU's thread: {ra.FlushLeft}; " + note; if (ra.FlushLeft == 0 && invalidWhy == null) invalidWhy = "no compiler thread ever saw a flush due (the arena never filled): the leg did not test what it is for"; }
                if (leg.Different > 0) leg.Fail = $"{leg.Different} different (seeds {string.Join(",", leg.BadSeeds.Take(8))}{(leg.BadSeeds.Count > 8 ? ",..." : "")})";
                else if (leg.CapAlone > 0) leg.Fail = $"{leg.CapAlone} programs hit the time cap on the arm ALONE, the interpreter finished them (seeds {string.Join(",", leg.CapSeeds.Take(8))}{(leg.CapSeeds.Count > 8 ? ",..." : "")}){(leg.Killed > 0 ? $"; {leg.Killed} of them never came back: the child was KILLED BY THE PARENT (seeds {string.Join(",", ra.Killed.Take(8))})" : "")}";
                else if (leg.Missing > 0) leg.Fail = $"{leg.Missing} programs without a result";
                else if (killMode && leg.NotJudged.Length > 0) { }
                else if (ra.Err.Length + rb.Err.Length > 0) leg.Fail = "a child failed: " + (ra.Err + rb.Err).Trim();
                else if (invalidWhy != null && arm == "x64") { if (killMode) leg.NotJudged = "INVALID as an x64 run: " + invalidWhy; else { leg.Fail = "INVALID as an x64 run: " + invalidWhy; invalid++; } }   // (NETGAP: --kill: not judged, never a catch)
                else if (leg.Capped * 100 > leg.Programs) leg.Fail = $"{leg.Capped} of {leg.Programs} programs hit the time cap (over 1%)";
            }
            if (killMode && leg.Arm == NetBgArm)
            {   // REV-NET200 issue 1: on this leg a program that differs is no proof of the planted error (its result depends on the host's timing): only the counter line is
                bool counter = ra.Err.Contains(NetBgCounter);
                if (!counter && leg.Fail.Length > 0) Say($"x86net:   NOTE {leg.Id}: NOT counted as a catch (only the compiler-thread counter is): {leg.Fail}");
                leg.Different = leg.CapAlone = leg.Killed = 0; leg.Fail = counter ? NetBgCounter : "";
            }
            totalPrograms += leg.Equal + leg.Different; totalDiff += leg.Different; totalMissing += leg.Missing; totalCapped += leg.Capped; totalCapAlone += leg.CapAlone; totalKilled += leg.Killed;
        }
        foreach (var leg in legs.Where(l => l.Kind != "fuzz")) { totalDiff += leg.Fail.Length > 0 ? 1 : 0; if (leg.Invalid) invalid++; if (leg.Fail.Contains("killed by the parent")) totalKilled++; }

        if (killMode)
        {
            var notJudged = legs.Where(l => l.NotJudged.Length > 0).ToList();   // NETGAP
            foreach (var l in notJudged) Say($"x86net:   NOT JUDGED {l.Id}: {(l.NotJudged.Length > 260 ? l.NotJudged[..260] : l.NotJudged)}");
            string njText = notJudged.Count == 0 ? "" : $"; {notJudged.Count} legs NOT JUDGED (INVALID runs, no evidence either way): {string.Join(" ", notJudged.Select(l => l.Id))}";
            if (killHit == null) { var f = legs.FirstOrDefault(l => l.Kind != "fuzz" && l.Fail.Length > 0); if (f != null) killHit = $"{f.Id}: {f.Fail}"; }
            if (killHit == null) { var f = legs.FirstOrDefault(l => l.Kind == "fuzz" && (l.Different > 0)); if (f != null) killHit = $"{f.Id} seed {f.BadSeeds.FirstOrDefault()}"; }
            if (killHit == null) { var f = legs.FirstOrDefault(l => l.Kind == "fuzz" && l.CapAlone > 0); if (f != null) killHit = $"{f.Id} seed {f.CapSeeds[0]} ({(f.Killed > 0 ? "the arm never came back: its child was killed by the parent" : "the arm hit the time cap alone")})"; }
            if (killAll)
            {   // the count: how many programs, on how many legs, show the planted error (a catch by ONE seed on ONE leg is a lucky catch)
                var cf = legs.Where(l => l.Kind == "fuzz" && l.Different + l.CapAlone > 0).ToList(); var co = legs.Where(l => l.Kind != "fuzz" && l.Fail.Length > 0).ToList();
                var ce = legs.Where(l => l.Kind == "fuzz" && l.Different + l.CapAlone == 0 && l.Fail.Length > 0).ToList();   // (a crashed child, a leg that is not an x64 run: a catch, but not a compare)
                long progs = cf.Sum(l => (long)l.Different), caps = cf.Sum(l => (long)l.CapAlone); int nf = legs.Count(l => l.Kind == "fuzz");
                string how = progs + caps + co.Count + ce.Count == 0 ? "SURVIVED" : progs > 0 ? "CAUGHT" : co.Count > 0 ? "CAUGHT-OTHER" : caps > 0 ? "CAUGHT-CAP" : "CAUGHT-CRASH";
                long kills = cf.Sum(l => (long)l.Killed);
                Say($"x86net: KILLALL {killText}: {how} at level {level}: {progs} programs differ and {caps} hit the cap on the arm alone, on {cf.Count} of {nf} fuzz legs [{string.Join(" ", cf.OrderByDescending(l => l.Different + l.CapAlone).Select(l => $"{l.Id}:{l.Different + l.CapAlone}"))}]; {kills} of the capped were children killed by the parent; other legs failing {co.Count} [{string.Join(" ", co.Select(l => l.Id + (l.Kind == "link" ? ":" + l.Different : "")))}]; fuzz legs failing without a compare {ce.Count} [{string.Join(" ", ce.Select(l => l.Id + ": " + (l.Fail.Length > 60 ? l.Fail[..60] : l.Fail)))}]; {totalPrograms} programs compared{njText}; {swAll.Elapsed.TotalSeconds:F0} s");
                try { Directory.Delete(dir, true); } catch { }
                if (Arg(args, "--out") is string kap) File.WriteAllText(kap, report.ToString());
                return how == "SURVIVED" ? (notJudged.Count > 0 ? 2 : 1) : 0;
            }
            foreach (var leg in legs.Where(l => l.Skip.Length > 0)) Say($"x86net:   SKIP {leg.Id,-22} {leg.Skip}");
            Say(killHit != null
                ? $"x86net: KILL {killText}: CAUGHT at level {level} by {killHit}; {swAll.Elapsed.TotalSeconds:F0} s"
                : $"x86net: KILL {killText}: {(notJudged.Count > 0 ? "NOT CAUGHT, NOT FULLY JUDGED" : "SURVIVED")} level {level} ({totalPrograms} programs equal on {legs.Count(l => l.Kind == "fuzz")} fuzz legs, {legs.Count(l => l.Kind != "fuzz" && l.Ok)} other legs equal, {legs.Count(l => l.Skip.Length > 0)} skipped{njText}); {swAll.Elapsed.TotalSeconds:F0} s");
            try { Directory.Delete(dir, true); } catch { }
            if (Arg(args, "--out") is string kop) File.WriteAllText(kop, report.ToString());
            return killHit != null ? 0 : notJudged.Count > 0 ? 2 : 1;   // (NETGAP: 2 = nothing caught it, but some legs gave no evidence: run it again)
        }

        foreach (var leg in legs)
        {
            string st = leg.Skip.Length > 0 ? "SKIP" : leg.Fail.Length > 0 ? "FAIL" : "pass";
            if (leg.Kind == "fuzz") Say($"x86net:   {st} {leg.Id,-22} {leg.Equal,5} of {leg.Programs,5} equal, {leg.Different} different, {leg.Missing} missing, {leg.Capped} capped ({leg.CapAlone} arm alone); {leg.Secs,5:F0} s; ends: {leg.Ends}; {leg.Note}{(leg.Fail.Length > 0 ? "  *** " + leg.Fail + " ***" : "")}");
            else Say($"x86net:   {st} {leg.Id,-22} {leg.Secs,5:F0} s; {leg.Note}{(leg.Skip.Length > 0 ? "  (" + leg.Skip + ")" : "")}{(leg.Fail.Length > 0 ? "  *** " + leg.Fail + " ***" : "")}");
        }
        foreach (var leg in legs.Where(l => l.Kind == "fuzz" && l.Different > 0).Take(6))
        {
            var g = NetGens.First(x => x.Name == leg.Gen); string armName = leg.Arm.StartsWith("il") ? "il" : "x64";
            Say($"x86net:   replay {leg.Id}: {string.Join(" ", g.Env.Select(e => e.k + "=" + e.v))} --x86armfuzz --arm {armName},interp{(leg.Fresh ? " --freshA" : "")}{(leg.Arm == NetBgArm ? $" --envA \"{swText};{NetFlush};X86_ARMFUZZ_BG=1\"" : leg.Arm.StartsWith("x64sw") ? $" --envA \"{swText}\"" : "")} --first {(g.Pin != 0 ? g.Pin + (leg.BadSeeds[0] - g.Pin) / 1000 * 1000 : first + (leg.BadSeeds[0] - first) / 256 * 256)} --seeds {(g.Pin != 0 ? 1000 : 256)} --shard {(g.Pin != 0 ? 1000 : 256)} --jobs 2{(leg.Ref != "interp" ? "  (both arms with " + string.Join(";", g.IlEnv!.Select(e => e.k + "=" + e.v)) + ")" : "")}{(leg.Arm == NetBgArm ? "  (with X86_JITSYNC NOT set in the environment; the result depends on the host's timing: repeat it)" : "")}");
        }
        Say($"x86net:   the interpreter's own runs: {runs.Where(kv => kv.Key.EndsWith("|interp") || kv.Key.EndsWith("|interp-il")).Sum(kv => kv.Value.Stats.Sum(l => { var tk = l.Split(' '); int i = Array.IndexOf(tk, "secs"); return i >= 0 ? double.Parse(tk[i + 1], System.Globalization.CultureInfo.InvariantCulture) : 0; })):F0} s in all (each generator once; every leg is compared with it)");
        if (legs.Any(l => l.Ref != "interp")) Say("x86net:   NOTE " + NetIlSkipWhy);
        int nFail = legs.Count(l => l.Fail.Length > 0), nSkip = legs.Count(l => l.Skip.Length > 0), nPass = legs.Count - nFail - nSkip;
        bool pass = nFail == 0;
        Say($"x86net: VERDICT {(pass ? "PASS" : "FAIL")} level {level}{(sw.Length > 0 ? " sw [" + swText + "]" : "")}: legs {nPass} pass, {nFail} FAIL, {nSkip} skipped; {totalPrograms} programs compared, {totalDiff} different, {totalMissing} missing, {totalCapped} capped ({totalCapAlone} on the arm alone = FAIL), {totalKilled} overdue children or legs killed by the parent (= FAIL, never a skip), {invalid} invalid x64 legs; {swAll.Elapsed.TotalSeconds:F0} s{(nFail > 0 ? "; failed: " + string.Join(", ", legs.Where(l => l.Fail.Length > 0).Take(12).Select(l => l.Id)) : "")}{(nSkip > 0 ? "; skipped: " + string.Join(", ", legs.Where(l => l.Skip.Length > 0).Select(l => l.Id).Take(6)) : "")}");
        try { Directory.Delete(dir, true); } catch { }
        if (Arg(args, "--out") is string op) File.WriteAllText(op, report.ToString());
        return pass ? 0 : 1;
    }
}
