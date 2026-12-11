using Microsoft.JSInterop;
using NesEmulator.Systems;

namespace BrokenNes
{
    // Lite's app menu (docs/projects/lite-align-plan.md, L1-L2): the few actions the desktop menus have that the Lite facade had no entry point for.
    // Lite-only partial (WebLite compiles it; the desktop never sees it).
    public partial class Emulator
    {
        /// <summary>Re-reads the input settings from IndexedDB and hands them to the JS input layer, so the Controllers sheet applies without a page reload
        /// (the old Input page navigated back to /nes to get the same effect).</summary>
        public async Task ReapplyInputSettingsAsync()
        {
            inputSettings = await _inputSettingsService.LoadAsync();
            if (_selfRef == null || inputSettings == null) { StateHasChanged(); return; }
            var cfg = new
            {
                allowOppositeDpad = inputSettings.AllowOppositeDpad,
                player1 = new { device = inputSettings.Player1.Device.ToString(), keyboard = inputSettings.Player1.Keyboard, gamepad = inputSettings.Player1.Gamepad, gamepadIndex = inputSettings.Player1.GamepadIndex },
                player2 = new { device = inputSettings.Player2.Device.ToString(), keyboard = inputSettings.Player2.Keyboard, gamepad = inputSettings.Player2.Gamepad, gamepadIndex = inputSettings.Player2.GamepadIndex },
            };
            await JS.InvokeVoidAsync("nesInterop.configureInput", _selfRef, cfg);
            StateHasChanged();
        }

        /// <summary>Config > Sound > channels (NES): bit n on = APU channel n plays (pulse 1, pulse 2, triangle, noise, DMC). Applies to the running NES.</summary>
        public int NesChannelMask { get; private set; } = 0x1F;
        public void SetNesChannel(int bit, bool on)
        {
            NesChannelMask = on ? (NesChannelMask | (1 << bit)) : (NesChannelMask & ~(1 << bit));
            try { nesController.nes?.SetApuChannelEnableMask(NesChannelMask); } catch { }
            StateHasChanged();
        }

        /// <summary>Console > Sega machine: region and Genesis model, the desktop's choices; they apply from the next game load (as on desktop).</summary>
        public NesEmulator.Sega.RegionChoice SegaRegion => NesEmulator.Sega.SegaSettings.Region;
        public NesEmulator.Sega.GenesisModelChoice GenesisModel => NesEmulator.Sega.SegaSettings.GenesisModelDefault;
        public async Task SetSegaMachineAsync(NesEmulator.Sega.RegionChoice? region, NesEmulator.Sega.GenesisModelChoice? model)
        {
            if (region is { } r) NesEmulator.Sega.SegaSettings.Region = r;
            if (model is { } m) NesEmulator.Sega.SegaSettings.GenesisModelDefault = m;
            try
            {
                await JS.InvokeVoidAsync("liteMenu.prefSet", "segaRegion", NesEmulator.Sega.SegaSettings.Region.ToString());
                await JS.InvokeVoidAsync("liteMenu.prefSet", "mdModel", NesEmulator.Sega.SegaSettings.GenesisModelDefault.ToString());
            }
            catch { }
            Status.Set("Sega machine: applies from the next game load");
            StateHasChanged();
        }

        /// <summary>Reads the stored Sega machine choices once (the menu calls this when it first renders).</summary>
        public async Task LoadSegaMachinePrefsAsync()
        {
            try
            {
                var r = await JS.InvokeAsync<string?>("liteMenu.prefGet", "segaRegion");
                var m = await JS.InvokeAsync<string?>("liteMenu.prefGet", "mdModel");
                if (Enum.TryParse<NesEmulator.Sega.RegionChoice>(r, out var rc)) NesEmulator.Sega.SegaSettings.Region = rc;
                if (Enum.TryParse<NesEmulator.Sega.GenesisModelChoice>(m, out var mc)) NesEmulator.Sega.SegaSettings.GenesisModelDefault = mc;
            }
            catch { }
        }

