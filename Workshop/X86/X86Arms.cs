using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>
/// Arm selection for the differential tools (x64 megasprint lane L9): <c>--arm X</c> runs a tool on one arm, <c>--arm A,B</c> runs it on both
/// (each in its own child process, since the backend is a process-wide choice) and compares what they wrote, line by line.
/// Arms: <c>interp</c> (X86_NOJIT + <see cref="I386.InterpretOnly"/>), <c>il</c> (the IL block compiler, X86_BACKEND=il), <c>x64</c>
/// (X86_BACKEND=x64). An arm the build cannot run is REFUSED with exit code 64 and a loud message: never a silent fallback.
/// </summary>
internal static class X86Arms
{
    public const int RcRefused = 64;
    /// <summary>The arms compared equal (or the one arm passed) but an arm did not run what its name says (an x64 arm with no native code: every
    /// region fell back to il, or the seam-test stub): the result is NOT a result for that arm. A real difference still returns 1.</summary>
    public const int RcInvalid = 65;
    public const string InvalidTag = "#!INVALID ";

    /// <summary>The note lines of one arm for an --armout file ('#': printed by <see cref="Compare"/>, not compared) or for the console: what ran
    /// compiled, natively, on il after a fallback, and (InvalidTag) why the run does not count as that arm. since: the process counters before the run;
    /// run: instructions run in x64 / il regions (I386.ArmRunInstrs of the CPUs, -1 = not counted); cycles: all instructions.</summary>
    public static List<string> Notes(string arm, I386.ArmBackendCounts since, long runX64, long runIl, long cycles, out string? invalid)
    {
        var l = new List<string> { "# " + I386.ArmBackendNote(arm, I386.ArmBackendNow() - since, runX64, runIl, cycles, out invalid) };
        if (invalid != null) l.Add($"{InvalidTag}arm {arm}: {invalid}");
        return l;
    }

    /// <summary>Print an arm's notes; returns <see cref="RcInvalid"/> when the arm is invalid and rc was 0, else rc.</summary>
    public static int SayNotes(string tool, string arm, List<string> notes, int rc, Action<string>? say = null)
    {
        say ??= Console.WriteLine; bool bad = false;
        foreach (var n in notes)
        {
            if (n.StartsWith(InvalidTag)) { bad = true; say($"{tool}: *** INVALID as an {arm} result: {n[InvalidTag.Length..]} *** (exit {(rc == 0 ? RcInvalid : rc)})"); }
            else say($"{tool}: {n[1..].Trim()}");
        }
        return bad && rc == 0 ? RcInvalid : rc;
    }

    /// <summary>A tool run without --arm on its compiled default: the arm X86_BACKEND really gives ("il" / "x64"), or null after a loud refusal
    /// (X86_BACKEND names a backend this process cannot run: the caller returns <see cref="RcRefused"/>; an il run is never reported as x64).</summary>
    public static string? EnvArm(string tool)
    {
        if (I386.ArmFromEnv(out string arm, out string why)) return arm;
        Refuse(tool, why + " (no --arm was given: the arm comes from X86_BACKEND)");
        return null;
    }
    private static readonly string[] Names = { "interp", "il", "x64" };

    /// <summary>The JIT switches a child must not inherit by accident (the parent sets what the arm needs).</summary>
    private static readonly string[] Scrub = { "X86_NOJIT", "X86_BACKEND", "X86_JITSYNC", "X86_JITHOT", "X86_JITSTAT", "X86_JITDELAY" };

