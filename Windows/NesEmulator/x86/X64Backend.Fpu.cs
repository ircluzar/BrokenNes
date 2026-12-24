// x64 megasprint: lane FPU's file (stub and worked example by lane core, 2026-12-21; lane L7 from 2026-12-22).
// THE CONTRACT is at the top of X64Backend.Core.cs: read it first (7: helpers). Reference: the interpreter's x87 (I386.Fpu.cs: 80-bit
// registers, arithmetic in IEEE double round to nearest whatever the control word says, IE / ZE / OE only) and the fast paths of
// I386.FpuJit.cs (FPUFAST2, the default: same model code, so the same guest results).
//
// WHAT IS HERE
//   1. Every x87 form through one helper (HFpu: the IL's DK_FPU case without its fast paths). This is the compile-time fallback of
//      every form below, and the only path with X86_X64FPU=helper.
//   2. NATIVE forms: lane R-FPU's proven SSE2 / integer recipes (X64FpuRecipes.cs; reports/R-FPU.md: 20.2 G vectors against the real
//      interpreter, 0 differences), wired to the core's contract. A recipe checks first and commits after; whatever it is not proven
//      for (NaN operands, infinite / NaN results, stack faults, unmasked exceptions, unnormals, a pending exception, CR0.EM / TS) leaves
//      through c.Restart BEFORE anything is written: the interpreter runs the instruction (counted by the core as FPU/Guard).
//   3. MMX through one helper (HMmx: the IL's DK_MMX case).
//
// WHERE THE x87 STATE IS (the hard part; REQUEST 1 in reports/L7.md asks for a pinned block instead)
//   The scalars (_ftop, _fempty, _ftagValid, _fcw, _fsw, _fip, _fcs, _fdp, _fds, _fop, Cr0) are fields of the CPU object, which is not
//   pinned and cannot be (it holds references). Native code reaches them as [object + field offset], with the object's address read
//   from the slot of a weak GC handle at the start of every native x87 instruction. That address is valid for as long as the thread
//   stays in native code, because the dispatcher enters a block WITHOUT a GC transition (X64Runtime.EnterFast): the collector cannot
//   run, so the object cannot move, until the block returns. With X86_X64RUN=gc (a block entered in preemptive mode) that is not
//   true, so x87 then goes through the helper only (said once on stderr). Checked when a CPU's pins are made: the handle slot holds
//   the object's address, the field offsets are the same twice in a row, the arrays are within 2 GB of each other.
//   The arrays (_fm, _fe, _fd, _fdM, _fdE, SegSel) are pinned per CPU for its life (FpuPin) and addressed absolutely: a compiled
//   block belongs to one CPU (X86_JITCACHE regions never reach this backend), so the addresses are constants of its code.
//
// REGISTERS OF A NATIVE x87 INSTRUCTION: the recipes need two bases, six scratch registers and RCX; the core gives four temporaries.
//   So the full forms store RAX RCX RDX RBX RSI RDI in the X-record's spill slots 0..5 and load them back at the end (and on the slow
//   path, before c.Restart). Slot 6 keeps the effective address for the operand pointer (_fdp). The control forms (FNSTSW AX / m16,
//   FNSTCW, FLDCW, FNCLEX) need only the temporaries: no spill.
//
// SWITCHES (all read only with X86_BACKEND=x64; nothing here runs on the default backend):
//   X86_X64FPU=helper      no native x87 (point 1 only)
//   X86_X64DENY names      fpu-native (all), fpu-arith, fpu-cmp, fpu-load, fpu-store, fpu-int, fpu-misc, fpu-ctl (one family), mmx-helper
//   X86_X64FPUMUT=<n>      TEST ONLY, a planted mutant the fuzzer must catch: 1..10 = lane R-FPU's deliberately wrong recipe n;
//                          101 = a wrong _fop, 102 = RBX not loaded back after a full form, 103 = a wrong _fdp, 104 = FNSTSW AX writes EAX
//
// HANDLER SIGNATURE:  private static bool EmitXxx(Ctx c)   registered in RegisterFpu with Register(DK_XXX, EmitXxx).
// HELPER SIGNATURE:   private static int HXxx(I386 cpu, BlockInfo b, int k, ref long cyc)   registered with RegisterHelper(id, &HXxx);
//                     ids 160..223 are this lane's. Returns HOk / HFail / HLeave.
//
// THIS LANE'S KINDS:
//   DK_FPU (34)   D8..DF (Op = the low 3 bits of the opcode, Reg / Rm / Mod of the ModRM byte)
//   DK_MMX (38)   MMX / SSE forms the decoder knows: through the helper

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NesEmulator.X86;

public sealed unsafe partial class I386
{
    private sealed unsafe partial class X64Backend
    {
        private const int HidFpu = 160, HidMmx = 161;
        /// <summary>The spill slot that keeps the effective address of a memory form (for _fdp).</summary>
        private const int FpuEaSlot = 6;