        // ---- Console > x86 machine (docs/projects/x86-old-cpus.md; the desktop's MainForm.Consoles.cs BuildPcMachineMenu): the machine preset, its CPU clock and Turbo.
        // The list is PcMachinePreset.All, so new presets appear without menu code; Lite boots floppies / small .img disks only, so the PCI (Windows) machines are greyed with the reason.

        /// <summary>The machine preset key the next x86 game boots on (stored as pref "pcMachine").</summary>
        public string PcMachineKey { get; private set; } = NesEmulator.X86.PcMachinePreset.ClassicKey;
        /// <summary>The CPU clock picked in CPU clock (0 = the model's own); cleared when the machine changes (stored as pref "pcCpuClock").</summary>
        public long PcCpuClockHz { get; private set; }
        private long pcClockPending;   // a clock change asked for from the menu, applied by the frame loop between frames (ApplyPendingPcClock)

        /// <summary>Null when Lite can run this machine; otherwise why not (the menu greys it and says so).</summary>
        public static string? PcMachineWhyNot(NesEmulator.X86.PcMachinePreset p) =>
            p.Config.Bus == NesEmulator.X86.PcBus.Pci430TX ? "Windows machines need a big hard disk install: desktop only" : null;

        /// <summary>The running x86 session's CPU model (its live clock), or the selected preset's when no PC runs.</summary>
        public NesEmulator.X86.CpuModel? PcCpuModel =>
            session is NesEmulator.X86.PcSession pc && pc.MachineKey == PcMachineKey ? pc.CpuModelNow
            : NesEmulator.X86.PcMachinePreset.Find(PcMachineKey).Cpu is { } m && m.ClockSteps != null && PcCpuClockHz > 0 ? m.WithClockHz(PcCpuClockHz) : NesEmulator.X86.PcMachinePreset.Find(PcMachineKey).Cpu;

        public async Task SetPcMachineAsync(string key)
        {
            var p = NesEmulator.X86.PcMachinePreset.Find(key);
            if (PcMachineWhyNot(p) is { } why) { Status.Set(why); StateHasChanged(); return; }
            if (p.Key != PcMachineKey) PcCpuClockHz = 0;
            PcMachineKey = p.Key;
            await SavePcPrefsAsync();
            Status.Set($"x86 machine: {p.Label} (applies from the next x86 game load)");
            StateHasChanged();
        }

        /// <summary>Console > x86 machine > CPU clock: stored, and on a running PC of this machine applied between frames.</summary>
        public async Task SetPcCpuClockAsync(long hz)
        {
            var m = PcCpuModel;
            if (m?.ClockSteps == null || Array.IndexOf(m.ClockSteps, hz) < 0) return;
            PcCpuClockHz = hz;
            await SavePcPrefsAsync();
            if (session is NesEmulator.X86.PcSession pc && pc.MachineKey == PcMachineKey)
            {
                pcClockPending = hz;
                if (!nesController.IsRunning) ApplyPendingPcClock();   // paused: no frame is coming, so apply now (nothing is mid-frame)
            }
            else Status.Set($"CPU clock {NesEmulator.X86.CpuModel.MhzText(hz)} MHz: applies from the next x86 game load");
            StateHasChanged();
        }

        /// <summary>Turbo: the board's fast clock or its slow one (XT 4.77 / 8, AT 8 / 12).</summary>
        public Task TogglePcTurboAsync()
        {
            var m = PcCpuModel;
            if (m is not { TurboFastHz: > 0 }) return Task.CompletedTask;
            long cur = pcClockPending != 0 ? pcClockPending : m.ClockHz;
            return SetPcCpuClockAsync(cur == m.TurboFastHz ? m.TurboSlowHz : m.TurboFastHz);
        }

        /// <summary>For the TURBO key on the PC touch pad.</summary>
        [JSInvokable]
        public Task PcTurboKey() => TogglePcTurboAsync();

