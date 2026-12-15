using System;

namespace cor64.PIF
{
    // [n64_l6 2026-12-15] N64 release lane L6: the peripherals cor64 does not emulate are said, never silently dropped.
    // Pure lookups on the cartridge id (header 0x3B..0x3E) and the header name: nothing here changes emulation (the KROM
    // gate hashes cannot move). The session puts the sentence in its LoadNotice, which the apps show when the game starts.
    // Game ids were read from the headers of the user's library (X:\EMULATION\Nintendo 64) on 2026-12-15.
    //   64DD          disk images are refused before a session exists (BrokenNes RomDetect.UnsupportedN64Hardware: .ndd
    //                 or the disk image sizes); carts that only PROBE for the drive (F-Zero X, DK64, MK64: the Q091 open-bus probe) say nothing.
    //   VRU           Hey You, Pikachu! (NPGx), Densha de Go! 64 (ND6J): the VruDevice answers "connected" but no voice reaches it.
    //   Transfer Pak  Pokemon Stadium (NPOx), Pocket Monsters Stadium (CPSJ) / 2 (CP2J), Pokemon Stadium 2 / GS (NP3x),
    //                 Mario Golf (NMFx), Mario Tennis (NM8x), Perfect Dark (NPDx). Silent when COR64_PIF_PAK names
    //                 transfer/tpak on some port (and COR64_PIF_TPAK is not 0): then the Transfer Pak is the user's choice.
    //   Mouse         Mario Artist is a 64DD disk series (refused with the 64DD); no cartridge needs the mouse.
    //   Bio Sensor    Tetris 64 (header name TETRIS64).
    //   Link cables   no N64 cartridge uses one; the Game Boy link of the Pokemon titles goes through the Transfer Pak.
    public static class UnsupportedPeripherals
    {
        private static readonly string[] s_Vru = { "PG", "D6" };
        private static readonly string[] s_Tpak = { "PO", "P3", "PS", "P2", "MF", "M8", "PD" };

        /// <summary>The 2-character game id of a cartridge id like "NPGE" (null when too short).</summary>
        private static string Id(string gameCode) => gameCode != null && gameCode.Length >= 3 ? gameCode.Substring(1, 2) : null;

        /// <summary>Whether COR64_PIF_PAK asks for a Transfer Pak on some port (and the Transfer Pak is not switched off).</summary>
        public static bool TransferPakChosen(string pakEnv)
        {
            if (!TransferPak.Enabled || string.IsNullOrEmpty(pakEnv)) return false;
            foreach (var p in pakEnv.Split(',')) if (JoybusPorts.ParsePak(p) == PakKind.Transfer) return true;
            return false;
        }

        /// <summary>One message per unsupported peripheral the game uses, joined by a space; "" when it needs none.</summary>
        public static string For(string gameCode, string headerName, string pakEnv)
        {
            string id = Id(gameCode);
            string name = (headerName ?? "").Replace(" ", "").ToUpperInvariant();
            var parts = new System.Collections.Generic.List<string>();
            if (id != null && Array.IndexOf(s_Vru, id) >= 0)
                parts.Add("Unsupported: this game uses the Voice Recognition Unit (VRU microphone). The VRU answers as connected, but no voice reaches it, so voice commands do nothing.");
            if (id != null && Array.IndexOf(s_Tpak, id) >= 0 && !TransferPakChosen(pakEnv))
                parts.Add("Unsupported: this game's Transfer Pak features (Game Boy cartridge link) are not available; the rest of the game plays.");
            if (name.StartsWith("TETRIS64", StringComparison.Ordinal))
                parts.Add("Unsupported: this game's Bio Sensor (heart-rate clip) is not emulated; it plays without it.");
            return string.Join(" ", parts);
        }
    }
}
