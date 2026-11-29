// GeForce FX / GeForce 256: compiled register combiners and fragment programs (x86 3D speed plan step s06).
//
// The interpreters (RunFpRef, RcStagesRef, CbStagesRef) stay the reference. When the combiner setup (RcSnap / CbSnap) or the fragment
// program (LoadFp) changes, it is decoded once into a small expression graph (JN nodes) with every operand selector, mapping, swizzle,
// scale, clamp and write mask resolved, and the graph is compiled (System.Linq.Expressions -> DynamicMethod) into a delegate that the
// pixel loop calls instead of the interpreter. Delegates are cached by program structure (the instruction / combiner words; the
// constants are passed in an array, so a constant change does not compile again).
//
// Exactness: every float operation of the interpreter is emitted as the same operation, in the same order, with the same methods
// (Math.Max / Math.Clamp / MathF.*); constants are folded only by evaluating that same operation in C#, and x * 1 is dropped (exact).
// The JIT does not contract a * b + c into an FMA. Values nobody reads are not computed.
//
// Knobs: X86_NVFPINTERP=1 runs the interpreters only. X86_NVFPDIFF=1 runs both for every pixel and throws on the first difference
// (test only, slow).
//
// Threading (s07): the delegates are stateless and shared (the cache is static, under a lock). Per raster context: _jt, _jpa, the
// RC/CB diff copies (_rcRegD, _cbRegD, _rcDiffO, _cbOut) and the per-draw slots _fpJit, _rcsFnZ/_rcsFnN, _cbsFn, _rcsK, _cbsK,
// _rs.FpConst.
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

public sealed partial class NvGeForce
{
    private static readonly bool ShaderJitOn = RuntimeFeature.IsDynamicCodeCompiled && Environment.GetEnvironmentVariable("X86_NVFPINTERP") != "1";
    private static readonly bool ShaderJitDiff = Environment.GetEnvironmentVariable("X86_NVFPDIFF") == "1";
    private static readonly bool ShaderJitLog = Environment.GetEnvironmentVariable("X86_NVJITLOG") == "1";
    /// <summary>Programs / combiner setups compiled so far (all instances).</summary>
    internal static int ShaderJitCompiles;

    private delegate void RcFn(Vec4[] reg, float[] k, float[] o);
    private delegate void RcFpFn(float[] fin, float[] fr, float[] fh, float[] k, float[] o);
    private delegate bool FpFn(NvGeForce self, uint inst, float[] fin, float[] c, float[] fr, float[] fh);
    private sealed class FpJit { public FpFn Fn = null!; public bool HalfOut; }

    // ---------------- the cache ----------------
    private sealed class WordsCmp : IEqualityComparer<uint[]>, IAlternateEqualityComparer<ReadOnlySpan<uint>, uint[]>
    {
        public static readonly WordsCmp I = new();
        public bool Equals(uint[]? a, uint[]? b) => a!.AsSpan().SequenceEqual(b);
        public int GetHashCode(uint[] a) => Hash(a);
        public bool Equals(ReadOnlySpan<uint> a, uint[] b) => a.SequenceEqual(b);
        public int GetHashCode(ReadOnlySpan<uint> a) => Hash(a);
        public uint[] Create(ReadOnlySpan<uint> a) => a.ToArray();
        private static int Hash(ReadOnlySpan<uint> a) { uint h = 2166136261; foreach (uint w in a) h = (h ^ w) * 16777619; return (int)h; }
    }
    private static readonly Dictionary<uint[], object> JitCache = new(WordsCmp.I);   // (all instances, under JitLock)
    private static readonly object JitLock = new();
    private static readonly object JitFailed = new();
    // the per-instance front of the cache: an allocation-free span lookup per draw / snapshot, no lock (per raster context for s07)
    private readonly Dictionary<uint[], object> _jitFront = new(WordsCmp.I);

    /// <summary>The compiled form for key (a program's or a combiner setup's words), compiled by compile(this, key) on a miss; null
    /// when it cannot be compiled (then interpreted).</summary>
    private object? JitGet(ReadOnlySpan<uint> key, Func<NvGeForce, uint[], object?> compile)
    {
        var front = _jitFront.GetAlternateLookup<ReadOnlySpan<uint>>();
        if (front.TryGetValue(key, out var hit)) return hit == JitFailed ? null : hit;
        var k = key.ToArray();
        object? made;
        lock (JitLock) JitCache.TryGetValue(k, out made);
        if (made == null)
        {
            try { made = compile(this, k); }
            catch (Exception e) { Console.Error.WriteLine($"[nvjit] compile failed, interpreting: {e.GetType().Name}: {e.Message}"); made = null; }
            made ??= JitFailed;
            lock (JitLock)
            {
                if (JitCache.Count >= 4096) JitCache.Clear();
                JitCache[k] = made; ShaderJitCompiles++;
            }
            if (ShaderJitLog) Console.Error.WriteLine($"[nvjit] compiled {(k[0] >> 16 == 0x5243 ? "combiners" : "fragment program")} #{ShaderJitCompiles}{(made == JitFailed ? " (failed)" : "")}: {string.Join(" ", Array.ConvertAll(k, x => x.ToString("X")))}");
        }
        if (_jitFront.Count >= 4096) _jitFront.Clear();
        _jitFront[k] = made;
        return made == JitFailed ? null : made;
    }

    // ---------------- the expression graph ----------------
    private enum JOp : byte { Const, Load, Tmp, Add, Sub, Mul, Div, Neg, MMax, MMin, MClamp, FMax, FMin, FFloor, FAbs, FSqrt, FPow, FLog2, FCos, FSin, Sel }
    private enum JCmp : byte { Lt, Le, Gt, Ge, Eq, Ne }

    private sealed class JN
    {
        public JOp Op; public JCmp Cmp; public float C;
        public JN[] K = Array.Empty<JN>();
        public Expression? Src;              // Load: the load; Tmp: the variable
        public ParameterExpression? Var;     // set once emitted into a variable
        public int Uses; public bool Seen;
    }

    private static readonly MethodInfo MiMMax = typeof(Math).GetMethod(nameof(Math.Max), new[] { typeof(float), typeof(float) })!;
    private static readonly MethodInfo MiMMin = typeof(Math).GetMethod(nameof(Math.Min), new[] { typeof(float), typeof(float) })!;
    private static readonly MethodInfo MiMClamp = typeof(Math).GetMethod(nameof(Math.Clamp), new[] { typeof(float), typeof(float), typeof(float) })!;
    private static readonly MethodInfo MiFMax = typeof(MathF).GetMethod(nameof(MathF.Max), new[] { typeof(float), typeof(float) })!;
    private static readonly MethodInfo MiFMin = typeof(MathF).GetMethod(nameof(MathF.Min), new[] { typeof(float), typeof(float) })!;
    private static readonly MethodInfo MiFFloor = typeof(MathF).GetMethod(nameof(MathF.Floor), new[] { typeof(float) })!;
    private static readonly MethodInfo MiFAbs = typeof(MathF).GetMethod(nameof(MathF.Abs), new[] { typeof(float) })!;
    private static readonly MethodInfo MiFSqrt = typeof(MathF).GetMethod(nameof(MathF.Sqrt), new[] { typeof(float) })!;
    private static readonly MethodInfo MiFPow = typeof(MathF).GetMethod(nameof(MathF.Pow), new[] { typeof(float), typeof(float) })!;
    private static readonly MethodInfo MiFLog2 = typeof(MathF).GetMethod(nameof(MathF.Log2), new[] { typeof(float) })!;
    private static readonly MethodInfo MiFCos = typeof(MathF).GetMethod(nameof(MathF.Cos), new[] { typeof(float) })!;
    private static readonly MethodInfo MiFSin = typeof(MathF).GetMethod(nameof(MathF.Sin), new[] { typeof(float) })!;