        /// <summary>Runs from the frame loop before a frame (Lite is single-threaded: never mid-frame).</summary>
        private void ApplyPendingPcClock()
        {
            long hz = pcClockPending; pcClockPending = 0;
            if (hz == 0 || session is not NesEmulator.X86.PcSession pc) return;
            if (pc.SetCpuClock(hz)) Status.Set($"CPU {pc.CpuModelNow?.Name} ({pc.CpuModelNow?.Ips / 1000:N0} K instr/s){(pc.Turbo ? " TURBO" : "")}");
        }

        /// <summary>A freshly booted PC gets the stored clock (as the desktop does after building the session).</summary>
        private void ApplyStoredPcClock(IConsoleSession s)
        {
            if (s is NesEmulator.X86.PcSession pc && PcCpuClockHz > 0 && pc.CpuModelNow?.ClockSteps is { } steps && Array.IndexOf(steps, PcCpuClockHz) >= 0) pc.SetCpuClock(PcCpuClockHz);
        }

        private async Task SavePcPrefsAsync()
        {
            try
            {
                await JS.InvokeVoidAsync("liteMenu.prefSet", "pcMachine", PcMachineKey);
                await JS.InvokeVoidAsync("liteMenu.prefSet", "pcCpuClock", PcCpuClockHz.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch { }
        }

        /// <summary>Reads the stored x86 machine choices once (with the Sega ones).</summary>
        public async Task LoadPcMachinePrefsAsync()
        {
            try
            {
                var k = await JS.InvokeAsync<string?>("liteMenu.prefGet", "pcMachine");
                var c = await JS.InvokeAsync<string?>("liteMenu.prefGet", "pcCpuClock");
                if (!string.IsNullOrEmpty(k) && PcMachineWhyNot(NesEmulator.X86.PcMachinePreset.Find(k)) == null) PcMachineKey = NesEmulator.X86.PcMachinePreset.Find(k).Key;
                if (long.TryParse(c, out var hz) && hz >= 0) PcCpuClockHz = hz;
            }
            catch { }
        }

        /// <summary>Emulator > Recent ROMs: load one of the ROMs the ROM Manager knows by key.</summary>
        public async Task LoadRomByKeyAsync(string key)
        {
            Controller.RomFileName = key;
            await LoadSelectedRomPublic();
            await StartAsync();
        }

        /// <summary>Config > Emulation Speed: 0.25x-4x. Above 1x the frame loop runs fast-forward (3 frames a tick) and paces those ticks down; 4x is "No limit"
        /// (as fast as the display's refresh lets, i.e. 3 frames each refresh).</summary>
        public double EmulationSpeed { get; private set; } = 1;
        [JSInvokable]
        public async Task<double> SetEmulationSpeed(double mul)
        {
            if (!double.IsFinite(mul)) mul = 1;
            mul = Math.Clamp(mul, 0.25, 4);
            if (Math.Abs(mul - 1) < 0.02) mul = 1;
            EmulationSpeed = mul;
            bool fast = mul > 1;
            nesController.FastForward = fast;
            try
            {
                await JS.InvokeVoidAsync("liteMenu.setPace", fast ? (mul >= 4 ? 4 : mul / 3.0) : mul);
                await JS.InvokeVoidAsync("liteMenu.prefSet", "speed", mul.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch { }
            StateHasChanged();
            return mul;
        }

        /// <summary>The status line, for the menu's own messages.</summary>
        public void SetStatus(string text) => Status.Set(text);

        /// <summary>Emulator > Pause/Resume.</summary>
        public Task TogglePauseAsync() => nesController.IsRunning ? PauseAsync() : StartAsync();

        /// <summary>Emulator > Capture Bug: is the last-30-s ring kept (BugCaptureEnabled), as a toggle.</summary>
        public void ToggleKeepLastBug() { SetBugCapture(!BugCaptureEnabled); StateHasChanged(); }
    }
}
