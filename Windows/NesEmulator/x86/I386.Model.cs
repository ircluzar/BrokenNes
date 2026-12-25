// Intel 80386 / 80486 / Pentium MMX core: the CPU models (our own addition, not in tiny386).
//
// One core, many chips: a CpuModel says which instructions exist (#UD otherwise), whether the x87 FPU and MMX are there, what CPUID
// answers, which EFLAGS bits stick, CR4 / MSRs / RDTSC, and the timing model (instructions per second at the chosen clock). The flags
// are copied into readonly fields once, in the constructor, so the hot paths branch on a field, never on the descriptor.
//
// CpuModel.Legacy is the x86 console as it always was (tiny386's permissive 486: every 0F opcode tiny386 knew, "TINY386 CPU " CPUID,
// RDTSC = the instruction count, no FPU, no CR4): the default machine keeps it, so its runs and save states stay byte-identical.

using System;
using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

/// <summary>A CPU model of the x86 PC. Build one with a preset (<see cref="I386DX"/>, <see cref="I486DX"/>, <see cref="I486DX2"/>,
/// <see cref="I486DX4"/>, <see cref="PentiumMmx"/>), optionally <see cref="WithClock"/>, or look one up with <see cref="Parse"/>.</summary>
public sealed record CpuModel
{
    /// <summary>Short id: LEGACY, 386DX, 486DX, 486DX2, 486DX4, P55C.</summary>
    public string Id { get; init; } = "LEGACY";
    public string Name { get; init; } = "tiny386 486-class";
    /// <summary>1 = 8086 / 8088, 2 = 80286, 3 = 386, 4 = 486, 5 = Pentium, 6 = P6.</summary>
    public int Gen { get; init; } = 4;
    /// <summary>The tiny386 behaviour of the original x86 console (no gating, no FPU). Every other flag is ignored when set.</summary>
    public bool Legacy { get; init; }
    public bool Fpu { get; init; }
    public bool Ops486 { get; init; }      // BSWAP, CMPXCHG, XADD, INVLPG, INVD, WBINVD, EFLAGS.AC
    public bool Cpuid { get; init; }       // CPUID and a writable EFLAGS.ID
    public bool Ops586 { get; init; }      // RDTSC, CMPXCHG8B, RDMSR / WRMSR, CR4
    public bool Mmx { get; init; }
    public bool Ops686 { get; init; }      // P6: CMOVcc, FCMOVcc, FCOMI / FUCOMI(P), RDPMC, SYSENTER / SYSEXIT, hint NOPs 0F 18-1F, MTRR / P6 MSRs, CR4.PCE
    /// <summary>NT-class strictness (X86-STRICT W1): #DF / shutdown, task-switch faults, LTR checks, debug registers + #DB (TF, DR0-7, ICEBP),
    /// MOV DR privilege. Off on every Windows 98 / DOS model, so their runs stay bit-exact (the strict code is never reached).</summary>
    public bool Strict { get; init; }
    public bool Sse { get; init; }         // P3: SSE, the MMX extensions, FXSAVE / FXRSTOR, CR4.OSFXSR / OSXMMEXCPT, #XM
    public uint Signature { get; init; }   // CPUID 1 EAX: family << 8 | model << 4 | stepping
    public uint FeatureEdx { get; init; }  // CPUID 1 EDX
    public string Vendor { get; init; } = "GenuineIntel";
    /// <summary>The core clock in Hz (RDTSC counts it).</summary>
    public long ClockHz { get; init; } = 20_000_000;
    /// <summary>Average core clocks per instruction of this generation (the timing model: instructions per second = clock / CPI).</summary>
    public double Cpi { get; init; } = 1.0;

    /// <summary>8088: the 8-bit external bus (every word transfer is two bus cycles of 4 clocks).</summary>
    public bool Bus8 { get; init; }
    /// <summary>NEC V20 / V30 (x86more lane): the 8088 / 8086 bus with the 80186 instruction set, NEC's timings and quirks (AAD / AAM ignore
    /// their immediate, D6 = XLAT, MUL / IMUL keep ZF) and the NEC 0F opcodes (TEST1 .. NOT1, ADD4S / SUB4S / CMP4S, ROL4 / ROR4, INS / EXT, BRKEM).</summary>
    public bool Nec { get; init; }
    /// <summary>386SX (x86more lane): the 386DX core on a 16-bit data bus (every dword memory access is two bus cycles) and a 24-bit address bus
    /// (physical addresses wrap at 16 MB). Interpreter only, like the pre-386 chips.</summary>
    public bool Sx { get; init; }
    /// <summary>The clocks this model is offered at (Hz), slowest first; null = the clock is fixed by the preset (Parse "@MHz" still works).
    /// A model with steps can change its clock on a running machine (PcMachine.SetCpuClock, the desktop's CPU clock menu).</summary>
    public long[]? ClockSteps { get; init; }
    /// <summary>The turbo button: the slow and the fast clock (Hz) a board of this model switched between (0 = no turbo button).</summary>
    public long TurboSlowHz { get; init; }
    public long TurboFastHz { get; init; }
    /// <summary>True for the 8086 / 8088 / 80286 (no 386 opcodes, no 32-bit operands, real-mode-era FLAGS).</summary>
    public bool Pre386 => !Legacy && Gen <= 2;

    /// <summary>The emulated instruction rate: the machine's InstructionsPerSecond for this model at its clock.</summary>
    public long Ips => Legacy ? 20_000_000 : Math.Max(1, (long)Math.Round(ClockHz / Cpi));

    public uint FlagsMask => Legacy ? (Gen == 3 ? 0x37fd7u : Gen == 4 ? 0x77fd7u : 0x277fd7u)
        : Gen <= 2 ? 0x0fd7u   // 8086 / 286 real mode: bits 12-15 (IOPL, NT) cannot be written (the 286 in protected mode: I386 widens it to 7FD7h)
        : Cpuid ? 0x277fd7u : Ops486 ? 0x77fd7u : 0x37fd7u;

    public CpuModel WithClock(int mhz) => this with { ClockHz = mhz * 1_000_000L, Name = $"{BaseName} {mhz} MHz" };
    /// <summary>This model at another clock in Hz (4.77 MHz = 4_772_727: the PC's 14.31818 MHz crystal / 3).</summary>
    public CpuModel WithClockHz(long hz) => this with { ClockHz = hz, Name = $"{BaseName} {MhzText(hz)} MHz" };
    public static string MhzText(long hz) => hz % 1_000_000 == 0 ? (hz / 1_000_000).ToString() : (hz / 1e6).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    private string BaseName => Name.Contains(" MHz") ? Name[..Name.LastIndexOf(' ', Name.Length - 5)] : Name;

    // ---- presets ----

    /// <summary>The original x86 console's CPU (gen 4 unless told otherwise).</summary>
    public static CpuModel LegacyModel(int gen = 4) => new() { Id = "LEGACY", Name = "tiny386 486-class", Gen = gen, Legacy = true };

