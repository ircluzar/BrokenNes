using System;

namespace NesEmulator.Snes;

/// <summary>
/// Capcom Cx4 (Mega Man X2 / X3, Rockman X2 / X3), high-level: every command the games use is
/// computed directly in C# the instant the SNES writes the command register, so no Cx4 data ROM
/// (firmware) is needed. The chip is a LoROM cart's helper: 3 KB of RAM at $6000-$6BFF and its
/// registers at $7F00-$7FFF in banks $00-$3F / $80-$BF; ROM stays the cartridge's.
///
/// Ported line by line from bsnes v063 src/chip/cx4 (cx4.cpp, functions.cpp, oam.cpp, opcodes.cpp,
/// data.cpp, serialization.cpp). Licence: GNU GPL v2 (bsnes v063 data/license.html).
/// Credits (from the source): "Portions (c) anomie, Overload, zsKnight, Nach, byuu".
/// The tables at the end (immediate data, wave offsets, sine tables) are the HLE math tables from
/// bsnes data.cpp, not a dump of the chip's firmware.
/// </summary>
public sealed partial class CX4_SFC : ISnesCoprocessor
{
    public string Name => "Cx4 (HLE)";

    private readonly byte[] ram = new byte[0x0C00];
    private readonly byte[] reg = new byte[0x0100];
    private uint r0, r1, r2, r3, r4, r5;
    private short C4WFXVal, C4WFYVal, C4WFZVal, C4WFX2Val, C4WFY2Val, C4WFDist, C4WFScale;
    private short C41FXVal, C41FYVal, C41FAngleRes, C41FDist, C41FDistVal;

    private Func<uint, byte> bus = _ => 0;

    /// <summary>Commands executed since reset (debug / tests).</summary>
    public long Commands { get; private set; }

    public CX4_SFC() { Reset(); }

    public void Reset() { Array.Clear(ram); Array.Clear(reg); }

    public void AttachBusReader(Func<uint, byte> read) => bus = read;

    public bool Owns(uint bank, uint offset) => (bank & 0x40) == 0 && offset >= 0x6000 && offset < 0x8000;

    public byte Read(uint bank, uint offset, long masterClock) => read(offset);
    public void Write(uint bank, uint offset, byte value, long masterClock) => write(offset, value);

    public string Describe() => $"Cx4 HLE: {Commands} commands, last ${reg[0x4F]:X2}/{reg[0x4D]:X2}";

    private byte busRead(uint a) => bus(a & 0xFFFFFF);

    // ---------------- cx4.cpp ----------------

    private uint ldr(int r) { int a = 0x80 + r * 3; return (uint)(reg[a] | reg[a + 1] << 8 | reg[a + 2] << 16); }
    private void str(int r, uint data) { int a = 0x80 + r * 3; reg[a] = (byte)data; reg[a + 1] = (byte)(data >> 8); reg[a + 2] = (byte)(data >> 16); }

    private static void mul(uint x, uint y, out uint rl, out uint rh)
    {
        long rx = x & 0xFFFFFF, ry = y & 0xFFFFFF;
        if ((rx & 0x800000) != 0) rx |= ~0x7FFFFFL;
        if ((ry & 0x800000) != 0) ry |= ~0x7FFFFFL;
        rx *= ry;
        rl = (uint)(rx & 0xFFFFFF);
        rh = (uint)((rx >> 24) & 0xFFFFFF);
    }

    private uint sin(uint rx)
    {
        r0 = rx & 0x1FF;
        if ((r0 & 0x100) != 0) r0 ^= 0x1FF;
        if ((r0 & 0x080) != 0) r0 ^= 0x0FF;
        return (rx & 0x100) != 0 ? sin_table[r0 + 0x80] : sin_table[r0];
    }

    private uint cos(uint rx) => sin(rx + 0x080);

    private void immediate_reg(int start)
    {
        r0 = ldr(0);
        for (int i = start; i < 48; i++)
        {
            if ((r0 & 0x0FFF) < 0x0C00) ram[r0 & 0x0FFF] = immediate_data[i];
            r0++;
        }
        str(0, r0);
    }

    private void transfer_data()
    {
        uint src = (uint)(reg[0x40] | reg[0x41] << 8 | reg[0x42] << 16);
        ushort count = (ushort)(reg[0x43] | reg[0x44] << 8);
        ushort dest = (ushort)(reg[0x45] | reg[0x46] << 8);
        // a transfer whose destination covers $1F47 must not start a nested transfer (fuzzed ROMs recursed into a stack overflow)
        inTransfer = true;
        try { for (uint i = 0; i < count; i++) write(dest++, busRead(src++)); }
        finally { inTransfer = false; }
    }
    private bool inTransfer;

    private void write(uint addr, byte data)
    {
        addr &= 0x1FFF;
        if (addr < 0x0C00) { ram[addr] = data; return; }
        if (addr < 0x1F00) return;
        reg[addr & 0xFF] = data;
        if (addr == 0x1F47) { if (!inTransfer) transfer_data(); return; }
        if (addr == 0x1F4F)
        {
            Commands++;
            if (reg[0x4D] == 0x0E && (data & 0xC3) == 0) { reg[0x80] = (byte)(data >> 2); return; }   // test command
            switch (data)
            {
                case 0x00: op00(); break;
                case 0x01: op01(); break;
                case 0x05: op05(); break;
                case 0x0D: op0d(); break;
                case 0x10: op10(); break;
                case 0x13: op13(); break;
                case 0x15: op15(); break;
                case 0x1F: op1f(); break;
                case 0x22: op22(); break;
                case 0x25: op25(); break;
                case 0x2D: op2d(); break;
                case 0x40: op40(); break;
                case 0x54: op54(); break;
                case 0x5C: str(0, 0); immediate_reg(0); break;
                case >= 0x5E and <= 0x7C when (data & 1) == 0: immediate_reg((data - 0x5E) / 2 * 3); break;
                case 0x89: str(0, 0x054336); str(1, 0xFFFFFF); break;
            }
        }
    }

