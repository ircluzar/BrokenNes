using System;
using BrokenNes;
using NesEmulator;
using NesEmulator.Systems;
using System.Threading.Tasks;

namespace NesEmulator.ToolApi
{
    /// <summary>
    /// The endpoints the corruption tool pages call (/api/rtc, /api/gh, /api/butcher, and the NES state reads beside them), written once
    /// and shared by the desktop HTTP server and BrokenNes Lite. The host fills in how to reach its emulator; anything a host leaves null
    /// behaves as it did on the desktop when that hook was missing.
    /// </summary>
    public sealed partial class ToolApi
    {
        public Func<NES?> _getNes = () => null;
        public Func<Corruptor?> _getCorruptor = () => null;
        /// <summary>Sets the crash behaviour the way the host's menus do (the desktop runs it on its UI thread); null = set it directly.</summary>
        public Action<string>? _setCrashBehavior;
        public Func<IConsoleSession?>? GetConsoleSession { get; set; }
        public Action<string>? ExternalChange { get; set; }
        /// <summary>The progression gate for ImagineBug blast types; null = unlocked.</summary>
        public Func<Task<bool>>? ImagineUnlocked { get; set; }

        private Task<bool> IsImagineUnlockedAsync() => ImagineUnlocked?.Invoke() ?? Task.FromResult(true);

        public ToolRouter Router { get; }

        public ToolApi()
        {
            Router = new ToolRouter();
            RegisterRtcEndpoints(Router);
            RegisterButcherEndpoints(Router);
            RegisterGlitchHarvesterEndpoints(Router);
            RegisterGlitchHarvesterConsoleEndpoints(Router);
            RegisterReproEndpoints(Router);
        }
    }
}