        /// <summary>X86_X64FPU=helper: every x87 instruction through the helper.</summary>
        private static readonly bool FpuHelperOnly = Environment.GetEnvironmentVariable("X86_X64FPU") == "helper";
        /// <summary>X86_X64FPUMUT: a planted wrong recipe (test only).</summary>
        private static readonly int FpuMutant = int.TryParse(Environment.GetEnvironmentVariable("X86_X64FPUMUT"), out int fm) ? fm : 0;

        // ---- counters: index = (register form: 64) | ESC << 3 | reg
        /// <summary>Compile time: sites compiled natively / through the helper, and why a site went to the helper.</summary>
        internal static readonly long[] FpuSitesNative = new long[128], FpuSitesHelper = new long[128];
        internal enum FpuWhy { Form, Switch, RunGc, NoCpu, Pins, Addr16, MemShape, M80, Count }
        internal static readonly long[] FpuHelperWhy = new long[(int)FpuWhy.Count];
        /// <summary>Run time: helper calls per form (CPU thread), and with X86_X64COUNT the native completions per form.</summary>
        internal static readonly long[] FpuHelperRun = new long[128];
        internal static readonly long* FpuNativeRun = (long*)NativeMemory.AllocZeroed(128 * sizeof(long));
        internal static long MmxHelperRun;
        private static int _fpuSaid;
        private static Func<string>? _fpuExtra, _fpuPrev;

        partial void RegisterFpu()
        {
            RegisterHelper(HidFpu, &HFpu);
            RegisterHelper(HidMmx, &HMmx);
            Register(DK_FPU, EmitFpu);
            Register(DK_MMX, EmitMmx);
            if (FpuMutant != 0)
            {
                X64FpuRecipes.TestMutant = FpuMutant;
                Console.Error.WriteLine($"x86 x64 backend: X86_X64FPUMUT={FpuMutant}: a deliberately WRONG x87 recipe is planted (test only)");
            }
        }

        private static string FpuFormName(int ix)
        {
            int esc = ix >> 3 & 7, reg = ix & 7;
            return $"D{(char)(esc < 2 ? '8' + esc : 'A' + esc - 2)}{((ix & 64) != 0 ? "r" : "m")}/{reg}";
        }

        /// <summary>The x87 lines of a run's report (chained behind the core's FormSummary when an x87 site is compiled).</summary>
        internal static string FpuSummary()
        {
            var sb = new System.Text.StringBuilder();
            long nat = 0, hlp = 0;
            for (int i = 0; i < 128; i++) { nat += Interlocked.Read(ref FpuSitesNative[i]); hlp += Interlocked.Read(ref FpuSitesHelper[i]); }
            sb.Append($"x86 x64 x87 sites compiled: native {nat}, helper {hlp} ({(nat + hlp == 0 ? 0 : 100.0 * nat / (nat + hlp)):F2}% native)");
            sb.Append("; helper sites by reason:");
            for (int w = 0; w < (int)FpuWhy.Count; w++) { long v = Interlocked.Read(ref FpuHelperWhy[w]); if (v > 0) sb.Append($" {(FpuWhy)w}={v}"); }
            sb.Append("; helper sites by form:");
            foreach (var (i, v) in Enumerable.Range(0, 128).Select(i => (i, v: Interlocked.Read(ref FpuSitesHelper[i]))).Where(x => x.v > 0).OrderByDescending(x => x.v)) sb.Append($" {FpuFormName(i)}={v}");
            sb.AppendLine();
            long hr = 0; for (int i = 0; i < 128; i++) hr += FpuHelperRun[i];
            sb.Append($"x86 x64 x87 run: helper calls {hr}, MMX helper calls {MmxHelperRun}; helper calls by form:");
            foreach (var (i, v) in Enumerable.Range(0, 128).Select(i => (i, v: FpuHelperRun[i])).Where(x => x.v > 0).OrderByDescending(x => x.v).Take(24)) sb.Append($" {FpuFormName(i)}={v}");
            if (_fpuLastPin != null && _fpuLastPin.TryGetTarget(out var lp) && lp.Obj.IsAllocated)
            {
                nint now = *(nint*)lp.Slot;
                sb.Append($"; the CPU object of the last pins: {(now == 0 ? "collected" : now == lp.ObjAt0 ? "where it was when they were made" : "MOVED since they were made (native x87 followed it through the handle slot)")}");
            }
            if (CountOn)
            {
                long nr = 0; for (int i = 0; i < 128; i++) nr += FpuNativeRun[i];
                sb.AppendLine();
                sb.Append($"x86 x64 x87 native instructions run (X86_X64COUNT): {nr} ({(nr + hr == 0 ? 0 : 100.0 * nr / (nr + hr)):F2}% of native + helper; the slow exits of native forms are the core's FPU/Guard interpreter steps); by form:");
                foreach (var (i, v) in Enumerable.Range(0, 128).Select(i => (i, v: FpuNativeRun[i])).Where(x => x.v > 0).OrderByDescending(x => x.v)) sb.Append($" {FpuFormName(i)}={v}");
            }
            return sb.ToString();
        }