    /// <summary>Builds nodes, folding an operation whose operands are all constants by running that same operation in C#.</summary>
    private sealed class JB
    {
        private readonly Dictionary<float, JN> _consts = new();
        public readonly List<JN> Loads = new();
        public JN Const(float c)
        {
            if (c == 0 && float.IsNegative(c) || float.IsNaN(c)) return new JN { Op = JOp.Const, C = c };   // (-0 / NaN: not keyed)
            if (!_consts.TryGetValue(c, out var n)) _consts[c] = n = new JN { Op = JOp.Const, C = c };
            return n;
        }
        public JN Load(Expression src) { var n = new JN { Op = JOp.Load, Src = src }; Loads.Add(n); return n; }
        private static bool AllC(JN[] k) { foreach (var x in k) if (x.Op != JOp.Const) return false; return true; }
        private JN Mk(JOp op, params JN[] k)
        {
            if (AllC(k)) return Const(Eval(op, default, k));
            return new JN { Op = op, K = k };
        }
        public JN Add(JN a, JN b) => Mk(JOp.Add, a, b);
        public JN Sub(JN a, JN b) => Mk(JOp.Sub, a, b);
        public JN Mul(JN a, JN b)
        {
            if (b.Op == JOp.Const && b.C == 1 && !float.IsNegative(b.C)) return a;   // (x * 1 == x for every x)
            if (a.Op == JOp.Const && a.C == 1 && !float.IsNegative(a.C)) return b;
            return Mk(JOp.Mul, a, b);
        }
        public JN Mul(JN a, float b) => Mul(a, Const(b));
        public JN Div(JN a, JN b) => Mk(JOp.Div, a, b);
        public JN Neg(JN a) => Mk(JOp.Neg, a);
        public JN MMax(JN a, JN b) => Mk(JOp.MMax, a, b);
        public JN MMin(JN a, JN b) => Mk(JOp.MMin, a, b);
        public JN MClamp(JN v, float lo, float hi) => Mk(JOp.MClamp, v, Const(lo), Const(hi));
        public JN F(JOp op, JN a) => Mk(op, a);
        public JN F(JOp op, JN a, JN b) => Mk(op, a, b);
        /// <summary>(x cmp y) ? a : b</summary>
        public JN Sel(JCmp cmp, JN x, JN y, JN a, JN b)
        {
            if (x.Op == JOp.Const && y.Op == JOp.Const) return Cmp(cmp, x.C, y.C) ? a : b;
            if (ReferenceEquals(a, b)) return a;
            return new JN { Op = JOp.Sel, Cmp = cmp, K = new[] { x, y, a, b } };
        }
        public static bool Cmp(JCmp c, float x, float y) => c switch
        {
            JCmp.Lt => x < y, JCmp.Le => x <= y, JCmp.Gt => x > y, JCmp.Ge => x >= y, JCmp.Eq => x == y, _ => x != y,
        };
        private static float Eval(JOp op, JCmp cmp, JN[] k) => op switch
        {
            JOp.Add => k[0].C + k[1].C, JOp.Sub => k[0].C - k[1].C, JOp.Mul => k[0].C * k[1].C, JOp.Div => k[0].C / k[1].C, JOp.Neg => -k[0].C,
            JOp.MMax => Math.Max(k[0].C, k[1].C), JOp.MMin => Math.Min(k[0].C, k[1].C), JOp.MClamp => Math.Clamp(k[0].C, k[1].C, k[2].C),
            JOp.FMax => MathF.Max(k[0].C, k[1].C), JOp.FMin => MathF.Min(k[0].C, k[1].C), JOp.FFloor => MathF.Floor(k[0].C),
            JOp.FAbs => MathF.Abs(k[0].C), JOp.FSqrt => MathF.Sqrt(k[0].C), JOp.FPow => MathF.Pow(k[0].C, k[1].C),
            JOp.FLog2 => MathF.Log2(k[0].C), JOp.FCos => MathF.Cos(k[0].C), JOp.FSin => MathF.Sin(k[0].C),
            _ => throw new InvalidOperationException(op.ToString()),
        };
    }

    /// <summary>Emits a node graph as statements: a node used more than once (and every load) goes into a variable, a node used once is
    /// inlined into its user. Every variable is assigned at the top level, so a value is always computed before any branch reads it.</summary>
    private sealed class JE
    {
        public readonly List<Expression> Body = new();
        public readonly List<ParameterExpression> Vars = new();
        public static void Count(JN n)
        {
            var st = new Stack<JN>(); n.Uses++; if (n.Seen) return; n.Seen = true; st.Push(n);
            while (st.Count > 0) { var x = st.Pop(); foreach (var k in x.K) { k.Uses++; if (!k.Seen) { k.Seen = true; st.Push(k); } } }
        }
        public Expression Get(JN n)
        {
            if (n.Op == JOp.Const) return Expression.Constant(n.C);
            if (n.Var != null) return n.Var;
            if (n.Op == JOp.Tmp) return n.Src!;
            var e = Build(n);
            if (n.Uses > 1 || n.Op == JOp.Load) return Assign(n, e);
            return e;
        }
        public Expression GetVar(JN n)
        {
            if (n.Op == JOp.Const) return Expression.Constant(n.C);
            var e = Get(n);
            return e is ParameterExpression ? e : Assign(n, e);
        }
        private ParameterExpression Assign(JN n, Expression e)
        {
            var v = Expression.Variable(typeof(float)); Vars.Add(v); Body.Add(Expression.Assign(v, e)); n.Var = v; return v;
        }
        public Expression Cond(JCmp c, Expression x, Expression y) => c switch
        {
            JCmp.Lt => Expression.LessThan(x, y), JCmp.Le => Expression.LessThanOrEqual(x, y), JCmp.Gt => Expression.GreaterThan(x, y),
            JCmp.Ge => Expression.GreaterThanOrEqual(x, y), JCmp.Eq => Expression.Equal(x, y), _ => Expression.NotEqual(x, y),
        };
        private Expression Build(JN n)
        {
            var k = n.K;
            switch (n.Op)
            {
                case JOp.Load: return n.Src!;
                case JOp.Add: return Expression.Add(Get(k[0]), Get(k[1]));
                case JOp.Sub: return Expression.Subtract(Get(k[0]), Get(k[1]));
                case JOp.Mul: return Expression.Multiply(Get(k[0]), Get(k[1]));
                case JOp.Div: return Expression.Divide(Get(k[0]), Get(k[1]));
                case JOp.Neg: return Expression.Negate(Get(k[0]));
                case JOp.MMax: return Expression.Call(MiMMax, Get(k[0]), Get(k[1]));
                case JOp.MMin: return Expression.Call(MiMMin, Get(k[0]), Get(k[1]));
                case JOp.MClamp: return Expression.Call(MiMClamp, Get(k[0]), Get(k[1]), Get(k[2]));
                case JOp.FMax: return Expression.Call(MiFMax, Get(k[0]), Get(k[1]));
                case JOp.FMin: return Expression.Call(MiFMin, Get(k[0]), Get(k[1]));
                case JOp.FFloor: return Expression.Call(MiFFloor, Get(k[0]));
                case JOp.FAbs: return Expression.Call(MiFAbs, Get(k[0]));
                case JOp.FSqrt: return Expression.Call(MiFSqrt, Get(k[0]));
                case JOp.FPow: return Expression.Call(MiFPow, Get(k[0]), Get(k[1]));
                case JOp.FLog2: return Expression.Call(MiFLog2, Get(k[0]));
                case JOp.FCos: return Expression.Call(MiFCos, Get(k[0]));
                case JOp.FSin: return Expression.Call(MiFSin, Get(k[0]));
                case JOp.Sel:
                {
                    var x = Get(k[0]); var y = Get(k[1]); var a = Get(k[2]); var b = Get(k[3]);
                    return Expression.Condition(Cond(n.Cmp, x, y), a, b);
                }
                default: throw new InvalidOperationException(n.Op.ToString());
            }
        }
    }