    // ---- the pre-386 chips (x86old lane, 2026-12-10): real-mode PCs for old DOS games at their real speed ----
    // CPI (clocks per average instruction), from the chips' published instruction rates (sources in docs/projects/x86-old-cpus.md):
    //   8086 5 MHz ~0.33 MIPS (Intel) = CPI 15; the 8088's 8-bit bus starves its 4-byte prefetch queue: ~25-30 % slower on real code
    //   (IBM PC 5150 4.77 MHz ~0.25-0.3 MIPS), CPI 19; 80286 ~0.21 instructions per clock (12.5 MHz 2.66 MIPS), CPI 4.8.
    //   Then checked against TOPBENCH's DATABASE.INI scores of real IBM PC / XT / AT machines (tools/x86-tests/dosbench.sh).
    public const long Xt477 = 4_772_727;   // 14.31818 MHz / 3
    /// <summary>Intel 8088 (IBM PC / XT): 4.77 MHz, turbo XT boards 8 / 10 MHz. No 186 / 286 / 386 opcodes, no #UD (undefined opcodes alias
    /// to defined ones), FLAGS bits 12-15 read as 1, shift counts not masked, PUSH SP pushes the new SP.</summary>
    public static CpuModel I8088 => new()
    {
        Id = "8088", Name = "Intel 8088 4.77 MHz", Gen = 1, Bus8 = true, ClockHz = Xt477, Cpi = 12.8,
        ClockSteps = new[] { Xt477, 7_159_090, 8_000_000, 9_545_454, 10_000_000 }, TurboSlowHz = Xt477, TurboFastHz = 8_000_000,
    };
    /// <summary>Intel 8086 (16-bit bus: the 8088's core without the prefetch starvation), 4.77 / 8 / 10 MHz (AT&amp;T 6300, Compaq Deskpro, Amstrad PC1512 at 8).</summary>
    public static CpuModel I8086 => I8088 with { Id = "8086", Name = "Intel 8086 8 MHz", Bus8 = false, ClockHz = 8_000_000, Cpi = 9.5, TurboFastHz = 8_000_000 };
    /// <summary>Intel 80286 (IBM AT): 6 / 8 / 10 / 12 / 16 / 20 MHz, turbo AT boards 8 / 12. 186 + 286 opcodes (PUSHA, ENTER, IMUL imm, shift imm,
    /// INS / OUTS, BOUND, 0F 00-03 + 06), #UD on the rest; real mode FLAGS bits 12-15 read as 0; protected mode through LMSW (the 386
    /// core's protected mode with the 386-only opcodes gated: see docs/projects/x86-old-cpus.md for what differs from a real 286).</summary>
    /// <summary>NEC V20 (uPD70108): the 8088's socket and 8-bit bus, the 80186 instruction set and NEC's faster microcode (hardware effective
    /// address, MUL / DIV, string loops). 4.77 / 8 / 10 MHz (the clock of the XT board it was dropped into).</summary>
    public static CpuModel NecV20 => I8088 with
    {
        Id = "V20", Name = "NEC V20 4.77 MHz", Nec = true, Cpi = 11.8,
        ClockSteps = new[] { Xt477, 7_159_090, 8_000_000, 10_000_000 }, TurboSlowHz = Xt477, TurboFastHz = 8_000_000,
    };
    /// <summary>NEC V30 (uPD70116): the V20 on the 8086's 16-bit bus, 8 / 10 MHz (AT&amp;T 6300, IBM PS/2 25, Tandy 1000 SL).</summary>
    public static CpuModel NecV30 => NecV20 with
    {
        Id = "V30", Name = "NEC V30 8 MHz", Bus8 = false, ClockHz = 8_000_000, Cpi = 9.0,
        ClockSteps = new[] { 8_000_000L, 10_000_000 }, TurboSlowHz = 8_000_000, TurboFastHz = 10_000_000,
    };

    public static CpuModel I80286 => new()
    {
        Id = "286", Name = "Intel 80286 12 MHz", Gen = 2, ClockHz = 12_000_000, Cpi = 5.1,
        ClockSteps = new[] { 6_000_000L, 8_000_000, 10_000_000, 12_000_000, 16_000_000, 20_000_000 }, TurboSlowHz = 8_000_000, TurboFastHz = 12_000_000,
    };

    // CPI: 386 ~4.4 clocks per instruction on DOS integer code, 486 ~2 (1-clock ALU ops, cache hits), Pentium ~1.1 (U/V pairing on
    // compiler output). Calibrated against published Dhrystone / TopBench scores, not per opcode (open issue: a per-opcode table).
    public static CpuModel I386DX => new() { Id = "386DX", Name = "Intel 386DX 33 MHz", Gen = 3, ClockHz = 33_000_000, Cpi = 4.4 };
    /// <summary>Intel 386SX: the 386DX core on a 16-bit data bus and a 24-bit address bus (16 MB), 16 / 20 / 25 / 33 MHz, turbo 16 / 25.</summary>
    public static CpuModel I386SX => new()
    {
        Id = "386SX", Name = "Intel 386SX 25 MHz", Gen = 3, Sx = true, ClockHz = 25_000_000, Cpi = 5.2,
        ClockSteps = new[] { 16_000_000L, 20_000_000, 25_000_000, 33_000_000 }, TurboSlowHz = 16_000_000, TurboFastHz = 25_000_000,
    };
    public static CpuModel I386DXFpu => I386DX with { Id = "386DX+387", Name = "Intel 386DX + 387 33 MHz", Fpu = true };
    public static CpuModel I486DX => new() { Id = "486DX", Name = "Intel 486DX 33 MHz", Gen = 4, Fpu = true, Ops486 = true, ClockHz = 33_000_000, Cpi = 2.0, Signature = 0x0410 };
    public static CpuModel I486DX2 => I486DX with { Id = "486DX2", Name = "Intel 486DX2 66 MHz", ClockHz = 66_000_000, Signature = 0x0435 };
    /// <summary>The 486DX4 has CPUID (family 4 model 8): FPU + VME bits.</summary>
    public static CpuModel I486DX4 => I486DX with { Id = "486DX4", Name = "Intel 486DX4 100 MHz", ClockHz = 100_000_000, Cpuid = true, Signature = 0x0480, FeatureEdx = 0x1 };
    /// <summary>Pentium MMX (P55C, family 5 model 4 stepping 3). CPUID EDX = FPU, DE, TSC, MSR, MCE, CX8, MMX. VME and PSE are NOT
    /// reported (not emulated; Windows 98 runs without them, as on a 486).</summary>
    public static CpuModel PentiumMmx => new()
    {
        Id = "P55C", Name = "Intel Pentium MMX 166 MHz", Gen = 5, Fpu = true, Ops486 = true, Cpuid = true, Ops586 = true, Mmx = true,
        Signature = 0x0543, FeatureEdx = 0x1 | 0x4 | 0x10 | 0x20 | 0x80 | 0x100 | 0x800000, ClockHz = 166_000_000, Cpi = 1.1,
    };

    /// <summary>Pentium II 400 (Deschutes, family 6 model 5 stepping 2, 512 KB half-speed L2). CPUID EDX = FPU, DE, TSC, MSR, MCE, CX8, SEP,
    /// MTRR, CMOV, MMX: only what this core implements. A real Deschutes also reports VME, PSE, PAE, PGE, MCA, PAT, PSE-36 and FXSR; those
    /// paging / FXSAVE features are not emulated, so they are left out (Windows 98 runs without them, as on our P55C).
    /// Timing (CPI 1.0 + the P6 column of the class tables): a P6 retires ~1 x86 instruction per clock on compiler output (3 decoders,
    /// out of order, loads hidden behind the window), so the average instruction is one clock and a memory operand one extra; the P6
    /// costs more than the P5 for segment loads, far transfers and INT / IRET (microcoded, serialising). Calibrated to SPECint95-class
    /// ratios (PII 400 ~ 2.7x a P166 MMX), not per opcode.</summary>
    public static CpuModel PentiumII => new CpuModel()
    {
        Id = "P2", Name = "Intel Pentium II 400 MHz", Gen = 6, Fpu = true, Ops486 = true, Cpuid = true, Ops586 = true, Mmx = true, Ops686 = true,
        Signature = 0x0652, FeatureEdx = 0x1 | 0x4 | 0x10 | 0x20 | 0x80 | 0x100 | 0x800 | 0x1000 | 0x8000 | 0x800000, ClockHz = 400_000_000, Cpi = P2Cpi,
    }.EnvOverride();

    /// <summary>The P2's guest clocks per instruction. 1.0 = the faithful model (400 M instructions per guest second); higher = fewer
    /// instructions per guest second (less host work), while RDTSC still counts 400 MHz, so Windows and Sandra still see a PII 400.
    /// X86_P2CPI overrides (user 2026-11-21: "try a cheaper P2 cost model first").</summary>
    private static double P2Cpi => P2CpiOverride ?? 1.0;
    /// <summary>X86_P2CPI when set (>= 1.0): the developer override, above a package's own hardware.p2cpi.</summary>
    public static double? P2CpiOverride => double.TryParse(Environment.GetEnvironmentVariable("X86_P2CPI"), System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out double v) && v >= 1.0 ? v : null;