    private void writew(uint addr, int data) { write(addr, (byte)data); write(addr + 1, (byte)(data >> 8)); }

    private byte read(uint addr)
    {
        addr &= 0x1FFF;
        if (addr < 0x0C00) return ram[addr];
        if (addr >= 0x1F00) return reg[addr & 0xFF];
        return 0;   // unmapped (bsnes: the CPU's open bus)
    }

    private ushort readw(uint addr) => (ushort)(read(addr) | read(addr + 1) << 8);
    private uint readl(uint addr) => (uint)(read(addr) | read(addr + 1) << 8 | read(addr + 2) << 16);

    private void ramOr(long i, byte v) { if ((ulong)i < (ulong)ram.Length) ram[i] |= v; }

    // ---------------- opcodes.cpp ----------------

    private void op00()
    {
        switch (reg[0x4D])
        {
            case 0x00: op00_00(); break;
            case 0x03: C4DoScaleRotate(0); break;
            case 0x05: op00_05(); break;
            case 0x07: C4DoScaleRotate(64); break;
            case 0x08: C4DrawWireFrame(); break;
            case 0x0B: op00_0b(); break;
            case 0x0C: op00_0c(); break;
        }
    }

    private void op01() { Array.Clear(ram, 0x300, 2304); C4DrawWireFrame(); }

    private void op05()
    {
        int temp = 0x10000;
        if (readw(0x1F83) != 0) temp = ((temp / readw(0x1F83)) * readw(0x1F81)) >> 8;
        writew(0x1F80, temp);
    }

    private void op0d()
    {
        C41FXVal = (short)readw(0x1F80);
        C41FYVal = (short)readw(0x1F83);
        C41FDistVal = (short)readw(0x1F86);
        double tanval = Math.Sqrt((double)C41FYVal * C41FYVal + (double)C41FXVal * C41FXVal);
        tanval = C41FDistVal / tanval;
        C41FYVal = D2S(C41FYVal * tanval * 0.99);
        C41FXVal = D2S(C41FXVal * tanval * 0.98);
        writew(0x1F89, C41FXVal);
        writew(0x1F8C, C41FYVal);
    }

    private void op10()
    {
        r0 = ldr(0); r1 = ldr(1);
        r4 = r0 & 0x1FF;
        if ((r1 & 0x8000) != 0) r1 |= ~0x7FFFu;
        mul(cos(r4), r1, out r5, out r2);
        r5 = (r5 >> 16) & 0xFF; r2 = (r2 << 8) + r5;
        mul(sin(r4), r1, out r5, out r3);
        r5 = (r5 >> 16) & 0xFF; r3 = (r3 << 8) + r5;
        str(0, r0); str(1, r1); str(2, r2); str(3, r3); str(4, r4); str(5, r5);
    }

    private void op13()
    {
        r0 = ldr(0); r1 = ldr(1);
        r4 = r0 & 0x1FF;
        mul(cos(r4), r1, out r5, out r2);
        r5 = (r5 >> 8) & 0xFFFF; r2 = (r2 << 16) + r5;
        mul(sin(r4), r1, out r5, out r3);
        r5 = (r5 >> 8) & 0xFFFF; r3 = (r3 << 16) + r5;
        str(0, r0); str(1, r1); str(2, r2); str(3, r3); str(4, r4); str(5, r5);
    }

    private void op15()
    {
        C41FXVal = (short)readw(0x1F80);
        C41FYVal = (short)readw(0x1F83);
        C41FDist = D2S(Math.Sqrt((double)C41FXVal * C41FXVal + (double)C41FYVal * C41FYVal));
        writew(0x1F80, C41FDist);
    }

    private void op1f()
    {
        C41FXVal = (short)readw(0x1F80);
        C41FYVal = (short)readw(0x1F83);
        if (C41FXVal == 0) C41FAngleRes = (short)(C41FYVal > 0 ? 0x080 : 0x180);
        else
        {
            double tanval = (double)C41FYVal / C41FXVal;
            C41FAngleRes = D2S(Math.Atan(tanval) / (Math.PI * 2) * 512);
            if (C41FXVal < 0) C41FAngleRes += 0x100;
            C41FAngleRes &= 0x1FF;
        }
        writew(0x1F86, C41FAngleRes);
    }

    private static int Tan(int a) => CosTable[a] != 0 ? (SinTable[a] << 16) / CosTable[a] : int.MinValue;

    private void op22()
    {
        int angle1 = readw(0x1F8C) & 0x1FF, angle2 = readw(0x1F8F) & 0x1FF;
        int tan1 = Tan(angle1), tan2 = Tan(angle2);
        short y = (short)(readw(0x1F83) - readw(0x1F89));
        short left, right;
        for (int j = 0; j < 225; j++, y++)
        {
            if (y >= 0)
            {
                left = (short)(((tan1 * y) >> 16) - readw(0x1F80) + readw(0x1F86));
                right = (short)(((tan2 * y) >> 16) - readw(0x1F80) + readw(0x1F86) + readw(0x1F93));
                if (left < 0 && right < 0) { left = 1; right = 0; }
                else if (left < 0) left = 0;
                else if (right < 0) right = 0;
                if (left > 255 && right > 255) { left = 255; right = 254; }
                else if (left > 255) left = 255;
                else if (right > 255) right = 255;
            }
            else { left = 1; right = 0; }
            ram[j + 0x800] = (byte)left;
            ram[j + 0x900] = (byte)right;
        }
    }

    private void op25() { r0 = ldr(0); r1 = ldr(1); mul(r0, r1, out r0, out r1); str(0, r0); str(1, r1); }

