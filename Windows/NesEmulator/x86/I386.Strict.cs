// Intel 80386+ core: NT-class strictness (X86-STRICT W1, our own addition, not in tiny386). Only a CpuModel with Strict (P3NT, the
// Windows 2000 machine) ever reaches this file: Step branches here once per batch on a readonly field, every other hook is behind the
// same field, so the Windows 98 / DOS models run exactly the code they ran before.
//
// What it adds (Intel SDM vol. 3, chapters 6, 7 and 17):
// - exception delivery by the double-fault table: a contributory fault (#DE #TS #NP #SS #GP) during the delivery of a contributory
//   one, or a contributory / #PF during a #PF, is #DF (error code 0); a fault while delivering #DF is shutdown (the machine's reset
//   line, never a host exception); a benign first event lets the second be delivered serially. A failed delivery leaves the CPU as it
//   was before it (registers, segments, CPL), so the second delivery starts from the faulting context.
// - the core's tiny386 aborts inside delivery / task switches / far transfers become faults (Try1 throws StrictFault, caught here).
// - the real-mode IVT limit (#GP, then #DF).
// - faults carry RF in the pushed EFLAGS (all faults but the instruction breakpoint).
// - task switches: target TSS must be a TSS of the GDT (#GP(sel)), available for JMP / CALL / a task gate, busy for IRET (#GP(sel) /
//   #TS(sel)), present (#NP(sel)), limit >= 67h (#TS(sel)); the T bit traps (#DB, DR6.BT) before the new task's first instruction.
// - LTR: null (#GP(0)), LDT selector / not a TSS / a busy TSS (#GP(sel)), not present (#NP(sel)); marks the descriptor busy.
// - debug: MOV DR at CPL > 0 or V86 (#GP(0)), DR7.GD (#DB fault, DR6.BD, GD cleared), DR4 / DR5 alias DR6 / DR7 or #UD with CR4.DE,
//   DR6 / DR7 fixed bits, ICEBP (F1: #DB trap), EFLAGS.TF single step (#DB trap after the instruction, DR6.BS; not after INT n /
//   an interrupt delivery, which clears TF), DR0-3 execute breakpoints (#DB fault before the instruction, RF honoured) and data
//   breakpoints (RW = 01 write, 11 read / write, LEN 1 / 2 / 4: #DB trap after the instruction, DR6.Bn).
// While TF or an enabled DR7 slot is armed, Step runs Exec1Strict: one interpreted instruction at a time, never a compiled block.
// Instructions that can arm it (POPF, IRET, MOV DR, task switches) end the batch in strict mode, so arming takes effect at once.

using System.Runtime.CompilerServices;

namespace NesEmulator.X86;

/// <summary>Strict mode only: a fault inside a multi-step system operation (the old tiny386 abort sites); Excno / Excerr are set.</summary>
internal sealed class StrictFault : Exception
{
    public static readonly StrictFault It = new();
    private StrictFault() : base("x86 strict fault") { }
}

public sealed partial class I386
{
    private readonly bool _strict;
    /// <summary>True on an NT-strict model (<see cref="CpuModel.Strict"/>).</summary>
    public bool Strict => _strict;
    /// <summary>Strict mode: the CPU is in shutdown (a fault while delivering #DF). Cleared by <see cref="Reset"/>.</summary>
    public bool InShutdown;
    /// <summary>Strict mode: called on shutdown (the PC wires it to its reset line, as a chipset does on a shutdown cycle).</summary>
    public Action? OnShutdown;
    /// <summary>Counts of strict events (not saved): #DF raised, shutdowns, #DB raised.</summary>
    public long StrictDf, StrictShutdowns, StrictDb;
    /// <summary>Test only (Workshop --x86strict --mutants): breaks one strict rule on purpose, so each probe cell is shown to catch its
    /// own rule (0 = none; the ids are <see cref="StrictMutants"/>). Read only on strict paths.</summary>
    public int StrictMutant;
    public static readonly string[] StrictMutants =
    {
        "", "no_df", "no_shutdown", "no_rm_idtlimit", "no_icebp", "no_tf", "no_execbp", "no_databp", "no_dr6bits", "no_dr4de", "no_gd",
        "no_drcpl", "no_tbit", "no_tsbusy", "no_tslimit", "no_ltrbusy", "no_ltrtype", "no_rf", "no_tsd", "cpuid_p2", "pf_err_nouser",
        "segerr_zero", "df_err_one", "tf_after_int", "tsc_frozen", "no_restore", "no_pgpe", "no_accessed", "pf_err_nowrite",
    };
    private bool Mut(string id) => StrictMutant != 0 && StrictMutants[StrictMutant] == id;

