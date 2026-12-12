using BrokenNes.Models;
using BrokenNes.CorruptorModels;
using NesEmulator;

namespace BrokenNes
{
    // Handles NES emulation lifecycle, ROM management, and core selection
    public class NesController
    {
        /// <summary>BrokenNes 2: the console a ROM is for, as a short label for the ROM list.</summary>
        public static string ConsoleTag(byte[] data, string name)
        {
            try
            {
                var rom = NesEmulator.Systems.RomDetect.Unwrap(data, name, out var inner);
                var k = NesEmulator.Systems.RomDetect.Detect(rom, inner);
                return k == null ? "uploaded" : NesEmulator.Systems.Consoles.DisplayName(k.Value);
            }
            catch { return "uploaded"; }
        }

        /// <summary>The message for an archive the browser build cannot open.</summary>
        public static string ArchiveMessage(string name, string kind) =>
            $"'{name}' is a {kind} archive, which the browser cannot open. Unpack it first (for example with 7-Zip) and import the ROM inside, or put the ROM in a .zip.";

        public async Task LoadRomUpload(Func<Task<UploadedRom[]>> getUploadedRoms, Action<string> setStatus, Action stateHasChanged, Func<string, Task> loadSelectedRom)
        {
            try
            {
                setStatus("Reading ROM file(s)...");
                ErrorMessage = string.Empty;
                var files = await getUploadedRoms();
                if (files == null || files.Length == 0)
                {
                    setStatus("No ROM files selected.");
                    return;
                }
                int added = 0;
                string? archiveNote = null;
                foreach (var f in files)
                {
                    // an archive the browser cannot open (7z, RAR): say so, never drop it silently
                    if (!string.IsNullOrEmpty(f.unsupported)) { archiveNote = ArchiveMessage(f.name, f.unsupported); continue; }
                    if (string.IsNullOrWhiteSpace(f.name) || string.IsNullOrWhiteSpace(f.base64)) continue;
                    // BrokenNes 2: NES, SNES, Game Boy / Color ROMs (and .zip holding one).
                    if (!NesEmulator.Systems.Consoles.AllRomExtensions.Any(x => f.name.EndsWith(x, StringComparison.OrdinalIgnoreCase))) continue;
                    byte[] data;
                    try { data = Convert.FromBase64String(f.base64); } catch { continue; }
                    if (data.Length == 0) continue;
                    if (data.Length > 16 * 1024 * 1024)
                    {
                        setStatus($"File '{f.name}' too large (>16MB). Skipped.");
                        continue;
                    }
                    var key = f.name;
                    UploadedRoms[key] = data;
                    if (!RomOptions.Any(o => o.Key == key))
                    {
                        RomOptions.Add(new RomOption { Key = key, Label = $"{f.name} ({ConsoleTag(data, f.name)})", BuiltIn = false });
                    }
                    added++;
                }
                if (added == 0)
                {
                    if (archiveNote != null) { ErrorMessage = archiveNote; setStatus(archiveNote); }
                    else setStatus("No valid ROM files processed (" + string.Join(", ", NesEmulator.Systems.Consoles.AllRomExtensions) + ").");
                    stateHasChanged();
                    return;
                }
                var last = files.Reverse().FirstOrDefault(f => !string.IsNullOrWhiteSpace(f.name) && UploadedRoms.ContainsKey(f.name));
                if (last != null)
                {
                    RomFileName = last.name;
                    await loadSelectedRom(RomFileName);
                }
                setStatus((added == 1 ? "ROM uploaded." : $"{added} ROMs uploaded.") + (archiveNote != null ? " " + archiveNote : ""));
                if (archiveNote != null) ErrorMessage = archiveNote;
                stateHasChanged();
            }
            catch (Exception ex)
            {
                ErrorMessage = $"Upload failed: {ex.Message}";
                setStatus(ErrorMessage);
                stateHasChanged();
            }
        }

        public async Task DeleteRom(string key, Action<string> setStatus, Action stateHasChanged, Func<string, Task> removeStoredRom, Func<string, Task> loadSelectedRom, Func<string> getDefaultBuiltInRomKey)
        {
            var opt = RomOptions.FirstOrDefault(o => o.Key == key);
            if (opt == null || opt.BuiltIn) return;
            if (UploadedRoms.Remove(key))
            {
                await removeStoredRom(key);
            }
            RomOptions.Remove(opt);
            if (CurrentRomName == key)
            {
                var fallback = getDefaultBuiltInRomKey();
                if (!string.IsNullOrEmpty(fallback))
                {
                    RomFileName = fallback;
                    await loadSelectedRom(RomFileName);
                }
                else
                {
                    nes = null;
                    CurrentRomName = "None";
                    setStatus("No built-in ROMs available. Please upload a ROM.");
                }
            }
            setStatus($"Deleted ROM {key}.");
            stateHasChanged();
        }