    private void op2d()
    {
        C4WFXVal = (short)readw(0x1F81);
        C4WFYVal = (short)readw(0x1F84);
        C4WFZVal = (short)readw(0x1F87);
        C4WFX2Val = read(0x1F89);
        C4WFY2Val = read(0x1F8A);
        C4WFDist = read(0x1F8B);
        C4WFScale = (short)readw(0x1F90);
        C4TransfWireFrame2();
        writew(0x1F80, C4WFXVal);
        writew(0x1F83, C4WFYVal);
    }

    private void op40() { r0 = 0; for (int i = 0; i < 0x800; i++) r0 += ram[i]; str(0, r0); }

    private void op54() { r0 = ldr(0); mul(r0, r0, out r1, out r2); str(1, r1); str(2, r2); }

    // ---------------- functions.cpp ----------------

    /// <summary>C's (int16)double: truncate toward zero, then keep the low 16 bits.</summary>
    private static short D2S(double v) => double.IsNaN(v) ? (short)0 : (short)(long)Math.Clamp(Math.Truncate(v), long.MinValue / 2, long.MaxValue / 2);

    private void C4TransfWireFrame()
    {
        double c4x = C4WFXVal, c4y = C4WFYVal, c4z = C4WFZVal - 0x95;
        double tanval, c4x2, c4y2, c4z2;
        tanval = -(double)C4WFX2Val * Math.PI * 2 / 128;
        c4y2 = c4y * Math.Cos(tanval) - c4z * Math.Sin(tanval);
        c4z2 = c4y * Math.Sin(tanval) + c4z * Math.Cos(tanval);
        tanval = -(double)C4WFY2Val * Math.PI * 2 / 128;
        c4x2 = c4x * Math.Cos(tanval) + c4z2 * Math.Sin(tanval);
        c4z = c4x * -Math.Sin(tanval) + c4z2 * Math.Cos(tanval);
        tanval = -(double)C4WFDist * Math.PI * 2 / 128;
        c4x = c4x2 * Math.Cos(tanval) - c4y2 * Math.Sin(tanval);
        c4y = c4x2 * Math.Sin(tanval) + c4y2 * Math.Cos(tanval);
        C4WFXVal = D2S(c4x * C4WFScale / (0x90 * (c4z + 0x95)) * 0x95);
        C4WFYVal = D2S(c4y * C4WFScale / (0x90 * (c4z + 0x95)) * 0x95);
    }

    private void C4CalcWireFrame()
    {
        C4WFXVal = (short)(C4WFX2Val - C4WFXVal);
        C4WFYVal = (short)(C4WFY2Val - C4WFYVal);
        int ax = Math.Abs((int)C4WFXVal), ay = Math.Abs((int)C4WFYVal);
        if (ax > ay)
        {
            C4WFDist = (short)(ax + 1);
            C4WFYVal = (short)(256 * (long)C4WFYVal / ax);
            C4WFXVal = (short)(C4WFXVal < 0 ? -256 : 256);
        }
        else if (C4WFYVal != 0)
        {
            C4WFDist = (short)(ay + 1);
            C4WFXVal = (short)(256 * (long)C4WFXVal / ay);
            C4WFYVal = (short)(C4WFYVal < 0 ? -256 : 256);
        }
        else C4WFDist = 0;
    }

    private void C4TransfWireFrame2()
    {
        double c4x = C4WFXVal, c4y = C4WFYVal, c4z = C4WFZVal;
        double tanval, c4x2, c4y2, c4z2;
        tanval = -(double)C4WFX2Val * Math.PI * 2 / 128;
        c4y2 = c4y * Math.Cos(tanval) - c4z * Math.Sin(tanval);
        c4z2 = c4y * Math.Sin(tanval) + c4z * Math.Cos(tanval);
        tanval = -(double)C4WFY2Val * Math.PI * 2 / 128;
        c4x2 = c4x * Math.Cos(tanval) + c4z2 * Math.Sin(tanval);
        c4z = c4x * -Math.Sin(tanval) + c4z2 * Math.Cos(tanval);
        tanval = -(double)C4WFDist * Math.PI * 2 / 128;
        c4x = c4x2 * Math.Cos(tanval) - c4y2 * Math.Sin(tanval);
        c4y = c4x2 * Math.Sin(tanval) + c4y2 * Math.Cos(tanval);
        C4WFXVal = D2S(c4x * C4WFScale / 0x100);
        C4WFYVal = D2S(c4y * C4WFScale / 0x100);
    }

    private void C4DrawWireFrame()
    {
        uint line = readl(0x1F80);
        uint point1, point2;
        for (int i = ram[0x0295]; i > 0; i--, line += 5)
        {
            if (busRead(line) == 0xFF && busRead(line + 1) == 0xFF)
            {
                int tmp = (int)line - 5;
                while (busRead((uint)(tmp + 2)) == 0xFF && busRead((uint)(tmp + 3)) == 0xFF && (tmp + 2) >= 0) tmp -= 5;
                point1 = (uint)(read(0x1F82) << 16 | busRead((uint)(tmp + 2)) << 8 | busRead((uint)(tmp + 3)));
            }
            else point1 = (uint)(read(0x1F82) << 16 | busRead(line) << 8 | busRead(line + 1));
            point2 = (uint)(read(0x1F82) << 16 | busRead(line + 2) << 8 | busRead(line + 3));

            short X1 = (short)(busRead(point1) << 8 | busRead(point1 + 1));
            short Y1 = (short)(busRead(point1 + 2) << 8 | busRead(point1 + 3));
            short Z1 = (short)(busRead(point1 + 4) << 8 | busRead(point1 + 5));
            short X2 = (short)(busRead(point2) << 8 | busRead(point2 + 1));
            short Y2 = (short)(busRead(point2 + 2) << 8 | busRead(point2 + 3));
            short Z2 = (short)(busRead(point2 + 4) << 8 | busRead(point2 + 5));
            byte color = busRead(line + 4);
            C4DrawLine(X1, Y1, Z1, X2, Y2, Z2, color);
        }
    }