        /// <summary>(Every backend's constructor sets X64Rt.Extra to the core's FormSummary: put this lane's lines behind whatever is there.)</summary>
        private static void FpuHookSummary()
        {
            return;   // TRIAL join: the core's constructor prints FpuSummary (see X64Backend.Core.cs)
#pragma warning disable CS0162
            var cur = X64Rt.Extra;
            if (cur != null && ReferenceEquals(cur, _fpuExtra)) return;
            _fpuPrev = cur;
            X64Rt.Extra = _fpuExtra ??= () => (_fpuPrev != null ? _fpuPrev() + Environment.NewLine : "") + FpuSummary();
        }

        // ================================================================================================================ the pins
        /// <summary>What native x87 code needs to know about one CPU: the weak handle whose slot holds the object's address, and the
        /// pinned arrays. Lives as long as the CPU (ConditionalWeakTable); the finalizer frees the handles.</summary>
        private sealed class FpuPin
        {
            public GCHandle Obj, Fm, Fe, Fd, FdM, FdE, Sel;
            public nint Slot, FmAt, SelAt, ObjAt0;   // (ObjAt0: where the object was when the pins were made: the report says if it moved)
            public int DFe, DFd, DFdM, DFdE;
            public string? Why;
            ~FpuPin()
            {
                if (Obj.IsAllocated) Obj.Free(); if (Fm.IsAllocated) Fm.Free(); if (Fe.IsAllocated) Fe.Free(); if (Fd.IsAllocated) Fd.Free();
                if (FdM.IsAllocated) FdM.Free(); if (FdE.IsAllocated) FdE.Free(); if (Sel.IsAllocated) Sel.Free();
            }
        }
        private static readonly ConditionalWeakTable<I386, FpuPin> _fpuPins = new();
        private static WeakReference<FpuPin>? _fpuLastPin;
        /// <summary>Field offsets inside an I386 object (from the object's address = what a handle slot holds); 0 = not measured yet.</summary>
        private static int _oEmpty, _oTop, _oTagValid, _oFcw, _oFsw, _oFip, _oFcs, _oFdp, _oFds, _oFop, _oCr0;
        private static string? _fpuOfsWhy;
        private static readonly object _fpuOfsLock = new();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static nint ObjAddr(I386 cpu) => Unsafe.As<I386, nint>(ref cpu);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MeasureOfs(I386 cpu, int* o)
        {
            nint b = ObjAddr(cpu);
            o[0] = (int)((nint)Unsafe.AsPointer(ref cpu._fempty) - b); o[1] = (int)((nint)Unsafe.AsPointer(ref cpu._ftop) - b);
            o[2] = (int)((nint)Unsafe.AsPointer(ref cpu._ftagValid) - b); o[3] = (int)((nint)Unsafe.AsPointer(ref cpu._fcw) - b);
            o[4] = (int)((nint)Unsafe.AsPointer(ref cpu._fsw) - b); o[5] = (int)((nint)Unsafe.AsPointer(ref cpu._fip) - b);
            o[6] = (int)((nint)Unsafe.AsPointer(ref cpu._fcs) - b); o[7] = (int)((nint)Unsafe.AsPointer(ref cpu._fdp) - b);
            o[8] = (int)((nint)Unsafe.AsPointer(ref cpu._fds) - b); o[9] = (int)((nint)Unsafe.AsPointer(ref cpu._fop) - b);
            o[10] = (int)((nint)Unsafe.AsPointer(ref cpu.Cr0) - b);
            o[11] = ObjAddr(cpu) == b ? 1 : 0;   // (the object did not move meanwhile)
        }
        /// <summary>The field offsets, measured until two consecutive measurements agree (a collection may move the object in between).</summary>
        private static bool FpuOffsets(I386 cpu)
        {
            lock (_fpuOfsLock)
            {
                if (_oTop != 0) return true;
                if (_fpuOfsWhy != null) return false;
                int* a = stackalloc int[12], b = stackalloc int[12];
                for (int t = 0; t < 16; t++)
                {
                    MeasureOfs(cpu, a); MeasureOfs(cpu, b);
                    bool same = a[11] == 1 && b[11] == 1;
                    for (int i = 0; i < 11 && same; i++) same = a[i] == b[i] && a[i] >= 8 && a[i] < 1 << 20 && (a[i] & 3) == 0;
                    if (!same) continue;
                    _oEmpty = a[0]; _oTagValid = a[2]; _oFcw = a[3]; _oFsw = a[4]; _oFip = a[5]; _oFcs = a[6]; _oFdp = a[7]; _oFds = a[8]; _oFop = a[9]; _oCr0 = a[10];
                    Volatile.Write(ref _oTop, a[1]);
                    return true;
                }
                _fpuOfsWhy = "the x87 field offsets could not be measured";
                return false;
            }
        }

