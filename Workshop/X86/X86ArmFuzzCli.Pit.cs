// Lane FORMS7 (x64 megasprint): the timer's ports for --x86armfuzz (X86_X64PIT, X64Backend.Forms.cs).
//   X86_ARMFUZZ_PIT=1    the fuzz bus has a real 8254 behind ports 40h - 43h, on a clock made of the CPU's Cycle and a wait counter (as PcMachine: every
//                        access waits 3 units), and every port access is logged with the clock. Port 41h ends the batch on some reads, port 42h
//                        raises the interrupt line on some; one seed in four has no IX86TimerPorts (the helper's ordinary bus path).
//                        Off: ports read FFh as before and no random number is drawn.
//   X86_ARMFUZZ_PITPCT=n share of the items (default 25)     X86_ARMFUZZ_PITONLY=k   template k only
//   0 latch counter c, two reads (E6 43 / E4 4c, some through DX), what was read goes into the data
//   1 commands and ports the native form must leave alone: read back, mode + count, OUT 40h - 42h, IN / OUT DX with other ports, 16 and 32 bits
//   2 a loop of 0 (hot; the port stays in DX)
//   3 CLI, latch, reads, STI (an interrupt raised by port 42h is pending under the CLI)
//   4 ring 3 with IOPL 0 (the TSS bitmap decides; some ports denied: #GP, the program ends) or IOPL 3, then back
using System;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

internal static partial class X86ArmFuzzCli
{
    private static readonly bool PitOn = Environment.GetEnvironmentVariable("X86_ARMFUZZ_PIT") == "1";
    private static readonly int PitPct = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_PITPCT"), out int pp) ? pp : 25;
    private static readonly int PitOnly = int.TryParse(Environment.GetEnvironmentVariable("X86_ARMFUZZ_PITONLY"), out int po) ? po : -1;

    /// <summary>X86_ARMFUZZ_CPU=386: the CPU under test is an i386 (the SIB rule of X86_ACCFIX part 100, REV-B2 FIX 3; use X86_ACCFIXMASK with bit 100h), =p3nt the strict
    /// Pentium III. Default: the Pentium II, as ever.</summary>
    private static readonly CpuModel FuzzCpu = Environment.GetEnvironmentVariable("X86_ARMFUZZ_CPU") switch { "386" => CpuModel.I386DX, "p3nt" => CpuModel.PentiumIIINt, _ => CpuModel.PentiumII };

    private sealed partial class Bus
    {
        public bool PitSlow; private Pit8254 _pit = null!; private long _wait; private int _pn;
        private long PitClock => (RevCpu?.Cycle ?? 0) + _wait;
        private void PitReset() { _wait = 0; _pn = 0; RevCpu = null; _pit = new Pit8254(() => PitClock / 3, () => { }); }
        private bool PitEvent(int port) => port == 0x41 && (_pn & 7) == 5 || port == 0x42 && (_pn & 15) == 9;
        private byte PitIn(int port)
        {
            _pn++; _wait += 3; Mix((uint)port, (uint)PitClock, 9);
            if (port is >= 0x40 and <= 0x42)
            {
                byte v = _pit.In(port); Mix(v, 0, 10);
                if (PitEvent(port)) { if (port == 0x41) RevCpu!.EndBatch(); else RevCpu!.RaiseIrq(); }
                return v;
            }
            return (byte)(port ^ _pn);
        }
        private void PitOut(int port, byte v) { _pn++; _wait += 3; Mix((uint)port, v, 11); Mix((uint)PitClock, 0, 12); if (port is >= 0x40 and <= 0x43) _pit.Out(port, v); }
        public bool TimerIn(int port, out byte v)
        {
            v = 0; if (!PitOn || PitSlow) return false;
            _pn++; bool ev = PitEvent(port); _pn--; if (ev) return false;      // (this access ends the batch or raises the line: not a plain one)
            v = PitIn(port); if (I386.PitMutNoWait != 0) _wait -= 3; return true;
        }
        public bool TimerLatch(byte v) { if (!PitOn || PitSlow) return false; PitOut(0x43, v); if (I386.PitMutNoWait != 0) _wait -= 3; return true; }
    }