    private void C4DrawLine(int X1, int Y1, short Z1, int X2, int Y2, short Z2, byte color)
    {
        C4WFXVal = (short)X1; C4WFYVal = (short)Y1; C4WFZVal = Z1;
        C4WFScale = read(0x1F90);
        C4WFX2Val = read(0x1F86);
        C4WFY2Val = read(0x1F87);
        C4WFDist = read(0x1F88);
        C4TransfWireFrame2();
        X1 = (C4WFXVal + 48) << 8;
        Y1 = (C4WFYVal + 48) << 8;

        C4WFXVal = (short)X2; C4WFYVal = (short)Y2; C4WFZVal = Z2;
        C4TransfWireFrame2();
        X2 = (C4WFXVal + 48) << 8;
        Y2 = (C4WFYVal + 48) << 8;

        C4WFXVal = (short)(X1 >> 8); C4WFYVal = (short)(Y1 >> 8);
        C4WFX2Val = (short)(X2 >> 8); C4WFY2Val = (short)(Y2 >> 8);
        C4CalcWireFrame();
        X2 = C4WFXVal;
        Y2 = C4WFYVal;

        for (int i = C4WFDist != 0 ? C4WFDist : 1; i > 0; i--)
        {
            if (X1 > 0xFF && Y1 > 0xFF && X1 < 0x6000 && Y1 < 0x6000)
            {
                int addr = (ushort)((((Y1 >> 8) >> 3) << 8) - (((Y1 >> 8) >> 3) << 6) + (((X1 >> 8) >> 3) << 4) + ((Y1 >> 8) & 7) * 2);
                byte bit = (byte)(0x80 >> ((X1 >> 8) & 7));
                ram[addr + 0x300] &= (byte)~bit;
                ram[addr + 0x301] &= (byte)~bit;
                if ((color & 1) != 0) ram[addr + 0x300] |= bit;
                if ((color & 2) != 0) ram[addr + 0x301] |= bit;
            }
            X1 += X2;
            Y1 += Y2;
        }
    }

    private void C4DoScaleRotate(int rowPadding)
    {
        short A, B, C, D;
        int XScale = readw(0x1F8F), YScale = readw(0x1F92);
        if ((XScale & 0x8000) != 0) XScale = 0x7FFF;
        if ((YScale & 0x8000) != 0) YScale = 0x7FFF;
        int angle = readw(0x1F80);
        if (angle == 0) { A = (short)XScale; B = 0; C = 0; D = (short)YScale; }
        else if (angle == 128) { A = 0; B = (short)-YScale; C = (short)XScale; D = 0; }
        else if (angle == 256) { A = (short)-XScale; B = 0; C = 0; D = (short)-YScale; }
        else if (angle == 384) { A = 0; B = (short)YScale; C = (short)-XScale; D = 0; }
        else
        {
            int a = angle & 0x1FF;
            A = (short)((CosTable[a] * XScale) >> 15);
            B = (short)-((SinTable[a] * YScale) >> 15);
            C = (short)((SinTable[a] * XScale) >> 15);
            D = (short)((CosTable[a] * YScale) >> 15);
        }

        byte w = (byte)(read(0x1F89) & ~7), h = (byte)(read(0x1F8C) & ~7);
        Array.Clear(ram, 0, Math.Min(ram.Length, (w + rowPadding / 4) * h / 2));

        int Cx = (short)readw(0x1F83), Cy = (short)readw(0x1F86);
        int LineX = (Cx << 12) - Cx * A - Cx * B;
        int LineY = (Cy << 12) - Cy * C - Cy * D;

        int outidx = 0;
        byte bit = 0x80;
        for (int y = 0; y < h; y++)
        {
            uint X = (uint)LineX, Y = (uint)LineY;
            for (int x = 0; x < w; x++)
            {
                byte b;
                if ((X >> 12) >= w || (Y >> 12) >= h) b = 0;
                else
                {
                    uint addr = (Y >> 12) * w + (X >> 12);
                    b = read(0x600 + (addr >> 1));
                    if ((addr & 1) != 0) b >>= 4;
                }
                if ((b & 1) != 0) ramOr(outidx, bit);
                if ((b & 2) != 0) ramOr(outidx + 1, bit);
                if ((b & 4) != 0) ramOr(outidx + 16, bit);
                if ((b & 8) != 0) ramOr(outidx + 17, bit);
                bit >>= 1;
                if (bit == 0) { bit = 0x80; outidx += 32; }
                X += (uint)A;
                Y += (uint)C;
            }
            outidx += 2 + rowPadding;
            if ((outidx & 0x10) != 0) outidx &= ~0x10;
            else outidx -= w * 4 + rowPadding;
            LineX += B;
            LineY += D;
        }
    }

    // ---------------- oam.cpp ----------------