    /// <summary>Pentium III 866 (Coppermine, family 6 model 8 stepping 6 (cD0), 256 KB full-speed on-die L2, 133 MHz FSB). CPUID EDX = the
    /// P2's + FXSR + SSE (the processor serial number is not reported, as on most boards that switched it off: leaf 3 absent, max leaf 2).
    /// Timing: the P6 core of the P2 (CPI 1.0 faithful + the P6 column) plus the SSE class costs; the gen-6 cost lever (X86_P2CPI and a
    /// package's hardware.p2cpi) applies to it the same way, RDTSC still counting 866 MHz.</summary>
    public static CpuModel PentiumIII => new CpuModel()
    {
        Id = "P3", Name = "Intel Pentium III 866 MHz", Gen = 6, Fpu = true, Ops486 = true, Cpuid = true, Ops586 = true, Mmx = true, Ops686 = true, Sse = true,
        Signature = 0x0686, FeatureEdx = 0x1 | 0x4 | 0x10 | 0x20 | 0x80 | 0x100 | 0x800 | 0x1000 | 0x8000 | 0x800000 | 0x1000000 | 0x2000000, ClockHz = 866_000_000, Cpi = P2Cpi,
    }.EnvOverride();

    /// <summary>The NT-class machine's CPU: the Pentium III 866 with <see cref="Strict"/> on (Windows 2000 / XP). Its own id, so states never cross.</summary>
    public static CpuModel PentiumIIINt => PentiumIII with { Id = "P3NT", Name = "Intel Pentium III 866 MHz (NT strict)", Strict = true };

    /// <summary>Bisect switches (measurement only): X86_CPUID_SIG / X86_CPUID_EDX (hex) replace CPUID 1 EAX / EDX.</summary>
    private CpuModel EnvOverride()
    {
        var m = this;
        string? s = Environment.GetEnvironmentVariable("X86_CPUID_SIG"), e = Environment.GetEnvironmentVariable("X86_CPUID_EDX");
        if (!string.IsNullOrEmpty(s)) m = m with { Signature = Convert.ToUInt32(s, 16) };
        if (!string.IsNullOrEmpty(e)) m = m with { FeatureEdx = Convert.ToUInt32(e, 16) };
        return m;
    }

    public static readonly string[] Ids = { "LEGACY", "386DX", "386DX+387", "486DX", "486DX2", "486DX4", "P55C", "P2", "P3" };   // (P3NT is parsed but not listed: the per-model CPU suites stay as they were)

    /// <summary>"P55C", "P55C@200", "486DX2@50", "386DX@40"...: a preset, optionally at another clock (MHz). Null if unknown.</summary>
    public static CpuModel? Parse(string s)
    {
        string id = s, mhz = "";
        int at = s.IndexOf('@');
        if (at >= 0) { id = s[..at]; mhz = s[(at + 1)..]; }
        CpuModel? m = id.ToUpperInvariant() switch
        {
            "8088" or "XT" or "PC" => I8088, "8086" => I8086, "V20" or "NECV20" or "UPD70108" => NecV20, "V30" or "NECV30" or "UPD70116" => NecV30,
            "386SX" or "80386SX" or "SX" => I386SX, "286" or "80286" or "AT" => I80286,
            "LEGACY" => LegacyModel(), "386DX" or "386" => I386DX, "386DX+387" => I386DXFpu, "486DX" or "486" => I486DX,
            "486DX2" => I486DX2, "486DX4" => I486DX4, "P55C" or "PMMX" or "P166MMX" or "PENTIUMMMX" => PentiumMmx,
            "P2" or "PII" or "P2-400" or "DESCHUTES" or "PENTIUMII" => PentiumII,
            "P3" or "PIII" or "P3-866" or "COPPERMINE" or "PENTIUMIII" => PentiumIII, "P3NT" or "P3-866-NT" => PentiumIIINt, _ => null,
        };
        if (m == null) return null;
        if (mhz.Length > 0)
        {
            if (m.Legacy || !double.TryParse(mhz, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double f) || f < 1 || f > 2000) return null;
            m = f == Math.Floor(f) ? m.WithClock((int)f) : m.WithClockHz(f is > 4.76 and < 4.78 ? Xt477 : (long)Math.Round(f * 1e6));
        }
        return m;
    }
}

public sealed partial class I386
{
    /// <summary>The CPU model. Only its clock ever changes on a running core (<see cref="SetClockHz"/>, models with <see cref="CpuModel.ClockSteps"/>).</summary>
    public CpuModel Model { get; private set; }
    // the model's flags, read once (the interpreter and the compiled blocks test these fields only)
    private readonly bool _old, _is8086, _is286;   // 8086 / 8088 / 286 (x86old lane): interpreter only, OldOp for the opcodes they lack or alias
    private readonly bool[] _pfx;                  // the prefix table: the pre-386 chips have no FS / GS / operand / address size prefixes
    private readonly byte[]? _oldOp;               // non-zero = the opcode goes to OldOp (null on every 386+ model)
    private readonly bool _isNec, _sx; private bool _interp;    // NEC V20 / V30; 386SX; the core never compiles (pre-386, 386SX)
    private readonly uint _amask = 0xffffffff;     // physical address mask (386SX: 24 address lines, wraps at 16 MB)
    private readonly int _sxDw16;                  // 386SX: one extra bus cycle (2 clocks) per dword access, in instruction units x 65536
    private int _sxFrac;                           // 386SX: the fraction of those not charged yet (saved with the model state)

    /// <summary>386SX: <paramref name="n"/> dword accesses, each one extra 16-bit bus cycle.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void SxDword(int n) { long f = _sxFrac + (long)n * _sxDw16; Cycle += f >> 16; _sxFrac = (int)(f & 0xffff); }
    private readonly bool _legacy, _hasFpu, _has486, _hasCpuid, _has586, _hasMmx, _has686, _hasSse;

    /// <summary>The clock RDTSC reads, in instructions (the machine passes its own: instructions + idle time); null = <see cref="Cycle"/>.</summary>
    public Func<long>? InstructionClock;
    /// <summary>FERR#: an unmasked x87 exception with CR0.NE clear (the PC routes it to IRQ 13).</summary>
    public Action? Ferr;

    // REP string timing: core clocks per iteration (after the first, which the instruction itself counts) of MOVS STOS LODS SCAS CMPS INS OUTS,
    // per generation (Intel's tables plus memory bandwidth past the cache: TopBench's memory test on real 486 / P5 machines), in instruction-clock units
    // (16.16: clocks / CPI). Legacy = null: a REP was one instruction, and the classic machine keeps that.
    private static readonly int[][] RepClocks = { new[] { 4, 5, 5, 8, 9, 8, 8 }, new[] { 4, 5, 4, 5, 7, 8, 8 }, new[] { 2, 2, 3, 4, 4, 8, 8 }, new[] { 2, 1, 2, 3, 3, 8, 8 } };
    private readonly long[]? _repCost16;
    public const int RepMovs = 0, RepStos = 1, RepLods = 2, RepScas = 3, RepCmps = 4, RepIns = 5, RepOuts = 6;

    private static long[]? RepCosts(CpuModel m)
    {
        if (m.Legacy) return null;
        var c = m.Gen <= 2 ? OldRepClocks(m) : RepClocks[Math.Clamp(m.Gen, 3, 6) - 3];
        var r = new long[c.Length];
        double bus = m.Sx ? 1.2 : 1.0;   // 386SX: string moves stream over the 16-bit bus (TopBench Memory on real SX boards: ~1.2x the DX column)
        for (int i = 0; i < c.Length; i++) r[i] = (long)Math.Round(c[i] * bus / m.Cpi * 65536);
        return r;
    }

    /// <summary>REP iteration clocks of the 8086 / 8088 / 286 (Intel's tables: MOVS STOS LODS SCAS CMPS INS OUTS; the 8088 pays 4 more clocks per
    /// word it moves over its 8-bit bus: word forms are what REP loops mostly use, so the word cost is charged).</summary>
    private static int[] OldRepClocks(CpuModel m) => m.Gen == 2 ? new[] { 5, 4, 6, 10, 11, 5, 5 }
        : m.Nec ? m.Bus8 ? new[] { 13, 7, 10, 11, 18, 8, 8 } : new[] { 8, 4, 9, 10, 14, 8, 8 }   // NEC: MOVBK 8n, STM 4n, LDM 9n, CMPM 10n, CMPBK 14n, INM / OUTM 8n (V20: +4 per word)
        : m.Bus8 ? new[] { 22, 13, 15, 17, 27, 8, 8 } : new[] { 17, 10, 13, 15, 22, 8, 8 };

