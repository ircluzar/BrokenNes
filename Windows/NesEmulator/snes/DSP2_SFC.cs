using System;
using System.IO;

namespace NesEmulator.Snes;

/// <summary>
/// Homemade DSP-2 (the NEC uPD77C25 running Nintendo's DSP-2 program, used only by Dungeon Master):
/// a high-level reimplementation of its bitmap command set, so the game runs without firmware.
/// When dsp2.rom is available <see cref="NECDSP_SFC"/> runs it instead (mapping LoRomDsp2).
///
/// Ports: $20-3F/$A0-BF:$8000-$BFFF is the data register (8-bit bytes), $C000-$FFFF the status
/// register (RQM always set: the answers are ready at once). The SNES writes a command byte, then
/// its parameter bytes, then reads the result bytes.
///   $01 convert one 8x8 tile from packed 4-bit pixels (32 bytes, left pixel in the high nibble) to SNES 4bpp planar (32 bytes)
///   $03 set the transparent colour (1 byte)
///   $05 overlay: len, then len bytes of picture and len bytes of background; transparent nibbles of the background take the picture's
///   $06 mirror: len, then len bytes; the bytes come back in reverse order with their two pixels swapped
///   $09 multiply two 16-bit words, 32-bit result (4 bytes)
///   $0D scale a row of pixels: in-length, out-length (bytes), then the row; nearest-pixel resampling
///   $0F nop
/// Commands with a length byte: a length of 0 ends the command at once.
/// </summary>
public sealed class DSP2_SFC : ISnesCoprocessor
{
    public string Name => "DSP-2 (homemade)";

    public static bool IsDsp2Board(SnesCartridge cart) =>
        !cart.HiRom && cart.Title.StartsWith("DUNGEON MASTER", StringComparison.OrdinalIgnoreCase);

    private readonly byte[] parameters = new byte[512];
    private readonly byte[] output = new byte[512];
    private bool waitingForCommand = true;
    private byte command;
    private int inCount, inIndex, outCount, outIndex;
    private byte transparent;
    private bool lenKnown;          // $05 / $06 / $0D: the length bytes have been received
    private int len, outLen;

    public DSP2_SFC() { Reset(); }

    public void Reset()
    {
        waitingForCommand = true; command = 0; inCount = inIndex = outCount = outIndex = 0;
        transparent = 0; lenKnown = false; len = outLen = 0;
        Array.Clear(parameters); Array.Clear(output);
    }

    public bool Owns(uint bank, uint offset) => (bank & 0x60) == 0x20 && offset >= 0x8000;

    public byte Read(uint bank, uint offset, long masterClock)
    {
        if ((offset & 0x4000) != 0) return 0x80;
        if (outCount == 0) return 0xFF;
        byte v = output[outIndex++];
        if (outIndex >= outCount) outCount = 0;
        return v;
    }

    public void Write(uint bank, uint offset, byte value, long masterClock)
    {
        if ((offset & 0x4000) != 0) return;
        if (waitingForCommand)
        {
            command = value; inIndex = 0; waitingForCommand = false; outCount = 0;
            inCount = value switch { 0x01 => 32, 0x03 or 0x05 or 0x06 => 1, 0x09 => 4, 0x0D => 2, _ => 0 };
        }
        else if (inIndex < parameters.Length) parameters[inIndex++] = value;
        if (inIndex == inCount) Finish();
    }

    private void Finish()
    {
        waitingForCommand = true; outIndex = 0;
        switch (command)
        {
            case 0x01: Convert(); outCount = 32; break;
            case 0x03: transparent = parameters[0]; break;
            case 0x05:
                if (lenKnown) { lenKnown = false; Overlay(); outCount = len; }
                else { len = parameters[0]; inIndex = 0; inCount = len * 2; lenKnown = true; if (len != 0) waitingForCommand = false; else lenKnown = false; }
                break;
            case 0x06:
                if (lenKnown) { lenKnown = false; Mirror(); outCount = len; }
                else { len = parameters[0]; inIndex = 0; inCount = len; lenKnown = true; if (len != 0) waitingForCommand = false; else lenKnown = false; }
                break;
            case 0x09:
            {
                uint r = (uint)(parameters[0] | parameters[1] << 8) * (uint)(parameters[2] | parameters[3] << 8);
                output[0] = (byte)r; output[1] = (byte)(r >> 8); output[2] = (byte)(r >> 16); output[3] = (byte)(r >> 24);
                outCount = 4; break;
            }
            case 0x0D:
                if (lenKnown) { lenKnown = false; Scale(); outCount = outLen; }
                else { len = parameters[0]; outLen = parameters[1]; inIndex = 0; inCount = len; lenKnown = true; if (len != 0) waitingForCommand = false; else lenKnown = false; }
                break;
        }
    }

