// A big hard disk image as a "ROM" that is only its name: the x86 console's sessions take their disk as a byte array, and a 2 GB
// Windows disk held that way was 2 GB of memory for as long as it ran (2026-12-07). Written for BrokenNes.

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace NesEmulator.X86;

/// <summary>
/// The stand-in for a raw hard disk image larger than <see cref="DiskImage.FileBackedOver"/>: two sectors of text naming the file, its
/// length and its last-write time. The hosts that open image FILES (the desktop app, the MCP's headless sessions, the Workshop) hand it
/// to <see cref="PcSession"/> in place of the file's bytes; the session opens the file and reads it on demand
/// (<see cref="DiskBigBase.OpenFile"/>). Everything that held "the ROM" (the restart on another machine, the bug capture, the replay farm)
/// holds these 1,024 bytes. A stand-in whose file is gone, or is no longer the file it named, is an error that says so.
/// </summary>
public static class DiskRef
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("BROKENNES-DISK-REF 1\n");
    private static readonly ConditionalWeakTable<byte[], DiskBigBase> _open = new();

    public static bool Is(byte[]? rom) => rom != null && rom.Length >= 1024 && rom.Length % 512 == 0 && rom.AsSpan(0, Magic.Length).SequenceEqual(Magic);

    /// <summary>The stand-in for <paramref name="path"/> as it is now.</summary>
    public static byte[] Make(string path)
    {
        path = Path.GetFullPath(path);
        var fi = new FileInfo(path);
        var text = Encoding.UTF8.GetBytes($"{path}\n{fi.Length}\n{fi.LastWriteTimeUtc.Ticks}\n");
        var rom = new byte[Math.Max(1024, (Magic.Length + text.Length + 511) / 512 * 512)];
        Magic.CopyTo(rom, 0); text.CopyTo(rom, Magic.Length);
        return rom;
    }

    public static bool TryParse(byte[]? rom, out string path, out long length, out long ticks)
    {
        path = ""; length = 0; ticks = 0;
        if (!Is(rom)) return false;
        int end = Array.IndexOf(rom!, (byte)0, Magic.Length);
        var l = Encoding.UTF8.GetString(rom!, Magic.Length, (end < 0 ? rom!.Length : end) - Magic.Length).Split('\n');
        if (l.Length < 3 || !long.TryParse(l[1], out length) || !long.TryParse(l[2], out ticks)) return false;
        path = l[0];
        return true;
    }

    /// <summary>The disk's length: the named file's for a stand-in, else the array's.</summary>
    public static long LengthOf(byte[] rom) => TryParse(rom, out _, out long n, out _) ? n : rom.LongLength;

    /// <summary>What a host that runs the x86 console reads an image file with: the stand-in for a raw x86 hard disk image over 64 MB (by its
    /// extension and its first MB, as <see cref="NesEmulator.Systems.RomDetect"/> tells the whole file), else the file's bytes (<see cref="DiskImage.ReadImageFile"/>).</summary>
    public static byte[] ReadOrRef(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".img" or ".ima" && DiskImage.WantsFile(path))
        {
            var head = new byte[1 << 20];
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) f.ReadExactly(head);
            if (NesEmulator.Systems.RomDetect.DetectContent(head, Path.GetFileName(path)) == null) return Make(path);   // (no other console's ROM: a disk, by its extension)
        }
        return DiskImage.ReadImageFile(path);
    }

    /// <summary>Opens the file a stand-in names. Refused, with the reason, when the file is not the one named (another size or time).</summary>
    public static DiskBigBase Open(byte[] rom)
    {
        if (!TryParse(rom, out string path, out long length, out long ticks)) throw new InvalidDataException("not a disk image stand-in");
        if (!File.Exists(path)) throw new FileNotFoundException($"the disk image {path} is no longer there (it was moved or deleted since it was opened); open it again from where it is now", path);
        var b = DiskBigBase.OpenFile(path);
        if (b.Length != length || b.FileTicks != ticks)
        {
            b.Dispose();
            throw new InvalidDataException($"the disk image {path} changed since it was opened ({b.Length:N0} bytes now, {length:N0} then{(b.FileTicks != ticks ? ", another date" : "")}); open it again");
        }
        _open.AddOrUpdate(rom, b);
        return b;
    }

    /// <summary>The base last opened from this stand-in (null: none, or not a stand-in).</summary>
    public static DiskBigBase? BaseOf(byte[]? rom) => rom != null && _open.TryGetValue(rom, out var b) ? b : null;
}