    private bool _trap;              // the pending exception is a trap: the pushed EIP is the next instruction's
    private uint _dbHit;             // data breakpoint hits (DR6 B0-B3) of the instruction now running
    private bool _dbData;            // a data breakpoint is armed (TranslateLaddr checks only while set)
    private uint _pendBt;            // DR6.BT after a task switch into a TSS with the T bit
    private long _isrSeq;            // bumped per CallIsr in strict mode (single step skips INT n and deliveries)

    private const uint DR6_BD = 1u << 13, DR6_BS = 1u << 14, DR6_BT = 1u << 15;

    private bool DebugArmed => (_h.Flags & TF) != 0 || (Dr[7] & 0xff) != 0;

    private void StepStrict(int stepcount)
    {
        if (Debug != null && Debug.Stop) return;
        if (InShutdown) return;
        if ((_h.Flags & IF) != 0 && Intr)
        {
            Intr = false; Halt = false;
            int no = _bus.AckIrq();
            Ip = NextIp;
            Debug?.Int(this, no, 1, 0);
            DeliverStrict(no, false, -1);
            if (InShutdown) return;
        }
        if (Halt) return;
        if (PubAny) JitPubStep(); else   // HUNT200 hook (I386.JitPub.cs)
        if (!_jitDone.IsEmpty) JitDrain();
        if (SuperTier) SuperSample();
        if (AhOn) AhSample();
        bool ret;
        _trap = false;
        try
        {
            ArmDataBp();
            if (DebugArmed) ret = Exec1Strict(stepcount);
            else ret = Debug == null ? Exec1(stepcount) : Exec1Dbg(stepcount);
        }
        catch (StrictFault) { ret = false; _trap = false; }
        _ifPaddr = 0;
        if (!ret)
        {
            bool pusherr = Excno is EX_DF or EX_TS or EX_NP or EX_SS or EX_GP or EX_PF or EX_AC;
            if (StrictMutant != 0)
            {
                if (Mut("pf_err_nouser") && Excno == EX_PF) Excerr &= ~4u;
                if (Mut("pf_err_nowrite") && Excno == EX_PF) Excerr &= ~2u;
                if (Mut("segerr_zero") && Excno is EX_GP or EX_NP or EX_SS or EX_TS) Excerr = 0;
            }
            if (_trap) Ip = NextIp; else NextIp = Ip;
            ExceptionLog?.Invoke(Excno, Excerr);
            Debug?.Int(this, Excno, 2, Excerr);
            DeliverStrict(Excno, pusherr, _trap ? -1 : Excno);
            _trap = false;
        }
        if (_pendBt != 0 && !InShutdown)
        {
            Dr[6] |= _pendBt; _pendBt = 0;
            Ip = NextIp; Excno = EX_DB; Excerr = 0; StrictDb++;
            ExceptionLog?.Invoke(EX_DB, 0);
            DeliverStrict(EX_DB, false, -1);
        }
    }

    private const int EX_AC = 17;

