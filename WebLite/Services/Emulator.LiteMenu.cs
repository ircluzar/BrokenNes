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
