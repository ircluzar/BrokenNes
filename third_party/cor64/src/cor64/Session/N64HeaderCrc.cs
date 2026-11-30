// [climb4 speed_cat6, restored by n64-crcfix 2026-11-29] Stale header CRC fix (COR64_SPDCAT6_CRCFIX, default on; =0 off).
// A cart whose header CRC1/CRC2 (bytes 0x10..0x17) does not match the IPL3 checksum of its first megabyte (romhacks with a
// stale header, e.g. the [f1] (PAL) dump of Bomberman 64 Arcade Edition, NHAJ) never leaves IPL3: the boot code checksums
// the ROM, finds a mismatch and never jumps to the game (real hardware behaviour), so the CPU spends every frame in boot
// (~500 Mcyc/frame, 11% speed). Emulators with an HLE boot skip the check; here the header words are rewritten to the
// computed checksum before the cart is attached. Carts with a correct header (or an unknown/6105 CIC) get the SAME array
// back, untouched. First added as cor64 4a51e4c; silently dropped by merge f76f935 (Quirk 64 ledger Q069 / M12). The
// regression gate is `SessionProbe.exe - crcfix` (UAT/n64/crcfix_gate.sh), which needs no ROM.
using System;
using System.Numerics;
using cor64.Utils;

namespace cor64.Session
{
    public static class N64HeaderCrc
    {
        /// <summary>COR64_SPDCAT6_CRCFIX (default on; "0" = off), read once per process.</summary>
        public static readonly bool Enabled = Environment.GetEnvironmentVariable("COR64_SPDCAT6_CRCFIX") != "0";

        /// <summary>How many ROMs this process rewrote (diagnostics and the gate).</summary>
        public static int FixedCount;

        /// <summary>The CIC the IPL3 at 0x40..0xFFF belongs to (CRC32 of those bytes), from a big-endian (z64) image.</summary>
        public static LockoutChipType DetectCic(byte[] z64)
        {
            using var crc = new Crc32HashAlgorithm();
            crc.Initialize();
            crc.ComputeHash(z64, 0x40, 0x1000 - 0x40);
            return crc.CrcValue switch {
                0x6170A4A1 or 0x009E9EA3 => LockoutChipType.X101, 0x90BB6CB5 => LockoutChipType.X102,
                0x0B050EE0 => LockoutChipType.X103, 0x98BC2C86 => LockoutChipType.X105, 0xACC8580A => LockoutChipType.X106,
                _ => LockoutChipType.Unknown };
        }

        /// <summary>The IPL3 checksum (CRC1, CRC2) of a big-endian image's first MB after the 4 KB boot area.
        /// Not for 6105 (it has its own extra term).</summary>
        public static (uint c1, uint c2) Compute(byte[] z64, LockoutChipType cic)
        {
            uint seed = cic == LockoutChipType.X103 ? 0xA3886759u : cic == LockoutChipType.X106 ? 0x1FEA617Au : 0xF8CA4DDCu;
            uint t1 = seed, t2 = seed, t3 = seed, t4 = seed, t5 = seed, t6 = seed;
            for (int i = 0x1000; i < 0x101000; i += 4) {
                uint d = (uint)(z64[i] << 24 | z64[i + 1] << 16 | z64[i + 2] << 8 | z64[i + 3]);
                if (t6 + d < t6) t4++;
                t6 += d; t3 ^= d;
                uint r = BitOperations.RotateLeft(d, (int)(d & 31));
                t5 += r;
                if (t2 > d) t2 ^= r; else t2 ^= t6 ^ d;
                t1 += t5 ^ d;
            }
            if (cic == LockoutChipType.X103) return ((t6 ^ t4) + t3, (t5 ^ t2) + t1);
            if (cic == LockoutChipType.X106) return (t6 * t4 + t3, t5 * t2 + t1);
            return (t6 ^ t4 ^ t3, t5 ^ t2 ^ t1);
        }

        /// <summary>A big-endian view of the ROM: the same array for z64, a swapped copy for v64 (16-bit) / n64 (32-bit
        /// little-endian), null for an unknown magic.</summary>
        public static byte[] ToZ64(byte[] rom)
        {
            if (rom[0] == 0x80 && rom[1] == 0x37 && rom[2] == 0x12 && rom[3] == 0x40) return rom;
            var d = new byte[rom.Length & ~3];
            if (rom[0] == 0x37 && rom[1] == 0x80 && rom[2] == 0x40 && rom[3] == 0x12) {
                for (int i = 0; i < d.Length; i += 2) { d[i] = rom[i + 1]; d[i + 1] = rom[i]; }
                return d;
            }
            if (rom[0] == 0x40 && rom[1] == 0x12 && rom[2] == 0x37 && rom[3] == 0x80) {
                for (int i = 0; i < d.Length; i += 4) { d[i] = rom[i + 3]; d[i + 1] = rom[i + 2]; d[i + 2] = rom[i + 1]; d[i + 3] = rom[i]; }
                return d;
            }
            return null;
        }

        /// <summary>Returns <paramref name="rom"/> itself unless its header CRC is stale for a known CIC (6101/6102/7101/
        /// 7102/6103/6106); then a big-endian (z64) copy with the corrected CRC words (Cartridge reads every byte order).</summary>
        public static byte[] Fix(byte[] rom) => Fix(rom, Enabled);

        public static byte[] Fix(byte[] rom, bool enabled)
        {
            if (!enabled || rom == null || rom.Length < CartridgeRomChecksum.InputSize) return rom;
            var z = ToZ64(rom);
            if (z == null) return rom;
            var cic = DetectCic(z);
            if (cic == LockoutChipType.Unknown || cic == LockoutChipType.X105) return rom; // 6105: its own t1 term; not needed so far
            var (c1, c2) = Compute(z, cic);
            var hdr = new byte[] { (byte)(c1 >> 24), (byte)(c1 >> 16), (byte)(c1 >> 8), (byte)c1, (byte)(c2 >> 24), (byte)(c2 >> 16), (byte)(c2 >> 8), (byte)c2 };
            for (int i = 0; i < 8; i++) if (z[0x10 + i] != hdr[i]) {
                var fixedRom = ReferenceEquals(z, rom) ? (byte[])rom.Clone() : z;
                Array.Copy(hdr, 0, fixedRom, 0x10, 8);
                System.Threading.Interlocked.Increment(ref FixedCount);
                Console.Error.WriteLine($"[spdcat6] header CRC fixed to {c1:X8} {c2:X8}");
                return fixedRom;
            }
            return rom;
        }
    }
}