    /// <summary>Interpreted, one instruction at a time, while TF or a DR7 slot is armed: execute breakpoints before, data breakpoints and
    /// single step after. Returns like Exec1 (false = Excno pending; <see cref="_trap"/> says whether it is a trap).</summary>
    private bool Exec1Strict(int stepcount)
    {
        _steps = stepcount;
        for (; _steps > 0; _steps--)
        {
            uint dr7 = Dr[7];
            bool rf = (_h.Flags & RF) != 0;
            if ((dr7 & 0xff) != 0 && (!rf || Mut("no_rf")))
            {
                uint lin = SegBase[SEG_CS] + NextIp, hit = 0;
                for (int i = 0; i < 4; i++)
                    if (((dr7 >> (2 * i)) & 3) != 0 && ((dr7 >> (16 + 4 * i)) & 3) == 0 && Dr[i] == lin) hit |= 1u << i;
                if (Mut("no_execbp")) hit = 0;
                if (hit != 0) { Dr[6] = (Dr[6] & ~0xfu) | hit | 0xffff0ff0; Ip = NextIp; Excno = EX_DB; Excerr = 0; _trap = false; StrictDb++; return false; }
            }
            bool tf = (_h.Flags & TF) != 0;
            long isr0 = _isrSeq;
            _dbHit = 0;
            int r = Step1(false);
            if (r == FAIL) return false;
            if (rf) _h.Flags &= ~RF;
            uint bits = Mut("no_databp") ? 0 : _dbHit;
            if (tf && (_isrSeq == isr0 || Mut("tf_after_int")) && !Mut("no_tf")) bits |= DR6_BS;
            if (bits != 0) { Dr[6] = (Dr[6] & ~0xfu) | bits | 0xffff0ff0; Excno = EX_DB; Excerr = 0; _trap = true; StrictDb++; return false; }
            if (r == END) return true;
            if (!DebugArmed) return true;
            ArmDataBp();
        }
        return true;
    }

    private void ArmDataBp()
    {
        uint dr7 = Dr[7];
        bool on = false;
        for (int i = 0; i < 4; i++) if (((dr7 >> (2 * i)) & 3) != 0 && ((dr7 >> (16 + 4 * i)) & 1) != 0) on = true;
        _dbData = on;
    }

    /// <summary>A data access at <paramref name="laddr"/> while a data breakpoint is armed (rwm: 1 read, 2 write, 3 both).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DataBp(uint laddr, int size, int rwm)
    {
        uint dr7 = Dr[7];
        for (int i = 0; i < 4; i++)
        {
            if (((dr7 >> (2 * i)) & 3) == 0) continue;
            uint rw = (dr7 >> (16 + 4 * i)) & 3, len = (dr7 >> (18 + 4 * i)) & 3;
            if (rw == 0 || rw == 2) continue;                       // execute / I/O
            if (rw == 1 && (rwm & 2) == 0) continue;                // write only
            uint n = len == 0 ? 1u : len == 1 ? 2u : len == 3 ? 4u : 8u;
            uint b = Dr[i] & ~(n - 1);
            if (laddr < b + n && laddr + (uint)size > b) _dbHit |= 1u << i;
        }
    }

    // ---------------- exception delivery ----------------

    private static int ExClass(int no) => no switch { 0 or 10 or 11 or 12 or 13 => 1, 14 => 2, _ => 0 };   // 0 benign, 1 contributory, 2 #PF

    private struct CpuSnap
    {
        public uint[] R, Sel, Base, Lim, Fl;
        public uint Flags, Ip, NextIp, Cr0, Cr3;
        public int Cpl; public bool Code16; public uint SpMask;
    }

    private CpuSnap Snap() => new()
    {
        R = R.ToArray(), Sel = (uint[])SegSel.Clone(), Base = (uint[])SegBase.Clone(), Lim = (uint[])SegLimit.Clone(), Fl = (uint[])SegFlags.Clone(),
        Flags = _h.Flags, Ip = Ip, NextIp = NextIp, Cr0 = Cr0, Cr3 = Cr3, Cpl = Cpl, Code16 = Code16, SpMask = SpMask,
    };

    private void Restore(in CpuSnap s)
    {
        s.R.CopyTo(R); s.Sel.CopyTo(SegSel, 0); s.Base.CopyTo(SegBase, 0); s.Lim.CopyTo(SegLimit, 0); s.Fl.CopyTo(SegFlags, 0);
        _h.Flags = s.Flags; Ip = s.Ip; NextIp = s.NextIp; Cr0 = s.Cr0; Cpl = s.Cpl; Code16 = s.Code16; SpMask = s.SpMask;
        if (Cr3 != s.Cr3) { Cr3 = s.Cr3; TlbClear(); }
        SegGen++; _h.CcMask = 0; _ifLim = true;   // (part 80: CS may have changed)
    }