    // ================= register combiners (Rankine RC + Celsius) =================

    // key layout: [tag, flags, n, (inA, inC, outA, outC) x n, f0, f1]; flags bit 0 = per-stage K0, 1 = per-stage K1, 2 = constants reset
    // before the final combiner (Rankine), 3 = registers 0/6/7/13/14/15 zero and 12 = (0, 0, 0, reg 8 alpha) at entry
    private readonly uint[] _rcKeyBuf = new uint[3 + 32 + 2];

    private Delegate? RcLookup(int n, uint flags, uint[] inA, uint[] inC, uint[] outA, uint[] outC, uint f0, uint f1)
    {
        var key = _rcKeyBuf; int q = 0;
        key[q++] = 0x52430000; key[q++] = flags; key[q++] = (uint)n;
        for (int s = 0; s < n; s++) { key[q++] = inA[s]; key[q++] = inC[s]; key[q++] = outA[s]; key[q++] = outC[s]; }
        key[q++] = f0; key[q++] = f1;
        return (Delegate?)JitGet(key.AsSpan(0, q), static (_, k) =>
        {
            int n = (int)k[2]; var a = new uint[n]; var c = new uint[n]; var oa = new uint[n]; var oc = new uint[n];
            for (int s = 0; s < n; s++) { a[s] = k[3 + s * 4]; c[s] = k[4 + s * 4]; oa[s] = k[5 + s * 4]; oc[s] = k[6 + s * 4]; }
            return RcCompile(n, k[1], a, c, oa, oc, k[3 + n * 4], k[4 + n * 4]);
        });
    }