    /// <summary>Charges the iterations of a REP string instruction past its first (no state: the fraction is dropped per instruction).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void RepCharge(int kind, uint iterations)
    {
        if (_repCost16 != null && iterations > 1) Cycle += ((iterations - 1) * _repCost16[kind]) >> 16;
        if (_sx && !_opsz16 && iterations > 1 && kind <= 4) SxDword((int)Math.Min(iterations - 1, 1u << 20) * (kind == 0 || kind == 4 ? 2 : 1));   // 386SX: each dword of a REP string op is two bus cycles
    }

    // Instruction classes slower than the average (the CPI covers the average instruction): extra clocks per generation (386 / 486 / P5,
    // Intel's tables, real-mode / typical forms), turned into extra instruction-clock units (clocks / CPI - 1, rounded). Charged once per
    // instruction at its start (Step1 by the first opcode byte, ExecTwo by the 0F byte, Grp3Body for MUL / DIV); the compiled code adds
    // the same constant for the forms it compiles (only F6 / F7 MUL / DIV among them), so JIT and interpreter count the same clock.
    private readonly byte[]? _opCost, _opCost0F;
    private readonly byte[]? _mulCost, _divCost;          // by operand size: 8, 16, 32

    private void BuildOpCosts(CpuModel m, out byte[]? op, out byte[]? op0f, out byte[]? mul, out byte[]? div)
    {
        op = op0f = mul = div = null;
        if (m.Legacy) return;
        int g = Math.Clamp(m.Gen, 3, 6) - 3;
        double cpi = m.Cpi;
        // c686 (P6 column): -1 = the P5 value (Intel's P6 optimization manual latencies / throughput where they differ)
        byte U(int c386, int c486, int c586, int c686 = -1) { int c = g == 0 ? c386 : g == 1 ? c486 : g == 2 || c686 < 0 ? c586 : c686; return (byte)Math.Clamp((int)Math.Round(c / cpi) - 1, 0, 255); }
        var t = new byte[256]; var t2 = new byte[256];
        void S(byte v, params int[] ops) { foreach (int o in ops) t[o] = v; }
        S(U(22, 26, 10, 4), 0x69, 0x6b);                         // IMUL r, rm, imm
        S(U(4, 3, 3, 8), 0x8e);                                  // MOV Sreg (real mode)
        S(U(7, 6, 4, 10), 0xc4, 0xc5);                            // LES / LDS
        S(U(17, 18, 4, 20), 0x9a); S(U(12, 17, 3, 18), 0xea);         // CALL / JMP far
        S(U(18, 13, 4, 20), 0xca, 0xcb); S(U(22, 15, 8, 25), 0xcf);   // RETF, IRET
        S(U(37, 30, 16, 30), 0xcc, 0xcd, 0xce);                   // INT
        S(U(18, 11, 5), 0x60); S(U(24, 9, 5), 0x61);          // PUSHA / POPA
        S(U(10, 14, 11), 0xc8); S(U(4, 5, 3), 0xc9);          // ENTER / LEAVE
        S(U(11, 7, 5), 0xe2); S(U(11, 9, 7), 0xe0, 0xe1); S(U(9, 8, 6), 0xe3);   // LOOP / LOOPcc / JCXZ
        S(U(12, 14, 7), 0xe4, 0xe5, 0xec, 0xed); S(U(10, 16, 12), 0xe6, 0xe7, 0xee, 0xef);   // IN / OUT
        S(U(4, 4, 4, 9), 0x9c); S(U(5, 9, 6, 17), 0x9d);             // PUSHF / POPF
        S(U(17, 15, 18), 0xd4); S(U(19, 14, 10), 0xd5); S(U(5, 4, 4), 0xd7);   // AAM / AAD / XLAT
        S(U(4, 2, 3), 0x27, 0x2f); S(U(4, 3, 3), 0x37, 0x3f);
        S(U(7, 7, 4), 0xa4, 0xa5); S(U(4, 5, 3), 0xaa, 0xab); S(U(5, 5, 2), 0xac, 0xad);   // string ops (one iteration)
        S(U(7, 6, 4), 0xae, 0xaf); S(U(10, 8, 5), 0xa6, 0xa7); S(U(15, 17, 10), 0x6c, 0x6d, 0x6e, 0x6f);
        if (m.Fpu) S(U(30, 12, 3, 2), 0xd8, 0xd9, 0xda, 0xdb, 0xdc, 0xdd, 0xde, 0xdf);   // x87: an average FP op
        void S2(byte v, params int[] ops) { foreach (int o in ops) t2[o] = v; }
        S2(U(22, 26, 10, 4), 0xaf);                              // IMUL r, rm
        S2(U(3, 3, 3, 1), 0xb6, 0xb7, 0xbe, 0xbf);               // MOVZX / MOVSX
        S2(U(20, 20, 20, 2), 0xbc, 0xbd);                        // BSF / BSR
        S2(U(6, 6, 7, 2), 0xa3, 0xab, 0xb3, 0xbb, 0xba);         // BT family
        S2(U(3, 3, 4), 0xa4, 0xa5, 0xac, 0xad);               // SHLD / SHRD
        S2(U(15, 15, 15), 0xa0, 0xa1, 0xa8, 0xa9, 0xb2, 0xb4, 0xb5);   // PUSH / POP FS GS, LSS / LFS / LGS
        if (m.Ops686) S2(U(1, 1, 1, 2), 0x40, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x4b, 0x4c, 0x4d, 0x4e, 0x4f);   // CMOVcc: 2 uops
        if (m.Sse)
        {   // P3 (Katmai / Coppermine): packed single ops are 2 uops on the 64-bit SIMD units (throughput 2 clocks), scalar 1; DIVPS / SQRTPS
            // ~36 / 56 clocks (DIVSS / SQRTSS 18 / 30: the 0F byte is shared, the packed-and-scalar mean is charged); FXSAVE / FXRSTOR ~ 60
            S2(U(2, 2, 2, 2), 0x10, 0x11, 0x14, 0x15, 0x28, 0x29, 0x2b, 0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5c, 0x5d, 0x5f, 0xc2, 0xc6);
            S2(U(3, 3, 3, 3), 0x2a, 0x2c, 0x2d, 0x2e, 0x2f);
            S2(U(27, 27, 27, 27), 0x5e); S2(U(43, 43, 43, 43), 0x51);
            S2(U(40, 40, 40, 40), 0xae);
        }
        op = t; op0f = t2;
        mul = new[] { U(12, 13, 11, 4), U(22, 26, 11, 5), U(38, 42, 10, 5) };
        div = new[] { U(14, 16, 17, 17), U(22, 24, 25, 25), U(38, 40, 41, 41) };
        if (m.Gen <= 2) { if (m.Nec) NecOpCosts(m, t, t2, mul, div); else OldOpCosts(m, t, t2, mul, div); }
        else if (m.Sx) { t[0x60] += 2; t[0x61] += 2; }   // 386SX: PUSHAD / POPAD move eight dwords over the 16-bit bus (the class rows are 32-bit-heavy only there)
    }