    /// <summary>One delivery attempt; false = it faulted (Excno / Excerr = the new fault) and the CPU is as before the attempt.</summary>
    private bool TryIsr(int no, bool pusherr, int ext)
    {
        RefreshFlags(); _h.CcMask = 0;
        var s = Snap();
        bool ok;
        try { ok = CallIsr(no, pusherr, ext); }
        catch (StrictFault) { ok = false; }
        if (!ok && !Mut("no_restore")) { int e = Excno; uint er = Excerr; Restore(s); Excno = e; Excerr = er; }
        return ok;
    }

    /// <summary>Delivers vector <paramref name="no"/> by the double-fault rules. <paramref name="fault"/> = the vector when it is a fault
    /// (RF goes into the pushed EFLAGS unless it is the instruction breakpoint), -1 for an interrupt or a trap.</summary>
    private void DeliverStrict(int no, bool pusherr, int fault)
    {
        int first = no;
        for (int guard = 0; guard < 4; guard++)
        {
            if (fault >= 0 && (Cr0 & 1) != 0 && !(fault == EX_DB && (Dr[6] & 0xf) != 0 && (Dr[6] & DR6_BS) == 0)) _h.Flags |= RF;
            if (TryIsr(no, pusherr, 1)) return;
            _h.Flags &= ~RF;
            int second = Excno;
            ExceptionLog?.Invoke(second, Excerr);
            if (no == EX_DF) { if (Mut("no_shutdown")) Abort("exception 8 delivery failed"); Shutdown(); return; }
            int c1 = ExClass(first), c2 = ExClass(second);
            if (((c1 == 1 && c2 == 1) || (c1 == 2 && c2 != 0)) && !Mut("no_df"))
            {
                StrictDf++;
                Excno = EX_DF; Excerr = Mut("df_err_one") ? 1u : 0u;
                ExceptionLog?.Invoke(EX_DF, 0);
                no = EX_DF; pusherr = true; fault = -1;
                continue;
            }
            // benign first event: the second is delivered serially (it is now the first)
            first = second; no = second; fault = second;
            pusherr = second is EX_DF or EX_TS or EX_NP or EX_SS or EX_GP or EX_PF or EX_AC;
        }
        Shutdown();
    }

    private void Shutdown()
    {
        StrictShutdowns++;
        InShutdown = true; Halt = true;
        OnShutdown?.Invoke();
    }

    // ---------------- instructions ----------------

    private int Icebp()
    {
        if (Mut("no_icebp")) return K(Throw0(EX_UD));
        Excno = EX_DB; Excerr = 0; _trap = true; StrictDb++;
        return FAIL;
    }

    /// <summary>MOV r32, DRn / MOV DRn, r32 (0F 21 / 0F 23) by the rules.</summary>
    private int MovDrStrict(bool write)
    {
        if (!Fetch8(out uint modrm)) return FAIL;
        if ((Cr0 & 1) != 0 && (Cpl != 0 || (_h.Flags & VM) != 0) && !Mut("no_drcpl")) return K(Throw(EX_GP, 0));
        int reg = (int)((modrm >> 3) & 7), rm = (int)(modrm & 7);
        if (reg == 4 || reg == 5)
        {
            if ((Cr4 & CR4_DE) != 0 && !Mut("no_dr4de")) return K(Throw0(EX_UD));
            reg += 2;
        }
        if ((Dr[7] & DR6_BD) != 0 && !Mut("no_gd"))   // DR7.GD (bit 13): the debugger's guard
        {
            Dr[7] &= ~DR6_BD; Dr[6] |= DR6_BD | 0xffff0ff0; StrictDb++;
            return K(Throw0(EX_DB));
        }
        if (Mut("no_dr6bits")) { if (write) Dr[reg] = Unsafe.Add(ref _h.R0, rm); else Unsafe.Add(ref _h.R0, rm) = Dr[reg]; return write ? END : OK; }
        if (!write) { Unsafe.Add(ref _h.R0, rm) = reg == 6 ? Dr[6] | 0xffff0ff0 : reg == 7 ? (Dr[7] & 0xffff23ff) | 0x400 : Dr[reg]; return OK; }
        uint v = Unsafe.Add(ref _h.R0, rm);
        if (reg == 6) Dr[6] = (v & 0xe00f) | 0xffff0ff0;
        else if (reg == 7) Dr[7] = (v & 0xffff23ff) | 0x400;
        else Dr[reg] = v;
        return END;   // DR7 / DR0-3 may arm the strict loop: end the batch
    }