    private void op00_00()
    {
        uint oamptr = (uint)ram[0x626] << 2;
        for (int i = 0x1FD; i > oamptr && i >= 0; i -= 4) ram[i] = 0xE0;

        ushort globalx = readw(0x621), globaly = readw(0x623);
        uint oamptr2 = 0x200 + (uint)(ram[0x626] >> 2);
        if (ram[0x620] == 0) return;

        byte sprcount = (byte)(128 - ram[0x626]);
        int offset = (ram[0x626] & 3) * 2;
        uint srcptr = 0x220;

        for (int i = ram[0x620]; i > 0 && sprcount > 0; i--, srcptr += 16)
        {
            short sprx = (short)(readw(srcptr) - globalx);
            short spry = (short)(readw(srcptr + 2) - globaly);
            byte sprname = ram[srcptr + 5];
            byte sprattr = (byte)(ram[srcptr + 4] | ram[srcptr + 6]);

            uint spraddr = readl(srcptr + 7);
            if (busRead(spraddr) != 0)
            {
                for (int sprcnt = busRead(spraddr++); sprcnt > 0 && sprcount > 0; sprcnt--, spraddr += 4)
                {
                    short x = (sbyte)busRead(spraddr + 1);
                    if ((sprattr & 0x40) != 0) x = (short)(-x - ((busRead(spraddr) & 0x20) != 0 ? 16 : 8));
                    x += sprx;
                    if (x >= -16 && x <= 272)
                    {
                        short y = (sbyte)busRead(spraddr + 2);
                        if ((sprattr & 0x80) != 0) y = (short)(-y - ((busRead(spraddr) & 0x20) != 0 ? 16 : 8));
                        y += spry;
                        if (y >= -16 && y <= 224)
                        {
                            if (oamptr + 3 >= ram.Length || oamptr2 >= ram.Length) return;
                            ram[oamptr] = (byte)x;
                            ram[oamptr + 1] = (byte)y;
                            ram[oamptr + 2] = (byte)(sprname + busRead(spraddr + 3));
                            ram[oamptr + 3] = (byte)(sprattr ^ (busRead(spraddr) & 0xC0));
                            ram[oamptr2] &= (byte)~(3 << offset);
                            if ((x & 0x100) != 0) ram[oamptr2] |= (byte)(1 << offset);
                            if ((busRead(spraddr) & 0x20) != 0) ram[oamptr2] |= (byte)(2 << offset);
                            oamptr += 4;
                            sprcount--;
                            offset = (offset + 2) & 6;
                            if (offset == 0) oamptr2++;
                        }
                    }
                }
            }
            else if (sprcount > 0)
            {
                if (oamptr + 3 >= ram.Length || oamptr2 >= ram.Length) return;
                ram[oamptr] = (byte)sprx;
                ram[oamptr + 1] = (byte)spry;
                ram[oamptr + 2] = sprname;
                ram[oamptr + 3] = sprattr;
                ram[oamptr2] &= (byte)~(3 << offset);
                if ((sprx & 0x100) != 0) ram[oamptr2] |= (byte)(3 << offset);
                else ram[oamptr2] |= (byte)(2 << offset);
                oamptr += 4;
                sprcount--;
                offset = (offset + 2) & 6;
                if (offset == 0) oamptr2++;
            }
        }
    }

    private void op00_05()
    {
        C4WFX2Val = read(0x1F83);
        C4WFY2Val = read(0x1F86);
        C4WFDist = read(0x1F89);
        C4WFScale = read(0x1F8C);

        uint ptr = 0;
        for (int i = readw(0x1F80); i > 0; i--, ptr += 0x10)
        {
            C4WFXVal = (short)readw(ptr + 1);
            C4WFYVal = (short)readw(ptr + 5);
            C4WFZVal = (short)readw(ptr + 9);
            C4TransfWireFrame();
            writew(ptr + 1, C4WFXVal + 0x80);
            writew(ptr + 5, C4WFYVal + 0x50);
        }

        writew(0x600, 23); writew(0x602, 0x60); writew(0x605, 0x40);
        writew(0x600 + 8, 23); writew(0x602 + 8, 0x60); writew(0x605 + 8, 0x40);

        ptr = 0xB02;
        uint ptr2 = 0;
        for (int i = readw(0xB00); i > 0; i--, ptr += 2, ptr2 += 8)
        {
            C4WFXVal = (short)readw((uint)(read(ptr) << 4) + 1);
            C4WFYVal = (short)readw((uint)(read(ptr) << 4) + 5);
            C4WFX2Val = (short)readw((uint)(read(ptr + 1) << 4) + 1);
            C4WFY2Val = (short)readw((uint)(read(ptr + 1) << 4) + 5);
            C4CalcWireFrame();
            writew(ptr2 + 0x600, C4WFDist != 0 ? C4WFDist : 1);
            writew(ptr2 + 0x602, C4WFXVal);
            writew(ptr2 + 0x605, C4WFYVal);
        }
    }

    private void op00_0b()
    {
        byte width = read(0x1F89), height = read(0x1F8C);
        int cx = readw(0x1F80), cy = readw(0x1F83);
        int scalex = (short)readw(0x1F86), scaley = (short)readw(0x1F8F);
        uint startx = (uint)(-cx * scalex + (cx << 8));
        uint starty = (uint)(-cy * scaley + (cy << 8));
        uint srcptr = 0x600;

        for (int i = 0; i < (width * height) >> 1; i++) write((uint)i, 0);

        uint y = starty;
        for (int i = 0; i < height; i++, y += (uint)scaley)
        {
            uint x = startx;
            for (int j = 0; j < width; j++, x += (uint)scalex)
            {
                if ((x >> 8) < width && (y >> 8) < height && (y >> 8) * width + (x >> 8) < 0x2000)
                {
                    byte src = srcptr < ram.Length ? ram[srcptr] : (byte)0;
                    byte pixel = (byte)((j & 1) != 0 ? src >> 4 : src);
                    int index = (int)((y >> 11) * width * 4 + (x >> 11) * 32 + ((y >> 8) & 7) * 2);
                    byte mask = (byte)(0x80 >> (int)((x >> 8) & 7));
                    if ((pixel & 1) != 0) ramOr(index, mask);
                    if ((pixel & 2) != 0) ramOr(index + 1, mask);
                    if ((pixel & 4) != 0) ramOr(index + 16, mask);
                    if ((pixel & 8) != 0) ramOr(index + 17, mask);
                }
                if ((j & 1) != 0) srcptr++;
            }
        }
    }