        private static FpuPin MakePin(I386 cpu)
        {
            var p = new FpuPin();
            if (!FpuOffsets(cpu)) { p.Why = _fpuOfsWhy; return p; }
            p.Obj = GCHandle.Alloc(cpu, GCHandleType.Weak);
            p.Slot = GCHandle.ToIntPtr(p.Obj);
            bool slotOk = false;
            for (int t = 0; t < 16 && !slotOk; t++) { nint b = ObjAddr(cpu); slotOk = *(nint*)p.Slot == b && ObjAddr(cpu) == b; }
            p.ObjAt0 = *(nint*)p.Slot;
            if (!slotOk) { p.Why = "a GC handle's slot does not hold the object's address on this runtime"; return p; }
            p.Fm = GCHandle.Alloc(cpu._fm, GCHandleType.Pinned); p.Fe = GCHandle.Alloc(cpu._fe, GCHandleType.Pinned);
            p.Fd = GCHandle.Alloc(cpu._fd, GCHandleType.Pinned); p.FdM = GCHandle.Alloc(cpu._fdM, GCHandleType.Pinned);
            p.FdE = GCHandle.Alloc(cpu._fdE, GCHandleType.Pinned); p.Sel = GCHandle.Alloc(cpu.SegSel, GCHandleType.Pinned);
            p.FmAt = p.Fm.AddrOfPinnedObject(); p.SelAt = p.Sel.AddrOfPinnedObject();
            long dFe = (long)p.Fe.AddrOfPinnedObject() - p.FmAt, dFd = (long)p.Fd.AddrOfPinnedObject() - p.FmAt,
                dFdM = (long)p.FdM.AddrOfPinnedObject() - p.FmAt, dFdE = (long)p.FdE.AddrOfPinnedObject() - p.FmAt;
            const long lim = 0x7fff0000;
            if (Math.Abs(dFe) > lim || Math.Abs(dFd) > lim || Math.Abs(dFdM) > lim || Math.Abs(dFdE) > lim) { p.Why = "the x87 arrays are more than 2 GB apart"; return p; }
            p.DFe = (int)dFe; p.DFd = (int)dFd; p.DFdM = (int)dFdM; p.DFdE = (int)dFdE;
            _fpuLastPin = new WeakReference<FpuPin>(p);
            return p;
        }

        // ================================================================================================================ the forms
        private enum FF : byte { None, ArithReg, ArithMem, CmpReg, FldMem, FldSt, FldConst, FstMem, FistMem, FstSt, Fxch, Chs, Abs, Xam, Ffree, IncStp, DecStp, Sqrt, Rndint,
            Fnstsw, Fnstcw, Fldcw, Fnclex }

        /// <summary>FLD1 / FLDL2T / FLDL2E / FLDPI / FLDLG2 / FLDLN2 / FLDZ: the interpreter's FConst pairs (I386.Fpu.cs).</summary>
        private static readonly (ulong m, ushort e)[] FpuConst =
        {
            (0x8000000000000000UL, 0x3fff), (0xd49a784bcd1b8afeUL, 0x4000), (0xb8aa3b295c17f0bcUL, 0x3fff), (0xc90fdaa22168c235UL, 0x4000),
            (0x9a209a84fbcff799UL, 0x3ffd), (0xb17217f7d1cf79acUL, 0x3ffe), (0, 0),
        };