    /// <summary>Sets the accessed bit of a code / data descriptor on a segment load (strict mode).</summary>
    private bool MarkAccessed(uint sel)
    {
        uint bas = (sel & 4) != 0 ? SegBase[SEG_LDT] : GdtBase;
        var m = new OptAddr();
        if (!TranslateLaddr(ref m, 3, bas + (sel & ~7u) + 5, 1, 0)) return false;
        Store8(ref m, Load8(ref m) | 1u);
        return true;
    }

    /// <summary>LTR by the rules: a present, available TSS of the GDT; marks it busy.</summary>
    private bool LtrStrict(uint sel)
    {
        sel &= 0xffff;
        if ((Cr0 & 1) == 0 || (_h.Flags & VM) != 0) return Throw0(EX_UD);
        if ((sel & ~3u) == 0) return Throw(EX_GP, 0);
        if ((sel & 4) != 0) return Throw(EX_GP, sel & ~3u);
        if (!ReadDesc(sel, out uint w1, out uint w2)) return false;
        uint type = (w2 >> 8) & 0x1f;
        if (type != 1 && type != 9 && !Mut("no_ltrtype")) return Throw(EX_GP, sel & ~3u);
        if ((w2 & 0x8000) == 0) return Throw(EX_NP, sel & ~3u);
        var m = new OptAddr();
        if (!TranslateLaddr(ref m, 3, GdtBase + (sel & ~7u) + 4, 4, 0)) return false;
        if (!Mut("no_ltrbusy")) { w2 |= 1u << 9; Store32(ref m, w2); }
        return SetSegDesc(SEG_TR, sel, w1, w2);
    }

    /// <summary>Task switch checks before anything changes: the target must be a present TSS of the GDT, available (JMP / CALL / gate)
    /// or busy (IRET), with a limit of at least 67h (2Bh for a 16-bit TSS).</summary>
    private bool TaskSwitchCheck(uint tss, int swType)
    {
        tss &= 0xffff;
        if ((tss & 4) != 0) return Throw(swType == TS_IRET ? EX_TS : EX_GP, tss & ~3u);
        if (!ReadDesc(tss, out uint w1, out uint w2)) return false;
        uint type = (w2 >> 8) & 0x1f;
        bool busy = (type & 2) != 0;
        if ((type & 0x15) != 1) return Throw(swType == TS_IRET ? EX_TS : EX_GP, tss & ~3u);
        if ((swType == TS_IRET ? !busy : busy) && !Mut("no_tsbusy")) return Throw(swType == TS_IRET ? EX_TS : EX_GP, tss & ~3u);
        if ((w2 & 0x8000) == 0) return Throw(EX_NP, tss & ~3u);
        uint lim = (w2 & 0xf0000) | (w1 & 0xffff);
        if ((w2 & 0x00800000) != 0) lim = (lim << 12) | 0xfff;
        if (lim < ((type & 8) != 0 ? 0x67u : 0x2bu) && !Mut("no_tslimit")) return Throw(EX_TS, tss & ~3u);
        return true;
    }

    /// <summary>After a task switch: the T bit of the new TSS arms a #DB trap; the batch ends (TF / DR7 may have changed).</summary>
    private void TaskSwitchDone()
    {
        var m = new OptAddr();
        if (Translate(ref m, 1, SEG_TR, 0x64, 2, 0) && (Load16(ref m) & 1) != 0 && !Mut("no_tbit")) _pendBt = DR6_BT;
        _steps = 1;
    }
}
