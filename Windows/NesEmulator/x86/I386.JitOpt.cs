// Intel 80386 / 80486 core: how the .NET runtime compiled the block compiler's methods (X86_JITOPT=1, measurement only; ticket X86-JIT M1).
//
// The .NET JIT gives up its optimiser ("MinOpts") for a method over any of its limits (IL bytes, IL instructions, basic blocks, locals, uses of
// locals). This counts the block methods by what the runtime says it did (the MethodLoadVerbose event's optimisation tier), with the IL
// counts of each, so the region size can be kept under the limit that bites.

using System.Diagnostics.Tracing;
using System.Reflection;
using System.Reflection.Emit;

namespace NesEmulator.X86;

public sealed partial class I386
{
    private static readonly bool JitOptOn = Environment.GetEnvironmentVariable("X86_JITOPT") == "1";
    private static readonly JitOptListener? JitOptL = JitOptOn ? new JitOptListener() : null;
    private static int _jitOptN;

    internal sealed class JitOptRec { public uint Start; public int Guest, Il, Ops, Blocks, Locals, Uses, Native = -1, Tier = -1; public bool Super; public double Ms; }

    private sealed class JitOptListener : EventListener
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, JitOptRec> Recs = new();
        protected override void OnEventSourceCreated(EventSource s)
        {
            if (s.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(s, EventLevel.Verbose, (EventKeywords)0x10);   // JIT
        }
        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventId != 143 || e.Payload == null || e.Payload.Count < 8) return;   // MethodLoadVerbose
            if (e.Payload[7] is string name && name.StartsWith("x86blk_") && Recs.TryGetValue(name, out var r))
            { r.Native = (int)(uint)e.Payload[3]!; r.Tier = (int)((uint)e.Payload[5]! >> 7 & 7); }
        }
    }

    private static readonly Dictionary<int, OpCode> JitOptOps = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => (int)(ushort)o.Value);

    /// <summary>The IL counts the runtime's limits are about, of a method as it was just emitted.</summary>
    private static void JitOptNote(string name, ILGenerator il, uint start, int guest, int locals, bool super)
    {
        var f = il.GetType(); FieldInfo? fs = null, fl = null;
        for (var t = f; t != null && fs == null; t = t.BaseType) { fs = t.GetField("m_ILStream", BindingFlags.Instance | BindingFlags.NonPublic); fl = t.GetField("m_length", BindingFlags.Instance | BindingFlags.NonPublic); }
        if (fs == null || fl == null) return;
        byte[] b = (byte[])fs.GetValue(il)!; int len = (int)fl.GetValue(il)!;
        int ops = 0, uses = 0, blocks = 1;
        for (int i = 0; i < len;)
        {
            int v = b[i++]; if (v == 0xfe) v = 0xfe00 | b[i++];
            var o = JitOptOps[v]; ops++;
            if (o.Name!.Contains("loc") || o.Name.StartsWith("ldarg")) uses++;
            if (o.FlowControl is FlowControl.Cond_Branch or FlowControl.Branch or FlowControl.Return) blocks++;   // (about: ends of blocks; the labels are not known here)
            i += o.OperandType switch
            {
                OperandType.InlineNone => 0, OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1, OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8, OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(b, i), _ => 4,
            };
        }
        JitOptL!.Recs[name] = new JitOptRec { Start = start, Guest = guest, Il = len, Ops = ops, Blocks = blocks, Locals = locals, Uses = uses, Super = super };
    }

    private static void JitOptMs(JitFn fn, long t0)
    {
        if (JitOptL!.Recs.TryGetValue(fn.Method.Name, out var r)) r.Ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    public static IEnumerable<string> JitOptReport()
    {
        if (JitOptL == null) yield break;
        System.Threading.Thread.Sleep(200);
        yield return "jitopt: start guest il ops blocks uses locals super tier(1=MinOpts 2=optimised) native ms";
        var all = JitOptL.Recs.Values.OrderBy(r => r.Il).ToList();
        foreach (bool s in new[] { false, true })
            foreach (var g in all.Where(r => r.Super == s).GroupBy(r => r.Tier))
                yield return $"jitopt: {(s ? "super" : "plain")} tier {g.Key}: {g.Count()} regions, guest {g.Sum(r => r.Guest)}, IL {g.Min(r => r.Il)}..{g.Max(r => r.Il)}, ops {g.Min(r => r.Ops)}..{g.Max(r => r.Ops)}, blocks {g.Min(r => r.Blocks)}..{g.Max(r => r.Blocks)}, uses {g.Min(r => r.Uses)}..{g.Max(r => r.Uses)}, native bytes/guest {g.Sum(r => (double)r.Native) / g.Sum(r => r.Guest):F0}, compile ms {g.Sum(r => r.Ms):F0} ({g.Sum(r => r.Ms) / g.Count():F1} each)";
        foreach (var r in all) yield return $"jo {r.Start:X8} {r.Guest} {r.Il} {r.Ops} {r.Blocks} {r.Uses} {r.Locals} {(r.Super ? 1 : 0)} {r.Tier} {r.Native} {r.Ms:F1}";
    }
}