    public static string? Arg(string[] a, string k) { int i = Array.FindIndex(a, x => x.Equals(k, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

    /// <summary>"il" / "interp,il" / "x64,interp" ... (null: the tool's default). Unknown names are refused here.</summary>
    public static string[] Parse(string[] args, string dflt)
    {
        var arms = (Arg(args, "--arm") ?? Arg(args, "--arms") ?? dflt).ToLowerInvariant().Split(new[] { ',', '|', ':' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var a in arms) if (Array.IndexOf(Names, a) < 0)   // (not I386.ArmNames: nothing here may touch I386 before Apply has set the arm's switches) throw new ArgumentException($"--arm {a}: not one of interp | il | x64");
        if (arms.Length is < 1 or > 2) throw new ArgumentException("--arm takes one arm or two (A,B)");
        return arms;
    }

    /// <summary>The environment of a process that runs <paramref name="arm"/>. hot &gt; 0: compile after that many visits, synchronously (a test must
    /// see compiled code at once and the same on every run); stat: X86_JITSTAT, so compiled instructions are counted.</summary>
    public static List<(string k, string? v)> Env(string arm, int hot, bool stat)
    {
        var e = Scrub.Select(k => (k, (string?)null)).ToList();
        void Set(string k, string v) { e.RemoveAll(x => x.k == k); e.Add((k, v)); }
        if (arm == "interp") Set("X86_NOJIT", "1");
        else
        {
            Set("X86_BACKEND", arm);
            if (hot > 0) { Set("X86_JITHOT", hot.ToString()); if (Environment.GetEnvironmentVariable("X86_ARMFUZZ_BG") != "1") Set("X86_JITSYNC", "1"); }   // (NET200: X86_ARMFUZZ_BG=1 in a child's environment = the BACKGROUND compiler: X86_JITSYNC stays unset; only the net's bgflush leg sets it)
            if (stat) Set("X86_JITSTAT", "1");
        }
        return e;
    }

    /// <summary>Make THIS process run the arm: must be called before anything touches <see cref="I386"/> (its switches are read once).
    /// Returns 0, or 64 after printing why the arm is refused.</summary>
    public static int Apply(string tool, string arm, int hot, bool stat)
    {
        foreach (var (k, v) in Env(arm, hot, stat)) Environment.SetEnvironmentVariable(k, v);
        if (I386.ArmAvailable(arm, out string why)) return 0;
        return Refuse(tool, why);
    }

    public static int Refuse(string tool, string why)
    {
        string l = $"{tool}: *** {why} *** (exit {RcRefused}; refusals counted {I386.ArmRefusals})";
        Console.Error.WriteLine(l); Console.WriteLine(l);
        return RcRefused;
    }

    /// <summary>Per-CPU half of <see cref="Apply"/> (an interp arm must also never compile on a model that could).</summary>
    public static void Bind(I386 cpu, string arm)
    {
        if (!cpu.SetArm(arm, out string why)) throw new InvalidOperationException(why);
    }

    public sealed record ChildResult(string Arm, int Rc, string Out, double Seconds);

    /// <summary>Run this exe again with <paramref name="args"/> under the arm's environment (plus <paramref name="extra"/>).</summary>
    /// <summary>NET200: exit code given to a child that the PARENT stopped because its result file did not grow for the stall time (a child that
    /// loops in native code cannot stop itself: its own watchdog thread never gets to run its exit).</summary>
    public const int RcParentKill = 68, RcParentLate = 69;

    /// <summary>Run this exe again with <paramref name="args"/> under the arm's environment (plus <paramref name="extra"/>).
    /// NET200: with <paramref name="watchFile"/> and <paramref name="stallSec"/> the parent watches the child's result file; when it has not grown for
    /// stallSec seconds the child (and its own children) is killed and the result's Rc is <see cref="RcParentKill"/>.</summary>
    public static ChildResult RunChild(string arm, IEnumerable<string> args, int hot, bool stat, IEnumerable<(string k, string? v)>? extra = null, int timeoutSec = 0, string? watchFile = null, int stallSec = 0)
    {
        if (watchFile != null && stallSec > 0)
        {
            var psiW = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psiW.ArgumentList.Add(a);
            foreach (var (k, v) in Env(arm, hot, stat).Concat(extra ?? Array.Empty<(string, string?)>()))
                if (v == null) psiW.Environment.Remove(k); else psiW.Environment[k] = v;
            var swW = Stopwatch.StartNew();
            using var pw = Process.Start(psiW)!;
            var errW = pw.StandardError.ReadToEndAsync(); var outW = pw.StandardOutput.ReadToEndAsync();
            long len = -1; var since = Stopwatch.StartNew(); bool killed = false, late = false;
            while (!pw.WaitForExit(250))
            {
                // (NET200: the child's whole time limit: a child that still writes lines, but crawls, is stopped too)
                if (timeoutSec > 0 && swW.Elapsed.TotalSeconds > timeoutSec) { killed = late = true; try { pw.Kill(true); } catch { } pw.WaitForExit(10000); break; }
                long now = -1; try { var fi = new FileInfo(watchFile); if (fi.Exists) now = fi.Length; } catch { }
                if (now != len) { len = now; since.Restart(); continue; }
                if (since.Elapsed.TotalSeconds < stallSec) continue;
                killed = true; try { pw.Kill(true); } catch { }
                pw.WaitForExit(10000); break;
            }
            if (!killed) pw.WaitForExit();
            string oW = (outW.Wait(20000) ? outW.Result : "") + (errW.Wait(20000) ? errW.Result : "");
            if (late) return new ChildResult(arm, RcParentLate, oW + $"\n(still running after its whole time limit of {timeoutSec} s: killed by the parent)\n", swW.Elapsed.TotalSeconds);
            return killed ? new ChildResult(arm, RcParentKill, oW + $"\n(no result line for {stallSec} s: killed by the parent)\n", swW.Elapsed.TotalSeconds) : new ChildResult(arm, pw.ExitCode, oW, swW.Elapsed.TotalSeconds);
        }
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in Env(arm, hot, stat).Concat(extra ?? Array.Empty<(string, string?)>()))
            if (v == null) psi.Environment.Remove(k); else psi.Environment[k] = v;
        var sw = Stopwatch.StartNew();
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        string o = p.StandardOutput.ReadToEnd();
        if (timeoutSec > 0 && !p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(true); } catch { } return new ChildResult(arm, -9, o + "\n(timeout)\n" + err.Result, sw.Elapsed.TotalSeconds); }
        p.WaitForExit();
        return new ChildResult(arm, p.ExitCode, o + err.Result, sw.Elapsed.TotalSeconds);
    }

    /// <summary>The pair mode of a one-arm tool: run it once per arm (children, side by side), each writing its comparable lines to --armout, then
    /// compare the two files line by line. Returns 0 = identical, 1 = different, 64 = an arm was refused, 2 = a child failed to write.</summary>
    public static int Pair(string tool, string[] args, string[] arms, int hot, bool stat, bool keyed = false)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"x86arms_{Environment.ProcessId}_{DateTime.UtcNow.Ticks & 0xffffff:x}");
        Directory.CreateDirectory(dir);
        try
        {
            var pass = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--arm", StringComparison.OrdinalIgnoreCase) || args[i].Equals("--arms", StringComparison.OrdinalIgnoreCase) || args[i].Equals("--out", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
                pass.Add(args[i]);
            }
            var files = arms.Select((a, i) => Path.Combine(dir, $"{i}_{a}.txt")).ToArray();
            var res = new ChildResult[2];
            // NET200: --stall SEC: an arm whose result file does not grow for SEC seconds is killed by this parent and the comparison FAILS (exit 3),
            // naming the last line the arm wrote. (The tool's child must flush every result line.)
            int stall = int.TryParse(Arg(args, "--stall"), out int stl) ? stl : 0;
            { int si = pass.FindIndex(x => x.Equals("--stall", StringComparison.OrdinalIgnoreCase)); if (si >= 0) pass.RemoveRange(si, Math.Min(2, pass.Count - si)); }
            Parallel.For(0, 2, i => res[i] = RunChild(arms[i], pass.Concat(new[] { "--arm", arms[i], "--armout", files[i] }), hot, stat, null, 0, stall > 0 ? files[i] : null, stall));
            for (int i = 0; i < 2; i++)
            {
                Console.WriteLine($"{tool}: arm {arms[i]} rc {res[i].Rc}, {res[i].Seconds:F1} s");
                if (res[i].Rc == RcParentKill)
                {
                    string[] got = File.Exists(files[i]) ? File.ReadAllLines(files[i]) : Array.Empty<string>();
                    Console.WriteLine($"{tool}: ARMS {arms[0]} vs {arms[1]}: HUNG: arm {arms[i]} wrote no result line for {stall} s and was killed by the parent after {got.Count(x => !x.StartsWith('#'))} lines (last: {(got.LastOrDefault(x => !x.StartsWith('#')) is string ll ? (ll.Length > 60 ? ll[..60] : ll) : "none")}). This is a FAILED comparison, not a skipped one (exit 3)");
                    return 3;
                }
                foreach (var l in res[i].Out.Split('\n').Select(x => x.TrimEnd()).Where(x => x.Length > 0).TakeLast(6)) Console.WriteLine($"  [{arms[i]}] {l}");
                if (res[i].Rc == RcRefused) { Console.WriteLine($"{tool}: ARMS {arms[0]} vs {arms[1]}: REFUSED (arm {arms[i]} cannot run in this build); nothing was compared"); return RcRefused; }
                if (!File.Exists(files[i])) { Console.WriteLine($"{tool}: arm {arms[i]} wrote no result file (rc {res[i].Rc})"); return 2; }
            }
            int rc = Compare(tool, arms, File.ReadAllLines(files[0]), File.ReadAllLines(files[1]), keyed);
            if (Arg(args, "--out") is string op) { File.WriteAllLines(op + "." + arms[0], File.ReadAllLines(files[0])); File.WriteAllLines(op + "." + arms[1], File.ReadAllLines(files[1])); }
            return rc;
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>Lines starting with '#' are the arm's own notes (coverage, fallback counts): printed, not compared.
    /// keyed: the lines are a SET of results (one arm having an extra line must not shift every later one): lines only one arm has are listed.</summary>
    public static int Compare(string tool, string[] arms, string[] a, string[] b, bool keyed = false)
    {
        var inval = new List<string>();
        foreach (var (arm, ls) in new[] { (arms[0], a), (arms[1], b) }) foreach (var l in ls.Where(x => x.StartsWith('#')))
        {
            if (l.StartsWith(InvalidTag)) { inval.Add(l[InvalidTag.Length..]); Console.WriteLine($"{tool}: [{arm}] *** INVALID: {l[InvalidTag.Length..]} ***"); }
            else Console.WriteLine($"{tool}: [{arm}] {l[1..].Trim()}");
        }
        int rc0 = Compare0(tool, arms, a, b, keyed);
        if (inval.Count == 0) return rc0;
        Console.WriteLine($"{tool}: ARMS {arms[0]} vs {arms[1]}: INVALID COMPARISON: {string.Join("; ", inval)}. The verdict above compares what really ran, it is NOT a result for the arm named (exit {(rc0 == 0 ? RcInvalid : rc0)})");
        return rc0 == 0 ? RcInvalid : rc0;
    }

    private static int Compare0(string tool, string[] arms, string[] a, string[] b, bool keyed)
    {
        a = a.Where(x => !x.StartsWith('#')).ToArray(); b = b.Where(x => !x.StartsWith('#')).ToArray();
        if (keyed)
        {
            var sa = new HashSet<string>(a); var sb = new HashSet<string>(b);
            var onlyA = a.Where(x => !sb.Contains(x)).ToList(); var onlyB = b.Where(x => !sa.Contains(x)).ToList();
            foreach (var x in onlyA.Take(40)) Console.WriteLine($"{tool}: DIFF only {arms[0],-6} {x}");
            foreach (var x in onlyB.Take(40)) Console.WriteLine($"{tool}: DIFF only {arms[1],-6} {x}");
            Console.WriteLine(onlyA.Count + onlyB.Count == 0 ? $"{tool}: ARMS {arms[0]} vs {arms[1]}: IDENTICAL ({a.Length} compared lines)" : $"{tool}: ARMS {arms[0]} vs {arms[1]}: DIFFER, {onlyA.Count} result lines only in {arms[0]}, {onlyB.Count} only in {arms[1]} (of {a.Length} / {b.Length})");
            return onlyA.Count + onlyB.Count == 0 ? 0 : 1;
        }
        int diff = 0, n = Math.Max(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            string x = i < a.Length ? a[i] : "(missing)", y = i < b.Length ? b[i] : "(missing)";
            if (x == y) continue;
            if (diff++ < 12) Console.WriteLine($"{tool}: DIFF line {i + 1}\n    {arms[0],-6} {x}\n    {arms[1],-6} {y}");
        }
        Console.WriteLine(diff == 0 ? $"{tool}: ARMS {arms[0]} vs {arms[1]}: IDENTICAL ({n} compared lines)" : $"{tool}: ARMS {arms[0]} vs {arms[1]}: {diff} of {n} lines DIFFER");
        return diff == 0 ? 0 : 1;
    }
}