    /// <summary>Compiles stages 0..n-1 plus the final combiner exactly as RcStagesRef / CbStagesRef run them on a prepared register file.
    /// k = C0, C1, K0[0..7], K1[0..7] (vec4 each), then the fog colour r, g, b; o = the final r, g, b, a.
    /// Flags bit 4: also the input setup of RunRc for a fragment program without packs (an RcFpFn: registers from fin / fr / fh;
    /// bit 5 = fog on, bit 6 = the program's output is H0).</summary>
    private static Delegate RcCompile(int n, uint flags, uint[] inAs, uint[] inCs, uint[] outAs, uint[] outCs, uint f0, uint f1)
    {
        var pReg = Expression.Parameter(typeof(Vec4[]), "reg"); var pK = Expression.Parameter(typeof(float[]), "k"); var pO = Expression.Parameter(typeof(float[]), "o");
        var pFin = Expression.Parameter(typeof(float[]), "fin"); var pFr = Expression.Parameter(typeof(float[]), "fr"); var pFh = Expression.Parameter(typeof(float[]), "fh");
        bool fused = (flags & 16) != 0;
        var b = new JB();
        var R = new JN[64];
        string[] fld = { "X", "Y", "Z", "W" };
        bool zk = (flags & 8) != 0;
        for (int r = 0; r < 16; r++)
            for (int c = 0; c < 4; c++)
            {
                if (r is 1 or 2) { R[r * 4 + c] = b.Load(Expression.ArrayIndex(pK, Expression.Constant((r - 1) * 4 + c))); continue; }
                if (zk && (r is 0 or 6 or 7 or 13 or 14 or 15 || (r == 12 && c < 3))) { R[r * 4 + c] = b.Const(0); continue; }
                if (zk && r == 12) continue;   // (alpha = reg 8 alpha, below)
                R[r * 4 + c] = b.Load(Expression.Field(Expression.ArrayIndex(pReg, Expression.Constant(r)), fld[c]));
            }
        if (fused)
        {   // RunRc's setup for fromFp without packs: fog, primary, secondary from the inputs, textures 0-3 = H0-H3 (or R0) clamped
            JN Ld(ParameterExpression arr, int i) => b.Load(Expression.ArrayIndex(arr, Expression.Constant(i)));
            for (int c = 0; c < 3; c++) R[12 + c] = Ld(pK, 72 + c);
            R[15] = (flags & 32) != 0 ? b.MClamp(Ld(pFin, 12), 0, 1) : b.Const(1);
            for (int c = 0; c < 4; c++) { R[16 + c] = b.MClamp(Ld(pFin, 4 + c), 0, 1); R[20 + c] = b.MClamp(Ld(pFin, 8 + c), 0, 1); }
            float lo = FpRcUns ? 0 : -1;
            for (int t = 0; t < 4; t++)
                for (int c = 0; c < 4; c++)
                {
                    var v = t == 0 && (flags & 64) == 0 ? Ld(pFr, c) : Ld(pFh, t * 4 + c);
                    R[(8 + t) * 4 + c] = b.Sel(JCmp.Ne, v, v, b.Const(0), b.MClamp(v, lo, 1));   // (float.IsNaN(v) ? 0 : clamp)
                }
        }
        if (zk) R[12 * 4 + 3] = R[8 * 4 + 3];
        JN KL(int i) => b.Load(Expression.ArrayIndex(pK, Expression.Constant(i)));
        JN Map(JN v, int m)
        {
            var z = b.Const(0);
            return m switch
            {
                0 => b.MMax(v, z), 1 => b.Sub(b.Const(1), b.MClamp(v, 0, 1)), 2 => b.Sub(b.Mul(b.Const(2), b.MMax(v, z)), b.Const(1)),
                3 => b.Add(b.Mul(b.Const(-2), b.MMax(v, z)), b.Const(1)), 4 => b.Sub(b.MMax(v, z), b.Const(0.5f)),
                5 => b.Add(b.Neg(b.MMax(v, z)), b.Const(0.5f)), 6 => v, _ => b.Neg(v),
            };
        }
        JN[] In(JN[] reg, uint by, bool final)
        {
            int var = (int)by & 15, m = (int)(by >> 5) & 7; bool alpha = (by & 0x10) != 0;
            var z = b.Const(0);
            JN sx = var == 0 ? z : reg[var * 4], sy = var == 0 ? z : reg[var * 4 + 1], sz = var == 0 ? z : reg[var * 4 + 2], sw = var == 0 ? z : reg[var * 4 + 3];
            if (alpha) sx = sy = sz = sw;
            if (final) m &= 1;
            return new[] { Map(sx, m), Map(sy, m), Map(sz, m), Map(sw, m) };
        }
        JN InA(JN[] reg, uint by, bool final)
        {
            int var = (int)by & 15, m = (int)(by >> 5) & 7;
            if (var == 0) return Map(b.Const(0), final ? m & 1 : m);
            return Map((by & 0x10) != 0 ? reg[var * 4 + 3] : reg[var * 4 + 2], final ? m & 1 : m);
        }
        JN Cl(JN x, uint o)
        {
            float bias = (o & 0x8000) != 0 ? -0.5f : 0, sc = ((o >> 16) & 3) switch { 1 => 2, 2 => 4, 3 => 0.5f, _ => 1 };
            return b.MClamp(b.Mul(b.Add(x, b.Const(bias)), sc), -1, 1);
        }
        for (int s = 0; s < n; s++)
        {
            uint inA = inAs[s], inC = inCs[s], outA = outAs[s], outC = outCs[s];
            if ((flags & 1) != 0) for (int c = 0; c < 4; c++) R[4 + c] = KL(8 + s * 4 + c);
            if ((flags & 2) != 0) for (int c = 0; c < 4; c++) R[8 + c] = KL(40 + s * 4 + c);
            var A = In(R, inC >> 24, false); var B = In(R, inC >> 16, false); var C = In(R, inC >> 8, false); var D = In(R, inC, false);
            JN[] ab, cd, sum = new JN[3];
            if ((outC & 0x2000) != 0) { var d = b.Add(b.Add(b.Mul(A[0], B[0]), b.Mul(A[1], B[1])), b.Mul(A[2], B[2])); ab = new[] { d, d, d }; }
            else ab = new[] { b.Mul(A[0], B[0]), b.Mul(A[1], B[1]), b.Mul(A[2], B[2]) };
            if ((outC & 0x1000) != 0) { var d = b.Add(b.Add(b.Mul(C[0], D[0]), b.Mul(C[1], D[1])), b.Mul(C[2], D[2])); cd = new[] { d, d, d }; }
            else cd = new[] { b.Mul(C[0], D[0]), b.Mul(C[1], D[1]), b.Mul(C[2], D[2]) };
            for (int c = 0; c < 3; c++) sum[c] = (outC & 0x4000) != 0 ? b.Sel(JCmp.Ge, R[12 * 4 + 3], b.Const(0.5f), cd[c], ab[c]) : b.Add(ab[c], cd[c]);
            JN aA = InA(R, inA >> 24, false), aB = InA(R, inA >> 16, false), aC = InA(R, inA >> 8, false), aD = InA(R, inA, false);
            JN aab = b.Mul(aA, aB), acd = b.Mul(aC, aD), asum = (outA & 0x4000) != 0 ? b.Sel(JCmp.Ge, R[12 * 4 + 3], b.Const(0.5f), acd, aab) : b.Add(aab, acd);
            var nr = (JN[])R.Clone();   // (outputs go to the copy: every input reads the old registers)
            void WO(int reg, JN[] v) { if (reg == 0) return; for (int c = 0; c < 3; c++) nr[reg * 4 + c] = Cl(v[c], outC); }
            void WA(int reg, JN a) { if (reg == 0) return; nr[reg * 4 + 3] = Cl(a, outA); }
            WO((int)(outC >> 4) & 15, ab); WO((int)outC & 15, cd); WO((int)(outC >> 8) & 15, sum);
            WA((int)(outA >> 4) & 15, aab); WA((int)outA & 15, acd); WA((int)(outA >> 8) & 15, asum);
            R = nr;
        }
        if ((flags & 4) != 0) for (int c = 0; c < 8; c++) R[4 + c] = KL(c);
        var E = In(R, f1 >> 24, true); var Fv = In(R, f1 >> 16, true);
        var r15 = new[] { b.Mul(E[0], Fv[0]), b.Mul(E[1], Fv[1]), b.Mul(E[2], Fv[2]), b.Const(0) };
        for (int c = 0; c < 4; c++) R[15 * 4 + c] = r15[c];
        var r14 = new[] { b.Add(R[48], R[20]), b.Add(R[49], R[21]), b.Add(R[50], R[22]), b.Const(0) };
        if ((f1 & 0x80) != 0) for (int c = 0; c < 3; c++) r14[c] = b.MMin(r14[c], b.Const(1));
        for (int c = 0; c < 4; c++) R[14 * 4 + c] = r14[c];
        var fa = In(R, f0 >> 24, true); var fb = In(R, f0 >> 16, true); var fc = In(R, f0 >> 8, true); var fd = In(R, f0, true);
        var outs = new JN[4];
        for (int c = 0; c < 3; c++) outs[c] = b.Add(b.Add(b.Mul(fa[c], fb[c]), b.Mul(b.Sub(b.Const(1), fa[c]), fc[c])), fd[c]);
        outs[3] = InA(R, f1 >> 8, true);
        var e = new JE();
        foreach (var o in outs) JE.Count(o);
        foreach (var l in b.Loads) if (l.Uses > 0) e.Get(l);
        var vals = new Expression[4];
        for (int c = 0; c < 4; c++) vals[c] = e.GetVar(outs[c]);
        for (int c = 0; c < 4; c++) e.Body.Add(Expression.Assign(Expression.ArrayAccess(pO, Expression.Constant(c)), vals[c]));
        e.Body.Add(Expression.Empty());
        if (fused) return Expression.Lambda<RcFpFn>(Expression.Block(e.Vars, e.Body), "nvrcfp", new[] { pFin, pFr, pFh, pK, pO }).Compile();
        return Expression.Lambda<RcFn>(Expression.Block(e.Vars, e.Body), "nvrc", new[] { pReg, pK, pO }).Compile();
    }

    // per-draw slots
    private RcFn? _rcsFnZ, _rcsFnN; private bool _rcsFnZt, _rcsFnNt;   // (t: looked up for this snapshot)
    private readonly float[] _rcsK = new float[76];
    private readonly RcFpFn?[] _rcsFnF = new RcFpFn?[2]; private readonly bool[] _rcsFnFt = new bool[2];   // (by FP output H0 / R0)
    private RcFn? _cbsFn; private bool _cbsFnT;
    private readonly float[] _cbsK = new float[72];
    private readonly float[] _cbOut = new float[4], _rcDiffO = new float[4];
    private readonly Vec4[] _rcRegD = new Vec4[16], _cbRegD = new Vec4[16];

    private static void K4(float[] k, int i, Vec4 v) { k[i] = v.X; k[i + 1] = v.Y; k[i + 2] = v.Z; k[i + 3] = v.W; }

    private void RcJitSnap()
    {
        _rcsFnZ = _rcsFnN = null; _rcsFnZt = _rcsFnNt = false;
        _rcsFnF[0] = _rcsFnF[1] = null; _rcsFnFt[0] = _rcsFnFt[1] = false;
        uint fogc = _rcsFogc; _rcsK[72] = (fogc & 0xff) / 255f; _rcsK[73] = ((fogc >> 8) & 0xff) / 255f; _rcsK[74] = ((fogc >> 16) & 0xff) / 255f;
        K4(_rcsK, 0, _rcsC0); K4(_rcsK, 4, _rcsC1);
        for (int s = 0; s < 8; s++) { K4(_rcsK, 8 + s * 4, _rcsK0[s]); K4(_rcsK, 40 + s * 4, _rcsK1[s]); }
    }