    private void op00_0c()
    {
        uint destptr = 0;
        uint waveptr = read(0x1F83);
        ushort mask1 = 0xC0C0, mask2 = 0x3F3F;
        for (int j = 0; j < 0x10; j++)
        {
            for (int half = 0; half < 2; half++)
            {
                uint baseRow = half == 0 ? 0xA00u : 0xA10u;
                do
                {
                    short height = (short)(-((sbyte)read(waveptr + 0xB00)) - 16);
                    for (int i = 0; i < 40; i++)
                    {
                        ushort temp = (ushort)(readw(destptr + wave_data[i]) & mask2);
                        if (height >= 0)
                        {
                            if (height < 8) temp |= (ushort)(mask1 & readw(baseRow + (uint)height * 2));
                            else temp |= (ushort)(mask1 & 0xFF00);
                        }
                        writew(destptr + wave_data[i], temp);
                        height++;
                    }
                    waveptr = (waveptr + 1) & 0x7F;
                    mask1 = (ushort)((mask1 >> 2) | (mask1 << 6));
                    mask2 = (ushort)((mask2 >> 2) | (mask2 << 6));
                } while (mask1 != 0xC0C0);
                destptr += 16;
            }
        }
    }

    // ---------------- data.cpp ----------------

    private static readonly byte[] immediate_data = {
        0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0x00, 0xff, 0x00, 0x00, 0x00, 0xff,
        0xff, 0xff, 0x00, 0x00, 0xff, 0xff, 0x00, 0x00, 0x80, 0xff, 0xff, 0x7f,
        0x00, 0x80, 0x00, 0xff, 0x7f, 0x00, 0xff, 0x7f, 0xff, 0x7f, 0xff, 0xff,
        0x00, 0x00, 0x01, 0xff, 0xff, 0xfe, 0x00, 0x01, 0x00, 0xff, 0xfe, 0x00,
    };

    private static readonly ushort[] wave_data = {
        0x0000, 0x0002, 0x0004, 0x0006, 0x0008, 0x000a, 0x000c, 0x000e, 0x0200, 0x0202, 0x0204, 0x0206,
        0x0208, 0x020a, 0x020c, 0x020e, 0x0400, 0x0402, 0x0404, 0x0406, 0x0408, 0x040a, 0x040c, 0x040e,
        0x0600, 0x0602, 0x0604, 0x0606, 0x0608, 0x060a, 0x060c, 0x060e, 0x0800, 0x0802, 0x0804, 0x0806,
        0x0808, 0x080a, 0x080c, 0x080e,
    };

    private static readonly uint[] sin_table = {
        0x000000, 0x000324, 0x000648, 0x00096c, 0x000c8f, 0x000fb2, 0x0012d5, 0x0015f6, 0x001917, 0x001c37, 0x001f56, 0x002273,
        0x002590, 0x0028aa, 0x002bc4, 0x002edb, 0x0031f1, 0x003505, 0x003817, 0x003b26, 0x003e33, 0x00413e, 0x004447, 0x00474d,
        0x004a50, 0x004d50, 0x00504d, 0x005347, 0x00563e, 0x005931, 0x005c22, 0x005f0e, 0x0061f7, 0x0064dc, 0x0067bd, 0x006a9b,
        0x006d74, 0x007049, 0x007319, 0x0075e5, 0x0078ad, 0x007b70, 0x007e2e, 0x0080e7, 0x00839c, 0x00864b, 0x0088f5, 0x008b9a,
        0x008e39, 0x0090d3, 0x009368, 0x0095f6, 0x00987f, 0x009b02, 0x009d7f, 0x009ff6, 0x00a267, 0x00a4d2, 0x00a736, 0x00a994,
        0x00abeb, 0x00ae3b, 0x00b085, 0x00b2c8, 0x00b504, 0x00b73a, 0x00b968, 0x00bb8f, 0x00bdae, 0x00bfc7, 0x00c1d8, 0x00c3e2,
        0x00c5e4, 0x00c7de, 0x00c9d1, 0x00cbbb, 0x00cd9f, 0x00cf7a, 0x00d14d, 0x00d318, 0x00d4db, 0x00d695, 0x00d848, 0x00d9f2,
        0x00db94, 0x00dd2d, 0x00debe, 0x00e046, 0x00e1c5, 0x00e33c, 0x00e4aa, 0x00e60f, 0x00e76b, 0x00e8bf, 0x00ea09, 0x00eb4b,
        0x00ec83, 0x00edb2, 0x00eed8, 0x00eff5, 0x00f109, 0x00f213, 0x00f314, 0x00f40b, 0x00f4fa, 0x00f5de, 0x00f6ba, 0x00f78b,
        0x00f853, 0x00f912, 0x00f9c7, 0x00fa73, 0x00fb14, 0x00fbac, 0x00fc3b, 0x00fcbf, 0x00fd3a, 0x00fdab, 0x00fe13, 0x00fe70,
        0x00fec4, 0x00ff0e, 0x00ff4e, 0x00ff84, 0x00ffb1, 0x00ffd3, 0x00ffec, 0x00fffb, 0x000000, 0xfffcdb, 0xfff9b7, 0xfff693,
        0xfff370, 0xfff04d, 0xffed2a, 0xffea09, 0xffe6e8, 0xffe3c8, 0xffe0a9, 0xffdd8c, 0xffda6f, 0xffd755, 0xffd43b, 0xffd124,
        0xffce0e, 0xffcafa, 0xffc7e8, 0xffc4d9, 0xffc1cc, 0xffbec1, 0xffbbb8, 0xffb8b2, 0xffb5af, 0xffb2af, 0xffafb2, 0xffacb8,
        0xffa9c1, 0xffa6ce, 0xffa3dd, 0xffa0f1, 0xff9e08, 0xff9b23, 0xff9842, 0xff9564, 0xff928b, 0xff8fb6, 0xff8ce6, 0xff8a1a,
        0xff8752, 0xff848f, 0xff81d1, 0xff7f18, 0xff7c63, 0xff79b4, 0xff770a, 0xff7465, 0xff71c6, 0xff6f2c, 0xff6c97, 0xff6a09,
        0xff6780, 0xff64fd, 0xff6280, 0xff6009, 0xff5d98, 0xff5b2d, 0xff58c9, 0xff566b, 0xff5414, 0xff51c4, 0xff4f7a, 0xff4d37,
        0xff4afb, 0xff48c5, 0xff4697, 0xff4470, 0xff4251, 0xff4038, 0xff3e27, 0xff3c1e, 0xff3a1b, 0xff3821, 0xff362e, 0xff3444,
        0xff3260, 0xff3085, 0xff2eb2, 0xff2ce7, 0xff2b24, 0xff296a, 0xff27b7, 0xff260d, 0xff246b, 0xff22d2, 0xff2141, 0xff1fb9,
        0xff1e3a, 0xff1cc3, 0xff1b55, 0xff19f0, 0xff1894, 0xff1740, 0xff15f6, 0xff14b4, 0xff137c, 0xff124d, 0xff1127, 0xff100a,
        0xff0ef6, 0xff0dec, 0xff0ceb, 0xff0bf4, 0xff0b05, 0xff0a21, 0xff0945, 0xff0874, 0xff07ac, 0xff06ed, 0xff0638, 0xff058d,
        0xff04eb, 0xff0453, 0xff03c4, 0xff0340, 0xff02c5, 0xff0254, 0xff01ec, 0xff018f, 0xff013b, 0xff00f1, 0xff00b1, 0xff007b,
        0xff004e, 0xff002c, 0xff0013, 0xff0004,
    };

