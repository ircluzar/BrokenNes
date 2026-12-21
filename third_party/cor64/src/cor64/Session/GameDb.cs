using System;
using System.Collections.Generic;

namespace cor64.Session
{
    /// <summary>Per-game settings in one table, keyed by the two middle letters of the cart game code (NSME -> "SM").
    /// Row = setting, game id, value, gate flag, note. The gate is a COR64_* variable that turns the row off when it is
    /// "0" (null = always on; "A+B" = both must be on). A lookup takes the FIRST enabled row for (setting, id), so row
    /// order is precedence. To add a game, append a row (a row appended for an id already listed is shadowed by the
    /// earlier one). Global env overrides (COR64_SESSION_BATCH, COR64_COUNT_SCALE, COR64_SPDPOLL2_FORCEBATCH,
    /// COR64_CATFIX2_COUNTX, COR64_SPDPOLL1=all, ...) stay in the consumers: N64Session.BatchFor,
    /// SystemController.CountScaleFor, Interpreter.Spd1For / Spd2LongFor and Telemetry.ViSpeedupFor.</summary>
    public static class GameDb
    {
        public enum Setting {
            Slice,       // CPU steps per RunBatch slice (default 16, or COR64_SPDCAT3_DEFSLICE for uncertified games)
            SliceCert,   // certified game: keeps 16 instead of the speed_cat3 default slice (value unused)
            SliceExcl,   // excluded from the speed_cat3 default slice (value unused; COR64_SPDCAT3_EXCL adds more)
            CountFixed,  // Count ticks per CPU step, returned as is
            CountBase,   // Count ticks per CPU step, then raised to ceil(ViSpeedup/2) for ViCountFix games
            ViCountFix,  // visp_fix1: Count follows the VI speed-up (value unused)
            ViCap,       // VI speed-up ceiling
            ViFloor,     // [n64climb_r1] VI speed-up floor: raised to this when COR64_VI_SPEEDUP asks for less (COR64_CLIMB1_FLOOR=0 off)
            PollSkip,    // speed_poll1 poll-loop skip (value unused)
            PollLong,    // speed_poll2 long cycles / store logs (value unused)
            ViLineWait,  // speed_cat9 VI line wait skip (value = loop head PC)
        }

        public readonly struct Row {
            public readonly Setting Setting; public readonly string Id; public readonly int Value; public readonly string Flag; public readonly string Note;
            public Row(Setting s, string id, int v, string flag, string note) { Setting = s; Id = id; Value = v; Flag = flag; Note = note; }
        }

        static Row R(Setting s, string id, int v, string flag, string note) => new Row(s, id, v, flag, note);
        const Setting Slice = Setting.Slice, SliceCert = Setting.SliceCert, SliceExcl = Setting.SliceExcl, CountFixed = Setting.CountFixed,
            CountBase = Setting.CountBase, ViCountFix = Setting.ViCountFix, ViCap = Setting.ViCap, PollSkip = Setting.PollSkip, PollLong = Setting.PollLong;
        const string P2 = "COR64_SPDPOLL2", C4 = "COR64_SPDCAT4_POLL", K1 = "COR64_SPDCAT1_BATCH", K2 = "COR64_SPDCAT2_BATCH";