    private static void PitTake(Gen g, uint v, int k) { if (g.RegOnly) g.Db(0x01, 0xC0 | 6); else g.Db(0x01, 0x05).D32(v + 4 * (uint)k); }   // add [v + 4 k], eax (or add esi, eax)
    private static void PitRead(Gen g, int port, bool dx)
    {
        if (dx) { g.Db(0xBA).D32((uint)port | (g.One(2) ? (uint)g.Rnd(0x10000) << 16 : 0)); g.Db(0xEC); }   // mov edx, port (its upper half is not part of it); in al, dx
        else g.Db(0xE4, port);
    }
    private static void PitLatch(Gen g, int ch, bool dx)
    {
        g.Db(0xB0, ch << 6 | g.Rnd(16));                                        // mov al, latch command (the low four bits mean nothing)
        if (dx) g.Db(0xBA).D32(0x43 | (g.One(2) ? (uint)g.Rnd(0x10000) << 16 : 0)).Db(0xEE); else g.Db(0xE6, 0x43);
    }

    private static bool PitItem(Gen g, Prog p)
    {
        int k = g.Rnd(4); if (g.One(40)) k = 4;
        if (PitOnly >= 0) k = PitOnly;
        if ((g.Avoid & 5) != 0) return false;                                   // (EAX and EDX are written)
        uint v = Data + 0xE800 + (uint)g.Rnd(0x80) * 8;
        int ch = g.Rnd(3);
        switch (k)
        {
            case 0:
            {
                if (g.One(5)) g.Simple();
                PitLatch(g, ch, g.One(3)); if (g.One(3)) g.Db(0x40);
                PitRead(g, 0x40 + (g.One(6) ? g.Rnd(3) : ch), g.One(3)); PitTake(g, v, 0);
                if (g.One(4)) g.Db(0x9C, 0x5A);                                 // pushfd; pop edx (the flags are not touched by a port)
                PitRead(g, 0x40 + ch, g.One(3)); PitTake(g, v, 1);
                return true;
            }
            case 1:
            {
                int n = 1 + g.Rnd(3);
                for (int i = 0; i < n; i++)
                    switch (g.Rnd(8))
                    {
                        case 0: g.Db(0xB0, 0xC0 | g.Rnd(64)); g.Db(0xE6, 0x43); break;                                 // read back
                        case 1: g.Db(0xB0, ch << 6 | 0x10 * (1 + g.Rnd(3)) | 2 * g.Rnd(4)); g.Db(0xE6, 0x43); break;   // a mode
                        case 2: g.Db(0xB0, 1 + g.Rnd(255)); g.Db(0xE6, 0x40 + ch); break;                              // a count
                        case 3: g.Db(0xB0, g.Rnd(256), 0xBA).D32((uint)(g.One(2) ? 0x40 + g.Rnd(4) : 0x3C0 + g.Rnd(32))).Db(0xEE); break;   // out dx, al
                        case 4: { int q = g.One(2) ? 0x3DA : g.One(2) ? 0x140 + g.Rnd(3) : 0x3F + 5 * g.Rnd(2); PitRead(g, q, true); PitTake(g, v, 0); break; }   // in al, dx: next to the timer, or 100h above
                        case 5: g.Db(0x66, 0xE5, g.One(2) ? 0x40 : 0x60); PitTake(g, v, 0); break;                     // in ax, 40h
                        case 6: g.Db(0xE5, 0x80); PitTake(g, v, 1); break;                                            // in eax, 80h
                        default: PitRead(g, 0x40 + ch, g.One(2)); PitTake(g, v, 1); break;                             // a read with nothing latched
                    }
                return true;
            }
            case 2:
            {
                if (g.RegOnly) return false;
                g.Db(0x51, 0xB9).D32((uint)(8 + g.Rnd(40)));                    // push ecx; mov ecx, n
                if (g.One(2)) g.Db(0xBA).D32(0x40u + (uint)ch);
                uint top = g.Here;
                bool dx = g.One(2);
                g.Db(0xB0, ch << 6, 0xE6, 0x43); if (dx) g.Db(0xBA).D32(0x40u + (uint)ch);
                for (int i = 0; i < 2; i++) { if (dx) g.Db(0xEC); else g.Db(0xE4, 0x40 + ch); PitTake(g, v, i); }
                if (g.One(2)) g.Db(0x90);
                g.Db(0x49, 0x75, (int)(top - (g.Here + 3)) & 0xff, 0x59);       // dec ecx; jnz top; pop ecx
                return true;
            }
            case 3:
            {
                g.Db(0x9C, 0xFA); PitLatch(g, 2, false);
                int n = 1 + g.Rnd(6); for (int i = 0; i < n; i++) { PitRead(g, 0x42, g.One(3)); PitTake(g, v, 0); }
                if (g.One(2)) g.Db(0xFB); if (g.One(2)) g.Db(0x90);
                g.Db(0x9D);
                return true;
            }
            default:
            {   // as T1's template 12: IRETD to ring 3, the ports there, INT 40h back
                if (g.RegOnly || g.B.Count > 0x680) return false;
                bool iopl3 = g.One(3); uint dsel = p.Xd ? 0x20u : 0x10u;
                T1Tables(p); var m = p.Img;
                int[] d = { 0x10, 0x03, 0x00, 0xF0, 0x27, 0x89, 0x00, 0x00 };   // 70h: the same TSS with a limit of 310h
                for (int i = 0; i < 8; i++) m[Gdt + 0x70 + i] = (byte)d[i];
                m[T1Tss + 0x66] = 0x00; m[T1Tss + 0x67] = 0x03;                 // the bitmap at 300h: ports 40h - 47h are byte 308h
                m[T1Tss + 0x308] = (byte)(p.Seed % 5 == 0 ? 1 << p.Seed / 5 % 4 : 0xF0); m[T1Tss + 0x309] = 0xFF;
                g.Db(0x89, 0x25).D32(T1SaveEsp).Db(0xC7, 0x05).D32(T1Cont); int contAt = g.B.Count; g.D32(0);
                g.Db(0x65, 0xC6, 0x05).D32(Gdt + 0x75).Db(0x89).Db(0xB8).D32(0x70).Db(0x0F, 0x00, 0xD8);     // (not busy); mov eax, 70h; ltr ax
                g.Db(0x6A, 0x63).Db(0x68).D32(T1Stk3).Db(0x68).D32(iopl3 ? 0x3002u : 0x002u).Db(0x6A, 0x5B).Db(0x68); int uAt = g.B.Count; g.D32(0); g.Db(0xCF);
                uint u = g.Here; for (int i = 0; i < 4; i++) g.B[uAt + i] = (byte)(u >> (8 * i));
                g.Db(0x51, 0xB9).D32((uint)(4 + g.Rnd(30))); uint top = g.Here;                              // push ecx; mov ecx, n
                PitLatch(g, ch, g.One(2)); PitRead(g, 0x40 + ch, false); g.Db(0x36); PitTake(g, v, 0); PitRead(g, 0x40 + ch, g.One(2)); g.Db(0x36); PitTake(g, v, 1);
                g.Db(0x49, 0x75, (int)(top - (g.Here + 3)) & 0xff, 0x59).Db(0xCD, 0x40);                     // dec ecx; jnz top; pop ecx; int 40h
                uint cont = g.Here; for (int i = 0; i < 4; i++) g.B[contAt + i] = (byte)(cont >> (8 * i));
                g.Db(0xB8).D32(dsel).Db(0x8E, 0xD8, 0x8E, 0xC0, 0x8E, 0xD0, 0xB8).D32(0x18).Db(0x8E, 0xE0, 0xB8).D32(0x10).Db(0x8E, 0xE8);   // the segments as main has them
                g.Db(0x68).D32(((uint)g.Rnd(0x1000) & 0xCD5) | 0x202).Db(0x9D);
                return true;
            }
        }
    }
}