    private static readonly short[] SinTable = unchecked(new short[] {
        0, 402, 804, 1206, 1607, 2009, 2410, 2811, 3211, 3611, 4011, 4409,
        4808, 5205, 5602, 5997, 6392, 6786, 7179, 7571, 7961, 8351, 8739, 9126,
        9512, 9896, 10278, 10659, 11039, 11416, 11793, 12167, 12539, 12910, 13278, 13645,
        14010, 14372, 14732, 15090, 15446, 15800, 16151, 16499, 16846, 17189, 17530, 17869,
        18204, 18537, 18868, 19195, 19519, 19841, 20159, 20475, 20787, 21097, 21403, 21706,
        22005, 22301, 22594, 22884, 23170, 23453, 23732, 24007, 24279, 24547, 24812, 25073,
        25330, 25583, 25832, 26077, 26319, 26557, 26790, 27020, 27245, 27466, 27684, 27897,
        28106, 28310, 28511, 28707, 28898, 29086, 29269, 29447, 29621, 29791, 29956, 30117,
        30273, 30425, 30572, 30714, 30852, 30985, 31114, 31237, 31357, 31471, 31581, 31685,
        31785, 31881, 31971, 32057, 32138, 32214, 32285, 32351, 32413, 32469, 32521, 32568,
        32610, 32647, 32679, 32706, 32728, 32745, 32758, 32765, 32767, 32765, 32758, 32745,
        32728, 32706, 32679, 32647, 32610, 32568, 32521, 32469, 32413, 32351, 32285, 32214,
        32138, 32057, 31971, 31881, 31785, 31685, 31581, 31471, 31357, 31237, 31114, 30985,
        30852, 30714, 30572, 30425, 30273, 30117, 29956, 29791, 29621, 29447, 29269, 29086,
        28898, 28707, 28511, 28310, 28106, 27897, 27684, 27466, 27245, 27020, 26790, 26557,
        26319, 26077, 25832, 25583, 25330, 25073, 24812, 24547, 24279, 24007, 23732, 23453,
        23170, 22884, 22594, 22301, 22005, 21706, 21403, 21097, 20787, 20475, 20159, 19841,
        19519, 19195, 18868, 18537, 18204, 17869, 17530, 17189, 16846, 16499, 16151, 15800,
        15446, 15090, 14732, 14372, 14010, 13645, 13278, 12910, 12539, 12167, 11793, 11416,
        11039, 10659, 10278, 9896, 9512, 9126, 8739, 8351, 7961, 7571, 7179, 6786,
        6392, 5997, 5602, 5205, 4808, 4409, 4011, 3611, 3211, 2811, 2410, 2009,
        1607, 1206, 804, 402, 0, -402, -804, -1206, -1607, -2009, -2410, -2811,
        -3211, -3611, -4011, -4409, -4808, -5205, -5602, -5997, -6392, -6786, -7179, -7571,
        -7961, -8351, -8739, -9126, -9512, -9896, -10278, -10659, -11039, -11416, -11793, -12167,
        -12539, -12910, -13278, -13645, -14010, -14372, -14732, -15090, -15446, -15800, -16151, -16499,
        -16846, -17189, -17530, -17869, -18204, -18537, -18868, -19195, -19519, -19841, -20159, -20475,
        -20787, -21097, -21403, -21706, -22005, -22301, -22594, -22884, -23170, -23453, -23732, -24007,
        -24279, -24547, -24812, -25073, -25330, -25583, -25832, -26077, -26319, -26557, -26790, -27020,
        -27245, -27466, -27684, -27897, -28106, -28310, -28511, -28707, -28898, -29086, -29269, -29447,
        -29621, -29791, -29956, -30117, -30273, -30425, -30572, -30714, -30852, -30985, -31114, -31237,
        -31357, -31471, -31581, -31685, -31785, -31881, -31971, -32057, -32138, -32214, -32285, -32351,
        -32413, -32469, -32521, -32568, -32610, -32647, -32679, -32706, -32728, -32745, -32758, -32765,
        -32767, -32765, -32758, -32745, -32728, -32706, -32679, -32647, -32610, -32568, -32521, -32469,
        -32413, -32351, -32285, -32214, -32138, -32057, -31971, -31881, -31785, -31685, -31581, -31471,
        -31357, -31237, -31114, -30985, -30852, -30714, -30572, -30425, -30273, -30117, -29956, -29791,
        -29621, -29447, -29269, -29086, -28898, -28707, -28511, -28310, -28106, -27897, -27684, -27466,
        -27245, -27020, -26790, -26557, -26319, -26077, -25832, -25583, -25330, -25073, -24812, -24547,
        -24279, -24007, -23732, -23453, -23170, -22884, -22594, -22301, -22005, -21706, -21403, -21097,
        -20787, -20475, -20159, -19841, -19519, -19195, -18868, -18537, -18204, -17869, -17530, -17189,
        -16846, -16499, -16151, -15800, -15446, -15090, -14732, -14372, -14010, -13645, -13278, -12910,
        -12539, -12167, -11793, -11416, -11039, -10659, -10278, -9896, -9512, -9126, -8739, -8351,
        -7961, -7571, -7179, -6786, -6392, -5997, -5602, -5205, -4808, -4409, -4011, -3611,
        -3211, -2811, -2410, -2009, -1607, -1206, -804, -402,
    });