    /// <summary>The NEC V20 / V30 column (uPD70108 / 70116 data sheet, the V30's 16-bit bus; the V20 adds 4 clocks per word it moves over its 8-bit
    /// bus). The effective address is computed in hardware (MemCost) and MUL / DIV / AAM / AAD are microcoded far faster than Intel's.</summary>
    private static void NecOpCosts(CpuModel m, byte[] t, byte[] t2, byte[] mul, byte[] div)
    {
        bool b8 = m.Bus8;
        double cpi = m.Cpi;
        byte O(int c, int w) { c += b8 ? 4 * w : 0; return (byte)Math.Clamp((int)Math.Round(c / cpi) - 1, 0, 255); }
        Array.Clear(t); Array.Clear(t2);
        void S(byte v, params int[] ops) { foreach (int o in ops) t[o] = v; }
        S(O(30, 0), 0x69, 0x6b);                                       // MUL r, rm, imm
        S(O(2, 0), 0x8e);                                              // MOV Sreg
        S(O(18, 2), 0xc4, 0xc5);                                       // LES / LDS
        S(O(21, 2), 0x9a); S(O(15, 0), 0xea);                          // CALL / BR far
        S(O(21, 2), 0xca, 0xcb); S(O(27, 3), 0xcf);                    // RETF, RETI
        S(O(50, 5), 0xcc, 0xcd, 0xce);                                 // BRK
        S(O(35, 8), 0x60); S(O(43, 8), 0x61);                          // PUSH R / POP R
        S(O(16, 1), 0xc8); S(O(6, 1), 0xc9);                           // PREPARE / DISPOSE
        S(O(13, 0), 0xe2); S(O(14, 0), 0xe0, 0xe1); S(O(13, 0), 0xe3); // DBNZ / DBNZE / DBNZNE / BCWZ (taken)
        S(O(9, 0), 0xe4, 0xe5); S(O(8, 0), 0xec, 0xed); S(O(8, 0), 0xe6, 0xe7); S(O(8, 0), 0xee, 0xef);   // IN / OUT
        S(O(8, 1), 0x9c); S(O(8, 1), 0x9d);                            // PUSH PSW / POP PSW
        S(O(15, 0), 0xd4); S(O(7, 0), 0xd5); S(O(9, 0), 0xd6, 0xd7);   // CVTBD / CVTDB / TRANS
        S(O(3, 0), 0x27, 0x2f); S(O(3, 0), 0x37, 0x3f);                // ADJ4A / ADJ4S / ADJBA / ADJBS
        S(O(11, 2), 0xa4, 0xa5); S(O(7, 1), 0xaa, 0xab); S(O(7, 1), 0xac, 0xad);   // MOVBK / STM / LDM (one)
        S(O(7, 1), 0xae, 0xaf); S(O(13, 2), 0xa6, 0xa7); S(O(10, 1), 0x6c, 0x6d, 0x6e, 0x6f);
        S(O(16, 1), 0xe8); S(O(12, 0), 0xe9, 0xeb); S(O(15, 1), 0xc3); S(O(9, 0), 0x70, 0x71, 0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x7b, 0x7c, 0x7d, 0x7e, 0x7f);
        S(O(10, 0), 0x0f);                                             // the NEC 0F group (bit / BCD string ops, mean)
        mul[0] = O(24, 0); mul[1] = O(32, 0); mul[2] = mul[1];         // MULU / MUL r8 21-39, r16 29-47
        div[0] = O(24, 0); div[1] = O(32, 0); div[2] = div[1];         // DIVU / DIV r8 19-29, r16 25-38
    }

    /// <summary>The 8086 / 8088 / 286 columns of the class table (Intel iAPX 86/88 and 80286 manuals, real mode; the 8088 column adds 4 clocks per
    /// word moved over its 8-bit bus). Replaces the 386 column BuildOpCosts used for them; every other model's table is untouched.</summary>
    private static void OldOpCosts(CpuModel m, byte[] t, byte[] t2, byte[] mul, byte[] div)
    {
        bool g2 = m.Gen == 2, b8 = m.Bus8;
        double cpi = m.Cpi;
        // c86 = 8086 clocks, w = words moved (the 8088 adds 4 each), c286 = 286 clocks
        byte O(int c86, int w, int c286) { int c = g2 ? c286 : c86 + (b8 ? 4 * w : 0); return (byte)Math.Clamp((int)Math.Round(c / cpi) - 1, 0, 255); }
        Array.Clear(t); Array.Clear(t2);
        void S(byte v, params int[] ops) { foreach (int o in ops) t[o] = v; }
        S(O(0, 0, 21), 0x69, 0x6b);                                   // IMUL r, rm, imm (186+)
        S(O(2, 0, 2), 0x8e);                                          // MOV Sreg
        S(O(16, 2, 7), 0xc4, 0xc5);                                   // LES / LDS
        S(O(28, 2, 13), 0x9a); S(O(15, 0, 11), 0xea);                 // CALL / JMP far
        S(O(26, 2, 15), 0xca, 0xcb); S(O(24, 3, 17), 0xcf);           // RETF, IRET
        S(O(51, 5, 23), 0xcc, 0xcd, 0xce);                            // INT
        S(O(0, 0, 17), 0x60); S(O(0, 0, 19), 0x61);                   // PUSHA / POPA
        S(O(0, 0, 11), 0xc8); S(O(0, 0, 5), 0xc9);                    // ENTER / LEAVE
        S(O(17, 0, 8), 0xe2); S(O(18, 0, 8), 0xe0, 0xe1); S(O(18, 0, 8), 0xe3);   // LOOP / LOOPcc / JCXZ (taken)
        S(O(10, 0, 5), 0xe4, 0xe5); S(O(8, 0, 5), 0xec, 0xed); S(O(10, 0, 3), 0xe6, 0xe7); S(O(8, 0, 3), 0xee, 0xef);   // IN / OUT
        S(O(10, 1, 3), 0x9c); S(O(8, 1, 5), 0x9d);                    // PUSHF / POPF
        S(O(83, 0, 16), 0xd4); S(O(60, 0, 14), 0xd5); S(O(11, 0, 5), 0xd7);   // AAM / AAD / XLAT
        S(O(4, 0, 3), 0x27, 0x2f); S(O(8, 0, 3), 0x37, 0x3f);       // DAA DAS / AAA AAS
        S(O(18, 2, 5), 0xa4, 0xa5); S(O(11, 1, 3), 0xaa, 0xab); S(O(12, 1, 5), 0xac, 0xad);   // MOVS / STOS / LODS (one)
        S(O(15, 1, 7), 0xae, 0xaf); S(O(22, 2, 8), 0xa6, 0xa7); S(O(0, 0, 5), 0x6c, 0x6d, 0x6e, 0x6f);
        S(O(19, 1, 7), 0xe8); S(O(15, 0, 7), 0xe9, 0xeb); S(O(20, 1, 11), 0xc3); S(O(10, 0, 5), 0x70, 0x71, 0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x7b, 0x7c, 0x7d, 0x7e, 0x7f);   // CALL / JMP / RET (the queue refills) / Jcc (taken or not: the mean)
        if (g2) { t2[0x00] = t2[0x01] = O(0, 0, 17); t2[0x02] = t2[0x03] = O(0, 0, 14); }   // the 286's 0F group (SLDT .. LMSW, LAR / LSL)
        mul[0] = O(70, 0, 13); mul[1] = O(118, 0, 21); mul[2] = mul[1];
        div[0] = O(80, 0, 14); div[1] = O(144, 0, 22); div[2] = div[1];
    }

    /// <summary>A memory operand (ModRM with mod != 3, LEA too): address generation and the cache / bus, extra clock units (0 = legacy).</summary>
    private readonly int _memCost;
    private static int MemCost(CpuModel m) => m.Legacy ? 0 : Math.Max(0, (int)Math.Round((m.Gen == 1 ? m.Nec ? (m.Bus8 ? 6 : 5) : (m.Bus8 ? 13 : 9) : m.Gen == 2 ? 3 : m.Gen <= 3 ? 4 : m.Gen == 4 ? 6 : m.Gen == 5 ? 3 : 1) / m.Cpi));

    private static int SizeIdx(int bits) => bits == 8 ? 0 : bits == 16 ? 1 : 2;

    /// <summary>The extra clock the compiled code adds for a form it compiles (the interpreter charges the same in Grp3Body).</summary>
    /// <summary>The extra clock the compiled code adds for the instruction at <paramref name="pa"/>: what the interpreter charges for it (Step1's first
    /// opcode byte, ExecTwo's 0F byte, Grp3Body's MUL / DIV, DecodeModrm's memory operand), from the same tables.</summary>
    private int JitExtraCost(uint pa, byte kind, int reg, int bits, bool mem) => JitExtraCost(Mem, (int)pa, kind, reg, bits, mem);   // (guest RAM as it is NOW: the CPU's own thread only)
    /// <summary>The same from code bytes at <paramref name="at"/> of <paramref name="code"/> (guest RAM or a copy of it).</summary>
    private int JitExtraCost(byte[] code, int at, byte kind, int reg, int bits, bool mem)
    {
        if (_opCost == null) return 0;
        int p = 0; uint b;
        do b = code[at + p++]; while (IsPrefix[b] && p < 15);
        int c = (mem ? _memCost : 0) + _opCost[b];
        if (b == 0x0f) { uint b2 = code[at + p]; if ((b2 & 0xf0) != 0x80) c += _opCost0F![b2]; }
        if (kind == DK_GRP3 && reg >= 4) c += reg < 6 ? _mulCost![SizeIdx(bits)] : _divCost![SizeIdx(bits)];
        return c;
    }