        /// <summary>Which recipe a form has (None: the helper), with its memory operand (bytes, kind, a store) and the deny name of its family.</summary>
        private static FF FpuForm(int esc, int reg, int rm, bool mem, out int bytes, out bool write, out X64FpuMem kind, out string family)
        {
            bytes = 0; write = false; kind = X64FpuMem.M32Real; family = "fpu-misc";
            if (mem)
            {
                switch (esc)
                {
                    case 0: case 2: case 4: case 6:
                        kind = esc == 0 ? X64FpuMem.M32Real : esc == 2 ? X64FpuMem.M32Int : esc == 4 ? X64FpuMem.M64Real : X64FpuMem.M16Int;
                        bytes = esc == 4 ? 8 : esc == 6 ? 2 : 4; family = reg is 2 or 3 ? "fpu-cmp" : "fpu-arith";
                        return FF.ArithMem;
                    case 1:
                        bytes = 4; kind = X64FpuMem.M32Real;
                        if (reg == 0) { family = "fpu-load"; return FF.FldMem; }
                        if (reg is 2 or 3) { family = "fpu-store"; write = true; return FF.FstMem; }
                        bytes = 2; family = "fpu-ctl";
                        if (reg == 5) return FF.Fldcw;
                        if (reg == 7) { write = true; return FF.Fnstcw; }
                        return FF.None;                                          // FLDENV, FNSTENV
                    case 3:
                        bytes = 4; kind = X64FpuMem.M32Int;
                        if (reg == 0) { family = "fpu-load"; return FF.FldMem; }
                        if (reg is 2 or 3) { family = "fpu-int"; write = true; return FF.FistMem; }
                        bytes = 10; kind = X64FpuMem.M80;                       // (a 10-byte operand: EmitFpu adds the guards for bytes 8 and 9)
                        if (reg == 5) { family = "fpu-load"; return FF.FldMem; }
                        if (reg == 7) { family = "fpu-store"; write = true; return FF.FstMem; }
                        return FF.None;                                          // FISTTP
                    case 5:
                        bytes = 8; kind = X64FpuMem.M64Real;
                        if (reg == 0) { family = "fpu-load"; return FF.FldMem; }
                        if (reg is 2 or 3) { family = "fpu-store"; write = true; return FF.FstMem; }
                        if (reg == 7) { bytes = 2; write = true; family = "fpu-ctl"; return FF.Fnstsw; }
                        return FF.None;                                          // FISTTP, FRSTOR, FNSAVE
                    default:
                        bytes = 2; kind = X64FpuMem.M16Int;
                        if (reg == 0) { family = "fpu-load"; return FF.FldMem; }
                        if (reg is 2 or 3) { family = "fpu-int"; write = true; return FF.FistMem; }
                        bytes = 8; kind = X64FpuMem.M64Int;
                        if (reg == 5) { family = "fpu-load"; return FF.FldMem; }
                        if (reg == 7) { family = "fpu-int"; write = true; return FF.FistMem; }
                        return FF.None;                                          // FISTTP, FBLD, FBSTP
                }
            }
            switch (esc)
            {
                case 0:
                    if (reg is 2 or 3) { family = "fpu-cmp"; return FF.CmpReg; }
                    family = "fpu-arith"; return FF.ArithReg;
                case 4: case 6:
                    if (reg is 2 or 3) { if (esc == 6 && reg == 3 && rm == 1) { family = "fpu-cmp"; return FF.CmpReg; } return FF.None; }   // FCOMPP; the DC / DE aliases: helper
                    family = "fpu-arith"; return FF.ArithReg;
                case 1:
                    switch (reg)
                    {
                        case 0: family = "fpu-load"; return FF.FldSt;
                        case 1: return FF.Fxch;
                        case 4: if (rm == 0) return FF.Chs; if (rm == 1) return FF.Abs; family = "fpu-cmp"; return rm == 4 ? FF.CmpReg : rm == 5 ? FF.Xam : FF.None;
                        case 5: family = "fpu-load"; return rm < 7 ? FF.FldConst : FF.None;
                        case 6: return rm == 6 ? FF.DecStp : rm == 7 ? FF.IncStp : FF.None;
                        case 7: return rm == 2 ? FF.Sqrt : rm == 4 ? FF.Rndint : FF.None;
                        default: return FF.None;                                 // FNOP, the FSTP ST(i) alias
                    }
                case 2: family = "fpu-cmp"; return reg == 5 && rm == 1 ? FF.CmpReg : FF.None;                                             // FUCOMPP; FCMOVcc: helper
                case 3: family = "fpu-ctl"; return reg == 4 && rm == 2 ? FF.Fnclex : FF.None;                                             // FNINIT, FCMOVNcc, FCOMI ...: helper
                case 5:
                    if (reg == 0) return FF.Ffree;
                    if (reg is 2 or 3) { family = "fpu-store"; return FF.FstSt; }
                    if (reg is 4 or 5) { family = "fpu-cmp"; return FF.CmpReg; }
                    return FF.None;
                default:
                    if (reg == 0) return FF.Ffree;
                    if (reg == 4 && rm == 0) { family = "fpu-ctl"; return FF.Fnstsw; }
                    return FF.None;
            }
        }

        /// <summary>Does the core's memory service test no segment limit for this segment (as its `flat || hi` in X64Backend.Mem.cs MemAt)?
        /// Then an operand longer than the 8 bytes the service takes needs only the page test.</summary>
        private static bool FpuSegNoLimit(Ctx c, int seg)
        {
            var sp = c.Spec;
            if (sp == null || (uint)seg >= 6) return false;
            uint bs = sp.Base[seg], span = sp.Span[seg], lo = sp.Lo[seg];
            bool flat = lo == 0 && span == 0xffffffffu && (bs & 0xfff) == 0;
            bool hi = M7Lo && !M7LoMut && bs == 0 && lo != 0 && lo <= LoPages << 12 && lo + span == 0xffffffffu;
            return flat || hi;
        }

        private static readonly X64R[] FpuSaved = { X64R.RAX, X64R.RCX, X64R.RDX, X64R.RBX, X64R.RSI, X64R.RDI };

