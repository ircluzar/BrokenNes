using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Services;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using BrokenNes.Models;
using BrokenNes.CorruptorModels;
using NesEmulator;
using NesEmulator.RetroAchievements;

namespace BrokenNes
{
    /// <summary>
    /// Standalone class intended to host logic migrated from Nes.razor @code block.
    /// This is a scaffold; large methods & fields should be pasted/re-homed here.
    /// </summary>
    public partial class Emulator : IDisposable
    {
        // Compact payload returned to JS once per frame to reduce interop crossings
        public sealed class FramePayload
        {
            [JsonPropertyName("fb"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public byte[]? Framebuffer { get; set; }
            [JsonPropertyName("audio"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float[]? Audio { get; set; }
            // BrokenNes 2 console sessions: the same samples as raw little-endian float bytes (the interop's byte-array path, far cheaper than a JSON array of floats); the page turns them into a Float32Array.
            [JsonPropertyName("pcm"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public byte[]? AudioBytes { get; set; }
            [JsonPropertyName("sr")] public int SampleRate { get; set; }
            // BrokenNes 2: the picture's size and display width (SNES / Game Boy sessions); omitted for the NES (256x240).
            [JsonPropertyName("w"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Width { get; set; }
            [JsonPropertyName("h"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Height { get; set; }
            [JsonPropertyName("aw"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? DisplayWidth { get; set; }
        }
        // --- Injected dependencies (mirrors Nes.razor @inject list) ---
    private readonly ILogger Logger;
        private readonly IJSRuntime JS;
        private readonly HttpClient Http;
    private readonly StatusService Status;
    private readonly BrokenNes.Services.InputSettingsService _inputSettingsService;
    private readonly NesEmulator.Shaders.IShaderProvider ShaderProvider;
    private readonly BrokenNes.Services.GameSaveService _gameSaveService;
    private readonly BrokenNes.Services.BatterySaveService _batterySaveService;
        private readonly NavigationManager Nav;

        // --- Controller instances (migrated) ---
        private NesController nesController = new();
        private Corruptor corruptor = new();
        private int autoCorruptFrameCounter = 0;
        private const int AutoCorruptFrameInterval = 8;

        // Constructor
    public Emulator(ILogger logger,
                        IJSRuntime js,
                        HttpClient http,
                        StatusService status,
                        NesEmulator.Shaders.IShaderProvider shaderProvider,
                        NavigationManager nav,
                        BrokenNes.Services.InputSettingsService inputSettingsService,
                        BrokenNes.Services.GameSaveService gameSaveService,
                        BrokenNes.Services.BatterySaveService batterySaveService)
        {
            Logger = logger;
            JS = js;
            Http = http;
            Status = status;
            ShaderProvider = shaderProvider;
            Nav = nav;
            // The Sega consoles are hidden until their cores exist; ?sega=1 shows them (each runs a labelled placeholder) so the plumbing can be exercised.
            if (nav.Uri.Contains("sega=1", StringComparison.OrdinalIgnoreCase)) NesEmulator.Systems.Consoles.SegaPreview = true;
            _inputSettingsService = inputSettingsService;
            _gameSaveService = gameSaveService;
            _batterySaveService = batterySaveService;
            _clockHost = new ClockHostFacade(this);
        }

        // Public surface to expose internal state if needed by UI after refactor
        public NesController Controller => nesController;
        public Corruptor Corruptor => corruptor;
        public Emulator UI => this;

        // Consumer (Razor page) can assign to receive change notifications
        public Action? OnStateChanged { get; set; }
        private void StateHasChanged() => OnStateChanged?.Invoke();

        // Achievements integration (optional)
        private AchievementsEngine? _achEngine;
        private readonly Dictionary<string, string> _achTitles = new(StringComparer.OrdinalIgnoreCase);
    // Random source for UX effects
    private static readonly Random s_rng = new();
    // Achievement unlock flow state
    private bool _achFlowActive = false;
    private bool _achModalOpen = false;
    private string _achModalTitle = string.Empty;
    private string _achModalId = string.Empty;
    public bool AchievementModalOpen => _achModalOpen;
    public string AchievementModalTitle => _achModalTitle;
    public string AchievementModalId => _achModalId;
        public void ConfigureAchievements(AchievementsEngine engine, IDictionary<string, string> titles)
        {
            _achEngine = engine;
            _achTitles.Clear();
            foreach (var kv in titles) _achTitles[kv.Key] = kv.Value ?? kv.Key;
        }

        // ================= Migrated Fields from Nes.razor =================
        private const int SaveChunkCharSize = 900_000; // chunk size for save state persistence
    private NesEmulator.NES? nes { get => nesController.nes; set => nesController.nes = value; }
    private bool[] inputState => nesController.inputState;
    private bool[] inputStateP2 => nesController.inputStateP2;
    private BrokenNes.Models.InputSettings? inputSettings;
    public BrokenNes.Models.InputSettings? InputSettingsPublic => inputSettings;
    // mobileFsView, touchControllerInitialized moved to UI.cs partial
        private const string SaveKey = "nes_state_slot0";
        private bool stateBusy = false;
        private string debugDump = string.Empty;
    private BrokenNes.Models.GameSave? _gameSave; // Loaded game save for DeckBuilder and feature gates
    // BrokenNes 2: savestates and the tools are unlocked from the start; the save's BrokenNes 1 flags no longer gate them.
    public bool SavestatesUnlocked => true;
    public bool RtcUnlocked => true;
    public bool GhUnlocked => true;
    public bool ImagineUnlocked => true;
    public bool DebugUnlocked => _gameSave?.DebugUnlocked == true;
    // Benchmark subsystem is moved to Benchmark.cs partial (fields retained there)
    private bool eventSchedulerOn = false; // still accessed by UI toggles
        private bool soundFontMode = false;
        private bool sampleFont = true; private bool soundFontLayering = false; private bool sfDevLogging = false; private bool sfOverlay = false; private string activeSfCore = string.Empty; private string activeSfCoreDisplay => string.IsNullOrEmpty(activeSfCore) ? (soundFontMode ? "(compat)" : "None") : activeSfCore;
    private DotNetObjectReference<Emulator>? _selfRef;
        // Clock core integration
        private NesEmulator.IClock? _activeClock;
        private CancellationTokenSource? _clockCts;
        private sealed class ClockHostFacade : NesEmulator.IClockHost
        {
            private readonly Emulator _emu;
            public ClockHostFacade(Emulator emu) { _emu = emu; }
            public bool IsRunning => _emu.nesController.IsRunning;
            public async ValueTask RequestStartJsLoopAsync()
            {
                _emu._selfRef ??= DotNetObjectReference.Create(_emu);
                try { await _emu.JS.InvokeVoidAsync("nesInterop.startEmulationLoop", _emu._selfRef!); } catch {}
            }
            public async ValueTask RequestStopJsLoopAsync()
            { try { await _emu.JS.InvokeVoidAsync("nesInterop.stopEmulationLoop"); } catch {} }
            public void RunFrame() { _emu.RunFrameAndBuildPayload(); }
            public BrokenNes.Emulator.FramePayload RunFrameAndBuildPayload() => _emu.RunFrameAndBuildPayload();
            public async ValueTask PresentAsync(BrokenNes.Emulator.FramePayload payload)
            {
                try { await _emu.JS.InvokeVoidAsync("nesInterop.presentFrame", "nes-canvas", payload.Framebuffer, payload.Audio, payload.SampleRate); }
                catch { }
            }
        }
        private readonly ClockHostFacade _clockHost;
    // mobileFsViewPending handled in UI partial

            private string GetCurrentSaveKey() => GetSaveKeyForRom(GetCurrentSaveSlotRomKey());

            private IEnumerable<string> GetSaveKeyCandidates(string? romKey = null)
            {
                var currentKey = GetSaveKeyForRom(romKey ?? GetCurrentSaveSlotRomKey());
                yield return currentKey;
                if (!string.Equals(currentKey, SaveKey, StringComparison.Ordinal))
                {
                    yield return SaveKey;
                }
            }

            private string? GetCurrentSaveSlotRomKey()
            {
                try
                {
                    return nesController.RomFileName
                        ?? nesController.CurrentRomName
                        ?? nes?.RomName;
                }
                catch
                {
                    return null;
                }
            }

            private string GetSaveKeyForRom(string? romKey)
            {
                var normalized = NormalizeSaveSlotKey(romKey);
                return string.IsNullOrWhiteSpace(normalized)
                    ? SaveKey
                    : $"{SaveKey}:{normalized}";
            }

            private static string NormalizeSaveSlotKey(string? romKey)
            {
                if (string.IsNullOrWhiteSpace(romKey))
                {
                    return string.Empty;
                }

                var trimmed = romKey.Trim().ToLowerInvariant();
                var fileName = Path.GetFileName(trimmed);
                var prefixBuilder = new StringBuilder(fileName.Length);
                foreach (var ch in fileName)
                {
                    prefixBuilder.Append(char.IsLetterOrDigit(ch) ? ch : '_');
                }

                var prefix = prefixBuilder.ToString().Trim('_');
                if (prefix.Length > 48)
                {
                    prefix = prefix[..48];
                }

                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed))).ToLowerInvariant();
                return string.IsNullOrWhiteSpace(prefix)
                    ? hash
                    : $"{prefix}:{hash[..16]}";
            }
        private IEnumerable<RomOption> FilteredRomOptions => string.IsNullOrWhiteSpace(nesController.RomSearch)
            ? nesController.RomOptions.OrderBy(o=>o.BuiltIn ? 0 : 1).ThenBy(o=>o.Label)
            : nesController.RomOptions.Where(o=>o.Label.Contains(nesController.RomSearch, StringComparison.OrdinalIgnoreCase) || o.Key.Contains(nesController.RomSearch, StringComparison.OrdinalIgnoreCase))
                .OrderBy(o=>o.BuiltIn ? 0 : 1).ThenBy(o=>o.Label);
        private bool IsBuiltInSelected => nesController.RomOptions.FirstOrDefault(o => o.Key == nesController.RomFileName)?.BuiltIn ?? true;

        // Hover / comparison state
    // Benchmark hover/tooltips moved to Benchmark.cs

        // ================== Migrated Methods (adapted) ==================
        // NOTE: Some methods referencing Blazor component life-cycle have been converted.

        public void Initialize()
        {
            // Content from OnInitialized
            // No test.nes any more: with no cartridge Lite is idle (nes == null, no session) and shows the
            // desktop's null provider (IdleFrame), like the desktop's idle screen. Deleting the playing ROM goes idle too.
            nesController.RomOptions = new()
            {
                // Bundled homebrew, shipped with the emulator by its author: the current MMC3 build of VRUN
                // (Homebrew/library.json lists it with the other consoles' games, the Homebrew Library panel).
                new RomOption{ Key="vrun.nes", Label="VRUN: Corrupt the World", BuiltIn=true},
            };
            // Provide hooks for corruptor -> imagine bridge
            try { corruptor.EmulatorHooks = new CorruptorImagineHooks(this); } catch {}
            try { Nav.LocationChanged += OnLocationChanged; } catch {}
            // BrokenNes 2: the NES menus in catalog order - the NES family first (FIX leading), then the SNES and
            // Game Boy parts that can stand in on a NES.
            nesController.CpuCoreOptions = NesEmulator.Systems.CoreCatalog.Options(NesEmulator.Systems.ConsoleKind.Nes, NesEmulator.Systems.CoreSlot.Cpu).Select(o => o.Id).ToList();
            if (string.IsNullOrEmpty(nesController.CpuCoreSel) || !nesController.CpuCoreOptions.Contains(nesController.CpuCoreSel))
            {
                if (nesController.CpuCoreOptions.Contains("FIX")) nesController.CpuCoreSel = "FIX";
                else if (nesController.CpuCoreOptions.Contains("FMC")) nesController.CpuCoreSel = "FMC";
                else if (nesController.CpuCoreOptions.Count>0) nesController.CpuCoreSel = nesController.CpuCoreOptions[0];
            }
            nesController.PpuCoreOptions = NesEmulator.Systems.CoreCatalog.Options(NesEmulator.Systems.ConsoleKind.Nes, NesEmulator.Systems.CoreSlot.Ppu).Select(o => o.Id).ToList();
            if (!nesController.PpuCoreOptions.Contains(nesController.PpuCoreSel) && nesController.PpuCoreOptions.Count>0)
            {
                // the stock FIX chips first (the desktop's default cores since 2026-09-25), then the old order
                if (nesController.PpuCoreOptions.Contains("FIX")) nesController.PpuCoreSel = "FIX"; else if (nesController.PpuCoreOptions.Contains("FMC")) nesController.PpuCoreSel = "FMC"; else if (nesController.PpuCoreOptions.Contains("NGTV")) nesController.PpuCoreSel = "NGTV"; else if (nesController.PpuCoreOptions.Contains("CUBE")) nesController.PpuCoreSel = "CUBE"; else nesController.PpuCoreSel = nesController.PpuCoreOptions[0];
            }
            nesController.ApuCoreOptions = NesEmulator.Systems.CoreCatalog.Options(NesEmulator.Systems.ConsoleKind.Nes, NesEmulator.Systems.CoreSlot.Apu).Select(o => o.Id).ToList();
            if (string.IsNullOrEmpty(nesController.ApuCoreSel) || !nesController.ApuCoreOptions.Contains(nesController.ApuCoreSel))
            {
                if (nesController.ApuCoreOptions.Contains("FIX")) nesController.ApuCoreSel = "FIX";
                else if (nesController.ApuCoreOptions.Contains("FMC")) nesController.ApuCoreSel = "FMC";
                else if (nesController.ApuCoreOptions.Count>0) nesController.ApuCoreSel = nesController.ApuCoreOptions[0];
            }
            _ = Task.Run(async () => { try { var val = await JS.InvokeAsync<string>("nesInterop.idbGetItem", "pref_eventScheduler"); if (!string.IsNullOrEmpty(val)) { bool on = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase); await InvokeAsync(()=>{ eventSchedulerOn = on; if (nes!=null) nes.EnableEventScheduler = on; StateHasChanged(); }); } } catch { } });
            // Initialize Clock Core registry and options
            try { NesEmulator.ClockRegistry.Initialize(); } catch {}
            try { nesController.ClockCoreOptions = NesEmulator.ClockRegistry.Ids.ToList(); } catch { nesController.ClockCoreOptions = new List<string>{"FMC"}; }
            if (string.IsNullOrWhiteSpace(nesController.ClockCoreSel) || !nesController.ClockCoreOptions.Contains(nesController.ClockCoreSel))
            {
                nesController.ClockCoreSel = nesController.ClockCoreOptions.Contains("FMC") ? "FMC" : (nesController.ClockCoreOptions.FirstOrDefault() ?? "FMC");
            }
        }

        private sealed class CorruptorImagineHooks : BrokenNes.CorruptorModels.ICorruptorEmulatorHooks
        {
            private readonly Emulator _emu;
            public CorruptorImagineHooks(Emulator emu) { _emu = emu; }
            public async void ImagineFromPc(ushort pc, int bytesToGenerate)
            {
                try
                {
                    if (!_emu.ImagineModelLoaded) { _emu.Status.Set("Imagine: model not loaded"); return; }
                    if (pc < 0x8000 || pc > 0xFFFF) { _emu.Status.Set("Imagine: PC not in PRG ROM"); return; }
                    int L = Math.Clamp(bytesToGenerate, 1, 32);
                    var tokens = _emu.BuildTokens128AroundPc(pc, L, out int hs, out int he);
                    var bytes = await _emu.ImaginePredictSpanAsync(tokens, hs, he, _emu.ImagineTemperature, _emu.ImagineTopK);
                    await _emu.ApplyImaginePatchAsync(pc, bytes);
                }
                catch (Exception ex) { _emu.Status.Set($"Imagine error: {ex.Message}"); }
            }
        }

        // Helper to dispatch back on sync context (simulate ComponentBase.InvokeAsync)
        private Task InvokeAsync(Action work)
        {
            try { work(); } catch {} return Task.CompletedTask;
        }

        public async Task OnAfterRenderAsync(bool firstRender)
        {
            if (firstRender)
            {
                try
                {
                    Logger.LogInformation("NES Emulator initializing...");
                    Status.Set("Loading default ROM...");
                    _selfRef = DotNetObjectReference.Create(this);
                    try { await JS.InvokeVoidAsync("nesInterop.registerDebugBridge", _selfRef); } catch {}   // BrokenDev D8: window.brokenNesDebug (read only)
                    try {
                        var pShader = await JS.InvokeAsync<string>("nesInterop.idbGetItem", "pref_shader"); if(!string.IsNullOrWhiteSpace(pShader)) nesController.ActiveShaderKey = pShader;
                        var pCpu = await JS.InvokeAsync<string>("nesInterop.idbGetItem", "pref_cpuCore"); if(!string.IsNullOrWhiteSpace(pCpu)) nesController.CpuCoreSel = pCpu;
                        var pPpu = await JS.InvokeAsync<string>("nesInterop.idbGetItem", "pref_ppuCore");
                        if(!string.IsNullOrWhiteSpace(pPpu))
                        {
                            // a retired picture chip (DMGX, the old DMGXI / DMGSI) is its successor, stored back - never reset to the default
                            bool moved = false, invertSprites = false;
                            nesController.PpuCoreSel = NesEmulator.Systems.CoreIdMigration.Migrate(NesEmulator.Systems.ConsoleKind.Nes, NesEmulator.Systems.CoreSlot.Ppu, pPpu, ref moved, ref invertSprites)!;
                            if (moved) await JS.InvokeVoidAsync("nesInterop.idbSetItem", "pref_ppuCore", nesController.PpuCoreSel);
                            if (invertSprites) { NesEmulator.Mix.GbLook.InvertSprites = true; await JS.InvokeVoidAsync("nesInterop.idbSetItem", "pref_gbinvobj", "1"); }
                        }
                        var pApu = await JS.InvokeAsync<string>("nesInterop.idbGetItem", "pref_apuCore"); if(!string.IsNullOrWhiteSpace(pApu)) nesController.ApuCoreSel = pApu;
                        var pClk = await JS.InvokeAsync<string>("nesInterop.idbGetItem", "pref_clockCore"); if(!string.IsNullOrWhiteSpace(pClk) && nesController.ClockCoreOptions.Contains(pClk)) nesController.ClockCoreSel = pClk;
                        // Absent key means "never set", which must keep the ON default - so only a
                        // stored value overrides it.
                        var pNtsc = await JS.InvokeAsync<string>("nesInterop.idbGetItem", "pref_ntscAccurate"); if(!string.IsNullOrWhiteSpace(pNtsc)) ntscAccurateOn = pNtsc == "1" || pNtsc.Equals("true", StringComparison.OrdinalIgnoreCase);
                        await LoadBenchHistory();
                    } catch {}
                    // Load DeckBuilder save and filter core options to owned items
                    // BrokenNes 2: the emulator comes first - every core and shader is available (the BrokenNes 1 Deck
                    // Builder ownership filter only applies with LegacyUnlockLocks on).
                    try { _gameSave = await _gameSaveService.LoadAsync(); if (LegacyUnlockLocks) FilterCoreOptionsBySave(_gameSave); } catch {}
                    await RefreshShaderOptions();
                    try { if (_gameSave != null && LegacyUnlockLocks) FilterShaderOptionsBySave(_gameSave); } catch {}
                    try { await JS.InvokeVoidAsync("nesInterop.migrateLocalStorageRoms"); } catch {}
                    var stored = await JS.InvokeAsync<UploadedRom[]>("nesInterop.getStoredRoms");
                    if (stored != null)
                    {
                        int restored = 0;
                        foreach (var r in stored)
                        {
                            if (string.IsNullOrWhiteSpace(r.name) || string.IsNullOrWhiteSpace(r.base64)) continue;
                            try
                            {
                                var data = Convert.FromBase64String(r.base64);
                                if (data.Length == 0) continue;
                                nesController.UploadedRoms[r.name] = data;
                                if (!nesController.RomOptions.Any(o => o.Key == r.name))
                                {
                                    nesController.RomOptions.Add(new RomOption { Key = r.name, Label = $"{r.name} ({NesController.ConsoleTag(data, r.name)})", BuiltIn = false });
                                    restored++;
                                }
                            }
                            catch { }
                        }
                        if (restored > 0) Status.Set($"Restored {restored} uploaded ROM(s).");
                    }
                    if (_selfRef != null) await JS.InvokeVoidAsync("nesInterop.initRomDragDrop", "rom-table", _selfRef);
                    if (string.IsNullOrEmpty(nesController.RomFileName)) EnterIdle(); else await LoadRomFromServer();
                    ApplySelectedCores();
                    if (_selfRef != null) await JS.InvokeVoidAsync("nesInterop.setMainRef", _selfRef);
                    if (_selfRef != null) await JS.InvokeVoidAsync("nesInterop.registerInput", _selfRef);
                    // Load saved input settings and configure JS input handlers for P1/P2
                    try
                    {
                        inputSettings = await _inputSettingsService.LoadAsync();
                        if (_selfRef != null && inputSettings != null)
                        {
                            var cfg = new
                            {
                                allowOppositeDpad = inputSettings.AllowOppositeDpad,
                                player1 = new
                                {
                                    device = inputSettings.Player1.Device.ToString(),
                                    keyboard = inputSettings.Player1.Keyboard,
                                    gamepad = inputSettings.Player1.Gamepad,
                                    gamepadIndex = inputSettings.Player1.GamepadIndex
                                },
                                player2 = new
                                {
                                    device = inputSettings.Player2.Device.ToString(),
                                    keyboard = inputSettings.Player2.Keyboard,
                                    gamepad = inputSettings.Player2.Gamepad,
                                    gamepadIndex = inputSettings.Player2.GamepadIndex
                                }
                            };
                            await JS.InvokeVoidAsync("nesInterop.configureInput", _selfRef, cfg);
                        }
                    }
                    catch (Exception ex) { Logger.LogWarning(ex, "Failed to configure input settings"); }
                    BuildMemoryDomains();
                    await RegisterShadersFromCSharp();
                    await RefreshShaderOptions();
                    try { if (_gameSave != null) FilterShaderOptionsBySave(_gameSave); } catch {}
                    await SetShader(nesController.ActiveShaderKey);
                    Logger.LogInformation("NES Emulator initialized successfully");
                    try { await JS.InvokeVoidAsync("nesInterop.ensureLayoutStyles"); } catch {}
                    try { await JS.InvokeVoidAsync("nesInterop.ensureAudioContext"); } catch {}
                    if (!nesController.IsRunning) { try { await StartEmulation(); } catch { } }   // a game, or the idle screen (nes == null)
                    // Register visibility events for CLR throttling and general lifecycle
                    if (_selfRef != null) { try { await JS.InvokeVoidAsync("nesInterop.registerVisibility", _selfRef); } catch { } }
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, $"Failed to initialize NES emulator. Exception: {ex}");
                    nesController.ErrorMessage = $"Initialization failed: {ex.Message}\n{ex.StackTrace}";
                    Status.Set("Failed to load default ROM. Please upload a ROM file above.");
                }
            }
            if (nesController.IsFullscreen && MobileFullscreenView == "controller")
            {
                // Idempotent init each render while in controller view; JS guards per-element via _nesBound
                try { await JS.InvokeVoidAsync("nesInterop.initTouchController", "touch-controller"); } catch { }
            }
        }

    // LoadBenchHistory now in Benchmark partial

        // ================== (Representative subset of migrated methods) ==================
        // Due to size constraints, not every single method from Nes.razor is duplicated here.
        // Continue migration as needed following the established pattern.

        private async Task RegisterShadersFromCSharp()
        {
            try
            {
                foreach (var s in ShaderProvider.All)
                {
                    await JS.InvokeVoidAsync("nesInterop.registerShader", s.Id, s.DisplayName, s.FragmentSource, (object?)null);
                }
            }
            catch (Exception ex) { Logger.LogWarning(ex, "Failed to register shaders from C#"); }
        }

        private async Task RefreshShaderOptions()
        {
            try
            {
                var opts = await JS.InvokeAsync<object>("nesInterop.getShaderOptions");
                var json = System.Text.Json.JsonSerializer.Serialize(opts);
                var parsed = System.Text.Json.JsonDocument.Parse(json).RootElement;
                nesController.ShaderOptions.Clear();
                foreach (var el in parsed.EnumerateArray())
                {
                    string key = ""; string label = "";
                    if(el.TryGetProperty("key", out var keyProp)) key = keyProp.GetString() ?? "";
                    if(el.TryGetProperty("Key", out var keyProp2) && string.IsNullOrEmpty(key)) key = keyProp2.GetString() ?? "";
                    if(el.TryGetProperty("label", out var labProp)) label = labProp.GetString() ?? "";
                    if(el.TryGetProperty("Label", out var labProp2) && string.IsNullOrEmpty(label)) label = labProp2.GetString() ?? "";
                    if(string.IsNullOrEmpty(label)) label = key;
                    if(!string.IsNullOrEmpty(key)) nesController.ShaderOptions.Add(new ShaderOption(key,label));
                }
                if(!nesController.ShaderOptions.Any(o=>o.Key==nesController.ActiveShaderKey) && nesController.ShaderOptions.Count>0) nesController.ActiveShaderKey = nesController.ShaderOptions[0].Key;
            }
            catch (Exception ex) { Logger.LogWarning(ex, "Failed to refresh shader options"); }
        }

        // Restrict shader options to owned shader ids from save; ensure sensible fallback
        private void FilterShaderOptionsBySave(BrokenNes.Models.GameSave save)
        {
            try
            {
                var owned = new HashSet<string>(save.OwnedShaderIds ?? new(), StringComparer.OrdinalIgnoreCase);
                if (owned.Count == 0) return;
                nesController.ShaderOptions = nesController.ShaderOptions.Where(s => owned.Contains(s.Key)).ToList();
                // Default to PX if available; else first owned
                if (!nesController.ShaderOptions.Any(o => o.Key == nesController.ActiveShaderKey))
                {
                    nesController.ActiveShaderKey = nesController.ShaderOptions.Any(o => o.Key == "PX") ? "PX" : (nesController.ShaderOptions.FirstOrDefault()?.Key ?? "PX");
                }
            }
            catch { }
        }

        private async Task SetShader(string key)
        {
            try
            {
                var displayName = await JS.InvokeAsync<string>("nesInterop.setShader", key);
                if(!string.IsNullOrEmpty(displayName))
                {
                    nesController.ActiveShaderKey = key;
                    nesController.ShaderOn = key != "PX";
                    Status.Set($"Shader: {displayName}");
                }
            }
            catch (Exception ex) { Logger.LogError(ex, $"SetShader error for {key}"); }
        }

        [JSInvokable]
        public Task<FramePayload> FrameTick()
        {
            if (!nesController.IsRunning)
            {
                return Task.FromResult(new FramePayload { Framebuffer = null, Audio = null, SampleRate = 0 });
            }
            if (session is { } s) return Task.FromResult(RunSessionFrame(s));   // BrokenNes 2: SNES / Game Boy
            if (nes == null) return Task.FromResult(IdleFrame());                 // no cartridge: the null provider
            var payload = RunFrameAndBuildPayload();
            return Task.FromResult(payload);
        }

        private FramePayload RunFrameAndBuildPayload()
        {
            if (nes == null || !nesController.IsRunning)
                return new FramePayload { Framebuffer = null, Audio = null, SampleRate = 0 };
            try
            {
                nes.EnableStatic(false);
                nes.SetInputs(inputState, inputStateP2);
                // one frame (three when fast-forwarding: RunFrames(3) is three RunFrame calls), each told to the bug capture first (D6; it returns at once when off)
                int runs = nesController.FastForward ? 3 : 1;
                for (int r = 0; r < runs; r++) { BugBeforeNesFrame(); nes.RunFrame(); }
                if (corruptor.AutoCorrupt)
                {
                    autoCorruptFrameCounter++;
                    if (autoCorruptFrameCounter >= AutoCorruptFrameInterval)
                    {
                        autoCorruptFrameCounter = 0;
                        _ = Blast();
                    }
                }
                else
                {
                    autoCorruptFrameCounter = 0;
                }
                MaybeAutoSaveBattery();
                // Evaluate achievements after the frame
                try
                {
                    if (_achEngine != null)
                    {
                        var unlocked = _achEngine.EvaluateFrame();
                        if (unlocked != null && unlocked.Count > 0)
                        {
                            // Trigger flow for the first unlocked id only (guard against duplicates/same-frame multiples)
                            var id = unlocked[0];
                            string title = _achTitles.TryGetValue(id, out var t) ? t : id;
                            if (!_achFlowActive)
                            {
                                _ = TriggerAchievementUnlockFlowAsync(id, title);
                            }
                        }
                    }
                }
                catch { }
                nesController.FrameCount++;
                int queued = nes.GetQueuedAudioSamples();
                float[] audioBuffer = nes.GetAudioBuffer();
                BugAudio(audioBuffer, audioBuffer.Length);
                bool queuedAudio = audioBuffer.Length > 0; int sampleRate = queuedAudio ? nes.GetAudioSampleRate() : 0;
                nesController.framebuffer = nes.GetFrameBuffer();
                if (nesController.FrameCount % nesController.StatsUpdateDivider == 0)
                {
                    var now = DateTime.Now;
                    if ((now - nesController.LastFpsUpdate).TotalSeconds >= 0.5)
                    {
                        nesController.Fps = (nesController.FrameCount - nesController.LastFrameCount) / (float)(now - nesController.LastFpsUpdate).TotalSeconds;
                        nesController.LastFrameCount = nesController.FrameCount;
                        nesController.LastFpsUpdate = now;
                    }
                    StateHasChanged();
                }
                // a NES picture chip that draws wider than the NES (the WideMess widescreen chip, PPU_WMSS, WideMess milestone 7b): its whole picture at its own size, square pixels, as the desktop shows it
                if (nes.WidePicture is { HasWidePicture: true } wide && WideNesFrame(wide) is { } wfb)
                    return new FramePayload { Framebuffer = wfb, Audio = queuedAudio ? audioBuffer : null, SampleRate = sampleRate, Width = wide.WideWidth, Height = wide.WideHeight, DisplayWidth = wide.WideWidth };
                return new FramePayload
                {
                    Framebuffer = nesController.framebuffer,
                    Audio = queuedAudio ? audioBuffer : null,
                    SampleRate = sampleRate
                };
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Error in RunFrame. Exception: {ex}");
                nesController.ErrorMessage = $"Runtime error: {ex.Message}\n{ex.StackTrace}";
                _ = PauseEmulation();
                StateHasChanged();
                return new FramePayload { Framebuffer = null, Audio = null, SampleRate = 0 };
            }
        }

        private byte[]? wideNesBuffer;

        /// <summary>The wide NES picture (0xFFRRGGBB) as the page's RGBA bytes, in a buffer kept between frames (made again only when the size changes); null when the chip's picture is not complete.</summary>
        private byte[]? WideNesFrame(NesEmulator.IWidePictureSource wide)
        {
            int w = wide.WideWidth, h = wide.WideHeight;
            var src = wide.WidePicture;
            if (w <= 0 || h <= 0 || src == null || src.Length < w * h) return null;
            if (wideNesBuffer == null || wideNesBuffer.Length != w * h * 4) wideNesBuffer = new byte[w * h * 4];
            var dst = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(wideNesBuffer.AsSpan());
            for (int i = 0; i < w * h; i++) { uint c = src[i]; dst[i] = 0xFF000000u | ((c & 0xFFu) << 16) | (c & 0x0000FF00u) | ((c >> 16) & 0xFFu); }
            return wideNesBuffer;
        }

        private async Task TriggerAchievementUnlockFlowAsync(string id, string title)
        {
            _achFlowActive = true;
            try
            {
                // Hard stop new frames immediately to avoid races before any awaits
                try { nesController.IsRunning = false; _activeClock?.Stop(); } catch { }
                // 1) Pause emulation immediately
                try { await PauseEmulation(); } catch { }
                // 2) Manually advance exactly one frame while paused to settle state
                try { await StepOneFrameForAchievementsAsync(); } catch { }
                // 3) Save state to the default slot (this also persists the paired achievements snapshot)
                try { await SaveStateAsync(); } catch { }
                // 2.5) Play a random victory song
                try
                {
                    try { await JS.InvokeVoidAsync("nesInterop.ensureAudioContext"); } catch { }
                    int pick = 1 + s_rng.Next(0, 5); // 1..5
                    string src = $"music/VictorySong{pick}.mp3";
                    var srcJson = System.Text.Json.JsonSerializer.Serialize(src);
                    await JS.InvokeVoidAsync("eval",
                        "(function(){ try{ if(window.music){ if(typeof window.music.stop==='function') window.music.stop(); if(typeof window.music.play==='function') window.music.play(" + srcJson + ", { fadeInMs: 600 }); } }catch(e){} })();");
                }
                catch { }
                // 4) Register achievement in game save (by unique ID) and mark level cleared
                bool hadClearedBefore = false;
                try
                {
                    var save = await _gameSaveService.LoadAsync();
                    save.Achievements ??= new();
                    hadClearedBefore = save.LevelCleared;
                    if (!save.Achievements.Contains(id, StringComparer.OrdinalIgnoreCase))
                    {
                        save.Achievements.Add(id);
                        // Mark the current level as cleared upon getting any achievement at this level
                        save.LevelCleared = true;
                        await _gameSaveService.SaveAsync(save);
                    }
                    else
                    {
                        // Even if already had the achievement, ensure LevelCleared is set
                        if (!save.LevelCleared)
                        {
                            save.LevelCleared = true;
                            await _gameSaveService.SaveAsync(save);
                        }
                    }
                }
                catch { }
                // 4b) Mark trusted DeckBuilder continue for this rom
                try
                {
                    var romKey = nesController.RomFileName ?? nesController.CurrentRomName ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(romKey))
                    {
                        await SetTrustedContinueAsync(romKey, title);
                    }
                }
                catch { }
                // 5) Open modal with title and id; 6) Auto-redirect after 5s
                _achModalId = id;
                _achModalTitle = title;
                _achModalOpen = true;
                StateHasChanged();
                // If in fullscreen on desktop, exit fullscreen so modal is visible and keyboard focus returns
                try { if (Controller.IsFullscreen) await JS.InvokeVoidAsync("nesInterop.exitDesktopFullscreenIfActive"); } catch { }
                try
                {
                    // Use JS to wait 5s then navigate to Continue page with flags
                    var firstClear = hadClearedBefore ? "0" : "1";
                    await JS.InvokeVoidAsync("eval",
                        "(function(){ setTimeout(function(){ try{ window.location.href = './continue?achieved=1&firstClear=" + firstClear + "'; }catch(e){} }, 5000); })();");
                }
                catch { }
            }
            finally
            {
                // Keep modal open until redirect; mark flow as inactive for subsequent unlocks
                _achFlowActive = false;
            }
        }

        // Run a single frame while paused to settle achievement state, then rotate RA windows
        private async Task StepOneFrameForAchievementsAsync()
        {
            try
            {
                if (nes == null) return;
                // Use current inputs, run exactly one frame without clock
                try { nes.SetInputs(inputState, inputStateP2); } catch { }
                nes.RunFrame();
                // Drain any audio generated by this frame and flush JS-side output
                try { var _ = nes.GetAudioBuffer(); await JS.InvokeVoidAsync("nesInterop.flushAudioOutput"); } catch { }
                // Update framebuffer to avoid stale canvas if any draw occurs while paused
                try { nesController.framebuffer = nes.GetFrameBuffer(); await JS.InvokeVoidAsync("nesInterop.drawFrame", "nes-canvas", nesController.framebuffer); } catch { }
                // Rotate RA RAM snapshots and internal counters; ignore returned unlocks
                try { _achEngine?.EvaluateFrame(); } catch { }
            }
            catch { }
        }

        // Build a stable key per resync spec: `${system}:${coreId}:${romHash}`
        private string BuildGameKey()
        {
            string system = "nes";
            string coreId = string.Empty;
            try { coreId = $"{nes?.GetCpuCoreId() ?? ""}|{nes?.GetPpuCoreId() ?? ""}|{nes?.GetApuCoreId() ?? ""}"; } catch { }
            string romHash = string.Empty;
            try { var t = nes?.ComputeGameIdentity(); if (t.HasValue) romHash = t.Value.GameId ?? string.Empty; } catch { }
            if (string.IsNullOrWhiteSpace(romHash)) romHash = Controller.CurrentRomName ?? "";
            return $"{system}:{coreId}:{romHash}";
        }

        private string BuildLatestSnapshotKey(string gameKey) => $"achv-snap-v1:{gameKey}:latest";

    private async Task SaveLatestAchievementSnapshotAsync()
        {
            if (_achEngine == null) return;
            // Read the most recent savestate payload back from storage (single or chunked)
            string? gameState = null;
            try
            {
                foreach (var saveKey in GetSaveKeyCandidates())
                {
                    var manifestJson = await JS.InvokeAsync<string>("nesInterop.getStateChunk", saveKey + ".manifest");
                    if (!string.IsNullOrWhiteSpace(manifestJson) && manifestJson.Contains("parts"))
                    {
                        int parts = ExtractInt(manifestJson, "parts");
                        bool compressed = manifestJson.Contains("\"compressed\":true");
                        var sb = new System.Text.StringBuilder();
                        for (int i = 0; i < parts; i++)
                        {
                            var part = await JS.InvokeAsync<string>("nesInterop.getStateChunk", saveKey + $".part{i}");
                            if (part == null) { sb.Clear(); break; }
                            sb.Append(part);
                        }
                        var full = sb.ToString();
                        if (compressed && full.StartsWith("GZ:")) full = DecompressString(full.Substring(3));
                        if (!string.IsNullOrWhiteSpace(full)) gameState = full;
                    }
                    else
                    {
                        var single = await JS.InvokeAsync<string>("nesInterop.getStateChunk", saveKey);
                        if (!string.IsNullOrWhiteSpace(single))
                        {
                            if (single.StartsWith("GZ:")) { try { gameState = DecompressString(single.Substring(3)); } catch { gameState = null; } }
                            else gameState = single;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(gameState))
                    {
                        break;
                    }
                }
            }
            catch { }
            if (string.IsNullOrWhiteSpace(gameState)) return;

            var achState = _achEngine.SerializeState();
            var snapshot = new
            {
                schema = "achv-snap-v1",
                gameKey = BuildGameKey(),
                timestamp = DateTime.UtcNow.ToString("o"),
                gameState,
                achvState = achState
            };
            try
            {
                string key = BuildLatestSnapshotKey(snapshot.gameKey);
                string json = System.Text.Json.JsonSerializer.Serialize(snapshot);
                await JS.InvokeVoidAsync("nesInterop.idbSetItem", key, json);
            }
            catch { }
        }

        private async Task RestoreLatestAchievementSnapshotAsync()
        {
            if (_achEngine == null) return;
            try
            {
                string key = BuildLatestSnapshotKey(BuildGameKey());
                var json = await JS.InvokeAsync<string>("nesInterop.idbGetItem", key);
                if (string.IsNullOrWhiteSpace(json)) return;
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("achvState", out var st))
                {
                    var dto = System.Text.Json.JsonSerializer.Deserialize<NesEmulator.RetroAchievements.AchievementsEngine.AchvStateDTO>(st.GetRawText());
                    if (dto != null) _achEngine.RestoreState(dto);
                }
            }
            catch { }
        }

        private async Task StartEmulation()
        {
            try
            {
                // nes == null with no session is the idle screen (IdleFrame): it runs like a game, so no error
                try { await JS.InvokeVoidAsync("nesInterop.ensureAudioContext"); } catch {}
                Logger.LogInformation("Starting emulation");
                nesController.IsRunning = true; nesController.ErrorMessage = SessionActive ? SessionLoadNotice : (nes?.UnsupportedMapperMessage ?? ""); Status.Set(nesController.ErrorMessage != "" ? nesController.ErrorMessage : "Emulation running...");
                await StartClockAsync();
                StateHasChanged();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Failed to start emulation. Exception: {ex}");
                nesController.ErrorMessage = $"Failed to start: {ex.Message}\n{ex.StackTrace}"; nesController.IsRunning = false; StateHasChanged();
            }
        }

        private async Task PauseEmulation()
        {
            try
            {
                Logger.LogInformation("Pausing emulation");
                nesController.IsRunning = false;
                await StopClockAsync();
                try { nes?.FlushSoundFont(); } catch {}
                try { await JS.InvokeVoidAsync("nesInterop.flushSoundFont"); } catch {}
                Status.Set("Emulation paused");
                StateHasChanged();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Failed to pause emulation. Exception: {ex}");
                nesController.ErrorMessage = $"Failed to pause: {ex.Message}\n{ex.StackTrace}";
            }
        }

    // ================= Public Wrapper API (for Razor) =================
    public float Fps => nesController.Fps;
    public bool IsRunning => nesController.IsRunning;
    public string CurrentRomName => nesController.CurrentRomName;
    public Task StartAsync() => StartEmulation();
    public Task PauseAsync() => PauseEmulation();
    public Task EnsureInitialRenderAsync(bool firstRender) => OnAfterRenderAsync(firstRender);

        // Force-complete an achievement by ID (debug). Reuses the normal unlock flow.
        public Task ForceCompleteAchievementPublic(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return Task.CompletedTask;
            string title = _achTitles.TryGetValue(id, out var t) ? t : id;
            return TriggerAchievementUnlockFlowAsync(id, title);
        }

        private async Task StartClockAsync()
        {
            // Ensure prior clock stopped
            await StopClockAsync();
            // Create selected clock; fallback to FMC
            var id = nesController.ClockCoreSel;
            _activeClock = NesEmulator.ClockRegistry.Create(id) ?? NesEmulator.ClockRegistry.Create("FMC");
            _clockCts = new CancellationTokenSource();
            // Reset audio timeline to avoid desync when swapping clocks
            try { await JS.InvokeVoidAsync("nesInterop.flushAudioOutput"); } catch {}
            // Inform JS of active clock id for per-core audio routing
            try { await JS.InvokeVoidAsync("nesInterop.setActiveClockId", _activeClock?.CoreId ?? string.Empty); } catch {}
            try { if (_activeClock != null) await _activeClock.StartAsync(_clockHost, _clockCts.Token); } catch {}
        }

        private async Task StopClockAsync()
        {
            try { _activeClock?.Stop(); } catch {}
            _activeClock = null;
            try { _clockCts?.Cancel(); } catch {}
            _clockCts = null;
            // Defensive: ensure JS rAF loop is stopped
            try { await JS.InvokeVoidAsync("nesInterop.stopEmulationLoop"); } catch {}
            // Flush audio to clear any scheduled buffers/ring tail
            try { await JS.InvokeVoidAsync("nesInterop.flushAudioOutput"); } catch {}
            // Clear JS clock id to default routing
            try { await JS.InvokeVoidAsync("nesInterop.setActiveClockId", string.Empty); } catch {}
        }

        /// <summary>The first NES of the page: on the stored sound core, else the stock FIX one (the desktop's default cores since 2026-09-25). A bare NES starts on
        /// the frozen FMC sound core, and the ROM load copies the running core into the selection, so Lite ran every NES game on APU_FMC (whose state load resyncs
        /// the audio: a loaded state did not continue sample for sample) and never applied a stored sound core. Later ROM loads keep the running core (LoadROM).</summary>
        // ------------------------------------------------------------------ the idle screen (no cartridge), like the desktop's
        /// <summary>True when no game is loaded: no NES cartridge and no console session. The page shows the selected null provider
        /// (Config > Null Providers) under the selected background (Config > Backgrounds), the desktop's idle screen.</summary>
        public bool IsIdle => nes == null && session == null;
        private byte[]? idleBuffer; private int idleFrameCounter;

        /// <summary>One idle frame: the shared null provider (NullProviderRegistry, the desktop's NES.GetFrameBuffer static path) drawn into a 256x240 RGBA buffer. No CPU, no sound.</summary>
        private FramePayload IdleFrame()
        {
            idleBuffer ??= new byte[256 * 240 * 4];
            try { NesEmulator.NullProviders.NullProviderRegistry.GetProvider(NesEmulator.NES.PreferredNullProvider).GenerateFrame(idleBuffer, idleFrameCounter++); } catch { }
            nesController.framebuffer = idleBuffer;
            nesController.FrameCount++;
            return new FramePayload { Framebuffer = idleBuffer, Audio = null, SampleRate = 0 };
        }

        /// <summary>Drop the cartridge and show the idle screen (start-up with no ROM, Emulator > Close Rom, deleting the playing ROM). The caller
        /// commits saves first (CloseRomAsync does); the clock keeps running so the null provider animates.</summary>
        private void EnterIdle()
        {
            nes = null;
            nesController.CurrentRomName = ""; nesController.RomFileName = ""; nesController.LastLoadedRomSize = 0;
            nesController.ErrorMessage = ""; nesController.RuntimeCpuCoreOverride = null;
            try { BuildMemoryDomains(); } catch { }
            // a fresh Random pick (null provider and background) every time the idle screen starts: app start and every Close Rom
            idleFrameCounter = 0;
            try { NesEmulator.NullProviders.NullProviderRegistry.RerollRandom(); } catch { }
            try { IdleEntered?.Invoke(); } catch { }
        }

        /// <summary>Raised when the idle screen starts (start-up with no ROM, Close Rom): IdleBackground re-picks a Random background.</summary>
        public static event Action? IdleEntered;

        /// <summary>The null provider shown now (Random resolved), for the tests and the status line.</summary>
        public string IdleProviderShown => NesEmulator.NullProviders.NullProviderRegistry.ResolveShown(NesEmulator.NES.PreferredNullProvider);

        private NesEmulator.NES NewNes()
        {
            var n = new NesEmulator.NES();
            var apu = string.IsNullOrEmpty(nesController.ApuCoreSel) ? "FIX" : nesController.ApuCoreSel;
            try { if (!n.SetApuCore(apu)) { Status.Set($"Sound core {apu} is not in this build: FIX"); n.SetApuCore("FIX"); } } catch { }
            return n;
        }

        private void ApplySelectedCores()
        {
            if (nes == null) return;
            try
            {
                // EffectiveCpuCoreSel, not CpuCoreSel: a cartridge that cannot run on the selected
                // core pins one for its own session without overwriting the player's preference.
                var cpuSel = nesController.EffectiveCpuCoreSel;
                if (!string.IsNullOrEmpty(cpuSel))
                {
                    if (!nes.SetCpuCore(cpuSel))
                        nes.SetCpuCore(cpuSel == "FIX" ? NesEmulator.Bus.CpuCore.FIX : NesEmulator.Bus.CpuCore.FMC);
                }
                if (!nes.SetPpuCore(nesController.PpuCoreSel))
                {
                    nes.SetPpuCore(nesController.PpuCoreSel switch { "FIX" => NesEmulator.Bus.PpuCore.FIX, "LQ" => NesEmulator.Bus.PpuCore.LQ, "ULQ" => NesEmulator.Bus.PpuCore.ULQ, "CUBE" => NesEmulator.Bus.PpuCore.CUBE, "BFR" => NesEmulator.Bus.PpuCore.BFR, _ => NesEmulator.Bus.PpuCore.FMC });
                }
                if (!string.IsNullOrEmpty(nesController.ApuCoreSel))
                {
                    if (!nes.SetApuCore(nesController.ApuCoreSel))
                    {
                        switch (nesController.ApuCoreSel)
                        {
                            case "FMC": nes.SetApuCore(NesEmulator.NES.ApuCore.Jank); nesController.FamicloneOn = true; break;
                            case "QN": nes.SetApuCore(NesEmulator.NES.ApuCore.QuickNes); nesController.FamicloneOn = false; break;
                            default: nes.SetApuCore(NesEmulator.NES.ApuCore.Modern); nesController.FamicloneOn = false; break;
                        }
                    }
                    nesController.FamicloneOn = nesController.ApuCoreSel.Equals("FMC", StringComparison.OrdinalIgnoreCase) || nesController.FamicloneOn;
                }
            }
            catch { }
            AutoConfigureForApuCore();
        }

        // Filter CPU/PPU/APU/Clock options using the save's owned lists and preserve ordering/fallbacks
        private void FilterCoreOptionsBySave(BrokenNes.Models.GameSave save)
        {
            try
            {
                var ownedCpu = new HashSet<string>(save.OwnedCpuIds ?? new(), StringComparer.OrdinalIgnoreCase);
                var ownedPpu = new HashSet<string>(save.OwnedPpuIds ?? new(), StringComparer.OrdinalIgnoreCase);
                var ownedApu = new HashSet<string>(save.OwnedApuIds ?? new(), StringComparer.OrdinalIgnoreCase);
                var ownedClock = new HashSet<string>(save.OwnedClockIds ?? new(), StringComparer.OrdinalIgnoreCase);

                if (ownedCpu.Count > 0)
                {
                    nesController.CpuCoreOptions = nesController.CpuCoreOptions.Where(id => ownedCpu.Contains(id)).ToList();
                    if (!nesController.CpuCoreOptions.Contains(nesController.CpuCoreSel))
                    {
                        nesController.CpuCoreSel = nesController.CpuCoreOptions.Contains("FMC") ? "FMC" : (nesController.CpuCoreOptions.FirstOrDefault() ?? nesController.CpuCoreSel);
                    }
                }
                if (ownedPpu.Count > 0)
                {
                    nesController.PpuCoreOptions = nesController.PpuCoreOptions.Where(id => ownedPpu.Contains(id)).ToList();
                    if (!nesController.PpuCoreOptions.Contains(nesController.PpuCoreSel))
                    {
                        nesController.PpuCoreSel = nesController.PpuCoreOptions.Contains("FMC") ? "FMC" : (nesController.PpuCoreOptions.FirstOrDefault() ?? nesController.PpuCoreSel);
                    }
                }
                if (ownedApu.Count > 0)
                {
                    nesController.ApuCoreOptions = nesController.ApuCoreOptions.Where(id => ownedApu.Contains(id)).ToList();
                    if (!nesController.ApuCoreOptions.Contains(nesController.ApuCoreSel))
                    {
                        nesController.ApuCoreSel = nesController.ApuCoreOptions.Contains("FIX") ? "FIX" : nesController.ApuCoreOptions.Contains("FMC") ? "FMC" : (nesController.ApuCoreOptions.FirstOrDefault() ?? nesController.ApuCoreSel);
                    }
                }
                if (ownedClock.Count > 0)
                {
                    nesController.ClockCoreOptions = nesController.ClockCoreOptions.Where(id => ownedClock.Contains(id)).ToList();
                    if (!nesController.ClockCoreOptions.Contains(nesController.ClockCoreSel))
                    {
                        nesController.ClockCoreSel = nesController.ClockCoreOptions.Contains("FMC") ? "FMC" : (nesController.ClockCoreOptions.FirstOrDefault() ?? nesController.ClockCoreSel);
                    }
                }
            }
            catch { }
        }

        private void AutoConfigureForApuCore()
        {
            if (nes == null) return;
            try
            {
                // Always flush JS-side soundfont when changing cores to avoid stale processors/ports
                try { JS.InvokeVoidAsync("nesInterop.flushSoundFont"); } catch {}
                // Always flush native SoundFont bindings before reconfiguring APU core routing.
                try { nes.FlushSoundFont(); } catch {}
                if (string.Equals(nesController.ApuCoreSel, "WF", StringComparison.OrdinalIgnoreCase))
                {
                    // Force rebind even if previously enabled to ensure switching WF<->MNES reattaches delegates
                    soundFontMode = nes.EnableSoundFontMode(true, (ch, prog, midi, vel, on, _) => { try { JS.InvokeVoidAsync("nesInterop.noteEvent", ch, prog, midi, vel, on); } catch { } });
                    sampleFont = true;
                    try { JS.InvokeVoidAsync("eval", "window.nesSoundFont && nesSoundFont.setPreferSampleBased && nesSoundFont.setPreferSampleBased(true);"); } catch {}
                    // the samples come from the internet (unpkg.com): offline, WF says it plays its built-in oscillator voices instead of failing quietly
                    _ = ((Func<Task>)(async () =>
                    {
                        bool samples = false;
                        try { samples = await JS.InvokeAsync<bool>("nesSoundFont.enableSampleMode"); } catch { }
                        if (!samples) await InvokeAsync(() => { Status.Set("WF: SoundFont samples unavailable (offline) - playing WF's built-in oscillator voices"); StateHasChanged(); });
                    }))();
                }
                else if (string.Equals(nesController.ApuCoreSel, "MNES", StringComparison.OrdinalIgnoreCase))
                {
                    // Unlike desktop's native MeltySynth backend, the web-tailored APU_MNES has no
                    // internal renderer - it only emits NoteEvent, so the JS FluidSynth bridge
                    // (mnesSf2.js) needs the same callback wiring WF gets above.
                    soundFontMode = nes.EnableSoundFontMode(true, (ch, prog, midi, vel, on, _) => { try { JS.InvokeVoidAsync("nesInterop.noteEvent", ch, prog, midi, vel, on); } catch { } });
                    if (!soundFontMode)
                    {
                        var msg = "MNES failed to enable native SF2 backend. Fallback is disabled.";
                        try { Console.Error.WriteLine(msg); } catch {}
                        throw new InvalidOperationException(msg);
                    }
                    try { Status.Set(nes.GetApuSoundFontStatus()); } catch {}
                }
                else
                {
                    if (soundFontMode) { nes.EnableSoundFontMode(false, null); soundFontMode = false; }
                }
            }
            catch (Exception ex)
            {
                if (string.Equals(nesController.ApuCoreSel, "MNES", StringComparison.OrdinalIgnoreCase))
                {
                    soundFontMode = false;
                    try { nes.EnableSoundFontMode(false, null); } catch {}
                    try { Console.Error.WriteLine($"MNES configuration error: {ex.Message}"); } catch {}
                    try { Status.Set($"MNES error: {ex.Message}"); } catch {}
                }
            }
            _ = UpdateActiveSoundFontCoreAsync();
            StateHasChanged();
        }

        private async Task UpdateActiveSoundFontCoreAsync()
        {
            if (!soundFontMode)
            {
                activeSfCore = string.Empty;
                try { await JS.InvokeVoidAsync("nesInterop.setActiveSoundFontCore", (object?)null); } catch {}
                return;
            }
            string? core = null;
            if (string.Equals(nesController.ApuCoreSel, "WF", StringComparison.OrdinalIgnoreCase)) core = "WF";
            else if (string.Equals(nesController.ApuCoreSel, "MNES", StringComparison.OrdinalIgnoreCase)) core = "MNES";
            activeSfCore = core ?? string.Empty;
            try { await JS.InvokeVoidAsync("nesInterop.setActiveSoundFontCore", core, new { eager = true, flush = true }); } catch {}
            try { await JS.InvokeVoidAsync("nesInterop.setSoundFontLayering", soundFontLayering); } catch {}
        }

        private async Task LoadRomFromServer()
        {
            try
            {
                Logger.LogInformation($"Loading ROM from server: {nesController.RomFileName}");
                Status.Set($"Loading {nesController.RomFileName}...");
                var romData = await LoadRomFromWwwroot(nesController.RomFileName);
                if (romData.Length == 0) throw new Exception($"ROM file '{nesController.RomFileName}' not found or empty");
                // BrokenNes 2: a SNES / Game Boy ROM from the server (?rom=...) starts a console session.
                if (await TryStartSessionAsync(nesController.RomFileName, romData)) return;
                bool wasRunning = nesController.IsRunning; if (wasRunning) await PauseEmulation();
                if (nes == null) nes = NewNes();
                // Wire Imagine Fix callback: when NES requests an Imagine shot, run with current settings.
                // Guard against overlapping predictions; allow periodic retries from NES core.
                try {
                    bool imagineInFlight = false;
                    nes.ImagineShot = pc => {
                        try {
                            if (imagineInFlight) return; // skip if a prior shot is still running
                            if (!ImagineModelLoaded) return;
                            imagineInFlight = true;
                            var L = Math.Clamp(ImagineBytesToGenerate, 1, 32);
                            var tokens = BuildTokens128AroundPc(pc, L, out int hs, out int he);
                            var _ = ImaginePredictSpanAsync(tokens, hs, he, ImagineTemperature, ImagineTopK)
                                .ContinueWith(async t =>
                                {
                                    try { if (t.Status == TaskStatus.RanToCompletion && t.Result != null) await ApplyImaginePatchAsync(pc, t.Result); }
                                    catch { }
                                    finally { imagineInFlight = false; }
                                });
                        } catch { imagineInFlight = false; }
                    };
                } catch { }
                nes.RomName = nesController.RomFileName; var prevApuSuffix = nesController.ApuCoreSel; nes.LoadROM(romData); if (!string.IsNullOrEmpty(prevApuSuffix)) { try { nes.SetApuCore(prevApuSuffix); } catch {} }
                // Same rule as the ROM-switch path: decide the cartridge's required CPU core before
                // ApplySelectedCores below, so boot and Reload pin it too, not just a row click.
                nesController.RuntimeCpuCoreOverride = RequiredCpuCoreFor(romData);
                // Apply currently selected crash behavior (preserve user choice)
                try { ApplySelectedCrashBehavior(); } catch {}
                SetApuCoreSelFromEmu(); ApplySelectedCores();
                ApplyNtscAccurateFrameRate(); // fresh NES => fresh SpeedConfig, so reapply
                nesController.CurrentRomName = nesController.RomFileName; nesController.LastLoadedRomSize = romData.Length; if (!nesController.UploadedRoms.ContainsKey(nesController.RomFileName)) nesController.BuiltInRomSizes[nesController.RomFileName] = romData.Length;
                // Restore the cartridge's battery/flash contents before ANY frame runs - including
                // the warm-up frame on the next line. Emulation is stopped here (we paused above),
                // so awaiting an IndexedDB read is safe.
                var batteryNotice = await LoadBatteryForCurrentRomAsync();
                try { nes.RunFrame(); nesController.framebuffer = nes.GetFrameBuffer(); await JS.InvokeVoidAsync("nesInterop.drawFrame", "nes-canvas", nesController.framebuffer); } catch {}
                Status.Set($"ROM '{nesController.RomFileName}' loaded successfully!"); nesController.ErrorMessage = "";
                if (nes.UnsupportedMapperMessage is { } um) { nesController.ErrorMessage = um; Status.Set(um); }
                if (batteryNotice != null) Status.Set(batteryNotice);
                try { await JS.InvokeVoidAsync("nesInterop.focusCorruptorPanel"); } catch {}
                if (nesController.HasBooted && wasRunning) { await StartEmulation(); }
                StateHasChanged();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Failed to load ROM from server: {nesController.RomFileName}. Exception: {ex}");
                nesController.ErrorMessage = $"Failed to load ROM: {ex.Message}\n{ex.StackTrace}"; Status.Clear(); StateHasChanged();
            }
        }

        private async Task<byte[]> LoadRomFromWwwroot(string filename)
        {
            try
            {
                Logger.LogInformation($"Loading ROM: {filename}");
                var romData = await Http.GetByteArrayAsync(filename);
                Logger.LogInformation($"ROM loaded successfully: {romData.Length} bytes");
                if (romData.Length >= 16)
                {
                    var headerHex = string.Join(" ", romData.Take(16).Select(b => b.ToString("X2")));
                    Logger.LogInformation($"ROM Header: {headerHex}");
                }
                return romData;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Failed to load ROM: {filename}");
                return Array.Empty<byte>();
            }
        }

        private void SetApuCoreSelFromEmu()
        {
            if (nes == null) return; try { var id = nes.GetApuCoreId(); var suffix = NesEmulator.CoreRegistry.ExtractSuffix(id, "APU_"); nesController.ApuCoreSel = suffix; nesController.FamicloneOn = suffix.Equals("FMC", StringComparison.OrdinalIgnoreCase); } catch { }
        }

        private void BuildMemoryDomains()
        {
            corruptor.MemoryDomains.Clear(); if (nes == null) return; try { corruptor.MemoryDomains.Add(new DomainSel{ Key="PRG", Label="PRG ROM", Size=GetApproxSize(idx=>nes.PeekPrg(idx)), Selected=false}); corruptor.MemoryDomains.Add(new DomainSel{ Key="PRGRAM", Label="PRG RAM", Size=GetApproxSize(idx=>nes.PeekPrgRam(idx)), Selected=false}); corruptor.MemoryDomains.Add(new DomainSel{ Key="CHR", Label="CHR", Size=GetApproxSize(idx=>nes.PeekChr(idx)), Selected=false}); corruptor.MemoryDomains.Add(new DomainSel{ Key="RAM", Label="System RAM", Size=2048, Selected=true}); } catch {} StateHasChanged();
        }

        private int GetApproxSize(Func<int,byte> peek)
        { int size = 1024; int lastNonZero = 0; for (int i=0;i<size;i+=128){ if (peek(i)!=0) lastNonZero=i; } for (int i=1024;i<=512*1024;i*=2) { byte v = peek(i-1); if (v!=0) lastNonZero = i-1; else { size = i; break; } } return Math.Max( (lastNonZero+256) & ~255, 0); }

        private Task Blast() { if (nes == null) return Task.CompletedTask; corruptor.Blast(nes); BugBreak("the game was corrupted"); return Task.CompletedTask; }

        // 8 buttons in NES order, optionally followed by X, Y, L, R (BrokenNes 2: SNES).
        [JSInvokable] public void UpdateInput(bool[] state) { try { if (state.Length >= 8) { for (int i=0;i<8;i++) inputState[i] = state[i]; for (int i=0;i<4;i++) extraP1[i] = state.Length >= 12 && state[8+i]; } } catch (Exception ex) { Logger.LogError(ex, "Error updating input"); } }
        [JSInvokable] public void UpdateInputForPlayer(int player, bool[] state)
        {
            try
            {
                if (state == null || state.Length < 8) return;
                var dst = (player == 2) ? inputStateP2 : inputState;
                for (int i = 0; i < 8; i++) dst[i] = state[i];
                var extra = (player == 2) ? extraP2 : extraP1;
                for (int i = 0; i < 4; i++) extra[i] = state.Length >= 12 && state[8 + i];
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"Error updating input for player {player}");
            }
        }

        // Load a ROM from wwwroot by filename for narration pages without registering it in the ROM manager
        // Returns true on success. This is intentionally not modifying RomOptions.
        [JSInvokable]
        public async Task<bool> JsLoadBuiltInRom(string filename)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filename)) return false;
                Logger.LogInformation($"[Story] Loading built-in page ROM: {filename}");
                var romData = await LoadRomFromWwwroot(filename);
                if (romData == null || romData.Length == 0)
                {
                    Logger.LogWarning($"[Story] Page ROM not found or empty: {filename}");
                    return false;
                }
                bool wasRunning = nesController.IsRunning; if (wasRunning) await PauseEmulation();
                if (nes == null) nes = NewNes();
                var prevApuSuffix = nesController.ApuCoreSel;
                nes.RomName = filename;
                nes.LoadROM(romData);
                if (!string.IsNullOrEmpty(prevApuSuffix)) { try { nes.SetApuCore(prevApuSuffix); } catch { } }
                try { ApplySelectedCrashBehavior(); } catch { }
                SetApuCoreSelFromEmu();
                ApplySelectedCores();
                // Update current ROM tracking (do not add to RomOptions; no registration)
                nesController.RomFileName = filename;
                nesController.CurrentRomName = filename;
                nesController.LastLoadedRomSize = romData.Length;
                if (!nesController.UploadedRoms.ContainsKey(filename)) nesController.BuiltInRomSizes[filename] = romData.Length;
                // Warm-up a frame to avoid stale canvas
                try { nes.RunFrame(); nesController.framebuffer = nes.GetFrameBuffer(); await JS.InvokeVoidAsync("nesInterop.drawFrame", "nes-canvas", nesController.framebuffer); } catch { }
                if (nesController.HasBooted && wasRunning) { await StartEmulation(); }
                StateHasChanged();
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, $"[Story] Failed to load page ROM: {filename}");
                return false;
            }
        }

        private bool _hardUnloadNavActive = false;
        private void OnLocationChanged(object? sender, LocationChangedEventArgs e)
        {
            if (_hardUnloadNavActive) return;
            try
            {
                var dest = new Uri(e.Location);
                if (!string.Equals(dest.AbsolutePath, "/nes", StringComparison.OrdinalIgnoreCase))
                {
                    _hardUnloadNavActive = true;
                    string safe = e.Location.Replace("'", "\\'");
                    _ = JS.InvokeVoidAsync("eval", $"window.location.href='" + safe + "'");
                }
            }
            catch { }
        }

        // ================== End of subset migration ==================

        public void Dispose()
        {
            try
            {
                JS?.InvokeVoidAsync("nesInterop.stopEmulationLoop");
                _selfRef?.Dispose();
                try { Nav.LocationChanged -= OnLocationChanged; } catch {}
                Logger?.LogInformation("Emulator disposed");
            }
            catch (Exception ex)
            {
                Logger?.LogError(ex, "Error disposing emulator");
            }
        }
    }
}