        // Order within a setting is precedence. Tags in [] name the FINDINGS.md entry.
        public static readonly Row[] Rows = {
            // ---- Slice ----
            R(Slice, "HX", 1024, "COR64_SPDPOLL2_BATCH", "Hexen [speed_poll2]"),
            R(Slice, "GE", 256, null, "GoldenEye 007 [ge_batch]"),
            R(Slice, "IJ", 1024, "COR64_SPEEDC2_F5+COR64_F5SPEED2_BATCH", "Indiana Jones [speed_c2]"),
            R(Slice, "NA", 1024, "COR64_SPEEDC2_F5+COR64_F5SPEED2_BATCH", "Battle for Naboo [speed_c2]"),
            R(Slice, "IJ", 256, "COR64_F5SPEED2_BATCH", "Indiana Jones [f5_speed2]"),
            R(Slice, "NA", 256, "COR64_F5SPEED2_BATCH", "Battle for Naboo [f5_speed2]"),
            R(Slice, "RS", 256, "COR64_F5SPEED2_BATCH", "Rogue Squadron [f5_speed2]"),
            R(Slice, "B7", 512, "COR64_BT_BATCH", "Banjo-Tooie [bt_speed]"),
            R(Slice, "FU", 512, "COR64_SPEEDC1_BATCH", "Conker [speed_c1]"),
            R(Slice, "RE", 512, "COR64_SPEEDC1_BATCH", "Resident Evil 2 [speed_c1]"),
            R(Slice, "N6", 512, "COR64_SPEEDC2_BATCH", "Dr. Mario 64 [speed_c2]"),
            R(Slice, "RT", 1024, K1, "Rat Attack [speed_cat1]"),
            R(Slice, "CU", 1024, K1, "Cruis'n USA [speed_cat1]"),
            R(Slice, "CW", 1024, K1, "Cruis'n World [speed_cat1]"),
            R(Slice, "HV", 1024, K1, "Hybrid Heaven [speed_cat1]"),
            R(Slice, "DN", 1024, K1, "Duke Nukem 64 [speed_cat1]"),
            R(Slice, "ER", 1024, K1, "AeroFighters Assault [speed_cat1]"),
            R(Slice, "CF", 1024, K1, "ClayFighter 63 1/3 [speed_cat1]"),
            R(Slice, "BE", 1024, K1, "All-Star Baseball 2000 [speed_cat1]"),
            R(Slice, "TE", 1024, K1, "1080 Snowboarding [speed_cat1]"),
            R(Slice, "WM", 1024, K2, "WCW Mayhem [speed_cat2]"),
            R(Slice, "EP", 1024, K2, "Episode I Racer [speed_cat2]"),
            R(Slice, "VR", 1024, K2, "Virtual Pool 64 [speed_cat2]"),
            R(Slice, "L2", 1024, K2, "Top Gear Rally 2 [speed_cat2]"),
            R(Slice, "MJ", 1024, K2, "Mahjong 64 [speed_cat2]"),
            R(Slice, "8M", 1024, K2, "Madden Football 64 [speed_cat2]"),
            R(Slice, "WP", 1024, K2, "Wipeout 64 [speed_cat2]"),
            R(Slice, "SC", 1024, K2, "Starshot [speed_cat2]"),
            R(Slice, "LR", 1024, K2, "Lode Runner 3D [speed_cat2]"),
            R(Slice, "9F", 1024, K2, "FIFA 99 [speed_cat2]"),
            R(Slice, "Q2", 1024, K2, "Quake II [speed_cat2]"),
            R(Slice, "QK", 1024, K2, "Quake 64 [speed_cat2]"),
            R(Slice, "BS", 1024, K2, "All-Star Baseball 99 [speed_cat2]"),
            R(Slice, "TP", 1024, K2, "Tetrisphere [speed_cat2]"),
            R(Slice, "SQ", 1024, K2, "StarCraft 64 [speed_cat2]"),
            R(Slice, "SK", 1024, K2, "Snowboard Kids [speed_cat2]"),
            R(Slice, "W4", 1024, "COR64_INGFIX3_BATCH", "WWF No Mercy [ingame_fix3]"),
            R(Slice, "DM", 1024, "COR64_INGFIX3_BATCH", "Doom 64 [ingame_fix3]"),
            R(Slice, "DM", 1024, "COR64_SPDPOLL1_BATCH", "Doom 64 [speed_poll1]"),
            // ---- SliceCert: certified games keep 16 [speed_cat3] ----
            R(SliceCert, "SM", 0, null, ""), R(SliceCert, "KT", 0, null, ""), R(SliceCert, "FX", 0, null, ""),
            R(SliceCert, "ZL", 0, null, ""), R(SliceCert, "WR", 0, null, ""), R(SliceCert, "AL", 0, null, ""),
            R(SliceCert, "DY", 0, null, ""), R(SliceCert, "LB", 0, null, ""), R(SliceCert, "K4", 0, null, ""),
            R(SliceCert, "YS", 0, null, ""), R(SliceCert, "PF", 0, null, ""), R(SliceCert, "GE", 0, null, ""),
            R(SliceCert, "FZ", 0, null, ""), R(SliceCert, "M8", 0, null, ""), R(SliceCert, "N6", 0, null, ""),
            R(SliceCert, "ZS", 0, null, ""), R(SliceCert, "PD", 0, null, ""), R(SliceCert, "DO", 0, null, ""),
            R(SliceCert, "FU", 0, null, ""), R(SliceCert, "B7", 0, null, ""), R(SliceCert, "JF", 0, null, ""),
            R(SliceCert, "RS", 0, null, ""), R(SliceCert, "NA", 0, null, ""), R(SliceCert, "IJ", 0, null, ""),
            R(SliceCert, "WO", 0, null, ""), R(SliceCert, "RE", 0, null, ""), R(SliceCert, "P3", 0, null, ""),
            R(SliceCert, "BC", 0, null, ""), R(SliceCert, "PW", 0, null, ""), R(SliceCert, "MX", 0, null, ""),
            R(SliceExcl, "AI", 0, null, "Midway's Greatest Arcade Hits 1: unimplemented op with 1024"),
            R(SliceExcl, "SY", 0, null, "Scooby-Doo: slower with 1024"),
            // [n64-revive] Roadsters Trophy (RR) row removed: its title_fix3 black boot was the VI_CURRENT wrap at 1024 slices (Video.ViMod).
            // ---- Count scale [catalog_fix2/5, ingame_fix1/3] (all gated by COR64_CATFIX2_COUNTX) ----
            R(CountFixed, "HC", 6, "COR64_VISPFIX2_COUNT", "Hercules at VI cap 6: the Titus licence needs Count >= 5 [visp_fix2]"),
            R(CountFixed, "GX", 2, "COR64_CATFIX5_COUNT", "Gauntlet Legends [catalog_fix5]"),
            R(CountFixed, "GD", 2, "COR64_CATFIX5_COUNT", "Gauntlet Legends [catalog_fix5]"),
            R(CountFixed, "7I", 2, "COR64_INGFIX1_FIFACOUNT", "FIFA Soccer 64 [ingame_fix1]"),
            R(CountFixed, "BQ", 3, "COR64_INGFIX3_BQCOUNT", "BattleTanx: Global Assault [ingame_fix3]"),
            R(CountBase, "BX", 4, null, "BattleTanx [catalog_fix2]"),
            R(CountBase, "BQ", 4, null, "BattleTanx: Global Assault [catalog_fix2]"),
            // ---- Count follows VI speed-up [visp_fix1] (COR64_VISPFIX1_COUNT=0 off / =all every game) ----
            R(ViCountFix, "HC", 0, null, "Hercules"), R(ViCountFix, "BP", 0, null, "Blues Brothers 2000"),
            R(ViCountFix, "BR", 0, null, "Milo's Astro Lanes"), R(ViCountFix, "W4", 0, null, "WWF No Mercy"),
            R(ViCountFix, "DE", 0, null, "Destruction Derby 64"), R(ViCountFix, "CU", 0, null, "Cruis'n USA"),
            R(ViCountFix, "M3", 0, null, "Monster Truck Madness 64"), R(ViCountFix, "DM", 0, null, "Doom 64"),
            // ---- VI speed-up ceiling [visp_fix1] ----
            R(ViCap, "M3", 6, "COR64_VISPFIX1_CAP", "Monster Truck Madness 64"),
            R(ViCap, "DM", 6, "COR64_VISPFIX1_CAP", "Doom 64"),
            R(ViCap, "TO", 3, "COR64_VISPFIX1_CAP", "Toukon Road: Brave Spirits"),
            R(Setting.ViFloor, "TO", 3, "COR64_CLIMB1_FLOOR", "Toukon Road: Brave Spirits: at VI_SPEEDUP 1 the match load after the character select hangs (black, silent, no DP syncs; interpreter too); plays at 3 [n64climb_r1]"),
            R(ViCap, "XO", 1, "COR64_VISPFIX1_CAP", "Cruis'n Exotica"),
            // [visp_fix2] VI-11 hangs past the visp_fix1 screens (FINDINGS: visp_fix2)
            R(ViCap, "HC", 6, "COR64_VISPFIX2_CAP", "Hercules: title never leaves at 9/11"),
            R(ViCap, "TH", 6, "COR64_VISPFIX2_CAP", "Toy Story 2: Etch A Sketch level screen freezes at 11"),
            R(ViCap, "SD", 6, "COR64_VISPFIX2_CAP", "Shadow Man: first level load hangs at 11"),
            R(ViCap, "PM", 3, "COR64_TITLE3_CAP", "Premier Manager 64: D-pad moves dropped/doubled at 6/11 (name entry, team select); squad screen at 3 [title_fix3]"),
            R(ViCap, "SJ", 6, "COR64_TITLE3_CAP", "J.League Tactics Soccer: VS-mode pre-match screen ignores A at 11; match plays at 6 [title_fix3]"),
            R(ViCap, "GL", 1, "COR64_TITLE2_CAP", "Getter Love!!: personality select hangs after the first pick at 6/11; board at 1 [title_fix2]"),
            R(ViCap, "GL", 6, "COR64_VISPFIX2_CAP", "Getter Love!!: intro text freezes at 11"),
            R(ViCap, "IB", 1, "COR64_VISPFIX2_CAP", "Bass Tsuri No.1: freezes at 11, black at 6"),
            R(ViCap, "CU", 6, "COR64_VISPFIX2_CAP", "Cruis'n USA: RDP stops after the car pick at 11"),
            // [title_fix1] short presses/START dropped at 11 (catalog_nav2: not SI/PIF); gameplay reached at 1 (FINDINGS: title_fix1)
            R(ViCap, "YW", 1, "COR64_TITLE1_CAP", "Harvest Moon 64: START ignored at 11; field play at 1"),
            R(ViCap, "FR", 1, "COR64_TITLE1_CAP", "F1 Racing Championship: Select Driver ignores A at 11; race at 1"),
            R(ViCap, "DZ", 1, "COR64_TITLE1_CAP", "Dezaemon 3D: stage black/dialogue only at 11; stage plays at 1"),
            R(ViCap, "KK", 1, "COR64_ACC2_KKCAP", "Knockout Kings 2000: garbage-stripe frames (menus, fight intro, replays) at 11 and 6; clean at 1, ~260% [accuracy1/accuracy2]"),
            R(ViCap, "FU", 1, "COR64_VIDEO1_CAP", "Conker's Bad Fur Day: video slideshow at 11 (gameplay swaps its framebuffer every ~12-25 VIs, 2-5 fps; sound and pace fine), 30 fps at 1; 129-131% realtime at 1 on an i3-7100T [n64-video]"),
            // [n64-vicap] slideshow survey 2026-12-17 (n64release/SLIDESHOW_BASELINE.md): at 11 these games lack the CPU time to finish frames
            R(ViCap, "KT", 1, "COR64_SLIDE1_CAP", "Mario Kart 64: 3-5 fps at 11, 30 at 1; 229-235% cold boot (DIAMOND), 189-235% race states (CORAL) [n64-vicap]"),
            R(ViCap, "AL", 1, "COR64_SLIDE1_CAP", "Super Smash Bros.: 4-10 fps at 11, 60 at 1; 123-130% cold boot (DIAMOND), 110-180% fight states (CORAL) [n64-vicap]"),
            R(ViCap, "ZL", 1, "COR64_SLIDE1_CAP", "Ocarina of Time: 1-2 fps at 11, 20 at 1; 168% cold boot (DIAMOND), 176-204% field states (CORAL) [n64-vicap]"),
            R(ViCap, "ZS", 1, "COR64_SLIDE1_CAP", "Majora's Mask: 6-8 fps at 11, 20 at 1; 189-197% cold boot (DIAMOND), 160-178% states (CORAL) [n64-vicap]"),
            R(ViCap, "BK", 1, "COR64_SLIDE1_CAP", "Banjo-Kazooie: 5-6 fps at 11, 30 at 1 (3 gives ~20-28); 289-369% cold boot (DIAMOND), 217-254% states (CORAL) [n64-vicap]"),
            R(ViCap, "B7", 1, "COR64_SLIDE1_CAP", "Banjo-Tooie: 0-7 fps at 11 (picture stops in one scene), 30 at 1; 280% cold boot (DIAMOND), 128-140% states (CORAL) [n64-vicap]"),
            R(ViCap, "DO", 1, "COR64_SLIDE1_CAP", "Donkey Kong 64: 0-1 fps at 11 and picture stops at 3 in one scene, 30 at 1; 126% cold boot (DIAMOND), 85-135% states (CORAL) [n64-vicap]"),
            R(ViCap, "FX", 1, "COR64_SLIDE1_CAP", "Star Fox 64: 3-4 fps at 11, 30 at 1 (3 gives ~18-21); 273% cold boot (SAPPHIRE), 193-210% states (CORAL) [n64-vicap]"),
            R(ViCap, "DY", 1, "COR64_SLIDE1_CAP", "Diddy Kong Racing: 4-6 fps at 11, 30 at 1 (15 at 3); 203-208% cold boot (EMERALD) [n64-vicap]"),
            R(ViCap, "GE", 1, "COR64_SLIDE1_CAP", "GoldenEye 007: ~1.5 fps at 11, ~45 at 1 (14 at 3); 109-112% cold boot (EMERALD), 143-146% (DIAMOND) [n64-vicap]"),
            R(ViCap, "PD", 3, "COR64_SLIDE1_CAP", "Perfect Dark: ~6 fps at 11 (menus), 30 at 3; 151-152% at 3, 91% at 2, 66-67% at 1 cold boot (DIAMOND) [n64-vicap]"),
            R(ViCap, "LB", 1, "COR64_SLIDE1_CAP", "Mario Party: title freezes at 11, 30 fps at 1 (21 at 3); 130% cold boot (SAPPHIRE) [n64-vicap]"),
            R(ViCap, "MW", 1, "COR64_SLIDE1_CAP", "Mario Party 2: ~7 fps at 11, 30 at 1; 212% cold boot (SAPPHIRE) [n64-vicap]"),
            R(ViCap, "MV", 1, "COR64_SLIDE1_CAP", "Mario Party 3: ~14 fps at 11 (half rate), 30 at 1; 275% cold boot (SAPPHIRE) [n64-vicap]"),
            R(ViCap, "WR", 1, "COR64_SLIDE1_CAP", "Wave Race 64: 6-20 fps at 11 (unsteady), 20 at 1; 255% cold boot (SAPPHIRE) [n64-vicap]"),
            R(ViCap, "FZ", 1, "COR64_SLIDE1_CAP", "F-Zero X: ~46 fps at 11, 60 at 1; 318-350% cold boot (OPAL) [n64-vicap]"),
            R(ViCap, "M8", 3, "COR64_SLIDE1_CAP", "Mario Tennis: ~4 fps at 11, 30 at 3 and 1; 129-138% at 3, 90% at 1 cold boot (DIAMOND) [n64-vicap]"),
            // [n64-r6] COR64_R6_EPCLOCK=1 (opt-in): Racer at speed-up 2. Count runs 1 tick per CPU step and a VI field is
            // 93.75M/60/speed-up steps, so Count per VI = 1.5625M/speed-up: 2x hardware (781250) at 1, 0.67x at 3, exact at 2.
            // The race clock follows Count (0:11.99 -> 1:11.98 at 1, -> 0:32.01 at 3 over the same 1800 VIs); 2 is the only
            // integer cap where it runs at hardware pace. Row order: this one shadows the cap-3 row below.
            // [n64-r7] default ON after a gameplay hash check (n64slow/r7_racer.md); COR64_R7_EPCLOCK=0 = the old cap 3 (opt-out).
            // [n64-r6] COR64_R6_F1CAP: F-1 World Grand Prix (NFWE) menus at speed-up 1. At 11 the menus after the title
            // come out black with half-drawn red tile backdrops (SAPPHIRE, parallel-rdp); at 1 the attract races and the menus draw.
            // Speed at 1: 145% realtime (SAPPHIRE bench cold boot 3600 VIs, n64-r7; the old "315%" QUARTZ survey figure was not reproduced).
            // [n64-r8] default ON after a gameplay hash check (n64slow/r8_f1.md); COR64_R6_F1CAP=0 = the old speed-up 11 (opt-out).
            R(ViCap, "FW", 1, "COR64_R6_F1CAP", "F-1 World Grand Prix: black/half-drawn menus at 11, drawn at 1; 145% at 1 [n64-r6, default since n64-r8]"),
            R(ViCap, "EP", 2, "COR64_R7_EPCLOCK", "Star Wars Episode I Racer: speed-up 2 = hardware Count per VI (race clock pace) [n64-r6, default since n64-r7]"),
            R(ViCap, "EP", 3, "COR64_SLIDE1_CAP", "Star Wars Episode I Racer: ~16 fps at 11, ~55 at 3, 60 at 1; 262-266% at 3, 96% at 1 cold boot (DIAMOND) [n64-vicap]"),
            R(ViCap, "TE", 1, "COR64_SLIDE1_CAP", "1080 Snowboarding: boot not finished after 9000 VIs at 11, 15 fps (select level) at 1 and 3; 150% cold boot (OPAL) [n64-vicap]"),
            R(ViCap, "PF", 3, "COR64_SLIDE1_CAP", "Pokemon Snap: ~33 fps at 11, ~58 at 3 and 1; 108-120% at 3, 75-116% at 1 cold boot (DIAMOND) [n64-vicap]"),
            R(ViCap, "JF", 1, "COR64_SLIDE1_CAP", "Jet Force Gemini: 2-5 fps at 11 in gameplay (Goldwood, jumpship), 30 at 1 (11-20 at 3); 350-354% cold boot (DIAMOND) [n64-vicap2]"),
            R(ViCap, "K4", 1, "COR64_SLIDE1_CAP", "Kirby 64: ~8 fps at 11 (Pop Star 1-1), 30 at 1; 158% cold boot (DIAMOND) [n64-vicap2]"),
            R(ViCap, "MQ", 1, "COR64_SLIDE1_CAP", "Paper Mario: 5-8 fps at 11 (Peach's castle, Mario's house), 30 at 1; 390-391% cold boot (DIAMOND) [n64-vicap2]"),
            R(ViCap, "SM", 1, "COR64_SLIDE1_CAP", "Super Mario 64: ~11 fps at 11 (castle), 30 at 1; 182% cold boot (DIAMOND) [n64-vicap2]"),
            R(ViCap, "RE", 1, "COR64_SLIDE1_CAP", "Resident Evil 2: ~5 fps at 11, 30 at 1; 269-274% cold boot (DIAMOND) [n64-vicap2]"),
            R(ViCap, "BC", 1, "COR64_SLIDE1_CAP", "Blast Corps: ~6 fps at 11, 30 at 1; 107-108% cold boot (DIAMOND) [n64-vicap2]"),
            R(ViCap, "MX", 1, "COR64_SLIDE1_CAP", "Excitebike 64: 2.5-5 fps at 11 (race), 30 at 1; 571-573% cold boot (DIAMOND) [n64-vicap2]"),
            R(ViCap, "PW", 1, "COR64_SLIDE1_CAP", "Pilotwings 64: ~2 fps at 11 (in flight), 30 at 1; 122-125% cold boot (EMERALD) [n64-vicap2]"),
            R(ViCap, "TU", 1, "COR64_SLIDE1_CAP", "Turok: 5-8 fps at 11, 30 at 1; 216-217% cold boot (EMERALD) [n64-vicap2]"),
            R(ViCap, "T2", 1, "COR64_SLIDE1_CAP", "Turok 2: 2-6 fps at 11, 15-30 at 1; 317-320% cold boot (EMERALD) [n64-vicap2]"),
            R(ViCap, "D3", 1, "COR64_SLIDE1_CAP", "Castlevania: 2-12 fps at 11, 30 at 1; 500% cold boot (EMERALD) [n64-vicap2]"),
            R(ViCap, "BM", 1, "COR64_SLIDE1_CAP", "Bomberman 64: ~4 fps at 11, 27-30 at 1; 415-461% cold boot (EMERALD) [n64-vicap2]"),
            R(ViCap, "TF", 1, "COR64_SLIDE1_CAP", "Tony Hawk's Pro Skater: 7-15 fps at 11, 30 at 1; 682-692% cold boot (EMERALD) [n64-vicap2]"),
            R(ViCap, "OB", 1, "COR64_SLIDE1_CAP", "Ogre Battle 64: ~3 fps at 11 (story scene), 15 at 1; 385-386% cold boot (EMERALD) [n64-vicap2]"),
            // [n64-vicap3] cold-boot survey (slideshow_pass3_survey.md): cap 1 where speed-up 1 ran >=130%, else 3; gameplay not yet checked
            R(ViCap, "TC", 1, "COR64_SLIDE1_CAP", "64 Trump Collection - Alice no Wakuwaku Trump World: 9.6 fps at 11, 60.0 at 1; 257% at 11, 105% at 1 cold boot; gameplay 59.7 fps 143% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "TW", 1, "COR64_SLIDE1_CAP", "64 de Hakken!! Tamagotchi Minna de Tamagotchi World: 19.6 fps at 11, 60.0 at 1; 612% at 11, 467% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "SA", 2, "COR64_SLIDE1_CAP", "AeroFighters Assault: 1.8 fps at 11, 37.0 at 1; 683% at 11, 116% at 1 cold boot; gameplay (U dump): 30 fps 128% at 2, 96% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "ER", 2, "COR64_SLIDE1_CAP", "AeroFighters Assault (U): regional id of the SA row, same cap; id checked unique across the 353-archive library; gameplay 30 fps 128% at 2, 96% at 1 (DIAMOND-class) [n64-vicap3, region ids, gameplay check]"),
            R(ViCap, "BS", 1, "COR64_SLIDE1_CAP", "All-Star Baseball '99: 5.5 fps at 11, 50.0 at 1; 713% at 11, 314% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "BE", 1, "COR64_SLIDE1_CAP", "All-Star Baseball 2000: 5.5 fps at 11, 50.0 at 1; 759% at 11, 473% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "AS", 1, "COR64_SLIDE1_CAP", "All-Star Baseball 2001: 5.4 fps at 11, 60.0 at 1; 686% at 11, 221% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "AR", 3, "COR64_SLIDE1_CAP", "Armorines - Project S.W.A.R.M.: 6.5 fps at 11, 22.8 at 1; 494% at 11, 123% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "32", 1, "COR64_SLIDE1_CAP", "Army Men - Sarge's Heroes 2: 16.6 fps at 11, 60.0 at 1; 828% at 11, 525% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "LC", 1, "COR64_SLIDE1_CAP", "Automobili Lamborghini: 4.5 fps at 11, 33.3 at 1; 581% at 11, 208% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "B4", 1, "COR64_SLIDE1_CAP", "Bassmasters 2000: 9.8 fps at 11, 30.0 at 1; 479% at 11, 330% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "MU", 1, "COR64_SLIDE1_CAP", "Big Mountain 2000: 9.8 fps at 11, 30.0 at 1; 903% at 11, 623% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "SN", 1, "COR64_SLIDE1_CAP", "Big Mountain 2000 (J, Snow Speeder): regional id of the MU row, same cap; id checked unique across the 353-archive library [n64-vicap3, region ids]"),
            R(ViCap, "BH", 1, "COR64_SLIDE1_CAP", "Body Harvest: 3.6 fps at 11, 16.7 at 1; 967% at 11, 258% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "BY", 1, "COR64_SLIDE1_CAP", "Bug's Life, A: 3.3 fps at 11, 13.7 at 1; 614% at 11, 427% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "CL", 1, "COR64_SLIDE1_CAP", "California Speed: 12.0 fps at 11, 30.0 at 1; 724% at 11, 598% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "CD", 1, "COR64_SLIDE1_CAP", "Carmageddon 64: 12.5 fps at 11, 50.0 at 1; 529% at 11, 142% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "D4", 1, "COR64_SLIDE1_CAP", "Castlevania - Legacy of Darkness: 5.2 fps at 11, 24.5 at 1; 520% at 11, 241% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "CT", 1, "COR64_SLIDE1_CAP", "Chameleon Twist: 0.0 fps at 11, 25.0 at 1; 2365% at 11, 465% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "PK", 1, "COR64_SLIDE1_CAP", "Chou Kuukan Night Pro Yakyuu King: 10.0 fps at 11, 30.0 at 1; 751% at 11, 467% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "C2", 1, "COR64_SLIDE1_CAP", "Clay Fighter - Sculptor's Cut: 2.2 fps at 11, 43.1 at 1; 466% at 11, 181% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "CF", 1, "COR64_SLIDE1_CAP", "Clay Fighter 63 1-3: 5.2 fps at 11, 50.0 at 1; 567% at 11, 163% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "CC", 2, "COR64_SLIDE1_CAP", "Command & Conquer: 3.3 fps at 11, 25.6 at 1; 686% at 11, 130% at 1 cold boot; gameplay 32 fps 152% at 2, 76% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "CW", 1, "COR64_SLIDE1_CAP", "Cruis'n World: 5.5 fps at 11, 25.0 at 1; 931% at 11, 232% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "DF", 1, "COR64_SLIDE1_CAP", "Dance Dance Revolution - Disney Dancing Museum: 7.2 fps at 11, 27.8 at 1; 583% at 11, 309% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "DK", 1, "COR64_SLIDE1_CAP", "Dark Rift: 3.6 fps at 11, 50.0 at 1; 1252% at 11, 251% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "D6", 1, "COR64_SLIDE1_CAP", "Densha de Go! 64: 3.8 fps at 11, 20.0 at 1; 1041% at 11, 274% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "DA", 1, "COR64_SLIDE1_CAP", "Derby Stallion 64: 0.0 fps at 11, 8.6 at 1; 1076% at 11, 452% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "TA", 1, "COR64_SLIDE1_CAP", "Disney's Tarzan: 9.6 fps at 11, 23.7 at 1; 603% at 11, 498% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "DN", 1, "COR64_SLIDE1_CAP", "Duke Nukem 64: 0.7 fps at 11, 12.6 at 1; 1645% at 11, 376% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "WI", 1, "COR64_SLIDE1_CAP", "ECW Hardcore Revolution: 4.0 fps at 11, 50.0 at 1; 1308% at 11, 433% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "EL", 2, "COR64_SLIDE1_CAP", "Elmo's Letter Adventure: 1.2 fps at 11, 50.4 at 1; 892% at 11, 152% at 1 cold boot; gameplay 24 fps 178% at 2, 88% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "EN", 2, "COR64_SLIDE1_CAP", "Elmo's Number Journey: 1.1 fps at 11, 48.0 at 1; 892% at 11, 117% at 1 cold boot; gameplay 20 fps 174% at 2, 91% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "G2", 1, "COR64_SLIDE1_CAP", "Extreme-G XG2: 0.3 fps at 11, 25.0 at 1; 894% at 11, 179% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "8I", 2, "COR64_SLIDE1_CAP", "FIFA - Road to World Cup 98: 4.3 fps at 11, 31.0 at 1; 630% at 11, 93% at 1 cold boot; gameplay 25 fps 120% at 2, 79% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "9F", 2, "COR64_SLIDE1_CAP", "FIFA 99: 4.1 fps at 11, 40.5 at 1; 737% at 11, 73% at 1 cold boot; gameplay 25 fps 124% at 2, 69% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "7I", 2, "COR64_SLIDE1_CAP", "FIFA Soccer 64: 5.9 fps at 11, 22.4 at 1; 612% at 11, 147% at 1 cold boot; gameplay 25 fps 142% at 2, 76% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "FG", 1, "COR64_SLIDE1_CAP", "Fighter Destiny 2: 7.8 fps at 11, 30.0 at 1; 909% at 11, 430% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "FY", 1, "COR64_SLIDE1_CAP", "Fighter Destiny 2 (J, Kakutou Denshou - F-Cup Maniax): regional id of the FG row, same cap; id checked unique across the 353-archive library [n64-vicap3, region ids]"),
            R(ViCap, "KA", 1, "COR64_SLIDE1_CAP", "Fighter's Destiny: 5.2 fps at 11, 23.8 at 1; 833% at 11, 451% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "IR", 1, "COR64_SLIDE1_CAP", "Fire Electric Pen: 7.3 fps at 11, 41.9 at 1; 1296% at 11, 356% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "FO", 1, "COR64_SLIDE1_CAP", "Forsaken 64: 2.6 fps at 11, 10.7 at 1; 929% at 11, 529% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "F9", 1, "COR64_SLIDE1_CAP", "Fox Sports College Hoops '99: 7.4 fps at 11, 17.6 at 1; 452% at 11, 169% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "X3", 1, "COR64_SLIDE1_CAP", "Gex 3 - Deep Cover Gecko: 4.3 fps at 11, 25.0 at 1; 850% at 11, 211% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "X2", 1, "COR64_SLIDE1_CAP", "Gex 64 - Enter the Gecko: 3.5 fps at 11, 25.0 at 1; 925% at 11, 219% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "GV", 1, "COR64_SLIDE1_CAP", "Glover: 1.7 fps at 11, 25.0 at 1; 798% at 11, 391% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "G6", 1, "COR64_SLIDE1_CAP", "Goemon's Great Adventure: 19.4 fps at 11, 54.1 at 1; 706% at 11, 528% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "GM", 1, "COR64_SLIDE1_CAP", "Goemon's Great Adventure (U/E, incl. Mystical Ninja 2 (E)): regional id of the G6 row, same cap; id checked unique across the 353-archive library [n64-vicap3, region ids]"),
            R(ViCap, "PG", 1, "COR64_SLIDE1_CAP", "Hey You, Pikachu!: 5.9 fps at 11, 60.0 at 1; 483% at 11, 176% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "HV", 1, "COR64_SLIDE1_CAP", "Hybrid Heaven: 3.6 fps at 11, 23.6 at 1; 693% at 11, 127% at 1 cold boot; gameplay 60 fps 107% at 1 (borderline; 30 fps 124% at 2) (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "HY", 1, "COR64_SLIDE1_CAP", "Hybrid Heaven (J): regional id of the HV row, same cap; id checked unique across the 353-archive library; follows HV (DIAMOND-class) [n64-vicap3, region ids, gameplay check]"),
            R(ViCap, "IM", 1, "COR64_SLIDE1_CAP", "Ide Yosuke no Mahjong Juku: 7.2 fps at 11, 22.2 at 1; 646% at 11, 334% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "IJ", 1, "COR64_SLIDE1_CAP", "Indiana Jones and the Infernal Machine: 2.2 fps at 11, 29.0 at 1; 482% at 11, 136% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "IC", 3, "COR64_SLIDE1_CAP", "Indy Racing 2000: 3.2 fps at 11, 29.8 at 1; 645% at 11, 95% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "3H", 1, "COR64_SLIDE1_CAP", "International Track & Field 2000: 9.2 fps at 11, 22.3 at 1; 780% at 11, 282% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "DS", 1, "COR64_SLIDE1_CAP", "J.League Dynamite Soccer 64: 5.6 fps at 11, 26.4 at 1; 611% at 11, 278% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "JL", 1, "COR64_SLIDE1_CAP", "J.League Live 64: 8.6 fps at 11, 60.0 at 1; 802% at 11, 256% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "CO", 1, "COR64_SLIDE1_CAP", "Jeremy McGrath Supercross 2000: 4.6 fps at 11, 47.5 at 1; 867% at 11, 172% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "P4", 1, "COR64_SLIDE1_CAP", "Jikkyou Powerful Pro Yakyuu 4: 8.2 fps at 11, 31.0 at 1; 795% at 11, 440% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "KI", 1, "COR64_SLIDE1_CAP", "Killer Instinct Gold: 0.0 fps at 11, 23.3 at 1; 825% at 11, 180% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "64", 1, "COR64_SLIDE1_CAP", "Kira to Kaiketsu! 64 Tanteidan: 0.0 fps at 11, 60.0 at 1; 1127% at 11, 250% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "KE", 1, "COR64_SLIDE1_CAP", "Knife Edge - Nose Gunner: 3.2 fps at 11, 50.0 at 1; 695% at 11, 246% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "LG", 1, "COR64_SLIDE1_CAP", "LEGO Racers: 13.2 fps at 11, 50.0 at 1; 1049% at 11, 241% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "LL", 1, "COR64_SLIDE1_CAP", "Last Legion UX: 0.0 fps at 11, 27.6 at 1; 1811% at 11, 296% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "LR", 2, "COR64_SLIDE1_CAP", "Lode Runner 3-D: 3.6 fps at 11, 50.0 at 1; 511% at 11, 143% at 1 cold boot; 60 fps 123% at 2, 77% at 1 (stage-select hub) (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "ME", 1, "COR64_SLIDE1_CAP", "Mace - The Dark Age: 1.5 fps at 11, 15.2 at 1; 734% at 11, 218% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "MD", 2, "COR64_SLIDE1_CAP", "Madden NFL 2000: 0.1 fps at 11, 53.1 at 1; 1163% at 11, 146% at 1 cold boot; gameplay 26 fps 148% at 2, 91% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "FL", 2, "COR64_SLIDE1_CAP", "Madden NFL 2001: 0.0 fps at 11, 42.4 at 1; 1124% at 11, 152% at 1 cold boot; gameplay 31 fps 153% at 2, 99% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "2M", 2, "COR64_SLIDE1_CAP", "Madden NFL 2002: 0.1 fps at 11, 52.7 at 1; 1254% at 11, 142% at 1 cold boot; gameplay 20 fps 140% at 2, 97% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "9M", 1, "COR64_SLIDE1_CAP", "Madden NFL 99: 7.6 fps at 11, 27.0 at 1; 865% at 11, 397% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "MH", 1, "COR64_SLIDE1_CAP", "Mahjong Hourouki Classic: 10.7 fps at 11, 30.0 at 1; 1069% at 11, 417% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "KG", 1, "COR64_SLIDE1_CAP", "Major League Baseball Featuring Ken Griffey Jr.: 3.7 fps at 11, 25.3 at 1; 722% at 11, 180% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "ML", 1, "COR64_SLIDE1_CAP", "Mickey's Speedway USA: 3.3 fps at 11, 25.2 at 1; 780% at 11, 400% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "V3", 1, "COR64_SLIDE1_CAP", "Micro Machines 64 Turbo: 2.8 fps at 11, 25.0 at 1; 965% at 11, 255% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "MI", 1, "COR64_SLIDE1_CAP", "Mission Impossible: 2.2 fps at 11, 13.4 at 1; 940% at 11, 289% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "M4", 1, "COR64_SLIDE1_CAP", "Mortal Kombat 4: 13.2 fps at 11, 37.1 at 1; 654% at 11, 278% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "MK", 1, "COR64_SLIDE1_CAP", "Mortal Kombat Trilogy: 7.9 fps at 11, 29.7 at 1; 527% at 11, 331% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "P9", 1, "COR64_SLIDE1_CAP", "Ms. Pac-Man - Maze Madness: 10.0 fps at 11, 60.0 at 1; 778% at 11, 198% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "OF", 1, "COR64_SLIDE1_CAP", "Off Road Challenge: 5.5 fps at 11, 50.0 at 1; 1051% at 11, 455% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "HN", 1, "COR64_SLIDE1_CAP", "Olympic Hockey Nagano '98: 4.4 fps at 11, 25.0 at 1; 911% at 11, 371% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "PX", 1, "COR64_SLIDE1_CAP", "Polaris SnoCross: 9.2 fps at 11, 20.0 at 1; 540% at 11, 262% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "PQ", 1, "COR64_SLIDE1_CAP", "Powerpuff Girls, The - Chemical X-Traction: 15.8 fps at 11, 60.0 at 1; 802% at 11, 568% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "KR", 1, "COR64_SLIDE1_CAP", "Rakuga Kids: 3.5 fps at 11, 29.9 at 1; 886% at 11, 250% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "RA", 1, "COR64_SLIDE1_CAP", "Rally Challenge 2000: 8.8 fps at 11, 30.0 at 1; 1549% at 11, 567% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "WQ", 1, "COR64_SLIDE1_CAP", "Rally Challenge 2000 (U): regional id of the RA row, same cap; id checked unique across the 353-archive library [n64-vicap3, region ids]"),
            R(ViCap, "RT", 1, "COR64_SLIDE1_CAP", "Rat Attack: 9.1 fps at 11, 50.0 at 1; 641% at 11, 222% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "RO", 1, "COR64_SLIDE1_CAP", "Road Rash 64: 4.0 fps at 11, 48.4 at 1; 878% at 11, 311% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "RR", 1, "COR64_SLIDE1_CAP", "Roadsters Trophy: 11.0 fps at 11, 50.0 at 1; 564% at 11, 176% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "RX", 1, "COR64_SLIDE1_CAP", "Robotron 64: 6.8 fps at 11, 49.6 at 1; 769% at 11, 196% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "R2", 1, "COR64_SLIDE1_CAP", "Rush 2 - Extreme Racing USA: 4.1 fps at 11, 25.0 at 1; 802% at 11, 352% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "SF", 1, "COR64_SLIDE1_CAP", "San Francisco Rush - Extreme Racing: 0.0 fps at 11, 25.0 at 1; 955% at 11, 359% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "RU", 1, "COR64_SLIDE1_CAP", "San Francisco Rush 2049: 1.7 fps at 11, 25.0 at 1; 778% at 11, 212% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "S2", 1, "COR64_SLIDE1_CAP", "Sim City 2000: 10.0 fps at 11, 30.0 at 1; 737% at 11, 407% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "K2", 1, "COR64_SLIDE1_CAP", "Snowboard Kids 2: 0.0 fps at 11, 19.5 at 1; 682% at 11, 723% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "PR", 1, "COR64_SLIDE1_CAP", "South Park Rally: 0.8 fps at 11, 50.0 at 1; 755% at 11, 153% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "SV", 1, "COR64_SLIDE1_CAP", "Space Station Silicon Valley: 8.9 fps at 11, 46.9 at 1; 794% at 11, 545% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "S6", 1, "COR64_SLIDE1_CAP", "Star Soldier - Vanishing Earth: 5.8 fps at 11, 18.4 at 1; 685% at 11, 286% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "SW", 3, "COR64_SLIDE1_CAP", "Star Wars - Shadows of the Empire: 13.4 fps at 11, 50.0 at 1; 520% at 11, 88% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "SC", 1, "COR64_SLIDE1_CAP", "Starshot - Space Circus Fever: 5.9 fps at 11, 43.3 at 1; 561% at 11, 299% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "SS", 1, "COR64_SLIDE1_CAP", "Super Robot Spirits: 0.3 fps at 11, 36.2 at 1; 812% at 11, 591% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "SX", 1, "COR64_SLIDE1_CAP", "Supercross 2000: 0.0 fps at 11, 11.4 at 1; 420% at 11, 181% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "TP", 2, "COR64_SLIDE1_CAP", "Tetrisphere: 2.1 fps at 11, 38.0 at 1; 1024% at 11, 173% at 1 cold boot; gameplay 16 fps 117% at 2, 75% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "T9", 1, "COR64_SLIDE1_CAP", "Tigger's Honey Hunt: 12.0 fps at 11, 47.6 at 1; 620% at 11, 465% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "RC", 1, "COR64_SLIDE1_CAP", "Top Gear Overdrive: 14.2 fps at 11, 50.0 at 1; 423% at 11, 276% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "TK", 1, "COR64_SLIDE1_CAP", "Turok 3 - Shadow of Oblivion: 10.3 fps at 11, 24.2 at 1; 555% at 11, 256% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "SB", 3, "COR64_SLIDE1_CAP", "Twisted Edge Extreme Snowboarding: 6.8 fps at 11, 27.6 at 1; 487% at 11, 138% at 1 cold boot; gameplay 30 fps at 1/2/3, 83/90/92%: heavy, none reach 100% (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "VR", 1, "COR64_SLIDE1_CAP", "Virtual Pool 64: 1.1 fps at 11, 18.1 at 1; 571% at 11, 125% at 1 cold boot; gameplay 55 fps 112% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "VP", 1, "COR64_SLIDE1_CAP", "Virtual Pro Wrestling 64: 14.8 fps at 11, 30.0 at 1; 355% at 11, 207% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "WV", 2, "COR64_SLIDE1_CAP", "WCW Backstage Assault: 0.1 fps at 11, 60.0 at 1; 496% at 11, 109% at 1 cold boot; gameplay 29 fps 168% at 2, 96% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "WM", 2, "COR64_SLIDE1_CAP", "WCW Mayhem: 0.2 fps at 11, 33.1 at 1; 1054% at 11, 112% at 1 cold boot; gameplay 37 fps 146% at 2, 71% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "TI", 1, "COR64_SLIDE1_CAP", "WWF Attitude: 5.4 fps at 11, 48.5 at 1; 1432% at 11, 528% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "WA", 1, "COR64_SLIDE1_CAP", "War Gods: 0.0 fps at 11, 13.5 at 1; 1384% at 11, 265% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "W8", 1, "COR64_SLIDE1_CAP", "Wayne Gretzky's 3D Hockey '98: 6.7 fps at 11, 50.0 at 1; 775% at 11, 201% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "WG", 1, "COR64_SLIDE1_CAP", "Wayne Gretzky's 3D Hockey: 6.3 fps at 11, 25.0 at 1; 789% at 11, 421% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "WT", 1, "COR64_SLIDE1_CAP", "Wetrix: 3.0 fps at 11, 50.0 at 1; 952% at 11, 194% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "WF", 1, "COR64_SLIDE1_CAP", "Wheel of Fortune: 4.4 fps at 11, 15.1 at 1; 739% at 11, 119% at 1 cold boot; gameplay 12 fps 120% at 1 (DIAMOND-class) [n64-vicap3, cold-boot survey, gameplay check]"),
            R(ViCap, "WD", 1, "COR64_SLIDE1_CAP", "WinBack - Covert Operations: 0.9 fps at 11, 26.2 at 1; 1030% at 11, 309% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "WP", 1, "COR64_SLIDE1_CAP", "Wipeout 64: 0.1 fps at 11, 50.0 at 1; 1501% at 11, 212% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "J2", 1, "COR64_SLIDE1_CAP", "Wonder Project J2: 14.9 fps at 11, 60.0 at 1; 730% at 11, 257% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            R(ViCap, "8W", 1, "COR64_SLIDE1_CAP", "World Cup 98: 2.0 fps at 11, 18.6 at 1; 673% at 11, 152% at 1 cold boot [n64-vicap3, cold-boot survey]"),
            // ---- Poll-loop skip [speed_poll1/2, speed_cat4] (COR64_SPDPOLL1=0 off / =all every cart) ----
            R(PollSkip, "DM", 0, null, "Doom 64 [speed_poll1]"), R(PollSkip, "SK", 0, null, "Snowboard Kids [speed_poll1]"),
            R(PollSkip, "QK", 0, null, "Quake 64 [speed_poll1]"),
            R(PollSkip, "SW", 0, "COR64_SPDCAT6_POLL", "Shadows of the Empire [speed_cat6]"), R(PollSkip, "C2", 0, "COR64_SPDCAT6_POLL", "ClayFighter SC [speed_cat6]"),
            R(PollSkip, "MO", 0, "COR64_SPDCAT7_POLL", "Monopoly [speed_cat7]"),
            R(PollSkip, "HX", 0, P2, "Hexen"), R(PollSkip, "B4", 0, P2, ""), R(PollSkip, "BF", 0, P2, ""), R(PollSkip, "CF", 0, P2, ""),
            R(PollSkip, "DA", 0, P2, ""), R(PollSkip, "9F", 0, P2, ""), R(PollSkip, "8I", 0, P2, ""), R(PollSkip, "7I", 0, P2, ""),
            R(PollSkip, "FF", 0, P2, ""), R(PollSkip, "GN", 0, P2, ""), R(PollSkip, "YW", 0, P2, ""), R(PollSkip, "JL", 0, P2, ""),
            R(PollSkip, "JO", 0, P2, ""), R(PollSkip, "LR", 0, P2, ""), R(PollSkip, "8M", 0, P2, ""), R(PollSkip, "9M", 0, P2, ""),
            R(PollSkip, "OF", 0, P2, ""), R(PollSkip, "Q2", 0, P2, ""), R(PollSkip, "RK", 0, P2, ""), R(PollSkip, "SQ", 0, P2, ""),
            R(PollSkip, "SC", 0, P2, ""), R(PollSkip, "VR", 0, P2, ""), R(PollSkip, "WV", 0, P2, ""), R(PollSkip, "W3", 0, P2, ""),
            R(PollSkip, "AD", 0, P2, ""),
            R(PollSkip, "AC", 0, C4, ""), R(PollSkip, "ZO", 0, C4, ""), R(PollSkip, "HF", 0, C4, ""), R(PollSkip, "MD", 0, C4, ""),
            R(PollSkip, "FL", 0, C4, ""), R(PollSkip, "2M", 0, C4, ""), R(PollSkip, "MP", 0, C4, ""), R(PollSkip, "MI", 0, C4, ""),
            R(PollSkip, "MK", 0, C4, ""), R(PollSkip, "PU", 0, C4, ""), R(PollSkip, "2P", 0, C4, ""), R(PollSkip, "RD", 0, C4, ""),
            R(PollSkip, "22", 0, C4, ""), R(PollSkip, "SW", 0, C4, ""), R(PollSkip, "SX", 0, C4, ""), R(PollSkip, "TX", 0, C4, ""),
            R(PollSkip, "3P", 0, C4, ""), R(PollSkip, "SB", 0, C4, ""), R(PollSkip, "WF", 0, C4, ""), R(PollSkip, "WD", 0, C4, ""),
            R(PollSkip, "8W", 0, C4, ""),
            R(PollLong, "DM", 0, null, "Doom 64 [speed_poll2]"),
            R(Setting.ViLineWait, "RR", unchecked((int)0x80001DE8u), "COR64_SPDCAT9_VIWAIT", "Roadsters Trophy [speed_cat9]"),
            // ---- append new rows above this line, inside their setting's block ----
        };

        static readonly Dictionary<string, bool> s_Flags = new();
        static bool FlagOn(string flag) {
            if (flag == null) return true;
            lock (s_Flags) {
                if (s_Flags.TryGetValue(flag, out var on)) return on;
                on = true;
                // [n64-r6] a "?" prefix marks an opt-in gate: the row is on only when that variable is "1" (default off)
                foreach (var f in flag.Split('+'))
                    if (f.StartsWith("?") ? Environment.GetEnvironmentVariable(f.Substring(1)) != "1" : Environment.GetEnvironmentVariable(f) == "0") on = false;
                s_Flags[flag] = on; return on;
            }
        }

        /// <summary>Middle two letters of a game code (null when too short).</summary>
        public static string Id(string gameCode) => gameCode == null || gameCode.Length < 3 ? null : gameCode.Substring(1, 2);

        /// <summary>First enabled row for (setting, id).</summary>
        public static bool TryGet(Setting s, string id, out int value) {
            if (id != null)
                foreach (var r in Rows)
                    if (r.Setting == s && r.Id == id && FlagOn(r.Flag)) { value = r.Value; return true; }
            value = 0; return false;
        }
        public static bool Has(Setting s, string id) => TryGet(s, id, out _);
    }
}