    private void Convert()
    {
        // 8 rows of 4 bytes = 8 pixels; planes 0/1 interleaved per row in bytes 0-15, planes 2/3 in 16-31.
        for (int row = 0; row < 8; row++)
        {
            int p0 = 0, p1 = 0, p2 = 0, p3 = 0;
            for (int px = 0; px < 8; px++)
            {
                byte b = parameters[row * 4 + (px >> 1)];
                int c = (px & 1) == 0 ? b >> 4 : b & 0x0F;
                int bit = 7 - px;
                p0 |= (c & 1) << bit; p1 |= (c >> 1 & 1) << bit; p2 |= (c >> 2 & 1) << bit; p3 |= (c >> 3 & 1) << bit;
            }
            output[row * 2] = (byte)p0; output[row * 2 + 1] = (byte)p1;
            output[16 + row * 2] = (byte)p2; output[16 + row * 2 + 1] = (byte)p3;
        }
    }

    private void Overlay()
    {
        int color = transparent & 0x0F;
        for (int n = 0; n < len; n++)
        {
            byte c1 = parameters[n], c2 = parameters[len + n];
            int hi = (c2 >> 4) == color ? c1 & 0xF0 : c2 & 0xF0;
            int lo = (c2 & 0x0F) == color ? c1 & 0x0F : c2 & 0x0F;
            output[n] = (byte)(hi | lo);
        }
    }

    private void Mirror()
    {
        for (int i = 0, j = len - 1; i < len; i++, j--)
            output[j] = (byte)(parameters[i] << 4 | parameters[i] >> 4);
    }

    private void Scale()
    {
        // Nearest-pixel resampling, 16.16 fixed point (the documented behaviour; the chip's exact rounding is not known).
        uint step = len <= outLen ? 0x10000u : (uint)((len << 17) / ((outLen << 1) + 1));
        uint pos = 0;
        Span<byte> px = stackalloc byte[512];
        for (int i = 0; i < outLen * 2; i++)
        {
            int j = (int)(pos >> 16);
            byte b = parameters[(j >> 1) & 0x1FF];
            px[i] = (byte)((j & 1) != 0 ? b & 0x0F : b >> 4);
            pos += step;
        }
        for (int i = 0; i < outLen; i++) output[i] = (byte)(px[i * 2] << 4 | px[i * 2 + 1]);
    }

    public string Describe() => $"{Name} cmd=${command:X2} in={inIndex}/{inCount} out={outIndex}/{outCount}{(waitingForCommand ? " idle" : "")}";

    private const byte StateVersion = 1;

    public void SaveState(BinaryWriter w)
    {
        SnesStateIo.Begin(w, StateVersion);
        w.Write(parameters); w.Write(output);
        w.Write(waitingForCommand); w.Write(command); w.Write(inCount); w.Write(inIndex); w.Write(outCount); w.Write(outIndex);
        w.Write(transparent); w.Write(lenKnown); w.Write(len); w.Write(outLen);
    }

    public void LoadState(BinaryReader r)
    {
        SnesStateIo.Expect(r, StateVersion, "DSP-2");
        r.Read(parameters, 0, parameters.Length); r.Read(output, 0, output.Length);
        waitingForCommand = r.ReadBoolean(); command = r.ReadByte(); inCount = r.ReadInt32(); inIndex = r.ReadInt32(); outCount = r.ReadInt32(); outIndex = r.ReadInt32();
        transparent = r.ReadByte(); lenKnown = r.ReadBoolean(); len = r.ReadInt32(); outLen = r.ReadInt32();
        if (inCount < 0 || inCount > 512 || inIndex < 0 || inIndex > 512 || outCount < 0 || outCount > 512 || outIndex < 0 || outIndex > 512 || len < 0 || len > 255 || outLen < 0 || outLen > 255)
            throw new InvalidDataException("The DSP-2 part of the state holds counts that do not fit the chip's buffers.");
    }
}
