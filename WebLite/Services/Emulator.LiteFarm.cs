using System;
using System.Collections.Generic;
using System.Linq;
using BrokenNes.CorruptorModels;
using NesEmulator.Corruption;
using NesEmulator.Systems;

namespace BrokenNes
{
    // The Glitch Harvester on console games in Lite (SNES, Game Boy, Master System, Game Gear, Genesis): Lite's side of what the desktop's
    // MainForm.ConsoleFarm.cs does - the farm that records the running game from power-on, the RTC tab's memory list for the session, and the
    // IConsoleGhHost the shared /api/gh and /api/rtc handlers (NesEmulator/toolapi) take the console path through. The browser has one thread,
    // so "between frames" is simply now. Lite-only partial (the desktop never compiles board/Emulator*.cs or WebLite).
    public partial class Emulator
    {
        private readonly ConsoleFarm farm = new();
        private LiteGhHost? liteGh;
        private bool farmBusy;
        private string farmLastMessage = "";

        /// <summary>The Glitch Harvester's way into the running console game.</summary>
        public IConsoleGhHost ConsoleGh => liteGh ??= new LiteGhHost(this);

        private MachineSpec FarmMachineNow(IConsoleSession s) => new()
        {
            Cpu = ConsoleCore(s.Console, CoreSlot.Cpu), Ppu = ConsoleCore(s.Console, CoreSlot.Ppu), Apu = ConsoleCore(s.Console, CoreSlot.Apu), Note = s.Description,
        };

        private bool FarmCoresAreOwn(ConsoleKind console, out string why)
        {
            why = "";
            if (!ConsoleCore(console, CoreSlot.Cpu).Equals(CoreCatalog.Default(console, CoreSlot.Cpu), StringComparison.OrdinalIgnoreCase)) { why = $"the CPU is not the {Consoles.DisplayName(console)}'s own"; return false; }
            if (!ConsoleCore(console, CoreSlot.Apu).Equals(CoreCatalog.Default(console, CoreSlot.Apu), StringComparison.OrdinalIgnoreCase)) { why = $"the sound unit is not the {Consoles.DisplayName(console)}'s own"; return false; }
            return true;
        }

        /// <summary>A console game started: record from its power-on and give the RTC tab its memories.</summary>
        private void FarmAttach(IConsoleSession s, byte[] rom, string romName)
        {
            try
            {
                bool own = FarmCoresAreOwn(s.Console, out string why);
                farm.Attach(s, rom, romName, FarmMachineNow(s), own, why);
                BuildSessionDomains();
            }
            catch (Exception ex) { Console.WriteLine("[Corruption] farm attach: " + ex.Message); }
        }

        private void FarmDetach()
        {
            farm.Detach();
            BuildMemoryDomains();   // back to the NES list
        }

        private void FarmBeforeFrame(PadButtons p1, PadButtons p2) { if (farm.Attached) farm.OnFrame((ushort)p1, (ushort)p2); }

        /// <summary>The RTC tab's domain list for the running console game (as the desktop: its memories at their true sizes, WRAM/RAM picked).</summary>
        private void BuildSessionDomains()
        {
            var s = session;
            if (s == null) return;
            var domains = MachineDomains.For(s);
            var before = corruptor.MemoryDomains.ToDictionary(d => d.Key, d => d.Selected);
            bool any = before.Count > 0 && domains.Any(d => before.ContainsKey(d.Id));
            corruptor.MemoryDomains.Clear();
            foreach (var d in domains)
                corruptor.MemoryDomains.Add(new DomainSel
                {
                    Key = d.Id, Label = d.Unavailable != null ? d.Label + " - not available: " + d.Unavailable : d.Label, Size = d.Size,
                    Selected = d.Unavailable == null && (any ? before.GetValueOrDefault(d.Id) : d.Id is "WRAM" or "RAM"),
                });
        }

        /// <summary>Starts a stockpile entry on the running console game; a replay from power-on builds a new machine and swaps it in.</summary>
        private StartResult StartFarmEntry(StockpileEntry entry, bool allowOtherGame)
        {
            if (farmBusy) return new StartResult { Ok = false, Message = "another start is still running" };
            farmBusy = true;
            try
            {
                if (session == null || !farm.Attached) return new StartResult { Ok = false, Message = "no console game is running" };
                var options = new StartOptions
                {
                    AllowOtherGame = allowOtherGame,
                    SessionFactory = (console, romCopy, m, fileName) => ConsoleSessions.Create(console, romCopy,
                        m.Cpu.Length == 0 ? CoreCatalog.Default(console, CoreSlot.Cpu) : m.Cpu, ConsoleCore(console, CoreSlot.Ppu),
                        m.Apu.Length == 0 ? CoreCatalog.Default(console, CoreSlot.Apu) : m.Apu, fileName: fileName),
                };
                var r = farm.Start(entry, null, options, ns =>
                {
                    var old = session;
                    session = ns; sessionFrames = 0;
                    try { if (!ReferenceEquals(old, ns)) old?.Dispose(); } catch { }
                    return true;
                });
                farmLastMessage = r.Message + (r.Warnings.Count > 0 ? " | " + string.Join(" | ", r.Warnings) : "");
                if (r.Ok) BuildSessionDomains();
                return r;
            }
            catch (Exception ex) { farmLastMessage = "could not start the entry: " + ex.Message; return new StartResult { Ok = false, Message = farmLastMessage }; }
            finally { farmBusy = false; }
        }

        /// <summary>What GET /api/gh/status reports as the farm (the desktop's FarmInfo shape).</summary>
        public object FarmInfo()
        {
            var s = session;
            if (s == null || !farm.Attached)
                return new { active = false, console = Consoles.Key(ActiveConsole), mode = "nes", message = "the NES keeps its own saved states; console farming is for the SNES, Game Boy, Master System, Game Gear and Genesis" };
            string how, reason = "";
            if (s.SupportsState) how = "state";
            else if (farm.PoisonReason == null) how = "boot";
            else { how = "none"; reason = $"the {Consoles.DisplayName(s.Console)} has no save states and the game cannot be replayed from power-on: {farm.PoisonReason}"; }
            return new
            {
                active = true, console = Consoles.Key(s.Console), consoleName = Consoles.DisplayName(s.Console), game = s.Title, file = farm.FileName,
                sha1 = farm.Game().Sha1, positions = how, reason,
                replayRecipe = farm.PoisonReason == null, replayReason = farm.PoisonReason ?? "",
                frames = farm.Frames, recordedWrites = farm.RecordedWrites, replayCapFrames = new StartOptions().MaxReplayFrames,
                saveRamProtected = farm.SaveRamTouched, busy = farmBusy, status = "", last = farmLastMessage,
                domains = farm.Domains().Select(d => new { id = d.Id, label = d.Label, size = d.Size, kind = d.Kind.ToString().ToLowerInvariant(), writable = d.Writable, unavailable = d.Unavailable }),
            };
        }

        private sealed class LiteGhHost : IConsoleGhHost
        {
            private readonly Emulator emu;
            public LiteGhHost(Emulator emu) { this.emu = emu; }
            public ConsoleFarm? Farm => emu.session != null && emu.farm.Attached ? emu.farm : null;
            public T BetweenFrames<T>(Func<T> work) => work();   // one thread: the frame loop is not running while this runs
            public StartResult StartEntry(StockpileEntry entry, bool allowOtherGame) => emu.StartFarmEntry(entry, allowOtherGame);
        }
    }
}