        /// <summary>
        /// One x87 instruction. Native when its form has a proven recipe and nothing at compile time speaks against it (else the helper,
        /// counted with the reason): the memory operand's guards (the core's c.MemOperand), the recipe's own guard (CR0.EM / TS, a pending
        /// exception), the recipe (every unproven case -> c.Restart, nothing written), then FpuBody's instruction / operand pointers.
        /// The interpreter writes the pointers first; a native instruction that completes has written the same values, and one that
        /// restarts has written nothing.
        /// </summary>
        private static bool EmitFpu(Ctx c)
        {
            FpuHookSummary();
            var e = c.E; var a = c.A;
            bool mem = e.Mod != 3;
            int esc = e.Op & 7, reg = e.Reg, rm = e.Rm;
            int ix = (mem ? 0 : 64) | esc << 3 | reg;
            FF f = FpuForm(esc, reg, rm, mem, out int bytes, out bool write, out var kind, out string family);
            FpuWhy why = FpuWhy.Form;
            FpuPin? pin = null;
            if (f == FF.None) why = FpuWhy.Form;
            else if (FpuHelperOnly || c.Denied("fpu-native") || c.Denied(family)) { why = FpuWhy.Switch; f = FF.None; }
            else if (RunGc)
            {
                why = FpuWhy.RunGc; f = FF.None;
                if (Interlocked.Exchange(ref _fpuSaid, 1) == 0) Console.Error.WriteLine("x86 x64 backend: X86_X64RUN=gc: x87 goes through the helper only (native x87 needs the CPU object to stay where it is while a block runs)");
            }
            else if (c.Cpu == null) { why = FpuWhy.NoCpu; f = FF.None; }
            else if (mem && e.A16) { why = FpuWhy.Addr16; f = FF.None; }          // (the interpreter reads an 8-byte operand in two pieces that wrap at 64 KB)
            else if (mem && !c.MemCan(e.Seg)) { why = FpuWhy.MemShape; f = FF.None; }
            else if (bytes == 10 && !FpuSegNoLimit(c, e.Seg)) { why = FpuWhy.M80; f = FF.None; }
            else
            {
                pin = _fpuPins.GetValue(c.Cpu, MakePin);
                if (pin.Why != null)
                {
                    why = FpuWhy.Pins; f = FF.None;
                    if (Interlocked.Exchange(ref _fpuSaid, 1) == 0) Console.Error.WriteLine($"x86 x64 backend: no native x87 for this CPU ({pin.Why}): the helper is used (counted)");
                }
            }
            if (f == FF.None)
            {
                Interlocked.Increment(ref FpuSitesHelper[ix]); Interlocked.Increment(ref FpuHelperWhy[(int)why]);
                c.FlagsTouched();        // (FCOMI / FNSTSW AX + SAHF ...: the helper may change the flags and the registers)
                c.Helper(HidFpu);
                return true;
            }
            Interlocked.Increment(ref FpuSitesNative[ix]);

            // FpuBody: which forms wait for a pending exception, and which write the instruction / operand pointers
            bool nowait = (mem && esc is 1 or 5 && reg is 6 or 7) || (!mem && esc is 3 or 7 && reg == 4);
            bool control = nowait || (mem && esc == 1 && reg is 4 or 5) || (mem && esc == 5 && reg == 4);
            bool light = f is FF.Fnstsw or FF.Fnstcw or FF.Fldcw or FF.Fnclex;
            if (light != control) throw new InvalidOperationException("x64 fpu: a control form without its recipe class");
            const X64R Obj = Ctx.T0, Arr = Ctx.T1;
            var lay = new X64FpuLayout
            {
                Base = Obj, ArrBase = light ? Obj : Arr, Fm = 0, Fe = pin!.DFe, Fd = pin.DFd, FdM = pin.DFdM, FdE = pin.DFdE,
                Empty = _oEmpty, Top = _oTop, TagValid = _oTagValid, Fcw = _oFcw, Fsw = _oFsw, Fip = _oFip, Fcs = _oFcs, Fdp = _oFdp, Fds = _oFds, Fop = _oFop, Cr0 = _oCr0,
            };

            X64M m = default;
            if (mem)
            {
                if (!control) { c.Ea(Ctx.T0); a.MovMR(4, St(XSpill + 8 * FpuEaSlot), Ctx.T0); }
                if (!c.MemOperand(Math.Min(bytes, 8), write, out m)) throw new InvalidOperationException("x64 fpu: MemOperand said no after MemCan said yes");
                if (bytes == 10)
                {   // m80: the core's service has guarded bytes 0..7 (a segment without a limit test: FpuSegNoLimit). Bytes 8 and 9 are on the
                    // same page (so the same translation, the same rights, plain RAM) when the first byte's page offset is at most FF6h, and a
                    // store needs their 64-byte line free of compiled code too. Else the interpreter runs the instruction.
                    a.MovRR(4, Ctx.T2, Ctx.T3); a.AluRI(X64Alu.And, 4, Ctx.T2, 0xfff); a.AluRI(X64Alu.Cmp, 4, Ctx.T2, 0xff6);
                    c.GuardJcc(X64Cc.A, X64Why.MemSlow);
                    if (write)
                    {
                        a.MovRM(8, Ctx.T1, St(HotState.OfsCodeMark));
                        a.Lea(4, Ctx.T2, new X64M(Ctx.T3, 9)); a.ShiftRI(X64Sh.Shr, 4, Ctx.T2, 6);
                        a.AluMI(X64Alu.Cmp, 1, new X64M(Ctx.T1, Ctx.T2, 1), 0);
                        c.GuardJcc(X64Cc.NE, X64Why.CodeLine);
                    }
                }
            }
            if (GuardForce) a.Jmp(c.Restart(X64Why.Forced));

            if (light)
            {   // the control forms: T1 and T2 are the recipe's scratch, nothing is spilled, the slow path is the restart itself
                var rl = new X64FpuRecipes(a, lay, new X64FpuRegs(X64R.RDX, X64R.RBX, X64R.RSI, X64R.RDI, Ctx.T2, Ctx.T1, 0, 1, 2));   // (only T and D are used by these four)
                int slow = c.Restart(X64Why.Guard);
                a.MovRI(8, Obj, pin.Slot); a.MovRM(8, Obj, new X64M(Obj));
                rl.Guard(slow, !nowait);
                switch (f)
                {
                    case FF.Fnstsw:
                        rl.Fnstsw(Ctx.T2);
                        if (mem) a.MovMR(2, m, Ctx.T2); else a.MovRR(FpuMutant == 104 ? 4 : 2, X64R.RAX, Ctx.T2);
                        break;
                    case FF.Fnstcw: rl.Fnstcw(Ctx.T2); a.MovMR(2, m, Ctx.T2); break;
                    case FF.Fldcw: a.MovzxRM(4, Ctx.T3, 2, m); rl.Fldcw(Ctx.T3, slow); break;
                    default: rl.Fnclex(); break;
                }
                rl.Flush();
                FpuCount(a, ix);
                return true;
            }

            for (int i = 0; i < FpuSaved.Length; i++) a.MovMR(8, St(XSpill + 8 * i), FpuSaved[i]);
            a.MovRI(8, Obj, pin.Slot); a.MovRM(8, Obj, new X64M(Obj));
            a.MovRI(8, Arr, pin.FmAt);
            var r = new X64FpuRecipes(a, lay, new X64FpuRegs(X64R.RDX, X64R.RBX, X64R.RSI, X64R.RDI, Ctx.T2, X64R.RAX, 0, 1, 2));
            int slowL = a.NewLabel(), done = a.NewLabel();
            r.Guard(slowL, true);
            switch (f)
            {
                case FF.ArithReg: r.ArithReg(esc, reg, rm, slowL); break;
                case FF.ArithMem: r.ArithMem(kind, reg, m, slowL); break;
                case FF.CmpReg:
                    if (esc == 0) r.CompareReg(rm, false, reg == 3 ? 1 : 0, slowL);
                    else if (esc == 5) r.CompareReg(rm, true, reg == 5 ? 1 : 0, slowL);
                    else if (esc == 6) r.CompareReg(1, false, 2, slowL);          // FCOMPP
                    else if (esc == 2) r.CompareReg(1, true, 2, slowL);           // FUCOMPP
                    else r.CompareReg(-1, false, 0, slowL);                       // FTST
                    break;
                case FF.FldMem: r.FldMem(kind, m, slowL); break;
                case FF.FldSt: r.FldSt(rm, slowL); break;
                case FF.FldConst: r.FldConst(FpuConst[rm].m, FpuConst[rm].e, slowL); break;
                case FF.FstMem: r.FstMem(kind, m, reg == 3 || kind == X64FpuMem.M80, slowL); break;
                case FF.FistMem: r.FistMem(bytes * 8, m, reg != 2, slowL); break;
                case FF.FstSt: r.FstSt(rm, reg == 3, slowL); break;
                case FF.Fxch: r.Fxch(rm, true, slowL); break;
                case FF.Chs: r.FchsFabs(false, true, slowL); break;
                case FF.Abs: r.FchsFabs(true, true, slowL); break;
                case FF.Xam: r.Fxam(); break;
                case FF.Ffree: r.Ffree(rm, esc == 7); break;
                case FF.IncStp: r.FincDecStp(true); break;
                case FF.DecStp: r.FincDecStp(false); break;
                case FF.Sqrt: r.Fsqrt(slowL); break;
                case FF.Rndint: r.Frndint(slowL); break;
                default: throw new InvalidOperationException("x64 fpu: form " + f);
            }
            // FpuBody's pointers (every full form writes them): _fip = this instruction's Ip, _fcs, _fop, and with a memory operand _fdp / _fds
            a.MovRM(4, X64R.RAX, St(XIpD)); if (c.IpRel != 0) a.Lea(4, X64R.RAX, new X64M(X64R.RAX, unchecked((int)c.IpRel)));
            a.MovMR(4, lay.F(lay.Fip), X64R.RAX);
            a.MovRI(8, X64R.RCX, pin.SelAt);
            a.MovRM(4, X64R.RAX, new X64M(X64R.RCX, 4 * SEG_CS)); a.MovMR(4, lay.F(lay.Fcs), X64R.RAX);
            a.MovMI(4, lay.F(lay.Fop), (esc << 8 | e.Mod << 6 | reg << 3 | rm) + (FpuMutant == 101 ? 1 : 0));
            if (mem)
            {
                a.MovRM(4, X64R.RAX, St(XSpill + 8 * FpuEaSlot)); if (FpuMutant == 103) a.Lea(4, X64R.RAX, new X64M(X64R.RAX, 1));
                a.MovMR(4, lay.F(lay.Fdp), X64R.RAX);
                a.MovRM(4, X64R.RAX, new X64M(X64R.RCX, 4 * e.Seg)); a.MovMR(4, lay.F(lay.Fds), X64R.RAX);
            }
            for (int i = 0; i < FpuSaved.Length; i++) if (FpuMutant != 102 || i != 3) a.MovRM(8, FpuSaved[i], St(XSpill + 8 * i));
            a.Jmp(done);
            a.Bind(slowL);
            for (int i = 0; i < FpuSaved.Length; i++) a.MovRM(8, FpuSaved[i], St(XSpill + 8 * i));
            a.Jmp(c.Restart(X64Why.Guard));
            r.Flush();
            a.Bind(done);
            FpuCount(a, ix);
            return true;
        }