    /// <summary>The extra clock of every instruction of a region, from the bytes the region was BUILT from (JitCode.Bytes / RunAt / RunLen), never from
    /// guest RAM: a background compile runs while the guest runs. Before 2026-12-24 the compilers read RAM here; a region whose code the guest had
    /// overwritten at that moment and put back before the install (Win98's 16-bit code during its start) got the clock of the other bytes for good:
    /// a run that depended on the host's timing (lane HUNT200).</summary>
    private int[] JitCosts(uint[] pas, DEntry[] ins, byte[] bytes, int[] runAt, int[] runLen)
    {
        var c = new int[pas.Length];
        if (_opCost == null) return c;
        if (PubMutCost) return JitCostsLive(pas, ins, bytes, runAt, runLen);   // HUNT200 hook (I386.JitPub.cs; test only)
        for (int k = 0; k < c.Length; k++)
        {
            ref readonly var e = ref ins[k];
            c[k] = JitExtraCost(bytes, JitByteAt(pas[k], runAt, runLen), e.Kind, e.Reg, e.Bits, DcHasModrm(e.Kind) && e.Mod != 3);
        }
        return c;
    }
    /// <summary>Where the byte at physical address <paramref name="pa"/> stands in a region's copy of its code.</summary>
    private static int JitByteAt(uint pa, int[] runAt, int[] runLen)
    {
        int ofs = 0;
        for (int i = 0; i < runAt.Length; i++) { uint d = pa - (uint)runAt[i]; if (d < (uint)runLen[i]) return ofs + (int)d; ofs += runLen[i]; }
        throw new InvalidOperationException($"x86 jit: {pa:X8} is not in the region's copy of its code");
    }

    public uint Cr4;
    private long _tscOffset;                         // TSC = clock * ClockHz / Ips + _tscOffset (WRMSR 10h moves it)
    private uint _msrCesr, _msrCtr0Lo, _msrCtr1Lo;   // P5 performance counter MSRs 11h-13h: kept, not counted

    public const int EX_MF = 16;
    private const uint CR4_TSD = 0x4, CR4_DE = 0x8, CR4_MCE = 0x40;

    private bool ModelAllows0F(uint b1)
    {
        // only called for a non-legacy model; true = the opcode exists on this chip
        if (_old) return b1 is 0x00 or 0x01 or 0x02 or 0x03 or 0x06;   // the 286 (the 8086 never gets here: 0F is POP CS)
        switch (b1)
        {
            case 0x08: case 0x09: return _has486;
            case 0xb0: case 0xb1: case 0xc0: case 0xc1: return _has486;
            case >= 0xc8 and <= 0xcf: return _has486;
            case 0xa2: return _hasCpuid;
            case 0x30: case 0x31: case 0x32: case 0xc7: return _has586;
            case 0x24: case 0x26: return !_has586;    // MOV TRn: 386 / 486 only
            case 0x0b: return false;                  // UD2 (P6): #UD by definition either way
            case 0x33: case 0x34: case 0x35: return _has686;   // RDPMC, SYSENTER, SYSEXIT
            case >= 0x18 and <= 0x1f: return _has686;          // hint NOPs (0F 1F /0 = the long NOP)
            case >= 0x40 and <= 0x4f: return _has686;          // CMOVcc
            case >= 0x60 and <= 0x7f: return _hasMmx && MmxOpcode(b1) || _hasSse && SseMmxOp(b1);
            case >= 0xd0 and <= 0xff: return _hasMmx && MmxOpcode(b1) || _hasSse && SseMmxOp(b1);
            case 0xae: case 0xc2: case 0xc4: case 0xc5: case 0xc6: return _hasSse;
            case >= 0x10 and <= 0x17: case >= 0x28 and <= 0x2f: case >= 0x50 and <= 0x5f: return _hasSse && SseXmmOp(b1);
        }
        return true;
    }

    /// <summary>A new clock for a model that offers clock steps (the MHz picker / turbo button). The machine follows with
    /// PcMachine.SetIps(Model.Ips) (PcMachine.SetCpuClock does both): CPI and the class tables do not depend on the clock, so only the
    /// instruction rate and the TSC scale move.</summary>
    public bool SetClockHz(long hz)
    {
        if (Model.Legacy || Model.ClockSteps == null || hz < 1_000_000 || hz > 2_000_000_000) return false;
        if (hz != Model.ClockHz) Model = Model.WithClockHz(hz);
        return true;
    }

    private static readonly bool[] OldPrefix = BuildOldPrefixTable();
    private static bool[] BuildOldPrefixTable()
    {
        var t = new bool[256];
        foreach (int b in new[] { 0x26, 0x2e, 0x36, 0x3e, 0xf0, 0xf2, 0xf3 }) t[b] = true;
        return t;
    }

    /// <summary>The opcodes the 8086 / 8088 / 286 run differently from the 386 core (see <see cref="OldOp"/>).</summary>
    private static byte[] OldOpTable(CpuModel m)
    {
        var t = new byte[256];
        if (m.Gen == 2) { foreach (int b in new[] { 0x0f, 0x64, 0x65, 0x66, 0x67 }) t[b] = 1; return t; }
        if (m.Nec)
        {   // the 186 opcodes run on the core; NEC's own: 0F group, 63-67 (no #UD on a V20 / V30), D4 / D5 / D6, F1, PUSH SP
            foreach (int b in new[] { 0x0f, 0x54, 0x63, 0x64, 0x65, 0x66, 0x67, 0xd4, 0xd5, 0xd6, 0xf1 }) t[b] = 1;
            if (!m.Fpu) for (int b = 0xd8; b <= 0xdf; b++) t[b] = 1;
            return t;
        }
        t[0x0f] = 1; t[0x54] = 1; t[0xf1] = 1;
        for (int b = 0x60; b <= 0x6f; b++) t[b] = 1;
        foreach (int b in new[] { 0xc0, 0xc1, 0xc8, 0xc9 }) t[b] = 1;
        if (!m.Fpu) for (int b = 0xd8; b <= 0xdf; b++) t[b] = 1;
        return t;
    }

    /// <summary>One instruction of the 8086 / 8088 / 286 that the 386 core would run as something else (the first byte read, prefixes done).
    /// 286: 0F goes to ExecTwo (ModelAllows0F lets only 0F 00-03 / 06 through; the near Jcc fast path of OpTwo is skipped), 64-67 are #UD.
    /// 8086 / 8088 (no #UD at all): 0F = POP CS, 60-6F = 70-7F (Jcc), C0 / C1 = C2 / C3 (RET), C8 / C9 = CA / CB (RETF), PUSH SP pushes
    /// the decremented SP, F1 = a LOCK prefix alias (run here as a one-byte no-op), D8-DF without an 8087 = ESC: the ModR/M is decoded, nothing runs.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private int OldOp(uint b1)
    {
        if (_is286) return b1 == 0x0f ? ExecTwo() : K(Throw0(EX_UD));
        if (_isNec) return NecOp(b1);
        switch (b1)
        {
            case 0x0f: Cycle += _opCost![0x07]; return K(PopSeg(SEG_CS));
            case >= 0x60 and <= 0x6f: Cycle += _opCost![b1 + 0x10]; return OpJcc8((int)b1 + 0x10);
            case 0xc0: case 0xc1: case 0xc8: case 0xc9: Cycle += _opCost![b1 + 2]; return ExecOne((int)b1 + 2);
            case 0x54: return K(Push(16, (Unsafe.Add(ref _h.R0, 4) - 2) & 0xffff));
            case 0xf1: return OK;
            default: return K(DecodeModrm());   // D8-DF: ESC, no coprocessor
        }
    }

