using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.Logging;
using BrokenNes;

// WideMess, the souped-up SNES fantasy console (docs/projects/widemess-spec.md): Lite offers it since its milestone 7 (the console menu, .wms files, SNES games on it).
NesEmulator.Systems.Consoles.WideMessEnabled = true;
// The x86 PC (a DOS machine booting a disk image): on in Lite since the 2026-11-14 Lite fix round, with its own touch layout (the pad as arrows / Ctrl / Alt / Space / Esc / Enter and a pop-up keyboard, nesInterop.js).
// A bootable floppy (.img: FreeDOS and the game on it) runs; a bare DOS program (.exe) needs the 33 MB FreeDOS disk, which Lite does not ship, and says so.
NesEmulator.Systems.Consoles.X86Enabled = true;
// [n64_l6] The Nintendo 64 runs on x64 PCs only (decided 2026-12-10): Lite recognises an N64 ROM and says so instead of taking it for another console.
NesEmulator.Systems.Consoles.N64UnavailableWhy = "N64 needs an x64 PC: open this game in the BrokenNes 2 desktop app on an x64 Windows PC.";

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(sp => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
// Emulator's constructor takes the NON-generic ILogger, which the DI container does not register
// by default (it only provides ILogger<T>). Without this the app dies at startup with
// "CannotResolveService, Microsoft.Extensions.Logging.ILogger, BrokenNes.Emulator".
builder.Services.AddScoped<ILogger>(sp => sp.GetRequiredService<ILoggerFactory>().CreateLogger("BrokenNes"));
builder.Services.AddSingleton<StatusService>();
builder.Services.AddSingleton<NesEmulator.Shaders.IShaderProvider, NesEmulator.Shaders.ShaderProvider>();
builder.Services.AddScoped<Emulator>();
builder.Services.AddScoped<BrokenNes.Services.InputSettingsService>();
builder.Services.AddScoped<BrokenNes.Services.GameSaveService>();
// Cartridge battery/flash persistence (IndexedDB). Scoped, like GameSaveService, because it holds
// per-session state: which game its "already stored" trackers describe, and the write in flight.
builder.Services.AddScoped<BrokenNes.Services.BatterySaveService>();

// Warning-level only. The original build ran at Debug and added a per-category filter, which on a
// low-end device means the logging pipeline formats and marshals strings across the JS boundary
// every frame for messages nobody reads.
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var app = builder.Build();

AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
{
    var logger = app.Services.GetService<ILogger<Program>>();
    logger?.LogCritical(e.ExceptionObject as Exception, "Unhandled exception occurred");
};

await app.RunAsync();