        private static void FpuCount(X64Asm a, int ix)
        {
            if (!CountOn) return;
            a.MovRI(8, Ctx.T2, (long)(FpuNativeRun + ix)); a.IncM(8, new X64M(Ctx.T2));
        }

        /// <summary>The IL's DK_FPU case without its fast paths: the #NM refund, JPrep, JFpu; a store may have written to this code.</summary>
        private static int HFpu(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            var e = b.Ins(k);
            bool mem = e.Mod != 3;
            int op = e.Op;
            FpuHelperRun[(mem ? 0 : 64) | (op & 7) << 3 | e.Reg]++;
            if (!ReferenceEquals(X64Rt.Extra, _fpuExtra)) FpuHookSummary();   // (a backend made later put the core's summary back)
            if (mem) cyc -= cpu.JFpuNmRefund();
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, e.O16, e.A16, mem ? e.Seg : e.SegRaw, e.Mod, e.Reg, e.Rm, mem ? HelperEa(cpu, e) : 0);
            if (!cpu.JFpu(op)) return HFail;
            bool load = op is 0 or 2 or 4 or 6 || (op == 1 && e.Reg is 0 or 4 or 5) || (op == 3 && e.Reg is 0 or 5) || (op == 5 && e.Reg is 0 or 4)
                || (op == 7 && e.Reg is 0 or 4 or 5);
            if (mem && !load) return b.CodeSame(cpu) ? HOk : HLeave;
            return HOk;
        }