    /// <summary>#DE from DIV / IDIV: the 8086 / 8088 push the address of the next instruction (the 286+ the DIV itself).</summary>
    private bool DivErr() { if (_is8086) Ip = NextIp; return Throw0(EX_DE); }

    /// <summary>The machine's instruction rate changes from <paramref name="oldIps"/> (what the TSC counted with so far) to the model's:
    /// move the TSC offset so RDTSC goes on from its value at instruction clock <paramref name="clk"/> (PcMachine.SetIps).</summary>
    public void RebaseTsc(long clk, long oldIps, long newIps)
    {
        if (Model.Legacy || oldIps <= 0 || newIps != Model.Ips) return;
        _tscOffset += (long)((Int128)clk * Model.ClockHz / oldIps) - (long)((Int128)clk * Model.ClockHz / newIps);
    }

    private ulong ReadTsc()
    {
        long clk = InstructionClock?.Invoke() ?? Cycle;
        long ips = Model.Ips;
        return (ulong)((long)((Int128)clk * Model.ClockHz / ips) + _tscOffset);
    }

    private int Rdtsc()
    {
        if (_legacy) { Unsafe.Add(ref _h.R0, 0) = (uint)Cycle; Unsafe.Add(ref _h.R0, 2) = (uint)((ulong)Cycle >> 32); return OK; }
        if ((Cr4 & CR4_TSD) != 0 && Cpl != 0 && !(_strict && Mut("no_tsd"))) return K(Throw(EX_GP, 0));
        ulong t = _strict && Mut("tsc_frozen") ? 0 : ReadTsc();
        Unsafe.Add(ref _h.R0, 0) = (uint)t; Unsafe.Add(ref _h.R0, 2) = (uint)(t >> 32);
        return OK;
    }

    // ---- P6 (Pentium II) MSRs: SYSENTER, MTRRs, performance counters, the BIOS / microcode identity. Kept, never acting on anything
    // (memory types do not change timing here). Saved only for a P6 model, so the P5 state layout is unchanged.
    private uint _sysCs, _sysEsp, _sysEip;
    private readonly ulong[] _mtrr = new ulong[MtrrSlots];   // 0-15 variable base/mask 200h-20Fh, 16-26 fixed 250h 258h 259h 268h-26Fh, 27 MTRRdefType 2FFh
    private ulong _pmcEvt0, _pmcEvt1, _pmc0, _pmc1, _biosSign;
    private const int MtrrSlots = 28;
    private const uint CR4_PCE = 0x100;
    private static int MtrrSlot(uint idx) => idx switch
    {
        >= 0x200 and <= 0x20f => (int)(idx - 0x200), 0x250 => 16, 0x258 => 17, 0x259 => 18, >= 0x268 and <= 0x26f => 19 + (int)(idx - 0x268), 0x2ff => 27, _ => -1,
    };

    private static readonly bool _msrLog = Environment.GetEnvironmentVariable("X86_MSRLOG") == "1";
    private static int _msrLogN;
    private void MsrLog(string what) { if (_msrLog && _msrLogN++ < 200) Console.WriteLine($"msrlog: {what} at {SegSel[1]:X4}:{Ip:X8} cpl {Cpl}"); }

    private int MsrP6(bool write, uint idx, ulong v)
    {
        if (_msrLog) MsrLog($"{(write ? "WRMSR" : "RDMSR")} {idx:X} v {v:X}");
        int ms = MtrrSlot(idx);
        if (ms >= 0)
        {   // variable MTRR masks / bases above 36 bits and the reserved defType bits are #GP on a real chip
            if (write) { if ((ms < 16 && (v >> 36) != 0) || (ms == 27 && (v & ~0xcffUL) != 0)) return K(Throw(EX_GP, 0)); _mtrr[ms] = v; }
            else { Unsafe.Add(ref _h.R0, 0) = (uint)_mtrr[ms]; Unsafe.Add(ref _h.R0, 2) = (uint)(_mtrr[ms] >> 32); }
            return OK;
        }
        ulong r;
        switch (idx)
        {
            case 0x00: case 0x01: r = 0; break;                       // P5_MC_ADDR / TYPE aliases
            case 0x10:
                if (write) { _tscOffset += (long)(v - ReadTsc()); return OK; }
                r = ReadTsc(); break;
            case 0x17: r = 1UL << 50; break;                          // IA32_PLATFORM_ID: platform 1 (Slot 1)
            case 0x1b: if (write) return OK; r = 0xFEE0_0100; break;  // APIC_BASE: every P6 has this MSR (Win98's VMM reads it on family 6
                                                                      // and shuts down on a #GP); BSP, base FEE00000, global enable OFF
            case 0x2a: r = 0x0C40_0000; break;                        // EBL_CR_POWERON: 4x bus ratio (100 MHz FSB -> 400), in-order queue 8
            case 0x79: return OK;                                     // BIOS_UPDT_TRIG: microcode loads are accepted and ignored
            case 0x8b: if (write) { _biosSign = v; return OK; } r = _biosSign; break;   // BIOS_SIGN_ID
            case 0xc1: if (write) { _pmc0 = v & 0xff_ffff_ffffUL; return OK; } r = _pmc0; break;
            case 0xc2: if (write) { _pmc1 = v & 0xff_ffff_ffffUL; return OK; } r = _pmc1; break;
            case 0xfe: r = 0x508; break;                              // MTRRcap: 8 variable ranges, fixed ranges, write combining
            case 0x174: if (write) { _sysCs = (uint)v; return OK; } r = _sysCs; break;
            case 0x175: if (write) { _sysEsp = (uint)v; return OK; } r = _sysEsp; break;
            case 0x176: if (write) { _sysEip = (uint)v; return OK; } r = _sysEip; break;
            case 0x179: case 0x17a: case 0x17b: if (write) return OK; r = 0; break;   // MCG_CAP / STATUS / CTL (MCA not reported: zero banks)
            case 0x186: if (write) { _pmcEvt0 = v; return OK; } r = _pmcEvt0; break;
            case 0x187: if (write) { _pmcEvt1 = v; return OK; } r = _pmcEvt1; break;
            case 0x1d9: if (write) return OK; r = 0; break;           // DEBUGCTLMSR
            default: return K(Throw(EX_GP, 0));
        }
        if (write) return K(Throw(EX_GP, 0));                         // the read-only ones
        Unsafe.Add(ref _h.R0, 0) = (uint)r; Unsafe.Add(ref _h.R0, 2) = (uint)(r >> 32);
        return OK;
    }

    /// <summary>RDPMC (P6): counter 0 / 1 (40 bits, kept as WRMSR left them: events are not counted). Ring 3 needs CR4.PCE.</summary>
    private int Rdpmc()
    {
        if ((Cr4 & CR4_PCE) == 0 && Cpl != 0 && (Cr0 & 1) != 0) return K(Throw(EX_GP, 0));
        if (Unsafe.Add(ref _h.R0, 1) > 1) return K(Throw(EX_GP, 0));
        ulong c = Unsafe.Add(ref _h.R0, 1) == 0 ? _pmc0 : _pmc1;
        Unsafe.Add(ref _h.R0, 0) = (uint)c; Unsafe.Add(ref _h.R0, 2) = (uint)(c >> 32) & 0xff;
        return OK;
    }

    /// <summary>SYSENTER / SYSEXIT (P6, CPUID SEP): flat ring 0 / ring 3 segments from SYSENTER_CS_MSR (CS, CS+8 SS, +16 CS3, +24 SS3).</summary>
    private int SysEnterExit(bool enter)
    {
        if ((Cr0 & 1) == 0 || (_sysCs & 0xfffc) == 0) return K(Throw(EX_GP, 0));
        if (!enter && (Cpl != 0 || (_h.Flags & VM) != 0)) return K(Throw(EX_GP, 0));
        uint cs = _sysCs & 0xfffc;
        if (enter)
        {
            _h.Flags &= ~(VM | IF | RF);
            SetSegDesc(SEG_CS, cs, 0xffff, 0x00cf9b00);
            SetSegDesc(SEG_SS, cs + 8, 0xffff, 0x00cf9300);
            Unsafe.Add(ref _h.R0, 4) = _sysEsp; NextIp = _sysEip;
        }
        else
        {
            SetSegDesc(SEG_CS, (cs + 16) | 3, 0xffff, 0x00cffb00);
            SetSegDesc(SEG_SS, (cs + 24) | 3, 0xffff, 0x00cff300);
            Unsafe.Add(ref _h.R0, 4) = Unsafe.Add(ref _h.R0, 1); NextIp = Unsafe.Add(ref _h.R0, 2);
        }
        return OK;
    }