    private static readonly short[] CosTable = unchecked(new short[] {
        32767, 32765, 32758, 32745, 32728, 32706, 32679, 32647, 32610, 32568, 32521, 32469,
        32413, 32351, 32285, 32214, 32138, 32057, 31971, 31881, 31785, 31685, 31581, 31471,
        31357, 31237, 31114, 30985, 30852, 30714, 30572, 30425, 30273, 30117, 29956, 29791,
        29621, 29447, 29269, 29086, 28898, 28707, 28511, 28310, 28106, 27897, 27684, 27466,
        27245, 27020, 26790, 26557, 26319, 26077, 25832, 25583, 25330, 25073, 24812, 24547,
        24279, 24007, 23732, 23453, 23170, 22884, 22594, 22301, 22005, 21706, 21403, 21097,
        20787, 20475, 20159, 19841, 19519, 19195, 18868, 18537, 18204, 17869, 17530, 17189,
        16846, 16499, 16151, 15800, 15446, 15090, 14732, 14372, 14010, 13645, 13278, 12910,
        12539, 12167, 11793, 11416, 11039, 10659, 10278, 9896, 9512, 9126, 8739, 8351,
        7961, 7571, 7179, 6786, 6392, 5997, 5602, 5205, 4808, 4409, 4011, 3611,
        3211, 2811, 2410, 2009, 1607, 1206, 804, 402, 0, -402, -804, -1206,
        -1607, -2009, -2410, -2811, -3211, -3611, -4011, -4409, -4808, -5205, -5602, -5997,
        -6392, -6786, -7179, -7571, -7961, -8351, -8739, -9126, -9512, -9896, -10278, -10659,
        -11039, -11416, -11793, -12167, -12539, -12910, -13278, -13645, -14010, -14372, -14732, -15090,
        -15446, -15800, -16151, -16499, -16846, -17189, -17530, -17869, -18204, -18537, -18868, -19195,
        -19519, -19841, -20159, -20475, -20787, -21097, -21403, -21706, -22005, -22301, -22594, -22884,
        -23170, -23453, -23732, -24007, -24279, -24547, -24812, -25073, -25330, -25583, -25832, -26077,
        -26319, -26557, -26790, -27020, -27245, -27466, -27684, -27897, -28106, -28310, -28511, -28707,
        -28898, -29086, -29269, -29447, -29621, -29791, -29956, -30117, -30273, -30425, -30572, -30714,
        -30852, -30985, -31114, -31237, -31357, -31471, -31581, -31685, -31785, -31881, -31971, -32057,
        -32138, -32214, -32285, -32351, -32413, -32469, -32521, -32568, -32610, -32647, -32679, -32706,
        -32728, -32745, -32758, -32765, -32767, -32765, -32758, -32745, -32728, -32706, -32679, -32647,
        -32610, -32568, -32521, -32469, -32413, -32351, -32285, -32214, -32138, -32057, -31971, -31881,
        -31785, -31685, -31581, -31471, -31357, -31237, -31114, -30985, -30852, -30714, -30572, -30425,
        -30273, -30117, -29956, -29791, -29621, -29447, -29269, -29086, -28898, -28707, -28511, -28310,
        -28106, -27897, -27684, -27466, -27245, -27020, -26790, -26557, -26319, -26077, -25832, -25583,
        -25330, -25073, -24812, -24547, -24279, -24007, -23732, -23453, -23170, -22884, -22594, -22301,
        -22005, -21706, -21403, -21097, -20787, -20475, -20159, -19841, -19519, -19195, -18868, -18537,
        -18204, -17869, -17530, -17189, -16846, -16499, -16151, -15800, -15446, -15090, -14732, -14372,
        -14010, -13645, -13278, -12910, -12539, -12167, -11793, -11416, -11039, -10659, -10278, -9896,
        -9512, -9126, -8739, -8351, -7961, -7571, -7179, -6786, -6392, -5997, -5602, -5205,
        -4808, -4409, -4011, -3611, -3211, -2811, -2410, -2009, -1607, -1206, -804, -402,
        0, 402, 804, 1206, 1607, 2009, 2410, 2811, 3211, 3611, 4011, 4409,
        4808, 5205, 5602, 5997, 6392, 6786, 7179, 7571, 7961, 8351, 8739, 9126,
        9512, 9896, 10278, 10659, 11039, 11416, 11793, 12167, 12539, 12910, 13278, 13645,
        14010, 14372, 14732, 15090, 15446, 15800, 16151, 16499, 16846, 17189, 17530, 17869,
        18204, 18537, 18868, 19195, 19519, 19841, 20159, 20475, 20787, 21097, 21403, 21706,
        22005, 22301, 22594, 22884, 23170, 23453, 23732, 24007, 24279, 24547, 24812, 25073,
        25330, 25583, 25832, 26077, 26319, 26557, 26790, 27020, 27245, 27466, 27684, 27897,
        28106, 28310, 28511, 28707, 28898, 29086, 29269, 29447, 29621, 29791, 29956, 30117,
        30273, 30425, 30572, 30714, 30852, 30985, 31114, 31237, 31357, 31471, 31581, 31685,
        31785, 31881, 31971, 32057, 32138, 32214, 32285, 32351, 32413, 32469, 32521, 32568,
        32610, 32647, 32679, 32706, 32728, 32745, 32758, 32765,
    });

}