    private RcFn? RcJitFn(bool zeroKnown)
    {
        if (!ShaderJitOn || OpLog != null || _rcFpDiffIn) return null;
        if (zeroKnown ? _rcsFnZt : _rcsFnNt) return zeroKnown ? _rcsFnZ : _rcsFnN;
        uint en = _rcsEn;
        int n = Math.Clamp((int)(en & 15), 1, 8);
        uint flags = ((en & RcStageMask0) != 0 ? 1u : 0) | ((en & RcStageMask1) != 0 ? 2u : 0) | 4u | (zeroKnown ? 8u : 0);
        var fn = RcLookup(n, flags, _rcsInA, _rcsInC, _rcsOutA, _rcsOutC, _rcsF0, _rcsF1) as RcFn;
        if (zeroKnown) { _rcsFnZ = fn; _rcsFnZt = true; } else { _rcsFnN = fn; _rcsFnNt = true; }
        return fn;
    }

    /// <summary>The compiled setup + combiners for a fragment program without packs (RunRc fromFp), or null.</summary>
    private RcFpFn? RcFpJitFn(bool halfOut)
    {
        if (!ShaderJitOn || OpLog != null || _rcFpDiffIn) return null;
        int h = halfOut ? 1 : 0;
        if (_rcsFnFt[h]) return _rcsFnF[h];
        uint en = _rcsEn;
        int n = Math.Clamp((int)(en & 15), 1, 8);
        uint flags = ((en & RcStageMask0) != 0 ? 1u : 0) | ((en & RcStageMask1) != 0 ? 2u : 0) | 4u | 8u | 16u | (_rcsFog ? 32u : 0) | (halfOut ? 64u : 0);
        _rcsFnF[h] = RcLookup(n, flags, _rcsInA, _rcsInC, _rcsOutA, _rcsOutC, _rcsF0, _rcsF1) as RcFpFn;
        _rcsFnFt[h] = true;
        return _rcsFnF[h];
    }

    private void CbJitSnap()
    {
        _cbsFn = null; _cbsFnT = false;
        K4(_cbsK, 0, _cbsC0); K4(_cbsK, 4, _cbsC1);
    }

    private RcFn? CbJitFn()
    {
        if (!ShaderJitOn || OpLog != null) return null;
        if (_cbsFnT) return _cbsFn;
        _cbsFn = RcLookup(2, 8u, _cbsInA, _cbsInC, _cbsOutA, _cbsOutC, _cbsF0, _cbsF1) as RcFn;
        _cbsFnT = true;
        return _cbsFn;
    }

    private static bool FEq(float a, float b) => a == b || (float.IsNaN(a) && float.IsNaN(b));

    /// <summary>X86_NVFPDIFF: the compiled combiners against the interpreter on the same prepared registers.</summary>
    private void RcDiff(RcFn fn, Vec4[] reg, float[] k, Func<Vec4[], Vec4> reference, string what)
    {
        var copy = what == "celsius" ? _cbRegD : _rcRegD;
        Array.Copy(reg, copy, 16);
        var want = reference(reg);
        fn(copy, k, _rcDiffO);
        if (!FEq(want.X, _rcDiffO[0]) || !FEq(want.Y, _rcDiffO[1]) || !FEq(want.Z, _rcDiffO[2]) || !FEq(want.W, _rcDiffO[3]))
            throw new InvalidOperationException($"[nvjit] {what} combiner mismatch: interpreter ({want.X:R},{want.Y:R},{want.Z:R},{want.W:R}) compiled ({_rcDiffO[0]:R},{_rcDiffO[1]:R},{_rcDiffO[2]:R},{_rcDiffO[3]:R}) key {string.Join(" ", Array.ConvertAll(_rcKeyBuf, x => x.ToString("X")))}");
    }

    private bool _rcFpDiffIn;
    private void RcFpDiff(RcFpFn ff, uint inst)
    {
        ff(_fin, _fr, _fh, _rcsK, _rcDiffO);
        _rcFpDiffIn = true;
        try { RunRc(inst, true); } finally { _rcFpDiffIn = false; }
        if (!FEq(_fr[0], _rcDiffO[0]) || !FEq(_fr[1], _rcDiffO[1]) || !FEq(_fr[2], _rcDiffO[2]) || !FEq(_fr[3], _rcDiffO[3]))
            throw new InvalidOperationException($"[nvjit] fused combiner mismatch: interpreter ({_fr[0]:R},{_fr[1]:R},{_fr[2]:R},{_fr[3]:R}) compiled ({_rcDiffO[0]:R},{_rcDiffO[1]:R},{_rcDiffO[2]:R},{_rcDiffO[3]:R})");
    }

    // ================= fragment programs (Rankine) =================

    private FpJit? _fpJit;
    private uint[] _fpKeyBuf = new uint[1 + 512 * 4];

    /// <summary>LoadFp: the compiled form of the program just loaded (null: interpret), and its constants into _rs.FpConst.</summary>
    private void FpJitLoad()
    {
        _fpJit = null;
        if (!ShaderJitOn) return;
        var fp = _fp; int nf = fp.Length;
        var c = _rs.FpConst;
        for (int i = 0; i < nf; i++) { ref var f = ref fp[i]; c[i * 4] = f.C0; c[i * 4 + 1] = f.C1; c[i * 4 + 2] = f.C2; c[i * 4 + 3] = f.C3; }
        var key = _fpKeyBuf; int q = 0;
        key[q++] = 0x46500000u | (uint)nf;
        for (int i = 0; i < nf; i++) { ref var f = ref fp[i]; key[q++] = f.W0; key[q++] = f.W1; key[q++] = f.W2; key[q++] = f.W3; }
        _fpJit = (FpJit?)JitGet(key.AsSpan(0, q), static (self, _) => FpCompile(self._fp));
    }

