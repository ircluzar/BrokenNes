// SNES instrument management (2026-12-03): the test hooks of a rip (PresetLibrary.Rip, Instruments/SnesRip.cs). The rip itself is the Runaway tree's "Save as preset" and the Instruments tab's "Send to Presets".
using BrokenNes2.Instruments;
using BrokenNes2.Ui;

namespace BrokenNes2;

public sealed unsafe partial class Bn2Plugin
{
    private string lastRipResult = "", lastRipId = "";

    /// <summary>Hooks 1200-1209 (Fpd.TestBase + n): 1200 rip sample <c>value</c> of this instance's frozen SNES game into the library (0 done, 1 refused; the words in 1201), 1201 copy the last rip's words (at most <c>index</c> chars into the
    /// UTF-16 buffer at <c>value</c>), 1202 copy the last rip's library id, 1203 the last rip's tuning (cents), 1204 its root as MIDI x 1000 (-1 none), 1205 its envelope (ADSR1 &lt;&lt; 16 | ADSR2 &lt;&lt; 8 | GAIN), 1206 switch a rip bug on
    /// (<c>value</c>; 0 none), 1207 the notes the listening window heard for sample <c>value</c> (-1 when the snapshot has no key-on summary), 1208 the samples with a key-on summary.</summary>
    private nint RipTestHook(int n, nint index, nint value)
    {
        var emu = assignment.Emulator;
        var f = PresetLibrary.Instance.LastRipFacts;
        switch (n)
        {
            case 1200:
            {
                if (emu == null) { lastRipResult = "no emulator"; return 1; }
                var r = PresetLibrary.Instance.Rip(emu, (int)value, null, out string? id);
                lastRipResult = r.Message; lastRipId = id ?? "";
                return r.Ok ? 0 : 1;
            }
            case 1201: return CopyText(lastRipResult, index, value);
            case 1202: return CopyText(lastRipId, index, value);
            case 1203: return f?.TuneCents ?? 0;
            case 1204: return f == null || !f.HasRoot ? -1 : (nint)Math.Round(f.RootMidi * 1000);
            case 1205: return f == null ? -1 : f.Adsr1 << 16 | f.Adsr2 << 8 | f.Gain;
            case 1206: SnesRip.Mutant = (int)value; return 0;
            case 1207: return emu?.Snapshot?.Uses is { } u ? (u.TryGetValue((int)value, out var su) ? su.Notes : 0) : -1;
            case 1208: return emu?.Snapshot?.Uses?.Count ?? -1;
            default: return 0;
        }
    }
}