    private int Msr(bool write)
    {
        if (Cpl != 0) return K(Throw(EX_GP, 0));
        uint idx = Unsafe.Add(ref _h.R0, 1);
        ulong v = ((ulong)Unsafe.Add(ref _h.R0, 2) << 32) | Unsafe.Add(ref _h.R0, 0);
        if (_has686) return MsrP6(write, idx, v);
        switch (idx)
        {
            case 0x00: case 0x01: if (write) return OK; Unsafe.Add(ref _h.R0, 0) = Unsafe.Add(ref _h.R0, 2) = 0; return OK;   // P5_MC_ADDR / P5_MC_TYPE
            case 0x10:
                if (write) { _tscOffset += (long)(v - ReadTsc()); return OK; }
                { ulong t = ReadTsc(); Unsafe.Add(ref _h.R0, 0) = (uint)t; Unsafe.Add(ref _h.R0, 2) = (uint)(t >> 32); }
                return OK;
            case 0x11: if (write) _msrCesr = (uint)v; else { Unsafe.Add(ref _h.R0, 0) = _msrCesr; Unsafe.Add(ref _h.R0, 2) = 0; } return OK;
            case 0x12: if (write) _msrCtr0Lo = (uint)v; else { Unsafe.Add(ref _h.R0, 0) = _msrCtr0Lo; Unsafe.Add(ref _h.R0, 2) = 0; } return OK;
            case 0x13: if (write) _msrCtr1Lo = (uint)v; else { Unsafe.Add(ref _h.R0, 0) = _msrCtr1Lo; Unsafe.Add(ref _h.R0, 2) = 0; } return OK;
            case 0x0e: if (!write) { Unsafe.Add(ref _h.R0, 0) = Unsafe.Add(ref _h.R0, 2) = 0; } return OK;                    // TR12 (feature control)
        }
        return K(Throw(EX_GP, 0));
    }

    /// <summary>MOV CR4, r32 on a model with CR4: only the bits this core implements (TSD, DE, MCE; VME / PVI / PSE are #GP since
    /// CPUID does not report them).</summary>
    private bool WriteCr4(uint v)
    {
        if ((v & ~(CR4_TSD | CR4_DE | CR4_MCE | (_has686 ? CR4_PCE : 0) | (_hasSse ? CR4_OSFXSR | CR4_OSXMMEXCPT : 0))) != 0) { MsrLog($"CR4 write {v:X} #GP"); return Throw(EX_GP, 0); }
        if (_msrLog) MsrLog($"CR4 write {v:X}");
        Cr4 = v;
        return true;
    }

    private void CpuidModel()
    {
        switch (Unsafe.Add(ref _h.R0, 0))
        {
            case 0:
            {
                Unsafe.Add(ref _h.R0, 0) = _has686 ? 2u : 1u;
                var v = System.Text.Encoding.ASCII.GetBytes(Model.Vendor.PadRight(12)[..12]);
                Unsafe.Add(ref _h.R0, 3) = BitConverter.ToUInt32(v, 0); Unsafe.Add(ref _h.R0, 2) = BitConverter.ToUInt32(v, 4); Unsafe.Add(ref _h.R0, 1) = BitConverter.ToUInt32(v, 8);
                break;
            }
            case 1 when _strict && Mut("cpuid_p2"): Unsafe.Add(ref _h.R0, 0) = 0x0652; Unsafe.Add(ref _h.R0, 3) = 0; Unsafe.Add(ref _h.R0, 1) = 0; Unsafe.Add(ref _h.R0, 2) = Model.FeatureEdx & ~0x3000000u; break;
            case 1: Unsafe.Add(ref _h.R0, 0) = Model.Signature; Unsafe.Add(ref _h.R0, 3) = _hasSse ? 2u : 0u; Unsafe.Add(ref _h.R0, 1) = 0; Unsafe.Add(ref _h.R0, 2) = Model.FeatureEdx; break;   // EBX brand index 02h = Pentium III (Coppermine tells Celeron / P3 / Xeon apart by it; Win98 SE names the CPU from it)
            // leaf 2 (P6): cache / TLB descriptors of a Deschutes with 512 KB L2: 01 ITLB 4K, 02 ITLB 4M, 03 DTLB 4K, 43 L2 512 KB, 08 L1I 16 KB,
            // 04 DTLB 4M, 0C L1D 16 KB (AL = 1: one call)
            case 2 when _has686: Unsafe.Add(ref _h.R0, 0) = 0x03020101; Unsafe.Add(ref _h.R0, 3) = 0; Unsafe.Add(ref _h.R0, 1) = 0; Unsafe.Add(ref _h.R0, 2) = _hasSse ? 0x0c040882u : 0x0c040843u; break;   // P3 Coppermine: 82 = L2 256 KB 8-way
            default: Unsafe.Add(ref _h.R0, 0) = 0; Unsafe.Add(ref _h.R0, 3) = 0; Unsafe.Add(ref _h.R0, 2) = 0; Unsafe.Add(ref _h.R0, 1) = 0; break;   // (a real P5 returns the leaf 1 data for higher leaves; harmless)
        }
    }

    // the model's extra state in a save state (never written for the legacy model, so its states keep their old layout)
    private void SaveModelState(System.IO.BinaryWriter w)
    {
        w.Write(Model.Id); w.Write(Model.ClockHz);
        w.Write(Cr4); w.Write(_tscOffset); w.Write(_msrCesr); w.Write(_msrCtr0Lo); w.Write(_msrCtr1Lo);
        SaveFpu(w);
        if (_has686)
        {
            w.Write(_sysCs); w.Write(_sysEsp); w.Write(_sysEip);
            foreach (ulong m in _mtrr) w.Write(m);
            w.Write(_pmcEvt0); w.Write(_pmcEvt1); w.Write(_pmc0); w.Write(_pmc1); w.Write(_biosSign);
        }
        if (_hasSse) SaveSse(w);   // after the P6 block: P2 / P55C states keep their layout
        if (_sx) w.Write(_sxFrac);   // 386SX: the dword bus-cycle fraction not charged yet
    }

    private void LoadModelState(System.IO.BinaryReader r)
    {
        string id = r.ReadString(); long clk = r.ReadInt64();
        if (id == Model.Id && clk != Model.ClockHz && Model.ClockSteps != null) SetClockHz(clk);   // a clock-step model: the state's clock (the machine's IPS comes with it)
        if (id != Model.Id || clk != Model.ClockHz)
            throw new System.IO.InvalidDataException($"the state is for CPU {id} at {CpuModel.MhzText(clk)} MHz, this machine has {Model.Id} at {CpuModel.MhzText(Model.ClockHz)} MHz");
        Cr4 = r.ReadUInt32(); _tscOffset = r.ReadInt64(); _msrCesr = r.ReadUInt32(); _msrCtr0Lo = r.ReadUInt32(); _msrCtr1Lo = r.ReadUInt32();
        LoadFpu(r);
        if (_has686)
        {
            _sysCs = r.ReadUInt32(); _sysEsp = r.ReadUInt32(); _sysEip = r.ReadUInt32();
            for (int i = 0; i < _mtrr.Length; i++) _mtrr[i] = r.ReadUInt64();
            _pmcEvt0 = r.ReadUInt64(); _pmcEvt1 = r.ReadUInt64(); _pmc0 = r.ReadUInt64(); _pmc1 = r.ReadUInt64(); _biosSign = r.ReadUInt64();
        }
        if (_hasSse) LoadSse(r);
        if (_sx) _sxFrac = r.ReadInt32();
        if (_old) FlagsMask = _is286 && (Cr0 & 1) != 0 ? 0x7fd7u : Model.FlagsMask;
    }
}