        // ================================================================================================================ MMX
        /// <summary>Every MMX form the decoder knows, through the helper (the block goes on after it; no interpreter decode).</summary>
        private static bool EmitMmx(Ctx c)
        {
            if (c.Denied("mmx-helper")) return c.Interp(X64Why.Denied);
            { int rr = ReachMmx(c); if (rr != 0) return rr == 1; }   // W3-S3 (X86_X64MMX: natively)
            c.FlagsTouched();
            c.Helper(HidMmx);
            return true;
        }

        /// <summary>The IL's DK_MMX case: the #NM refund, JPrep, JMmx; a store (0F 7E / 0F 7F to memory) may have written to this code.</summary>
        private static int HMmx(I386 cpu, BlockInfo b, int k, ref long cyc)
        {
            var e = b.Ins(k);
            bool mem = e.Mod != 3;
            int op = e.Op;
            MmxHelperRun++;
            if (!ReferenceEquals(X64Rt.Extra, _fpuExtra)) FpuHookSummary();
            if (mem) cyc -= cpu.JMmxNmRefund();
            cpu.JPrep(b.Ip(cpu, k), b.NextIp(cpu, k), b.Pa(k) + e.Len, e.O16, e.A16, mem ? e.Seg : e.SegRaw, e.Mod, e.Reg, e.Rm, mem ? HelperEa(cpu, e) : 0);
            if (!cpu.JMmx(op, op is >= 0x71 and <= 0x73 ? (int)e.Imm : -1)) return HFail;
            if (mem && op is 0x7e or 0x7f) return b.CodeSame(cpu) ? HOk : HLeave;
            return HOk;
        }
    }
}
