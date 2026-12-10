// Butchering-mode stress fuzzer. Usage: bfuzz <console> <seconds> <outdir> [startSeed]
// IDEM=1 bfuzz <console> <seconds> <outdir>: the save/load idempotency sweep (every core of every slot, no butchering): save->load->save and load->replay must be byte-identical. IDEM_ROMS=n, IDEM_ONLY=apu=SPD2,..., IDEM_DUMP=1.
// One process per console (process isolation catches static-state leaks between consoles too).
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using NesEmulator;
using NesEmulator.Systems;

var console = args[0]; int budget = int.Parse(args[1]); string outDir = args[2]; int seed0 = args.Length > 3 ? int.Parse(args[3]) : Environment.TickCount;
Directory.CreateDirectory(outDir);
var Zeroed = new HashSet<string>();
var log = new StreamWriter(Path.Combine(outDir, Environment.GetEnvironmentVariable("REPRO_CHILD") != null ? $"{console}.child{Environment.ProcessId}.log" : $"{console}.log")) { AutoFlush = true };
var findings = new Dictionary<string, (int count, string first)>();
void Find(string kind, string sig, string detail)
{
    string key = kind + " | " + sig;
    lock (findings)
    {
        if (findings.TryGetValue(key, out var f)) findings[key] = (f.count + 1, f.first);
        else { findings[key] = (1, detail); log.WriteLine($"NEW {key}\n{detail}\n"); }
    }
}

// ---------- ROM pool ----------
// the NES corpus: BN_REPO's (the battery sets it), else the main checkout's; without either, the local ROM store's NES library (RomStore.Corpus)
string corpus = "C:/Users/philt/OneDrive/Documents/PROJECTS/BrokenNes/SubProjects/65-o-borked/bin/Debug/net8.0/roms";
if (Environment.GetEnvironmentVariable("BN_REPO") is { Length: > 0 } bnRepo && Directory.Exists(Path.Combine(bnRepo, "SubProjects/65-o-borked/bin/Debug/net8.0/roms"))) corpus = Path.Combine(bnRepo, "SubProjects/65-o-borked/bin/Debug/net8.0/roms");
corpus = RomStore.Corpus(corpus);
var dirs = new Dictionary<string, (ConsoleKind k, string dir, string[] ext)>
{
    ["nes"] = (ConsoleKind.Nes, corpus, new[] { ".nes" }),
    ["gb"] = (ConsoleKind.GameBoy, RomStore.Dir("X:/EMULATION/GameBoy"), new[] { ".zip", ".gb" }),
    ["gbc"] = (ConsoleKind.GameBoyColor, RomStore.Dir("X:/EMULATION/GameBoy Color"), new[] { ".gbc", ".zip" }),
    ["sms"] = (ConsoleKind.MasterSystem, RomStore.Dir("X:/EMULATION/Sega Master System"), new[] { ".sms", ".zip" }),
    ["gg"] = (ConsoleKind.GameGear, RomStore.Dir("X:/EMULATION/Sega Game Gear"), new[] { ".gg", ".zip" }),
    ["md"] = (ConsoleKind.Genesis, RomStore.Dir("X:/EMULATION/Sega Genesis"), new[] { ".bin", ".md", ".gen", ".zip" }),
    ["snes"] = (ConsoleKind.Snes, RomStore.Dir("X:/EMULATION/Super Nintendo/Super Nintendo (U)"), new[] { ".smc", ".sfc", ".zip" }),
    ["wm"] = (ConsoleKind.WideMess, RomStore.Dir("X:/EMULATION/Super Nintendo/Super Nintendo (U)"), new[] { ".smc", ".sfc" }),
};
var (kind, dir, exts) = dirs[console];
// BFUZZ_ROMS: another ROM folder (the fleet PCs get a copy of the pool; they cannot see X: or this PC's corpus)
if (Environment.GetEnvironmentVariable("BFUZZ_ROMS") is { Length: > 0 } romDir) dir = romDir;
if (kind == ConsoleKind.WideMess) Consoles.WideMessEnabled = true;
var roms = Directory.EnumerateFiles(dir).Where(f => exts.Contains(Path.GetExtension(f).ToLowerInvariant()) && !f.Contains("32X")).ToArray();
log.WriteLine($"{console}: {roms.Length} roms, seed0 {seed0}, budget {budget}s");

