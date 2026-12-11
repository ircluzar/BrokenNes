using System.Security.Cryptography;
using NesEmulator.X86;

namespace BrokenNes.Workshop.X86;

/// <summary>--diskhashtest: the cached identities of a big disk image (IMAGE.p256). A state from before p256 names its disk by the SHA-256 of the
/// whole image; that hash is made once per file and kept, and a file written since (also one byte that no sampled check sees, with its
/// last-write time put back), replaced or given another's sidecar is read whole again and refused. Exit 0 = all pass.</summary>
internal static class DiskHashTest
{
    public static int Run(string[] args)
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("diskhash: needs Windows (no change times elsewhere: nothing is cached there)"); return 0; }
        int fails = 0;
        void Check(string what, bool ok, string detail) { if (!ok) fails++; Console.WriteLine($"diskhash: {(ok ? "ok  " : "FAIL")} {what}: {detail}"); }
        string dir = Path.Combine(Path.GetTempPath(), $"diskhashtest_{Environment.ProcessId}"); Directory.CreateDirectory(dir);
        string img = Path.Combine(dir, "a.img"), side = img + ".p256";
        try
        {
            const int Len = 72 << 20, Deep = (40 << 20) + 12345;   // (Deep: a byte the sampled check does not read, asserted below)
            var bytes = new byte[Len]; new Random(5).NextBytes(bytes);
            File.WriteAllBytes(img, bytes);
            var when = new DateTime(2026, 11, 20, 3, 0, 0, DateTimeKind.Utc); File.SetLastWriteTimeUtc(img, when);
            string sha = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)), p256 = DiskImage.HashOf(bytes);

            byte[] State(string name) { var ms = new MemoryStream(); using (var w = new BinaryWriter(ms)) { w.Write(false); w.Write((long)Len); w.Write(name); w.Write(0); } return ms.ToArray(); }
            // opens the file as a machine does and loads a state's disk naming it: accepted or not, and how many times the whole file was read for it
            (bool ok, long passes) Load(string path, string name)
            {
                using var b = DiskBigBase.OpenFile(path); long p0 = DiskBigBase.FullPasses;
                bool ok; try { ok = ReferenceEquals(DiskImage.LoadDiff(new BinaryReader(new MemoryStream(State(name))), Array.Empty<byte[]?>(), new[] { b }).Big, b); } catch (InvalidDataException) { ok = false; }
                return (ok, DiskBigBase.FullPasses - p0);
            }
            void Expect(string what, string path, string name, bool ok, long passes)
            { var r = Load(path, name); Check(what, r.ok == ok && r.passes == passes, $"{(r.ok ? "accepted" : "refused")}, {r.passes} whole reads"); }
            string[] Side(string s) => File.ReadAllLines(s);
            void Poke(int at) { using (var f = new FileStream(img, FileMode.Open, FileAccess.Write)) { f.Position = at; f.WriteByte((byte)~bytes[at]); } File.SetLastWriteTimeUtc(img, when); bytes[at] = (byte)~bytes[at]; }

            Expect("an old state, the first time", img, sha, true, 1);
            Check("the sidecar without a p256", File.Exists(side) && Side(side)[4] == "-" && Side(side).Contains(sha), string.Join(" | ", Side(side).Skip(4)));
            Expect("an old state, the second time", img, sha, true, 0);
            Expect("a state with a p256 name, the first time", img, p256, true, 1);
            Expect("a state with a p256 name, the second time", img, p256, true, 0);
            Expect("the old state's name is still cached", img, sha, true, 0);
            using (var b = DiskBigBase.OpenFile(img)) { string s1 = b.Sha1; long p0 = DiskBigBase.FullPasses; using var b2 = DiskBigBase.OpenFile(img); Check("the SHA-1 joins them", b2.Sha1 == s1 && s1 == Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant() && b2.Hash == p256 && b2.LegacyHash == sha && DiskBigBase.FullPasses == p0, s1); }
            Check("line 6 is the SHA-1, where older builds look", Side(side)[5].StartsWith("sha1:"), Side(side)[5]);
            Expect("another disk's name", img, "sha256:" + new string('0', 64), false, 0);

            // a program reading the file does not cost the cache
            File.ReadAllBytes(img); Expect("after the file was only read", img, sha, true, 0);

            string[] before = Side(side);
            Poke(Deep);
            Expect("one byte changed, the last-write time put back", img, sha, false, 1);
            Expect("... and by its p256 name", img, p256, false, 1);
            string sha2 = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes));
            Check("the sidecar now names the changed disk", Side(side).Contains(sha2) && !Side(side).Contains(sha), sha2[..20]);
            Check("that change is invisible to size, time and samples (only the file's stamp tells)", Side(side)[1] == before[1] && Side(side)[2] == before[2] && Side(side)[3] == before[3], "first lines equal");
            // NEGATIVE: the old hash under the changed file's stamp is taken, so it is the stamp that refuses it above
            string stamp = Side(side).First(l => l.StartsWith("id:"));
            File.WriteAllLines(side, before.Select(l => l.StartsWith("id:") ? stamp : l));
            Expect("NEGATIVE: the old sidecar with a forged stamp would be believed (the test can fail)", img, sha, true, 0);

            File.WriteAllLines(side, before);
            Expect("the old sidecar put back beside the changed disk", img, sha, false, 1);
            File.WriteAllLines(side, before);
            Expect("... and by its p256 name", img, p256, false, 1);
            Poke(Deep);
            Expect("the byte put back: the same disk again", img, sha, true, 1);
            Expect("... by both names", img, p256, true, 1);

            // a copy with the image's sidecar beside it, and a replacement under the same name
            string cp = Path.Combine(dir, "b.img"); File.Copy(img, cp); File.Copy(side, cp + ".p256");
            Expect("a copy with a copied sidecar: hashed itself once", cp, sha, true, 1);
            Expect("... and its p256 is the image's, taken as before", cp, p256, true, 0);
            var other = (byte[])bytes.Clone(); other[Deep] ^= 1; string repl = Path.Combine(dir, "c.img"); File.WriteAllBytes(repl, other); File.SetLastWriteTimeUtc(repl, when);
            File.Delete(img); File.Move(repl, img);
            Expect("replaced by another disk of the same size and time", img, sha, false, 1);

            // broken sidecars
            File.Delete(side); Expect("no sidecar", cp, sha, true, 0);
            File.WriteAllText(cp + ".p256", "brokennes-p256-cache v1\r\n"); Expect("a cut sidecar", cp, sha, true, 1);

            // two disks named the old way: the second is hashed beside the first, both right
            string d2 = Path.Combine(dir, "d.img"); var small = bytes.AsSpan(0, 66 << 20).ToArray(); File.WriteAllBytes(d2, small); File.Delete(cp + ".p256");
            using (var b1 = DiskBigBase.OpenFile(cp)) using (var b2 = DiskBigBase.OpenFile(d2))
            {
                var bigs = new[] { b1, b2 }; long p0 = DiskBigBase.FullPasses;
                bool r1 = ReferenceEquals(DiskImage.LoadDiff(new BinaryReader(new MemoryStream(State(sha))), Array.Empty<byte[]?>(), bigs).Big, b1);
                bool r2 = b2.LegacyHash == "sha256:" + Convert.ToHexString(SHA256.HashData(small));
                Check("two disks", r1 && r2 && DiskBigBase.FullPasses - p0 == 2, $"{DiskBigBase.FullPasses - p0} whole reads");
            }
            // an image in the asset library: nothing is written there, its hashes are kept in the user's local application data
            string lib = Path.Combine(dir, "lib"), li = Path.Combine(lib, "e.img"); Directory.CreateDirectory(lib); File.Copy(cp, li);
            string? libWas = Environment.GetEnvironmentVariable("BROKENNES_LIBRARY"); Environment.SetEnvironmentVariable("BROKENNES_LIBRARY", lib); string? own = null;
            try
            {
                using (var b = DiskBigBase.OpenFile(li)) own = b.SidecarPath;
                Expect("an image in the library, the first time", li, sha, true, 1);
                Expect("an image in the library, the second time", li, sha, true, 0);
                Check("nothing written in the library", Directory.GetFiles(lib).Length == 1 && File.Exists(own), own ?? "-");
                using (var f = new FileStream(li, FileMode.Open, FileAccess.Write)) { f.Position = Deep; f.WriteByte((byte)~bytes[Deep]); }
                Expect("an image in the library, changed", li, sha, false, 1);
            }
            finally { Environment.SetEnvironmentVariable("BROKENNES_LIBRARY", libWas); if (own != null && !own.StartsWith(li, StringComparison.OrdinalIgnoreCase)) File.Delete(own); }
            Check("no temporary files left", Directory.GetFiles(dir, "*.tmp*").Length == 0, "none");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        Console.WriteLine(fails == 0 ? "diskhash: PASS" : $"diskhash: {fails} FAIL");
        return fails == 0 ? 0 : 1;
    }
}
