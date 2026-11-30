// [n64-crcfix] Regression gate for the stale header CRC fix (COR64_SPDCAT6_CRCFIX, N64HeaderCrc / N64Session.FixHeaderCrc).
// It was silently dropped once by a merge (cor64 f76f935, Quirk 64 ledger Q069 / M12); this gate fails if it goes missing,
// stops being applied by N64Session, or starts touching carts whose CRC is already right.
//   SessionProbe - crcfix              run the checks (no ROM needed: synthetic carts), prints "CRCFIX PASS" or "CRCFIX FAIL"
//   SessionProbe - crcfix-dump <dir>   write the synthetic carts (to check the expected values with another implementation)
//   SessionProbe <rom> crccheck        no emulation: would this ROM be rewritten? ("CRCCHECK <cic> header=.. calc=.. fix=yes|no")
// The synthetic carts are random bytes (no IPL3 code): 4 bytes at 0xFFC are forged so the CRC32 of 0x40..0xFFF is the
// CIC's IPL3 CRC, which is all the CIC detection looks at. The expected CRC words below were computed independently
// (UAT/n64/crcfix_ref.py, a Python port of the 6102/6103/6106 checksum) from the crcfix-dump output.
using System;
using System.IO;
using cor64;
using cor64.Session;

static class CrcFixGate
{
    static int s_Fail;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) s_Fail++; }

    static readonly uint[] CrcTable = MakeTable();
    static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++) { uint c = i; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[i] = c; }
        return t;
    }

    // Make CRC32(d[0x40..0x1000)) == target by choosing d[0xFFC..0xFFF] (CRC32 is invertible over its last 4 bytes).
    static void ForgeBootCrc(byte[] d, uint target)
    {
        uint s = 0xFFFFFFFF;
        for (int i = 0x40; i < 0xFFC; i++) s = CrcTable[(s ^ d[i]) & 0xFF] ^ (s >> 8);
        uint want = target ^ 0xFFFFFFFF;
        for (int k = 0; k < 4; k++) {
            int idx = 0; while ((CrcTable[idx] >> 24) != (want >> 24)) idx++;
            want = ((want ^ CrcTable[idx]) << 8) | (uint)idx;
        }
        uint patch = want ^ s;
        for (int k = 0; k < 4; k++) d[0xFFC + k] = (byte)(patch >> (8 * k));
    }

    public const uint Cic6102 = 0x90BB6CB5, Cic6103 = 0x0B050EE0, Cic6105 = 0x98BC2C86, Cic6106 = 0xACC8580A;

    // A 2 MB big-endian cart: magic, a stale header CRC (DEADBEEF 0BADF00D), random boot area and data.
    public static byte[] Synthetic(uint bootCrc, uint seed)
    {
        var d = new byte[0x200000];
        uint x = seed;
        for (int i = 0; i < d.Length; i++) { x ^= x << 13; x ^= x >> 17; x ^= x << 5; d[i] = (byte)x; }
        d[0] = 0x80; d[1] = 0x37; d[2] = 0x12; d[3] = 0x40;
        new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x0B, 0xAD, 0xF0, 0x0D }.CopyTo(d, 0x10);
        ForgeBootCrc(d, bootCrc);
        return d;
    }

    // Independently computed (crcfix_ref.py) IPL3 checksums of the synthetic carts.
    static readonly (string name, uint boot, uint seed, uint c1, uint c2)[] Carts = {
        ("6102", Cic6102, 0x6102u, 0x258456DA, 0x6AD6D0D8),
        ("6103", Cic6103, 0x6103u, 0x86E11224, 0xF5784A80),
        ("6106", Cic6106, 0x6106u, 0x32B8DF7D, 0xB26A8984),
    };

    static uint Be(byte[] d, int o) => (uint)(d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3]);
    static byte[] V64(byte[] z) { var d = (byte[])z.Clone(); for (int i = 0; i < d.Length; i += 2) (d[i], d[i + 1]) = (z[i + 1], z[i]); return d; }
    static byte[] N64(byte[] z) { var d = (byte[])z.Clone(); for (int i = 0; i < d.Length; i += 4) { d[i] = z[i + 3]; d[i + 1] = z[i + 2]; d[i + 2] = z[i + 1]; d[i + 3] = z[i]; } return d; }
    static bool SameExceptHeader(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if ((i < 0x10 || i >= 0x18) && a[i] != b[i]) return false;
        return true;
    }

    public static int Dump(string dir)
    {
        Directory.CreateDirectory(dir);
        foreach (var c in Carts) File.WriteAllBytes(Path.Combine(dir, $"synthetic_{c.name}.z64"), Synthetic(c.boot, c.seed));
        File.WriteAllBytes(Path.Combine(dir, "synthetic_6105.z64"), Synthetic(Cic6105, 0x6105u));
        Console.WriteLine($"wrote {Carts.Length + 1} synthetic carts to {dir}");
        return 0;
    }

    public static int CheckRom(string path)
    {
        var rom = File.ReadAllBytes(path);
        var z = N64HeaderCrc.ToZ64(rom);
        if (z == null || rom.Length < 0x101000) { Console.WriteLine($"CRCCHECK unknown-or-small fix=no {Path.GetFileName(path)}"); return 0; }
        var cic = N64HeaderCrc.DetectCic(z);
        string calc = cic is LockoutChipType.Unknown or LockoutChipType.X105 ? "-" : $"{N64HeaderCrc.Compute(z, cic).c1:X8} {N64HeaderCrc.Compute(z, cic).c2:X8}";
        bool fix = !ReferenceEquals(N64HeaderCrc.Fix(rom, true), rom);
        Console.WriteLine($"CRCCHECK {cic} header={Be(z, 0x10):X8} {Be(z, 0x14):X8} calc={calc} fix={(fix ? "yes" : "no")} {Path.GetFileName(path)}");
        return 0;
    }

    public static int Run()
    {
        Check(N64HeaderCrc.Enabled == (Environment.GetEnvironmentVariable("COR64_SPDCAT6_CRCFIX") != "0"), $"switch COR64_SPDCAT6_CRCFIX read (enabled={N64HeaderCrc.Enabled}, default on)");
        Console.WriteLine($"CRCFIX enabled={N64HeaderCrc.Enabled}");
        foreach (var c in Carts) {
            var stale = Synthetic(c.boot, c.seed); var keep = (byte[])stale.Clone();
            var cic = N64HeaderCrc.DetectCic(stale);
            Check(cic != LockoutChipType.Unknown, $"{c.name}: synthetic boot area detected as {cic}");
            var (c1, c2) = N64HeaderCrc.Compute(stale, cic);
            Check(c1 == c.c1 && c2 == c.c2, $"{c.name}: checksum {c1:X8} {c2:X8} matches the independent reference {c.c1:X8} {c.c2:X8}");
            var f = N64HeaderCrc.Fix(stale, true);
            Check(!ReferenceEquals(f, stale) && Be(f, 0x10) == c.c1 && Be(f, 0x14) == c.c2, $"{c.name}: stale header rewritten");
            Check(SameExceptHeader(f, stale), $"{c.name}: only bytes 0x10..0x17 change");
            Check(stale.AsSpan().SequenceEqual(keep), $"{c.name}: the caller's array is not modified");
            var good = (byte[])f.Clone();
            Check(ReferenceEquals(N64HeaderCrc.Fix(good, true), good), $"{c.name}: a correct header is left alone (same array)");
            var gv = V64(good); Check(ReferenceEquals(N64HeaderCrc.Fix(gv, true), gv), $"{c.name}: a correct v64 cart is left alone");
            var gn = N64(good); Check(ReferenceEquals(N64HeaderCrc.Fix(gn, true), gn), $"{c.name}: a correct n64 cart is left alone");
            var fv = N64HeaderCrc.Fix(V64(stale), true); Check(fv.AsSpan().SequenceEqual(f), $"{c.name}: a stale v64 cart is fixed (as z64)");
            var fn = N64HeaderCrc.Fix(N64(stale), true); Check(fn.AsSpan().SequenceEqual(f), $"{c.name}: a stale n64 cart is fixed (as z64)");
            Check(ReferenceEquals(N64HeaderCrc.Fix(stale, false), stale), $"{c.name}: switch off leaves it alone");
        }
        var s05 = Synthetic(Cic6105, 0x6105u);
        Check(N64HeaderCrc.DetectCic(s05) == LockoutChipType.X105 && ReferenceEquals(N64HeaderCrc.Fix(s05, true), s05), "6105: skipped (own checksum term)");
        var unk = Synthetic(0x12345678u, 7u);
        Check(ReferenceEquals(N64HeaderCrc.Fix(unk, true), unk), "unknown CIC: left alone");
        var small = new byte[0x100000]; small[0] = 0x80; small[1] = 0x37; small[2] = 0x12; small[3] = 0x40;
        Check(ReferenceEquals(N64HeaderCrc.Fix(small, true), small), "ROM under 1 MB + 4 KB: left alone");
        var junk = Synthetic(Cic6102, 0x6102u); junk[0] = 0x12;
        Check(ReferenceEquals(N64HeaderCrc.Fix(junk, true), junk), "unknown byte order: left alone");

        // The fix must be applied where carts are booted: N64Session's constructor (desktop, MCP, Workshop, SessionProbe).
        if (N64HeaderCrc.Enabled) {
            var opt = new N64SessionOptions { Ppu = cor64.Cores.N64Cores.PpuSoftware };
            var staleRom = Synthetic(Cic6102, 0x6102u); int n0 = N64HeaderCrc.FixedCount;
            using (var s = new N64Session(staleRom, opt)) Check(s.HeaderCrcFixed && N64HeaderCrc.FixedCount == n0 + 1, "N64Session applies the fix to a stale cart");
            var goodRom = N64HeaderCrc.Fix(staleRom, true); n0 = N64HeaderCrc.FixedCount;
            using (var s = new N64Session(goodRom, opt)) Check(!s.HeaderCrcFixed && N64HeaderCrc.FixedCount == n0, "N64Session leaves a correct cart alone");
            Check(ReferenceEquals(N64Session.FixHeaderCrc(goodRom), goodRom) && !ReferenceEquals(N64Session.FixHeaderCrc(staleRom), staleRom), "N64Session.FixHeaderCrc is the same fix");
        } else {
            var staleRom = Synthetic(Cic6102, 0x6102u);
            using (var s = new N64Session(staleRom, new N64SessionOptions { Ppu = cor64.Cores.N64Cores.PpuSoftware })) Check(!s.HeaderCrcFixed, "switch off: N64Session leaves a stale cart alone");
        }
        Console.WriteLine(s_Fail == 0 ? "CRCFIX PASS" : $"CRCFIX FAIL ({s_Fail})");
        return s_Fail == 0 ? 0 : 1;
    }
}