// ---------- settings randomizer (reflection over the whole tree, so every effect is reached) ----------
void Randomize(object o, Random r, double density, bool hostile, int depth = 0)
{
    foreach (var p in o.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
    {
        if (!p.CanWrite || !p.CanRead) continue;
        var t = p.PropertyType;
        if (p.Name == "Enabled") { p.SetValue(o, true); continue; }
        if (t == typeof(bool)) p.SetValue(o, r.NextDouble() < density);
        else if (t == typeof(double)) p.SetValue(o, hostile && r.Next(6) == 0 ? new[] { -50.0, 0, 1e9, 100, 1e-9, -1e9 }[r.Next(6)] : r.NextDouble() * 100);
        else if (t == typeof(int)) p.SetValue(o, hostile && r.Next(6) == 0 ? new[] { -1, 0, int.MaxValue, int.MinValue, 100000, 255 }[r.Next(6)] : r.Next(0, p.Name is "Duration" ? 120 : p.Name is "Bits" ? 9 : 64));
        else if (t == typeof(int[])) { int n = hostile && r.Next(5) == 0 ? r.Next(0, 80) : r.Next(0, 25); var a = new int[n]; for (int i = 0; i < n; i++) a[i] = r.NextDouble() < density ? (hostile && r.Next(8) == 0 ? r.Next(-3, 300) : r.Next(1, 4)) : 0; p.SetValue(o, a); }
        else if (t == typeof(bool[])) { int n = r.Next(0, hostile ? 70 : 20); var a = new bool[n]; for (int i = 0; i < n; i++) a[i] = r.NextDouble() < density; p.SetValue(o, a); }
        else if (t.IsClass && t != typeof(string) && depth < 6) { var v = p.GetValue(o) ?? Activator.CreateInstance(t); if (v != null) { Randomize(v, r, density, hostile, depth + 1); p.SetValue(o, v); } }
    }
}
ButcherSettings Rand(Random r, bool hostile)
{
    var s = new ButcherSettings(); double d = new[] { 0.02, 0.08, 0.25, 0.6 }[r.Next(4)];
    Randomize(s, r, d, hostile);
    foreach (var path in Zeroed) { object o = s; var parts = path.Split('.'); for (int i = 0; i < parts.Length - 1; i++) o = o.GetType().GetProperty(parts[i])!.GetValue(o)!; var pp = o.GetType().GetProperty(parts[^1])!; pp.SetValue(o, pp.PropertyType.IsArray ? Array.CreateInstance(pp.PropertyType.GetElementType()!, 0) : Activator.CreateInstance(pp.PropertyType)); }
    s.Enabled = Environment.GetEnvironmentVariable("FUZZ_CONTROL") != "1"; return s;
}

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

// ---------- machine adapter ----------
IMachine Make(string rom, Random r, out string desc)
{
    byte[] raw = File.ReadAllBytes(rom);
    if (kind == ConsoleKind.Nes)
    {
        var n = new NES(); n.LoadROM(raw);
        string Pick(IReadOnlyList<string> ids, string fix) => r.Next(3) == 0 && ids.Count > 0 ? ids[r.Next(ids.Count)] : fix;
        string c = Pick(n.GetCpuCoreIds(), "FIX"), p = Pick(n.GetPpuCoreIds(), "FIX"), a = Pick(n.GetApuCoreIds(), "FIX");
        n.SetCpuCore(c); n.SetPpuCore(p); n.SetApuCore(a);
        desc = $"{Path.GetFileName(rom)} cpu={c} ppu={p} apu={a}";
        return new NesM(n);
    }
    byte[] data = RomDetect.Unwrap(raw, rom, out string inner);
    string Opt(CoreSlot sl) { var o = CoreCatalog.Options(kind, sl).Where(x => !x.Wall).ToList(); return r.Next(3) == 0 && o.Count > 0 ? o[r.Next(o.Count)].Id : CoreCatalog.Default(kind, sl); }
    string cpu = Opt(CoreSlot.Cpu), ppu = Opt(CoreSlot.Ppu), apu = Opt(CoreSlot.Apu);
    desc = $"{Path.GetFileName(rom)} cpu={cpu} ppu={ppu} apu={apu}";
    return new SesM(ConsoleSessions.Create(kind, data, cpu, ppu, apu, null, inner));
}

// ---------- one trial ----------
ulong HashP(IMachine m, ulong h) { foreach (var p in m.Frame.AsSpan(0, Math.Min(m.Frame.Length, m.Visible))) { h ^= p; h *= 1099511628211UL; } m.Audio(); return h; }
ulong Hash(IMachine m, ulong h) { foreach (var p in m.Frame.AsSpan(0, Math.Min(m.Frame.Length, m.Visible))) { h ^= p; h *= 1099511628211UL; } foreach (var s in m.Audio()) { h ^= (ushort)s; h *= 1099511628211UL; } return h; }
PadButtons Pad(Random r, int f) { var v = (PadButtons)r.Next(0, 4096); return f < 200 ? (f % 40 < 4 ? PadButtons.Start : PadButtons.None) : v; }

(ulong h, string? oracle) Trial(int seed, string rom, bool deep)
{
    var r = new Random(seed); var pr = new Random(seed ^ 0x5A5A);
    string desc = "";
    IMachine m;
    try { m = Make(rom, r, out desc); } catch (Exception e) { Find("create", Sig(e), $"seed {seed} {desc} {rom}\n{e}"); return (0, null); }
    if (Environment.GetEnvironmentVariable("FTRACE") == "1") Console.WriteLine("DESC " + desc);
    bool hostile = r.Next(4) == 0;
    var s = Rand(r, hostile);
    string sj = JsonSerializer.Serialize(s, json);
    // oracle: JSON round-trip
    if (JsonSerializer.Serialize(JsonSerializer.Deserialize<ButcherSettings>(sj, json), json) != sj) Find("oracle", "json-roundtrip", $"seed {seed}");
    ulong h = 1469598103934665603UL; string ctx = $"seed {seed} hostile={hostile} {desc}";
    int applyAt = 150 + r.Next(100), total = applyAt + 250;
    byte[]? before = null, refState = null; ulong cleanRef = 0; int refLen = 60;
    for (int f = 0; f < total; f++)
    {
        string step = "run";
        try
        {
            if (f == applyAt)
            {
                if (deep && m.CanState)
                {
                    step = "save-before"; before = m.Save(); m.Load(before); m.Audio(); if (Environment.GetEnvironmentVariable("GRAPHDUMP") == "1" && m is NesM gm1) File.WriteAllText($"graph-{seed}-ref.txt", GraphDump.Of(gm1.N));
                    { var again = m.Save(); if (!again.AsSpan().SequenceEqual(before)) { if (Environment.GetEnvironmentVariable("DUMP") == "1") { File.WriteAllBytes($"dump-{seed}-ls1.st", before); File.WriteAllBytes($"dump-{seed}-ls2.st", again); } int i0 = 0; while (i0 < Math.Min(again.Length, before.Length) && again[i0] == before[i0]) i0++; var tx = System.Text.Encoding.UTF8.GetString(before); Find("oracle", "load-save-not-idempotent " + (tx.StartsWith("{") ? tx.Substring(Math.Max(0, i0 - 50), Math.Min(70, tx.Length - Math.Max(0, i0 - 50))).Replace("\\", "") : $"byte {i0}"), ctx); } }
                    var prA = new Random(seed ^ 0x5A5A); for (int i = 0; i < applyAt; i++) Pad(prA, i);
                    ulong c = 0; for (int i = 0; i < refLen; i++) { m.Pad(Pad(prA, 1000 + i)); m.Run(); c = HashP(m, c); if (Environment.GetEnvironmentVariable("STEPDUMP") == "1") File.WriteAllBytes($"step-ref-{i:D2}.st", m.Save()); } cleanRef = c; refState = m.CanState ? m.Save() : null;
                    m.Load(before); m.Audio();
                    var prB = new Random(seed ^ 0x5A5A); for (int i = 0; i < applyAt; i++) Pad(prB, i);
                    ulong c2 = 0; for (int i = 0; i < refLen; i++) { m.Pad(Pad(prB, 1000 + i)); m.Run(); c2 = HashP(m, c2); }
                    if (c2 != cleanRef) { Find("info", "savestate-not-replayable " + desc.Split(' ').Skip(1).Aggregate("", (a, b) => a + " " + b), ctx); before = null; }
                    step = "load-before"; if (before != null) m.Load(before); m.Audio();
                }
                step = "apply"; if (Environment.GetEnvironmentVariable("FTRACE") == "1") Console.WriteLine("APPLY " + sj); m.Host.ApplyButcher(s);
            }
            if (f > applyAt)
            {
                int ev = r.Next(200); if ((Environment.GetEnvironmentVariable("NOEV") ?? "").Contains((char)('0' + Math.Min(ev, 9)))) ev = 199; if (ev < 6 && Environment.GetEnvironmentVariable("FTRACE") == "1") Console.WriteLine($"EV{ev} f{f}");
                if (ev == 0) { step = "mutate"; s = Rand(r, hostile); if (Environment.GetEnvironmentVariable("FTRACE") == "1") Console.WriteLine("MUTATE " + JsonSerializer.Serialize(s, json)); m.Host.ApplyButcher(s); sj = JsonSerializer.Serialize(s, json); }
                else if (ev == 1) { step = "off-on"; m.Host.ApplyButcher(new ButcherSettings()); m.Host.ApplyButcher(s); }
                else if (ev == 2 && m.CanState) { step = "state-roundtrip-butchered"; var st = m.Save(); m.Load(st); }
                else if (ev == 3 && !deep) { step = "swap-core"; if (Environment.GetEnvironmentVariable("FTRACE") == "1" && m.CanState) { File.WriteAllBytes("pre-swap.state", m.Save()); File.WriteAllText("pre-swap.json", sj); } m.TrySwap(r); }
                else if (ev == 4) { step = "reset"; m.Reset(); }
                else if (ev == 5) { step = "reach"; m.Host.GetButcherReach(); }
            }
            step = "run"; if (Environment.GetEnvironmentVariable("FTRACE") == "1") { Console.WriteLine($"f{f} {DateTime.Now:HH:mm:ss.fff}"); if (m.CanState && f > applyAt) { File.WriteAllBytes("pre.state", m.Save()); File.WriteAllText("pre.json", JsonSerializer.Serialize(s, json)); } } m.Pad(Pad(pr, f)); m.Run(); h = Hash(m, h);
            if (m.Frame.Length == 0) Find("oracle", "empty-frame", ctx + $" frame {f}");
        }
        catch (Exception e) { Find("crash:" + step, Sig(e), $"{ctx} frame {f}\nsettings {sj}\n{e}"); return (h, "crash"); }
    }
    // oracle: Reload State + Off undoes everything
    if (deep && before != null)
    {
        try
        {
            m.Load(before); m.Host.ApplyButcher(new ButcherSettings()); m.Audio(); if (Environment.GetEnvironmentVariable("GRAPHDUMP") == "1" && m is NesM gm2) File.WriteAllText($"graph-{seed}-undo.txt", GraphDump.Of(gm2.N));
            var pr2 = new Random(seed ^ 0x5A5A); // the pad stream used for the reference was drawn after the warm-up; redo it identically
            for (int i = 0; i < applyAt; i++) Pad(pr2, i);
            ulong c = 0; for (int i = 0; i < refLen; i++) { m.Pad(Pad(pr2, 1000 + i)); m.Run(); c = HashP(m, c); if (Environment.GetEnvironmentVariable("STEPDUMP") == "1") File.WriteAllBytes($"step-undo-{i:D2}.st", m.Save()); }
            if (c != cleanRef) { var ns = m.Save(); bool same = refState != null && ns.AsSpan().SequenceEqual(refState); if (Environment.GetEnvironmentVariable("DUMP") == "1" && refState != null) { File.WriteAllBytes($"dump-{seed}-before.st", before!); File.WriteAllBytes($"dump-{seed}-ref.st", refState); File.WriteAllBytes($"dump-{seed}-undo.st", ns); } string where = ""; if (!same && refState != null) { int i0 = 0; while (i0 < Math.Min(ns.Length, refState.Length) && ns[i0] == refState[i0]) i0++; var t1 = System.Text.Encoding.UTF8.GetString(refState); if (t1.Length > i0 && t1.StartsWith("{")) where = " near " + t1.Substring(Math.Max(0, i0 - 40), Math.Min(50, t1.Length - Math.Max(0, i0 - 40))).Replace("\\", ""); else where = $" at byte {i0}/{refState.Length}"; } Find("oracle", "undo-mismatch " + (same ? "picture-only " : "STATE" + where + " ") + (hostile ? "hostile" : "normal"), $"{ctx}\nsettings {sj}"); return (h, "undo"); }
            if (m.Host.Butcher is { Idle: false } bb) { var names = "RamBusFaults IrqActive irqLeft CiramFault PaletteBusFaults VideoBusFaults PadActive SoundBus SampleFaults DacActive Dma Copro Console Cart CpuPins SoundCpu SpritesActive SoundActive BandsActive dropMask RamActive PaletteActive RotActive".Split(' '); var on = names.Where(n => { const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance; object? v = bb.GetType().GetField(n, F)?.GetValue(bb) ?? bb.GetType().GetProperty(n, F)?.GetValue(bb); return v is true || v is int i && i != 0 || v is uint u && u != 0 || (v != null && v is not bool && v is not int && v is not uint); }); Find("oracle", "engine-not-idle-after-off: " + string.Join(",", on), ctx); }
        }
        catch (Exception e) { Find("crash:undo", Sig(e), $"{ctx}\n{e}"); }
    }
    return (h, null);
}

string Sig(Exception e)
{
    var fr = new StackTrace(e, false).GetFrames()?.Select(x => x.GetMethod()).Where(x => x != null).Take(2).Select(x => x!.DeclaringType?.Name + "." + x.Name);
    return e.GetType().Name + " @ " + string.Join(" < ", fr ?? Array.Empty<string>());
}

// ---------- repro / minimize: REPRO=<seed> ----------
if (Environment.GetEnvironmentVariable("REPRO") is string rs)
{
    int sd = int.Parse(rs); var rom = roms[new Random(sd * 7919).Next(roms.Length)];
    bool undo = Environment.GetEnvironmentVariable("REPRO_UNDO") == "1";
    if (Environment.GetEnvironmentVariable("REPRO_CHILD") is string zl) { foreach (var z in zl.Split(';', StringSplitOptions.RemoveEmptyEntries)) Zeroed.Add(z); var res = Trial(sd, rom, undo || Environment.GetEnvironmentVariable("REPRO_DEEP") == "1"); Environment.Exit(res.oracle == (undo ? "undo" : "crash") ? 1 : 0); }
    bool Crashes() { var psi = new ProcessStartInfo(Environment.ProcessPath!, string.Join(" ", args.Select(a => "\"" + a + "\""))) { UseShellExecute = false, RedirectStandardOutput = true }; psi.Environment["REPRO_CHILD"] = string.Join(";", Zeroed) + ";"; var pc = Process.Start(psi)!; pc.StandardOutput.ReadToEndAsync(); if (!pc.WaitForExit(25000)) { pc.Kill(); return true; } return pc.ExitCode == 1; }
    Console.WriteLine($"repro seed {sd} {rom}: crashes={Crashes()}");
    var paths = new List<string>();
    void Walk(Type t, string pre, int d) { foreach (var p in t.GetProperties()) { if (!p.CanWrite || p.Name == "Enabled") continue; var pt = p.PropertyType; if (pt.IsClass && pt != typeof(string) && !pt.IsArray && d < 1) Walk(pt, pre + p.Name + ".", d + 1); else if (pt.IsClass && pt != typeof(string) && !pt.IsArray || pt.IsArray) paths.Add(pre + p.Name); } }
    Walk(typeof(ButcherSettings), "", 0);
    if (Environment.GetEnvironmentVariable("REPRO_ONLY") is string only) { var keep = only.Split(','); foreach (var pth in paths) if (!keep.Contains(pth)) Zeroed.Add(pth); Console.WriteLine($"only {only}: crashes={Crashes()}"); Environment.Exit(0); }   // REPRO_ONLY=a,b: does the finding still happen with just these effects on
    foreach (var pth in paths) { Zeroed.Add(pth); if (!Crashes()) Zeroed.Remove(pth); }
    Console.WriteLine("needed: " + string.Join(", ", paths.Where(x => !Zeroed.Contains(x))));
    Environment.Exit(0);
}
// ---------- idempotency sweep: IDEM=1 (bfuzz <console> <seconds> <outdir>) ----------
// Every core of every slot (the other two slots on their defaults) on IDEM_ROMS ROMs (default 4): run 150 frames with pads, then
//   save A -> load A -> save B : B must equal A byte for byte (load-save idempotent)
//   from A run 20 frames -> save C ; load A, run the same 20 frames -> save D : D must equal C (a load replays exactly)
// No butchering: this checks the cores' own save/load. One line per failure: "IDEM <kind> <console> <rom> <slot>=<core> byte <n>".
if (Environment.GetEnvironmentVariable("IDEM") == "1")
{
    int nRoms = int.TryParse(Environment.GetEnvironmentVariable("IDEM_ROMS"), out var nr) ? nr : 4;
    var pick = roms.OrderBy(x => Path.GetFileName(x)).Where((x, i) => i % Math.Max(1, roms.Length / nRoms) == 0).Take(nRoms).ToArray();
    int checks = 0, fails = 0, skipped = 0;
    var slots = new[] { "cpu", "ppu", "apu" };
    IMachine MakeWith(byte[] raw, string rom, string slot, string id)
    {
        if (kind == ConsoleKind.Nes)
        {
            var n = new NES(); n.LoadROM(raw);
            n.SetCpuCore(slot == "cpu" ? id : "FIX"); n.SetPpuCore(slot == "ppu" ? id : "FIX"); n.SetApuCore(slot == "apu" ? id : "FIX");
            return new NesM(n);
        }
        byte[] data = RomDetect.Unwrap(raw, rom, out string inner);
        string D(CoreSlot sl) => CoreCatalog.Default(kind, sl);
        return new SesM(ConsoleSessions.Create(kind, data, slot == "cpu" ? id : D(CoreSlot.Cpu), slot == "ppu" ? id : D(CoreSlot.Ppu), slot == "apu" ? id : D(CoreSlot.Apu), null, inner));
    }
    IReadOnlyList<string> Ids(string slot, byte[] raw)
    {
        if (kind == ConsoleKind.Nes) { var n = new NES(); n.LoadROM(raw); return slot == "cpu" ? n.GetCpuCoreIds() : slot == "ppu" ? n.GetPpuCoreIds() : n.GetApuCoreIds(); }
        var sl = slot == "cpu" ? CoreSlot.Cpu : slot == "ppu" ? CoreSlot.Ppu : CoreSlot.Apu;
        return CoreCatalog.Options(kind, sl).Where(x => !x.Wall).Select(x => x.Id).ToList();
    }
    int FirstDiff(byte[] a, byte[] b) { int i = 0; while (i < Math.Min(a.Length, b.Length) && a[i] == b[i]) i++; return i; }
    string Near(byte[] a, int i) { var t = System.Text.Encoding.UTF8.GetString(a, Math.Max(0, i - 40), Math.Min(60, a.Length - Math.Max(0, i - 40))); return t.All(ch => ch >= 32 && ch < 127) ? " near " + t.Replace("\\", "") : ""; }
    var swI = Stopwatch.StartNew();
    foreach (var rom in pick)
    {
        byte[] raw = File.ReadAllBytes(rom);
        foreach (var slot in slots)
            foreach (var id in Ids(slot, raw))
            {
                if (swI.Elapsed.TotalSeconds > budget) break;
                string tag = $"{console} {Path.GetFileName(rom)} {slot}={id}";
                if (Environment.GetEnvironmentVariable("IDEM_ONLY") is { Length: > 0 } io && !io.Split(',').Contains($"{slot}={id}")) continue;
                var task = Task.Run(() =>
                {
                    IMachine m;
                    try { m = MakeWith(raw, rom, slot, id); } catch (Exception e) { return "skip " + e.GetType().Name + ": " + e.Message.Split((char)10)[0]; }
                    if (!m.CanState) return "skip no savestates";
                    var pr = new Random(7);
                    for (int f = 0; f < 150; f++) { m.Pad(Pad(pr, f)); m.Run(); m.Audio(); }
                    var A = m.Save(); m.Load(A); var B = m.Save();
                    string res = "";
                    if (!A.AsSpan().SequenceEqual(B)) { int i = FirstDiff(A, B); if (Environment.GetEnvironmentVariable("IDEM_DUMP") == "1") { var fn = string.Concat(tag.Split(Path.GetInvalidFileNameChars())).Replace(" ", "_"); File.WriteAllBytes(fn + ".A.st", A); File.WriteAllBytes(fn + ".B.st", B); } res += $"IDEM load-save {tag} byte {i}/{A.Length}{Near(A, i)}\n"; }
                    var pads = Enumerable.Range(0, 20).Select(i => Pad(new Random(100 + i), 300 + i)).ToArray();
                    m.Load(A); foreach (var pd in pads) { m.Pad(pd); m.Run(); m.Audio(); } var C = m.Save();
                    m.Load(A); foreach (var pd in pads) { m.Pad(pd); m.Run(); m.Audio(); } var D = m.Save();
                    if (!C.AsSpan().SequenceEqual(D)) { int i = FirstDiff(C, D); if (Environment.GetEnvironmentVariable("IDEM_DUMP") == "1") { var fn = string.Concat(tag.Split(Path.GetInvalidFileNameChars())).Replace(" ", "_"); File.WriteAllBytes(fn + ".C.st", kind == ConsoleKind.Nes ? C : ConsoleStateFile.PayloadOf(C)); File.WriteAllBytes(fn + ".D.st", kind == ConsoleKind.Nes ? D : ConsoleStateFile.PayloadOf(D)); } res += $"IDEM replay {tag} byte {i}/{C.Length}{Near(C, i)}\n"; }
                    return res;
                });
                string r0;
                try { r0 = task.Wait(TimeSpan.FromSeconds(90)) ? task.Result : $"IDEM hang {tag}\n"; } catch (Exception e) { r0 = $"IDEM crash {tag} {Sig(e.InnerException ?? e)}\n"; }
                if (r0.StartsWith("skip")) { skipped++; log.WriteLine($"IDEM {r0} {tag}"); continue; }
                checks++; if (r0.Length > 0) { fails++; log.Write(r0); Console.Write(r0); }
            }
    }
    log.WriteLine($"IDEM DONE {console}: {checks} core/ROM checks, {fails} failing, {skipped} skipped, {swI.Elapsed.TotalSeconds:F0}s");
    Console.WriteLine($"IDEM DONE {console}: {checks} core/ROM checks, {fails} failing, {skipped} skipped");
    log.Flush(); Environment.Exit(fails == 0 ? 0 : 1);
}
// ---------- pinned regression seeds: findings that were fixed, run first on every campaign (the seed picks the ROM from the same corpus) ----------
// (console, seed, what it found). Add a fixed finding here; a pinned seed that finds anything again is reported like any other finding.
var pinned = new (string Console, int Seed, string Why)[]
{
    ("nes", 316254, "undo-mismatch picture-only: PPU_FIX kept a pattern-swap band's override across a state load (WWF Wrestlemania Challenge, FIX/FIX/FIX)"),
    ("nes", 965044, "undo-mismatch STATE: Off released the old timeline's stuck-IRQ hold into the loaded CPU (Burai Fighter, cpu=SM83)"),
    ("sms", 316345, "crash in Ym2413.CommitSlotUpdate: an APU swap to SMS-FM half-loaded a NES-bridge unit's state (The Jungle Book, apu NES:QLQ2)"),
};
int pinnedRun = 0;
if (Environment.GetEnvironmentVariable("REPRO") == null && Environment.GetEnvironmentVariable("NOPIN") != "1")
    foreach (var pin in pinned.Where(x => x.Console == console))
    {
        var rom = roms[new Random(pin.Seed * 7919).Next(roms.Length)];
        var task = Task.Run(() => Trial(pin.Seed, rom, pin.Seed % 2 == 0));
        if (!task.Wait(TimeSpan.FromSeconds(90))) Find("hang", Path.GetFileName(rom), $"seed {pin.Seed} {rom} (pinned; thread abandoned)");
        pinnedRun++;
        log.WriteLine($"pinned seed {pin.Seed}: {(task.IsCompleted ? task.Result.oracle ?? "clean" : "hang")} ({pin.Why})");
    }
// ---------- main loop with a hang watchdog ----------
var sw = Stopwatch.StartNew(); int trials = pinnedRun, seed = seed0;
while (sw.Elapsed.TotalSeconds < budget)
{
    int sd = seed++; var rom = roms[new Random(sd * 7919).Next(roms.Length)];
    bool deep = sd % 2 == 0, det = sd % 5 == 0;
    var task = Task.Run(() => Trial(sd, rom, deep));
    if (!task.Wait(TimeSpan.FromSeconds(90)) && Environment.GetEnvironmentVariable("TRAP") == "1") { try { task.Wait(10000); } catch (Exception e) { Console.WriteLine(e.InnerException); } Environment.Exit(3); }
    if (!task.IsCompleted) { Find("hang", Path.GetFileName(rom), $"seed {sd} {rom} (thread abandoned)"); trials++; continue; }
    if (det && task.Result.oracle == null && task.Result.h != 0)
    {
        var t2 = Task.Run(() => Trial(sd, rom, deep));
        if (t2.Wait(TimeSpan.FromSeconds(90)) && t2.Result.h != task.Result.h) Find("oracle", "nondeterministic", $"seed {sd} {rom}");
    }
    trials++;
    if (trials % 20 == 0) log.WriteLine($"... {trials} trials, {sw.Elapsed.TotalSeconds:F0}s, {findings.Count} distinct findings");
}
log.WriteLine($"\nDONE {trials} trials in {sw.Elapsed.TotalSeconds:F0}s");
foreach (var (k, v) in findings.OrderByDescending(x => x.Value.count)) log.WriteLine($"{v.count,5}  {k}");
log.Flush(); Environment.Exit(0);

interface IMachine
{
    IButcherHost Host { get; } uint[] Frame { get; } bool CanState { get; } int Visible { get; }
    void Run(); void Pad(PadButtons b); short[] Audio(); byte[] Save(); void Load(byte[] s); void Reset(); void TrySwap(Random r);
}
sealed class NesM(NES n) : IMachine
{
    public NES N => n;
    public IButcherHost Host => n; public uint[] Frame => n.GetFrameBuffer().Select(x => (uint)x).ToArray(); public bool CanState => true; public int Visible => int.MaxValue;
    public void Run() => n.RunFrame();
    public void Pad(PadButtons b) { int v = (int)b; n.SetInput(Enumerable.Range(0, 8).Select(i => (v >> i & 1) != 0).ToArray()); }
    public short[] Audio() => n.GetAudioBuffer().Select(x => (short)Math.Clamp(x * 32767, -32768, 32767)).ToArray();
    public byte[] Save() => System.Text.Encoding.UTF8.GetBytes(n.SaveState());
    public void Load(byte[] s) => n.LoadState(System.Text.Encoding.UTF8.GetString(s));
    public void Reset() => n.Reset();
    public void TrySwap(Random r) { var ids = n.GetPpuCoreIds(); if (ids.Count > 0) n.SetPpuCore(ids[r.Next(ids.Count)]); }
}
sealed class SesM(IConsoleSession s) : IMachine
{
    readonly short[] buf = new short[65536];
    public IButcherHost Host => (IButcherHost)(s is NesEmulator.Mix.SegaPictureSession sp ? sp.Inner : s);
    public uint[] Frame => s.Frame; public bool CanState => s.SupportsState; public int Visible => s.FrameWidth * s.FrameHeight;
    public void Run() => s.RunFrame(); public void Pad(PadButtons b) => s.SetPad(0, b);
    public short[] Audio() { var l = new List<short>(); int g; while ((g = s.ReadSamples(buf)) > 0) l.AddRange(buf.AsSpan(0, g).ToArray()); return l.ToArray(); }
    public byte[] Save() => s.SaveState(); public void Load(byte[] st) => s.LoadState(st); public void Reset() => s.Reset();
    public void TrySwap(Random r) { var sl = (CoreSlot)r.Next(3); var o = CoreCatalog.Options(s.Console, sl); if (o.Count > 0) { var id = o[r.Next(o.Count)].Id; bool ok = s.TrySwapCore(sl, id); if (Environment.GetEnvironmentVariable("FTRACE") == "1") Console.WriteLine($"SWAP {sl} {id} {ok}"); } }
}

/// <summary>Debug (GRAPHDUMP=1): every field reachable from the machine, one line each (arrays hashed), to diff the machine after a load on two timelines.</summary>
static class GraphDump
{
    public static string Of(object root)
    {
        var sb = new System.Text.StringBuilder(); var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        void Walk(object o, string path, int depth)
        {
            if (depth > 7 || !seen.Add(o)) return;
            var t = o.GetType();
            if (t.Namespace != null && (t.Namespace.StartsWith("System") || t.Namespace.StartsWith("Microsoft"))) return;
            for (var c = t; c != null && c != typeof(object); c = c.BaseType)
                foreach (var f in c.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (typeof(Delegate).IsAssignableFrom(f.FieldType)) continue;
                    object? v; try { v = f.GetValue(o); } catch { continue; }
                    string p = path + "." + f.Name;
                    if (v == null) { sb.Append(p).Append(" = null\n"); continue; }
                    var vt = v.GetType();
                    if (vt.IsPrimitive || vt.IsEnum || v is string || v is decimal) { sb.Append(p).Append(" = ").Append(v is float fl ? fl.ToString("R") : v is double db ? db.ToString("R") : v.ToString()).Append('\n'); continue; }
                    if (v is Array a)
                    {
                        if (a.GetType().GetElementType()!.IsPrimitive) { var bytes = new byte[Buffer.ByteLength(a)]; Buffer.BlockCopy(a, 0, bytes, 0, bytes.Length); sb.Append(p).Append($" = arr[{a.Length}] {Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes))[..12]}\n"); }
                        else { int i = 0; foreach (var e in a) { if (e != null && i < 64) Walk(e, p + "[" + i + "]", depth + 1); i++; } }
                        continue;
                    }
                    if (vt.IsValueType) { sb.Append(p).Append(" = ").Append(v.ToString()).Append('\n'); continue; }
                    Walk(v, p, depth + 1);
                }
        }
        Walk(root, "nes", 0);
        return sb.ToString();
    }
}