    private static readonly MethodInfo MiJTex = typeof(NvGeForce).GetMethod(nameof(JTex), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo MiJBump = typeof(NvGeForce).GetMethod(nameof(JBump), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo MiJPack = typeof(NvGeForce).GetMethod(nameof(JPack), BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo FiJt = typeof(NvGeForce).GetField(nameof(_jt), BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly float[] _jt = new float[4], _jpa = new float[4];

    /// <summary>TEX / TXP / TXD / TXB as RunFpRef runs them; the colour into _jt.</summary>
    private void JTex(uint inst, int op, uint w0, float a0, float a1, float a2, float a3)
    {
        float r0, r1, r2, r3;
        float u = a0, v = a1;
        if (op == 0x18 && a3 != 0) { u /= a3; v /= a3; }
        float rr = a2; if (op == 0x18 && a3 != 0) rr /= a3;
        int tu = (int)(w0 >> 17) & 15;
        uint c = RTex(inst, tu, u, v, rr, op == 0x31 ? a3 : 0);
        if (_rtex[tu].Fmt == 0x28) { (r0, r1) = DsdtSample(_rtex[tu], u, v); r2 = 0; r3 = 1; }
        else { r0 = ((c >> 16) & 0xff) / 255f; r1 = ((c >> 8) & 0xff) / 255f; r2 = (c & 0xff) / 255f; r3 = (c >> 24) / 255f; }
        _jt[0] = r0; _jt[1] = r1; _jt[2] = r2; _jt[3] = r3;
    }

    /// <summary>Opcode 0x33 (BUMPENVMAP) as RunFpRef runs it.</summary>
    private void JBump(uint inst, uint w0, float a0, float a1, float a4, float a5, float a8, float a9, float a10, float a11)
    {
        float du = a4, dv = a5;
        float bu = a0 + a8 * du + a10 * dv, bv = a1 + a9 * du + a11 * dv;
        uint c = RTex(inst, (int)(w0 >> 17) & 15, bu, bv, 0, 0);
        _jt[0] = ((c >> 16) & 0xff) / 255f; _jt[1] = ((c >> 8) & 0xff) / 255f; _jt[2] = (c & 0xff) / 255f; _jt[3] = (c >> 24) / 255f;
    }

    /// <summary>The pack / fetch opcodes (0x2E, 0x2F, 0x27, 0x13) as RunFpRef runs them (into _pk / _pkReg / _pkSet).</summary>
    private void JPack(uint inst, int op, uint w0, float a0, float a1, float a2, float a3)
    {
        int pm = (int)(w0 >> 9) & 15, pd = (int)(w0 >> 1) & 63;
        bool uns = op == 0x27 || (op != 0x13 && PackUnsigned.Contains(op));
        float[] pv = _jpa; pv[0] = a0; pv[1] = a1; pv[2] = a2; pv[3] = a3;
        if ((op == 0x2e || op == 0x2f) && !PackRaw)
        {
            float pu = a0, pvv = a1, pr = a2;
            if (op == 0x2f && a3 != 0) { pu /= a3; pvv /= a3; pr /= a3; }
            uint tc = RTex(inst, (int)(w0 >> 17) & 15, pu, pvv, pr, 0);
            pv = _fpv; pv[0] = ((tc >> 16) & 0xff) / 255f; pv[1] = ((tc >> 8) & 0xff) / 255f; pv[2] = (tc & 0xff) / 255f; pv[3] = (tc >> 24) / 255f;
            uns = true;
        }
        for (int c = 0; c < 4; c++)
            if ((pm & (1 << c)) != 0 && pd < 2)
                for (int kk = 0; kk < 4; kk++) { float v = pv[kk]; _pk[(pd * 4 + c) * 4 + kk] = uns ? Math.Clamp(v, 0, 1) : Math.Clamp(v, -1, 1); }
        if (PkMode2)
        {
            int tgt;
            if (op is 0x2e or 0x2f) { int un = (int)(w0 >> 17) & 15; tgt = un <= 3 ? 8 + un : un == 4 ? (Pk45Old ? 4 : 12) : un == 5 ? (Pk45Old ? 5 : 13) : -1; }
            else
            {
                int c0 = pm switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => 0 }, sl = pd * 4 + c0;
                tgt = sl switch { 0 => 8, 1 => 9, 2 => 10, 3 => 11, 4 => 4, 5 => 5, 6 => 11, _ => 13 };
            }
            if (tgt >= 0) for (int kk = 0; kk < 4; kk++) { float v = pv[kk]; _pkReg[tgt * 4 + kk] = uns ? Math.Clamp(v, 0, 1) : Math.Clamp(v, -1, 1); }
            if (tgt >= 0) _pkSet |= 1 << tgt;
        }
    }

    private abstract class FpStmt { }
    private sealed class FpCall : FpStmt { public MethodInfo M = null!; public object[] Args = null!; public JN[]? Res; }   // Args: JN or a constant Expression
    private sealed class FpKill : FpStmt { public int Cond; public JN[] Cc = null!; public List<(bool h, int i, JN v)> Store = null!; }

    /// <summary>Compiles a fragment program exactly as RunFpRef runs it. The registers R0-R3 / H0-H7 start cleared (R0 = H0 = 0,0,0,1);
    /// the others start as the arrays hold them (stale values, as the interpreter sees them). At the end R0 and H0-H3 (what the combiners
    /// and the pixel read) and every other written register beyond R3 / H7 are stored back.</summary>
    private static FpJit FpCompile(FpInsn[] fp)
    {
        var pSelf = Expression.Parameter(typeof(NvGeForce), "self"); var pInst = Expression.Parameter(typeof(uint), "inst");
        var pFin = Expression.Parameter(typeof(float[]), "fin"); var pC = Expression.Parameter(typeof(float[]), "c");
        var pFr = Expression.Parameter(typeof(float[]), "fr"); var pFh = Expression.Parameter(typeof(float[]), "fh");
        var b = new JB();
        var Rf = new JN?[256]; var Hf = new JN?[256];
        var dirtyR = new bool[256]; var dirtyH = new bool[256];
        for (int i = 0; i < 16; i++) Rf[i] = b.Const(i == 3 ? 1 : 0);
        for (int i = 0; i < 32; i++) Hf[i] = b.Const(i == 3 ? 1 : 0);
        var cc = new JN[4]; for (int i = 0; i < 4; i++) cc[i] = b.Const(0);
        var finL = new JN?[48]; var cL = new Dictionary<int, JN>();
        JN RegR(int i) => Rf[i] ??= b.Load(Expression.ArrayIndex(pFr, Expression.Constant(i)));
        JN RegH(int i) => Hf[i] ??= b.Load(Expression.ArrayIndex(pFh, Expression.Constant(i)));
        JN Fin(int i) => finL[i] ??= b.Load(Expression.ArrayIndex(pFin, Expression.Constant(i)));
        JN Cst(int i) { if (!cL.TryGetValue(i, out var n)) cL[i] = n = b.Load(Expression.ArrayIndex(pC, Expression.Constant(i))); return n; }
        var stmts = new List<FpStmt>();
        bool halfOut = false;
        var a = new JN[12];
        List<(bool h, int i, JN v)> Snapshot(bool all)
        {
            var l = new List<(bool, int, JN)>();
            for (int i = 0; i < 256; i++)
            {
                if ((all && i < 4) || (dirtyR[i] && i >= 16)) l.Add((false, i, RegR(i)));
                if ((all && i < 16) || (dirtyH[i] && i >= 32)) l.Add((true, i, RegH(i)));
            }
            return l;
        }
        JN CondSel(int cond, JN v, JN pass, JN fail) => cond switch
        {   // CondTest(cond, v) ? pass : fail
            0 => fail, 1 => b.Sel(JCmp.Lt, v, b.Const(0), pass, fail), 2 => b.Sel(JCmp.Eq, v, b.Const(0), pass, fail), 3 => b.Sel(JCmp.Le, v, b.Const(0), pass, fail),
            4 => b.Sel(JCmp.Gt, v, b.Const(0), pass, fail), 5 => b.Sel(JCmp.Ne, v, b.Const(0), pass, fail), 6 => b.Sel(JCmp.Ge, v, b.Const(0), pass, fail), _ => pass,
        };
        bool ended = false;
        for (int k = 0; k < fp.Length && !ended; k++)
        {
            var f = fp[k];
            int op = (int)(f.W0 >> 24) & 0x3f;
            int input = (int)(f.W0 >> 13) & 15;
            void Src(uint w, bool abs, int pos)
            {
                int type = (int)(w & 3);
                for (int c = 0; c < 4; c++)
                {
                    int sw = (int)(w >> (9 + 2 * c)) & 3;
                    JN v;
                    if (type == 2) v = Cst(k * 4 + sw);
                    else if (type == 1) v = Fin(Math.Min(input, 11) * 4 + sw);
                    else { int idx = (int)(w >> 2) & 63; v = (w & 0x100) != 0 ? RegH(idx * 4 + sw) : RegR(idx * 4 + sw); }
                    if (abs) v = b.F(JOp.FAbs, v);
                    if ((w & (1u << 17)) != 0) v = b.Neg(v);
                    a[pos * 4 + c] = v;
                }
            }
            Src(f.W1, (f.W1 & (1u << 29)) != 0, 0);
            Src(f.W2, (f.W2 & (1u << 18)) != 0, 1);
            Src(f.W3, (f.W3 & (1u << 18)) != 0, 2);
            JN z = b.Const(0), one = b.Const(1);
            JN r0 = z, r1 = z, r2 = z, r3 = z;
            void All(JN v) { r0 = r1 = r2 = r3 = v; }
            void Per(Func<int, JN> g) { r0 = g(0); r1 = g(1); r2 = g(2); r3 = g(3); }
            JN[] CallRes(MethodInfo m, params object[] args) { var res = new JN[4]; for (int i = 0; i < 4; i++) res[i] = new JN { Op = JOp.Tmp, Src = Expression.Variable(typeof(float)) }; stmts.Add(new FpCall { M = m, Args = args, Res = res }); return res; }
            switch (op)
            {
                case 0x00: break;
                case 0x01: Per(c => a[c]); break;
                case 0x02: Per(c => b.Mul(a[c], a[4 + c])); break;
                case 0x03: Per(c => b.Add(a[c], a[4 + c])); break;
                case 0x04: Per(c => b.Add(b.Mul(a[c], a[4 + c]), a[8 + c])); break;
                case 0x05: All(b.Add(b.Add(b.Mul(a[0], a[4]), b.Mul(a[1], a[5])), b.Mul(a[2], a[6]))); break;
                case 0x06: All(b.Add(b.Add(b.Add(b.Mul(a[0], a[4]), b.Mul(a[1], a[5])), b.Mul(a[2], a[6])), b.Mul(a[3], a[7]))); break;
                case 0x07: r0 = one; r1 = b.Mul(a[1], a[5]); r2 = a[2]; r3 = a[7]; break;
                case 0x08: Per(c => b.F(JOp.FMin, a[c], a[4 + c])); break;
                case 0x09: Per(c => b.F(JOp.FMax, a[c], a[4 + c])); break;
                case 0x0a: Per(c => b.Sel(JCmp.Lt, a[c], a[4 + c], one, z)); break;
                case 0x0b: Per(c => b.Sel(JCmp.Ge, a[c], a[4 + c], one, z)); break;
                case 0x0c: Per(c => b.Sel(JCmp.Le, a[c], a[4 + c], one, z)); break;
                case 0x0d: Per(c => b.Sel(JCmp.Gt, a[c], a[4 + c], one, z)); break;
                case 0x0e: Per(c => b.Sel(JCmp.Ne, a[c], a[4 + c], one, z)); break;
                case 0x0f: Per(c => b.Sel(JCmp.Eq, a[c], a[4 + c], one, z)); break;
                case 0x10: Per(c => b.Sub(a[c], b.F(JOp.FFloor, a[c]))); break;
                case 0x11: Per(c => b.F(JOp.FFloor, a[c])); break;
                case 0x12:
                {
                    int cond = (int)(f.W1 >> 18) & 7;
                    var ccs = new JN[4]; for (int c = 0; c < 4; c++) ccs[c] = cc[(int)(f.W1 >> (21 + 2 * c)) & 3];
                    bool always = cond == 7, never = cond == 0;
                    if (!always && !never)
                    {   // fold a test whose cc values are all constants
                        bool anyVar = false, constKill = false;
                        foreach (var x in ccs) { if (x.Op != JOp.Const) anyVar = true; else if (CondTest(cond, x.C)) constKill = true; }
                        if (constKill) always = true; else if (!anyVar) never = true;
                    }
                    if (never) continue;
                    stmts.Add(new FpKill { Cond = always ? 7 : cond, Cc = ccs, Store = Snapshot(false) });
                    if (always) ended = true;
                    continue;
                }
                case 0x17: case 0x18: case 0x19: case 0x31:
                {
                    var res = CallRes(MiJTex, Expression.Constant(op), Expression.Constant(f.W0), a[0], a[1], a[2], a[3]);
                    r0 = res[0]; r1 = res[1]; r2 = res[2]; r3 = res[3];
                    break;
                }
                case 0x33:
                {
                    var res = CallRes(MiJBump, Expression.Constant(f.W0), a[0], a[1], a[4], a[5], a[8], a[9], a[10], a[11]);
                    r0 = res[0]; r1 = res[1]; r2 = res[2]; r3 = res[3];
                    break;
                }
                case 0x1a: All(b.Div(one, a[0])); break;
                case 0x1b: All(b.Div(one, b.F(JOp.FSqrt, b.F(JOp.FAbs, a[0])))); break;
                case 0x1c: All(b.F(JOp.FPow, b.Const(2), a[0])); break;
                case 0x1d: All(b.F(JOp.FLog2, a[0])); break;
                case 0x1e:
                {
                    JN d = a[0], s = a[1], p = b.MClamp(a[3], -128f, 128f);
                    r0 = one; r1 = b.F(JOp.FMax, z, d); r2 = b.Sel(JCmp.Gt, d, z, b.F(JOp.FPow, b.F(JOp.FMax, z, s), p), z); r3 = one;
                    break;
                }
                case 0x1f: Per(c => b.Add(b.Mul(a[c], a[4 + c]), b.Mul(b.Sub(one, a[c]), a[8 + c]))); break;
                case 0x20: All(one); break;
                case 0x21: break;
                case 0x22: All(b.F(JOp.FCos, a[0])); break;
                case 0x23: All(b.F(JOp.FSin, a[0])); break;
                case 0x26: All(b.F(JOp.FPow, a[0], a[4])); break;
                case 0x2e: case 0x2f: case 0x27: case 0x13:
                    stmts.Add(new FpCall { M = MiJPack, Args = new object[] { Expression.Constant(op), Expression.Constant(f.W0), a[0], a[1], a[2], a[3] } });
                    if ((f.W0 & 1) != 0) ended = true;
                    continue;
                case 0x3a: Per(c => b.Div(a[c], a[4])); break;
                case 0x15: case 0x16: break;
                default: Per(c => a[c]); break;
            }
            int scale = (int)(f.W2 >> 28) & 7;
            if (scale != 0) { float m = scale switch { 1 => 2, 2 => 4, 3 => 8, 5 => 0.5f, 6 => 0.25f, 7 => 0.125f, _ => 1 }; r0 = b.Mul(r0, m); r1 = b.Mul(r1, m); r2 = b.Mul(r2, m); r3 = b.Mul(r3, m); }
            if ((f.W0 & 0x80000000) != 0) { r0 = b.MClamp(r0, 0, 1); r1 = b.MClamp(r1, 0, 1); r2 = b.MClamp(r2, 0, 1); r3 = b.MClamp(r3, 0, 1); }
            int prec = (int)(f.W0 >> 22) & 3;
            if (prec == 2) { r0 = b.MClamp(r0, -2, 2); r1 = b.MClamp(r1, -2, 2); r2 = b.MClamp(r2, -2, 2); r3 = b.MClamp(r3, -2, 2); }
            int mask = (int)(f.W0 >> 9) & 15;
            bool half = (f.W0 & 0x80) != 0;
            int di = (int)(f.W0 >> 1) & 63;
            var res4 = new[] { r0, r1, r2, r3 };
            int cnd = (int)(f.W1 >> 18) & 7;
            for (int c = 0; c < 4; c++)
            {
                if ((mask & (1 << c)) == 0) continue;
                if (cnd == 0) continue;
                JN ccv = cc[(int)(f.W1 >> (21 + 2 * c)) & 3];
                if (cnd != 7 && ccv.Op == JOp.Const && !CondTest(cnd, ccv.C)) continue;
                bool uncond = cnd == 7 || ccv.Op == JOp.Const;
                JN Put(JN old) => uncond ? res4[c] : CondSel(cnd, ccv, res4[c], old);
                if (half)
                {
                    int hi = (di & 63) * 4 + c; Hf[hi] = Put(RegH(hi)); dirtyH[hi] = true;
                    if ((di & 1) == 0) { int ri = (di >> 1) * 4 + c; Rf[ri] = Put(RegR(ri)); dirtyR[ri] = true; }
                }
                else
                {
                    int ri = (di & 63) * 4 + c; Rf[ri] = Put(RegR(ri)); dirtyR[ri] = true;
                    if (di < 32) { int hi = di * 2 * 4 + c; Hf[hi] = Put(RegH(hi)); dirtyH[hi] = true; }
                }
                if ((f.W0 & 0x100) != 0) cc[c] = Put(cc[c]);
            }
            if (half && di == 0) halfOut = true;
            if (!half && di == 0) halfOut = false;
            if ((f.W0 & 1) != 0) ended = true;
        }
        var final = Snapshot(true);
        // emission
        foreach (var s in stmts)
        {
            if (s is FpCall call) { foreach (var x in call.Args) if (x is JN jn) JE.Count(jn); }
            else if (s is FpKill kill) { foreach (var x in kill.Cc) JE.Count(x); foreach (var x in kill.Store) JE.Count(x.v); }
        }
        foreach (var x in final) JE.Count(x.v);
        var e = new JE();
        foreach (var l in b.Loads) if (l.Uses > 0) e.Get(l);
        var ret = Expression.Label(typeof(bool), "ret");
        var jt = Expression.Field(pSelf, FiJt);
        Expression StoreOf((bool h, int i, JN v) x, Expression v) => Expression.Assign(Expression.ArrayAccess(x.h ? pFh : pFr, Expression.Constant(x.i)), v);
        foreach (var s in stmts)
        {
            if (s is FpCall call)
            {
                var args = new List<Expression> { pInst };
                foreach (var x in call.Args) args.Add(x is JN jn ? e.Get(jn) : (Expression)x);
                e.Body.Add(Expression.Call(pSelf, call.M, args));
                if (call.Res != null)
                    for (int i = 0; i < 4; i++)
                    {
                        var v = (ParameterExpression)call.Res[i].Src!;
                        e.Vars.Add(v); e.Body.Add(Expression.Assign(v, Expression.ArrayIndex(jt, Expression.Constant(i))));
                    }
            }
            else if (s is FpKill kill)
            {
                var vals = kill.Store.ConvertAll(x => e.GetVar(x.v));
                Expression test;
                if (kill.Cond == 7) test = Expression.Constant(true);
                else
                {
                    test = Expression.Constant(false);
                    var cmp = kill.Cond switch { 1 => JCmp.Lt, 2 => JCmp.Eq, 3 => JCmp.Le, 4 => JCmp.Gt, 5 => JCmp.Ne, _ => JCmp.Ge };
                    for (int c = 3; c >= 0; c--)
                    {
                        var x = kill.Cc[c];
                        Expression t = x.Op == JOp.Const ? Expression.Constant(CondTest(kill.Cond, x.C)) : e.Cond(cmp, e.Get(x), Expression.Constant(0f));
                        test = c == 3 ? t : Expression.OrElse(t, test);
                    }
                }
                var blk = new List<Expression>();
                for (int i = 0; i < vals.Count; i++) blk.Add(StoreOf(kill.Store[i], vals[i]));
                blk.Add(Expression.Return(ret, Expression.Constant(false)));
                e.Body.Add(Expression.IfThen(test, Expression.Block(blk)));
            }
        }
        var fv = final.ConvertAll(x => e.GetVar(x.v));
        for (int i = 0; i < fv.Count; i++) e.Body.Add(StoreOf(final[i], fv[i]));
        e.Body.Add(Expression.Label(ret, Expression.Constant(true)));
        var fn = Expression.Lambda<FpFn>(Expression.Block(typeof(bool), e.Vars, e.Body), "nvfp", new[] { pSelf, pInst, pFin, pC, pFr, pFh }).Compile();
        return new FpJit { Fn = fn, HalfOut = halfOut };
    }

    private float[]? _fpDiffSave;

    /// <summary>X86_NVFPDIFF: the compiled program against RunFpRef for the same pixel, from the same register state.</summary>
    private bool RunFpDiff(FpJit j, uint inst, int px, int py)
    {
        var sv = _fpDiffSave ??= new float[256 * 2 * 2 + 64 * 2 + 32 * 2 + 4];
        Array.Copy(_fr, 0, sv, 0, 256); Array.Copy(_fh, 0, sv, 256, 256); Array.Copy(_pkReg, 0, sv, 512, 64); int pkSet0 = _pkSet;
        bool okR = RunFpRef(inst, px, py);
        Array.Copy(_fr, 0, sv, 576, 256); Array.Copy(_fh, 0, sv, 832, 256); Array.Copy(_pkReg, 0, sv, 1088, 64); Array.Copy(_pk, 0, sv, 1152, 32);
        int pkSetR = _pkSet; bool halfR = _fpHalfOut;
        Array.Copy(sv, 0, _fr, 0, 256); Array.Copy(sv, 256, _fh, 0, 256); Array.Copy(sv, 512, _pkReg, 0, 64); _pkSet = pkSet0;
        if (_fpPacks) { Array.Clear(_pk); _pkSet = 0; }
        bool okC = j.Fn(this, inst, _fin, _rs.FpConst, _fr, _fh);
        _fpHalfOut = j.HalfOut;
        string? bad = null;
        if (okR != okC) bad = $"kill {!okR} vs {!okC}";
        for (int i = 16; i < 256 && bad == null; i++) if (!FEq(sv[576 + i], _fr[i])) bad = $"R[{i}] {sv[576 + i]:R} vs {_fr[i]:R}";
        for (int i = 32; i < 256 && bad == null; i++) if (!FEq(sv[832 + i], _fh[i])) bad = $"H[{i}] {sv[832 + i]:R} vs {_fh[i]:R}";
        if (okR && bad == null)
        {
            if (halfR != _fpHalfOut) bad = $"halfout {halfR} vs {_fpHalfOut}";
            for (int i = 0; i < 4 && bad == null; i++) if (!FEq(sv[576 + i], _fr[i])) bad = $"R[{i}] {sv[576 + i]:R} vs {_fr[i]:R}";
            for (int i = 0; i < 16 && bad == null; i++) if (!FEq(sv[832 + i], _fh[i])) bad = $"H[{i}] {sv[832 + i]:R} vs {_fh[i]:R}";
            if (bad == null && _fpPacks)
            {
                if (pkSetR != _pkSet) bad = $"pkset {pkSetR:X} vs {_pkSet:X}";
                for (int i = 0; i < 64 && bad == null; i++) if (!FEq(sv[1088 + i], _pkReg[i])) bad = $"pkreg[{i}]";
                for (int i = 0; i < 32 && bad == null; i++) if (!FEq(sv[1152 + i], _pk[i])) bad = $"pk[{i}]";
            }
        }
        if (bad != null)
            throw new InvalidOperationException($"[nvjit] fragment program mismatch at {px},{py}: {bad}; program {string.Join(" ", Array.ConvertAll(_fp, f => $"{f.W0:X8} {f.W1:X8} {f.W2:X8} {f.W3:X8}"))}");
        return okC;
    }
}