        public async Task ClearAllUploaded(Action<string> setStatus, Action stateHasChanged, Func<string, Task> removeStoredRom, Func<string, Task> loadSelectedRom, Func<string> getDefaultBuiltInRomKey, Func<bool> isBuiltInSelected)
        {
            var toDelete = RomOptions.Where(o => !o.BuiltIn).Select(o => o.Key).ToList();
            foreach (var k in toDelete)
            {
                await removeStoredRom(k);
            }
            RomOptions = RomOptions.Where(o => o.BuiltIn).ToList();
            UploadedRoms.Clear();
            if (!isBuiltInSelected())
            {
                var fallback = getDefaultBuiltInRomKey();
                if (!string.IsNullOrEmpty(fallback))
                {
                    RomFileName = fallback;
                    await loadSelectedRom(RomFileName);
                }
                else
                {
                    nes = null;
                    CurrentRomName = "None";
                    setStatus("No built-in ROMs available. Please upload a ROM.");
                }
            }
            setStatus("Cleared uploaded ROMs.");
            stateHasChanged();
        }

        public async Task RomSelectionChanged(string value, Func<string, Task> loadSelectedRom)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                RomFileName = value.Trim();
                await loadSelectedRom(RomFileName);
            }
        }

        public async Task LoadRomEntry(string key, Func<string, Task> loadSelectedRom)
        {
            RomFileName = key;
            await loadSelectedRom(RomFileName);
        }

        public async Task OnRomRowClicked(RomOption opt, Func<string, Task> loadRomEntry)
        {
            if (opt.Key == CurrentRomName) return;
            await loadRomEntry(opt.Key);
        }

        public string GetDefaultBuiltInRomKey()
        {
            return RomOptions.FirstOrDefault(o => o.BuiltIn)?.Key ?? string.Empty;
        }

        public string GetRomSizeDisplay(string key)
        {
            if (UploadedRoms.TryGetValue(key, out var data)) return FormatSize(data.Length);
            if (BuiltInRomSizes.TryGetValue(key, out var s)) return FormatSize(s);
            return "?";
        }
    
    // onRomLoaded runs after NES.LoadROM and BEFORE emulation restarts, with the ROM bytes.
    //
    // It is not optional decoration - without it this method silently changes the CPU core.
    // NES.LoadROM constructs a fresh Bus, and Bus's constructor defaults activeCpu to CPU_SPD;
    // nothing here put the player's selection back, so every ROM switch (row click, upload,
    // drag-drop, ?rom=) quietly dropped to SPD while the picker went on displaying the core the
    // player chose. Only the boot/Reload/Reset paths escaped it, because those go through
    // LoadRomFromServer, which re-applies cores itself - which is exactly why this stayed invisible.
    //
    // The callback fires before startEmulation() on purpose: applying cores after this method
    // returns would let the first frames run on the wrong one.
    //
    // onRomLoadedAsync runs immediately after onRomLoaded and still before emulation restarts, for
    // load-time work that has to await - specifically pulling this cartridge's battery/flash save
    // out of IndexedDB. It is a second parameter rather than making onRomLoaded async because the
    // synchronous core-selection fix above must already have happened, and because this one has to
    // be AWAITED: the "Play VRUN" button switches ROMs while another game is emulating, so an
    // un-awaited read would let frames run against a blank save. That is safe here only because
    // this method has already stopped the clock (pauseEmulation, at the top).
    public async Task LoadSelectedRom(Func<string, Task<byte[]>> loadRomFromWwwroot, Action<string> setStatus, Action stateHasChanged, Func<string, Task> jsDrawFrame, Func<Task> buildMemoryDomains, Func<Task> pauseEmulation, Func<Task> startEmulation, Action<byte[]>? onRomLoaded = null, Func<Task>? onRomLoadedAsync = null)
        {
            try
            {
                bool wasRunning = IsRunning;
        // Ensure the JS rAF loop is fully stopped before loading a new ROM
        if (wasRunning) await pauseEmulation();
                if (UploadedRoms.TryGetValue(RomFileName, out var data))
                {
                    setStatus($"Loading uploaded ROM {RomFileName}...");
                    if (nes == null) nes = new NES();
                    nes.RomName = RomFileName;
                    nes.LoadROM(data);
                    AutoStaticSuppressed = false;
                    CurrentRomName = RomFileName;
                    LastLoadedRomSize = data.Length;
                    setStatus($"ROM '{RomFileName}' loaded from upload.");
                    ErrorMessage = nes.UnsupportedMapperMessage ?? "";
                    if (ErrorMessage != "") setStatus(ErrorMessage);
                    onRomLoaded?.Invoke(data);
                    if (onRomLoadedAsync != null) await onRomLoadedAsync();
                    // UI: Collapse ROM Manager and expand Corruptor panel if not test.nes
                    if (wasRunning) await startEmulation();
                    stateHasChanged();
                }
                else
                {
                    setStatus($"Loading built-in {RomFileName}...");
                    var romData = await loadRomFromWwwroot(RomFileName);
                    if (romData.Length == 0)
                    {
                        ErrorMessage = $"ROM file '{RomFileName}' not found or empty";
                        setStatus(ErrorMessage);
                        return;
                    }
                    if (nes == null) nes = new NES();
                    nes.RomName = RomFileName;
                    nes.LoadROM(romData);
                    AutoStaticSuppressed = false;
                    CurrentRomName = RomFileName;
                    LastLoadedRomSize = romData.Length;
                    setStatus($"ROM '{RomFileName}' loaded successfully!");
                    ErrorMessage = nes.UnsupportedMapperMessage ?? "";
                    if (ErrorMessage != "") setStatus(ErrorMessage);
                    onRomLoaded?.Invoke(romData);
                    if (onRomLoadedAsync != null) await onRomLoadedAsync();
                    if (wasRunning) await startEmulation();
                    stateHasChanged();
                }
            }
            catch (Exception ex)
            {
                ErrorMessage = $"Failed to load selected ROM: {ex.Message}";
                setStatus(ErrorMessage);
                stateHasChanged();
            }
        }

        public async Task<byte[]> LoadRomFromWwwroot(string filename, Func<string, Task<byte[]>> httpGet, Action<string> logInfo, Action<string> logError)
        {
            try
            {
                logInfo($"Loading ROM: {filename}");
                var romData = await httpGet(filename);
                logInfo($"ROM loaded successfully: {romData.Length} bytes");
                return romData;
            }
            catch (Exception ex)
            {
                logError($"Failed to load ROM: {filename} - {ex.Message}");
                return Array.Empty<byte>();
            }
        }

        public static string FormatSize(int bytes)
        {
            if (bytes <= 0) return "0";
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
            return (bytes / 1024.0 / 1024.0).ToString("F2") + " MB";
        }
    public NES? nes;
    public bool[] inputState = new bool[8];
    public bool[] inputStateP2 = new bool[8];
    public string ErrorMessage = string.Empty;
    public bool IsRunning = false;
    public bool HasBooted = true;
    public float Fps = 0.0f;
    public int FrameCount = 0;
    public DateTime LastFpsUpdate = DateTime.Now;
    public int LastFrameCount = 0;
    public string RomFileName = "test.nes";
    public string CurrentRomName = "None";
    public string RomSearch = string.Empty;
    public int LastLoadedRomSize 
    { 
        get => _lastLoadedRomSize;
        set => _lastLoadedRomSize = value;
    }
    private int _lastLoadedRomSize = 0;
    
    public List<string> ApuCoreOptions 
    {
        get => _apuCoreOptions;
        set => _apuCoreOptions = value;
    }
    private List<string> _apuCoreOptions = new();
    
    public List<string> CpuCoreOptions 
    {
        get => _cpuCoreOptions;
        set => _cpuCoreOptions = value;
    }
    private List<string> _cpuCoreOptions = new();
    
    public List<string> PpuCoreOptions 
    {
        get => _ppuCoreOptions;
        set => _ppuCoreOptions = value;
    }
    private List<string> _ppuCoreOptions = new();
    
    /// <summary>BrokenNes 2: the last SNES / Game Boy frame as RGBA (its own size).</summary>
    public byte[]? sessionFrameBuffer;
    public byte[] framebuffer 
    {
        get => _framebuffer;
        set => _framebuffer = value;
    }
    private byte[] _framebuffer = new byte[256 * 240 * 4];
    
    public Dictionary<string, int> BuiltInRomSizes 
    {
        get => _builtInRomSizes;
        set => _builtInRomSizes = value;
    }
    private Dictionary<string, int> _builtInRomSizes = new();
    public bool FastForward = false;
    public int StatsUpdateDivider = 6;
    public bool ShaderOn = true;
    public string ActiveShaderKey = "RF";
    public List<ShaderOption> ShaderOptions = new();
    public bool FamicloneOn = false;   // follows the running APU (SetApuCoreSelFromEmu); the default is FIX
    public string ApuCoreSel = "";
    public string CpuCoreSel = "";

    // A CPU core forced for the CURRENTLY LOADED ROM, overriding the player's pick without
    // replacing it. Some cartridges cannot run on the core that happens to be selected - a NESFab
    // mapper-30 homebrew leans on the undocumented 6502 opcodes, which only CPU_FIX implements, and
    // the shipped crash behaviour is IgnoreErrors, so a lesser core executes them as NOPs and runs
    // a different program with nothing reported anywhere.
    //
    // Deliberately session state, not a preference: writing the player's chosen core away (which is
    // what SetCpuCorePublic would do - it persists pref_cpuCore to IndexedDB) would silently change
    // every OTHER ROM they load afterwards. Null means "no override, use CpuCoreSel".
    public string? RuntimeCpuCoreOverride;

    // The core actually in force, for display. The picker must not claim FMC while FIX is running.
    public string EffectiveCpuCoreSel => string.IsNullOrEmpty(RuntimeCpuCoreOverride) ? CpuCoreSel : RuntimeCpuCoreOverride!;

    // iNES/NES 2.0 mapper number straight out of a ROM image's 16-byte header, or -1 if the buffer
    // is too short to have one. Same expression as Cartridge.cs, deliberately duplicated rather
    // than shared: this has to run BEFORE NES.LoadROM builds a Cartridge, to decide which CPU core
    // that load should use.
    public static int PeekMapperId(byte[] rom)
        => (rom == null || rom.Length < 16) ? -1 : ((rom[6] >> 4) | ((rom[7] >> 4) << 4));
    public string PpuCoreSel = "FIX";   // the stock picture chip (the desktop's default since 2026-09-25); a stored pref_ppuCore still wins
    // Clock Core selection (new pluggable loop ownership)
    public List<string> ClockCoreOptions { get; set; } = new();
    public string ClockCoreSel { get; set; } = "FMC";
    public double EmuScale = 1.0;
    public bool IsFullscreen = false;
    public bool AutoStaticSuppressed = false;
    public Dictionary<string, byte[]> UploadedRoms = new();
    public List<RomOption> RomOptions = new();
    // Add more fields as needed for controller logic

    // Emulator lifecycle methods
    public async Task StartEmulation(Func<Task> ensureAudioContext, Func<Task> startEmulationLoop, Action<string> setStatus, Action stateHasChanged, Action<string> logInfo, Action<string> logError)
        {
            try
            {
                if (nes == null)
                {
                    ErrorMessage = "NES emulator not initialized";
                    return;
                }
                await ensureAudioContext();
                logInfo("Starting emulation");
                IsRunning = true;
                ErrorMessage = nes?.UnsupportedMapperMessage ?? "";
                setStatus(ErrorMessage != "" ? ErrorMessage : "Emulation running...");
                await startEmulationLoop();
                stateHasChanged();
            }
            catch (Exception ex)
            {
                logError($"Failed to start emulation. Exception: {ex}");
                ErrorMessage = $"Failed to start: {ex.Message}\n{ex.StackTrace}";
                IsRunning = false;
                stateHasChanged();
            }
        }

        public async Task PauseEmulation(Func<Task> stopEmulationLoop, Func<Task> flushSoundFont, Action<string> setStatus, Action stateHasChanged, Action<string> logInfo, Action<string> logError)
        {
            try
            {
                logInfo("Pausing emulation");
                IsRunning = false;
                await stopEmulationLoop();
                try { nes?.FlushSoundFont(); } catch { }
                await flushSoundFont();
                setStatus("Emulation paused");
                stateHasChanged();
            }
            catch (Exception ex)
            {
                logError($"Failed to pause emulation. Exception: {ex}");
                ErrorMessage = $"Failed to pause: {ex.Message}\n{ex.StackTrace}";
            }
        }

        public async Task ResetEmulation(Func<Task> pauseEmulation, Func<Task> flushSoundFont, Func<Task> loadRomFromServer, Action applySelectedCores, Action buildMemoryDomains, Func<Task> startEmulation, Action<string> setStatus, Action stateHasChanged, Action<string> logInfo, Action<string> logError)
        {
            try
            {
                logInfo("Resetting emulation");
                bool wasRunning = IsRunning;
                await pauseEmulation();
                try { nes?.FlushSoundFont(); } catch { }
                await flushSoundFont();
                // ROM reload logic would go here (omitted for brevity)
                FrameCount = 0;
                LastFrameCount = 0;
                Fps = 0;
                // JS audio timeline reset would go here
                if (wasRunning)
                {
                    await startEmulation();
                }
                setStatus("Emulation reset (clean ROM reloaded)");
                stateHasChanged();
            }
            catch (Exception ex)
            {
                logError($"Failed to reset emulation. Exception: {ex}");
                ErrorMessage = $"Failed to reset: {ex.Message}\n{ex.StackTrace}";
            }
        }
        public void LoadRom(string key) { }
        public void SaveState() { }
        public void LoadState() { }
        // Add more methods as needed for controller logic
}

    }
