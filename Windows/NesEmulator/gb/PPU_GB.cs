using System;
using System.IO;

namespace NesEmulator.Gb;

/// <summary>
/// Game Boy / Game Boy Color picture processor, dot accurate. Each line runs OAM scan, then a pixel-FIFO
/// drawing phase (background/window fetcher feeding an 8-pixel FIFO, objects fetched into their own FIFO and
/// stalling the output as they are met), then HBlank; STAT, LY/LYC, interrupts and CPU access blocking follow
/// the documented per-dot timeline. Written from Pan Docs ("Rendering", "Pixel FIFO", "STAT", "Palettes"),
/// the GBEDG PPU notes and The Cycle-Accurate Game Boy Docs.
///
/// Timing frame: <c>dot</c> counts dots since LY last changed. The board ticks a whole M-cycle and then lets
/// the CPU access the bus, so an access sees the state after that M-cycle's dots. In that frame, per line:
/// dot 0 LY changes (STAT still reads mode 0), dot 4 STAT reads mode 2 (or 1 on line 144), drawing starts at
/// dot 78 (VRAM reads lock), STAT reads mode 3 from dot 84, the last pixel leaves the FIFO at 250 + SCX&amp;7 +
/// window/object penalties (HBlank interrupt) and STAT reads mode 0 three dots later. Colours are looked up
/// in a palette stage 5 dots behind the FIFO. The interrupt side leads STAT: the OAM-scan interrupt comes
/// at dot 452 of the line before, LY=LYC and VBlank at 454. Calibrated against gbmicrotest, Mooneye and the
/// Mealybug Tearoom mid-scanline tests.
/// </summary>
public sealed class PPU_GB
{
    public const int Width = 160, Height = 144, DotsPerLine = 456, Lines = 154;

    public readonly GbModel Model;
    /// <summary>CGB hardware running a DMG game: DMG registers, colour from the compatibility palettes.</summary>
    public bool CompatMode { get; set; }
    private bool Cgb => Model == GbModel.Cgb && !CompatMode;

    public readonly byte[] Vram = new byte[0x4000];      // 2 banks on CGB
    public readonly byte[] Oam = new byte[0xA0];
    /// <summary>CGB (revisions up to C, the one emulated): $FEA0-$FEFF is memory behind the same blocking as OAM, with address
    /// bits 3 and 4 not decoded (24 distinct bytes, each seen at 4 addresses). The DMG reads 00 there and ignores writes.
    /// gambatte oamdma_src*_busypushFEA1 / busypushFF01: dmg08 reads back 00, cgb04c the pushed 34 / 12; cgb-acid-hell
    /// writes $FEA0 then $FEB8 and shows its failure screen if $FEA0 kept the first value.</summary>
    public readonly byte[] OamHigh = new byte[0x60];
    public readonly byte[] BgPalRam = new byte[64], ObjPalRam = new byte[64];
    /// <summary>0xFFRRGGBB, 160x144. Written pixel by pixel; complete at VBlank.</summary>
    public readonly uint[] FrameBuffer = new uint[Width * Height];
    /// <summary>Per pixel: DMG shade 0-3 after palette mapping (DMG), or the colour index 0-3 (CGB). Handy for bridges.</summary>
    public readonly byte[] ShadeBuffer = new byte[Width * Height];
    /// <summary>The four DMG shades as 0xFFRRGGBB (lightest first). Frontends can recolour.</summary>
    public uint[] DmgColors = { 0xFFFFFFFF, 0xFFAAAAAA, 0xFF555555, 0xFF000000 };

    public byte Lcdc = 0x91, Scy, Scx, Lyc, Bgp = 0xFC, Obp0 = 0xFF, Obp1 = 0xFF, Wy, Wx;
    private byte statEnable;          // STAT bits 3-6
    private byte vbk, bcps, ocps, opri;
    public long FrameCount { get; private set; }
    /// <summary>Raised as each visible line (0-143) begins, before it is drawn. For tools and cross-console bridges
    /// that need the scroll/palette registers each line was drawn with.</summary>
    public Action<int>? LineStarted;

    /// <summary>Raised with the IF bit to set: 0 = VBlank, 1 = STAT.</summary>
    public Action<int>? RequestInterrupt;
    /// <summary>True while <see cref="RequestInterrupt"/> runs for an interrupt that arrives late in its M-cycle:
    /// after the point where a halted CPU samples IF, so it wakes the CPU one M-cycle later.</summary>
    public bool InterruptLate { get; private set; }
    /// <summary>Raised when HBlank starts on a visible line (CGB HBlank DMA).</summary>
    public Action? HBlankStarted;

    public PPU_GB(GbModel model)
    {
        Model = model;
        for (int i = 0; i < 64; i += 2) { BgPalRam[i] = 0xFF; BgPalRam[i + 1] = 0x7F; ObjPalRam[i] = 0xFF; ObjPalRam[i + 1] = 0x7F; }
    }

    public bool LcdOn => (Lcdc & 0x80) != 0;
    public int Mode => visMode;
    public int LY => ly;
    public int Dot => dot;
    /// <summary>Inside Tick: dots of the current M-cycle still to run after the event being handled.</summary>
    public int TickDotsLeft => tickEnd - dot;

    // =================================================================================== line state
    private int ly;                   // internal line 0-153
    private int dot;                  // dots since LY changed, 0-455
    private int visMode;              // mode as STAT reports it (and as CPU access blocking sees it)
    private int nextEvent;            // dot of the next scheduled line event (when not drawing)
    private int phase;                // which event nextEvent is
    private bool drawing;             // mode 3 pixel pipeline running
    // The interrupt side of the PPU runs a few dots ahead of what the CPU reads back from STAT: the LY=LYC
    // comparison and the mode sources change for the interrupt line one M-cycle before STAT shows them.
    private int lyCmpVis, lyCmpIrq;   // values the two LYC comparisons see, -1 while LY is changing
    private bool lycEqual, lycIrq;
    private bool lyReadsZero;         // line 153 after its first dots reads LY=0
    private bool src0, src1, src2;    // STAT interrupt sources: HBlank, VBlank, OAM scan
    private bool statLine;            // OR of the enabled sources (the interrupt fires on its rising edge)
    private bool firstLine;           // the line the LCD was switched on in: no OAM scan
    private bool skipFrame;           // the first frame after switching on is not shown
    private int offDots;              // LCD off: keep delivering blank frames at the normal rate
    private int windowLine;           // internal window line counter
    private bool windowYTriggered;    // WY matched LY at some point this frame

    // Line events (phase values).
    private const int PhLineStart = 0, PhDot4 = 1, PhDraw = 2, PhHblankIrq = 3, PhHblank = 4, PhPreLine = 5, PhIrqLine = 6,
        PhL153Dot2 = 7, PhL153Dot6 = 8, PhL153Dot8 = 9, PhL153Dot12 = 10;
    /// <summary>Dot at which the pixel pipeline starts (the first pixel leaves it 12 dots later).</summary>
    private const int DrawStart = 78;

    /// <summary>State right after the boot ROM hands over: line 153 of the last boot frame, 60 dots before line 0.</summary>
    public void ResetPostBoot()
    {
        Lcdc = 0x91; Bgp = 0xFC; Scx = Scy = Wy = Wx = Lyc = 0; statEnable = 0;
        // OBP0 / OBP1 are never written by a boot ROM: they hold $FF on a monochrome Game Boy and $00 on a Color
        // (wilbertpol misc/boot_hwio-C asserts $FF48 = $FF49 = $00).
        Obp0 = Obp1 = Model == GbModel.Cgb ? (byte)0x00 : (byte)0xFF;
        // A Color that found a monochrome cartridge: its boot ROM wrote one background and two object palettes through the
        // auto-incrementing index registers and chose the monochrome object priority (mooneye misc/boot_hwio-C: BCPS reads $C8,
        // OCPS $D0, OPRI $FF).
        vbk = 0; bcps = (byte)(CompatMode ? 0x88 : 0); ocps = (byte)(CompatMode ? 0x90 : 0); opri = (byte)(CompatMode ? 1 : 0);
        ly = 153; dot = 396; visMode = 1; drawing = false; lyReadsZero = true; lyCmpVis = 0; lyCmpIrq = 0;
        src0 = false; src1 = true; src2 = false; statLine = false;
        windowLine = 0; windowYTriggered = false; firstLine = false; skipFrame = false; offDots = 0;
        phase = PhPreLine; nextEvent = 452;
        scanCount = 0; scanLine = -1; lineSerial = 0; oamHidden = false;
        Array.Fill(FrameBuffer, DmgColors[0]);
        UpdateLyc(); UpdateStatLine();
    }

    /// <summary>
    /// Move the post-boot state forward by <paramref name="dots"/> dots of a running LCD, with no side effect outside the chip:
    /// no interrupt request, no frame counted, no pixel kept. The board uses it to hand over at the line and dot where the
    /// emulated model's boot ROM jumps to the cartridge (a Game Boy Color hands over in line 144, not at the end of line 153).
    /// Call it last in a reset: the lines it passes run their OAM scan and drawing on the memory as it is then.
    /// </summary>
    public void AdvancePostBoot(int dots)
    {
        if (dots <= 0) return;
        var ri = RequestInterrupt; var hb = HBlankStarted; var ls = LineStarted; var to = TickObserver; var bu = Butcher;
        RequestInterrupt = null; HBlankStarted = null; LineStarted = null; TickObserver = null; Butcher = null;
        long frames = FrameCount;
        var keepFrame = (uint[])FrameBuffer.Clone(); var keepShade = (byte[])ShadeBuffer.Clone();
        for (int i = 0; i < dots; i++) Tick(1);
        keepFrame.CopyTo(FrameBuffer, 0); keepShade.CopyTo(ShadeBuffer, 0);
        FrameCount = frames;
        RequestInterrupt = ri; HBlankStarted = hb; LineStarted = ls; TickObserver = to; Butcher = bu;
    }

    /// <summary>
    /// VRAM as the DMG boot ROM leaves it: the cartridge header logo (48 bytes from $0104) expanded into tiles
    /// 1-24 (each bit doubled across, each row doubled down, low bitplane only), the (R) mark as tile 25, and the
    /// logo placed in the tile map at rows 8-9. Some software (and some test ROMs) draw with these tiles.
    /// </summary>
    public void LoadBootLogo(ReadOnlySpan<byte> headerLogo)
    {
        Array.Clear(Vram);
        int a = 0x0010;
        for (int i = 0; i < 48 && i < headerLogo.Length; i++)
        {
            for (int half = 0; half < 2; half++)
            {
                int nibble = half == 0 ? headerLogo[i] >> 4 : headerLogo[i] & 0x0F, v = 0;
                for (int b = 3; b >= 0; b--) v = v << 2 | ((nibble >> b & 1) != 0 ? 3 : 0);
                Vram[a] = (byte)v; Vram[a + 2] = (byte)v; a += 4;
            }
        }
        ReadOnlySpan<byte> registered = stackalloc byte[] { 0x3C, 0x42, 0xB9, 0xA5, 0xB9, 0xA5, 0x42, 0x3C };
        for (int i = 0; i < 8; i++) Vram[0x0190 + i * 2] = registered[i];
        for (int i = 0; i < 12; i++) { Vram[0x1904 + i] = (byte)(1 + i); Vram[0x1924 + i] = (byte)(13 + i); }
        Vram[0x1910] = 0x19;
    }

    // =================================================================================== timing
    private int tickEnd, tickHalf;    // the M-cycle being run: its last dot, and half its length

    /// <summary>Advance by <paramref name="dots"/> dots (4 per M-cycle at single speed, 2 at double speed).</summary>
    /// <summary>Called at the start of every <see cref="Tick"/> (the machine as the last M-cycle left it): the PPU harvest's foreign renderers
    /// (gb/SameBoyV01Display.cs) draw their own picture from the live registers alongside this chip. Null = one null test per M-cycle.</summary>
    public Action? TickObserver;

    /// <summary>The CPU runs at CGB double speed (2 dots per M-cycle). Set by the board on reset, speed switch and state load,
    /// so not saved here. Used instead of the dot count of the last Tick, which a CPU clock factor other than 1 rescales.</summary>
    public bool DoubleSpeedClock;
    /// <summary>The LCD was switched on in double speed, so the picture chip's dot grid starts on the CPU clock edge (the board's
    /// halfPhase is off). The mode 3 / mode 0 edges then sit at other dots of the line than with an LCD switched on in single
    /// speed (the t016 calibration): from line 1 on, drawing starts 2 dots earlier, the HBlank interrupt source rises 2 dots after
    /// the last pixel (the same dot as before) and STAT reads mode 0 one dot earlier. The first line keeps its own timing.
    /// Saved by the board (state version 11); a speed switch clears it.
    /// Proof (sweep regression 12-10, lane lego): GBC LEGO Racers, gambatte enable_display *_ds_2 (5 gained) together with
    /// scx_during_m3_ds_2/6/7, scy_during_m3 spx08_ds_3 / spx09_ds_2, bgtilemap spx08/09 _ds, age stat-mode-sprites-ds and
    /// speedchange m2int_m3stat_lcdoffds_2 kept.
    /// CALIBRATED, not derived: the three offsets were picked on those same ROMs, from about 35 variants. With draw -2 and the
    /// first line unshifted, interrupt +0..+3 x mode 0 +0..+3 was tried in full: (+2, +1) loses nothing and gains 5, (+3, +1)
    /// loses nothing and gains 3, the other 14 lose cases. Draw -1 and -3 were not searched with those offsets. It stands in
    /// for a real half-dot picture clock with per-register write commit points, which is still not built.</summary>
    public bool DsLcdOnGrid;
    private int DrawShiftNow => DsLcdOnGrid ? -2 : 0;
    public void Tick(int dots)
    {
        TickObserver?.Invoke();
        if (!LcdOn)
        {
            offDots += dots;
            if (offDots >= DotsPerLine * Lines) { offDots -= DotsPerLine * Lines; FrameCount++; }
            return;
        }
        int target = dot + dots;
        tickEnd = target; tickHalf = dots >> 1;
        while (true)
        {
            if (drawing)
            {
                while (dot < target)
                {
                    if (bgCount == 0 && fetchDots == 8 && target - dot >= 8 && DrawTiles(target)) continue;
                    if (pendCount != 0) ResolveDue();
                    StepDraw();
                    dot++;
                    if (!drawing) { phase = PhHblankIrq; nextEvent = dot + (DsLcdOnGrid && !firstLine ? 2 : 0); break; }
                }
                if (drawing) return;
            }
            if (nextEvent <= dot) { RunEvent(); continue; }
            if (pendCount != 0)
            {
                // Pixels are still in the palette stage after drawing ended: finish them dot by dot.
                int stop = Math.Min(target, nextEvent);
                while (dot < stop && pendCount != 0) { ResolveDue(); dot++; }
                if (dot >= target && nextEvent > dot) return;
                continue;
            }
            if (nextEvent > target) { dot = target; return; }
            int ev = nextEvent;
            if (ev >= DotsPerLine) { target -= DotsPerLine; tickEnd = target; ev -= DotsPerLine; nextEvent = ev; }
            dot = ev;
        }
    }

    // Per line: LY changes at dot 0 (STAT still reads mode 0), STAT shows the new mode and LY=LYC at dot 4, drawing
    // runs from DrawStart, HBlank follows. The interrupt side leads: the OAM-scan source rises at dot 452 of the
    // line before, the LYC comparison and the VBlank interrupt move to the next line at dot 454.
    private void RunEvent()
    {
        switch (phase)
        {
            case PhLineStart:
                NextLine();
                // CGB: the HBlank (mode 0) STAT source drops at the line change, not with STAT's mode at dot 4, so enabling it
                // in dots 0-3 raises no interrupt and switching from it to another source in those dots leaves an edge.
                // Proven by gambatte m0enable/late_enable_2 and _lcdoffset1_2 (cgb out0, dmg out2: the DMG keeps the dot-4 drop),
                // m1/ly143_late_m0enable_2, _lcdoffset1_2, _ds_2, lyc143_late_m0enable_lycdisable_ds_2,
                // m2enable/late_enable_m0disable_2 (cgb out2, dmg out0), _ds_1, miscmstatirq/lycwirq_trigger_m0_late_ly44_lyc45_ds_4.
                if (Model == GbModel.Cgb && src0) { src0 = false; UpdateStatLine(); }
                if (ly == 0) { src1 = false; src2 = true; UpdateStatLine(); }   // line 0's OAM-scan source comes with the line change
                if (ly == 153) { phase = PhL153Dot2; nextEvent = 2; }
                else { phase = PhDot4; nextEvent = 4; }
                break;
            case PhDot4:
                src0 = false; src2 = false;   // the OAM-scan source is only a short pulse at the line change
                if (ly < Height) { if (!firstLine) visMode = 2; }
                else if (ly == Height) visMode = 1;
                lyCmpVis = ly;
                if (ly == 153) { lyReadsZero = true; phase = PhL153Dot6; nextEvent = 6; }
                else if (ly < Height) { phase = PhDraw; nextEvent = DrawStart + DrawShiftNow; }
                else { phase = PhPreLine; nextEvent = 452; }
                UpdateLyc(); UpdateStatLine();
                break;
            // Line 153: LY reads 0 from dot 4, and both comparisons pass through "no value" on the way from 153 to 0.
            case PhL153Dot2:
                lyCmpIrq = -1; UpdateLyc(); UpdateStatLine();
                phase = PhDot4; nextEvent = 4;
                break;
            case PhL153Dot6:
                lyCmpIrq = 0; UpdateLyc(); UpdateStatLine();
                phase = PhL153Dot8; nextEvent = 8;
                break;
            case PhL153Dot8:
                lyCmpVis = -1; UpdateLyc(); UpdateStatLine();
                phase = PhL153Dot12; nextEvent = 12;
                break;
            case PhL153Dot12:
                lyCmpVis = 0; UpdateLyc(); UpdateStatLine();
                phase = PhPreLine; nextEvent = 452;
                break;
            case PhDraw:              // OAM scan done, drawing starts
                src2 = false; UpdateStatLine();
                StartDrawing();
                break;
            case PhHblankIrq:         // drawing just finished
                src0 = true; UpdateStatLine();
                phase = PhHblank; nextEvent = dot + (DsLcdOnGrid && !firstLine ? 2 : 3);
                break;
            case PhHblank:
                visMode = 0;
                HBlankStarted?.Invoke();
                phase = PhPreLine; nextEvent = 452;
                break;
            case PhPreLine:
            {
                int next = ly == 153 ? 0 : ly + 1;
                if (next <= Height && next != 0)
                {
                    // The OAM-scan source rises for the next visible line (and also, as a quirk, for line 144).
                    src1 = false; src2 = true;
                }
                UpdateLyc(); UpdateStatLine();
                phase = PhIrqLine; nextEvent = 454;
                break;
            }
            case PhIrqLine:
            {
                int next = ly == 153 ? 0 : ly + 1;
                lyCmpIrq = next;
                if (next == Height)
                {
                    src2 = false; src1 = true;
                    InterruptLate = tickEnd - dot < tickHalf;
                    RequestInterrupt?.Invoke(0);
                    InterruptLate = false;
                }
                UpdateLyc(); UpdateStatLine();
                phase = PhLineStart; nextEvent = DotsPerLine;
                break;
            }
        }
    }

    // Butchering mode's bands, natively: LCDC, SCX, SCY and WX are changed for one line, then put back at the next line start
    // unless the CPU rewrote them meanwhile. (A CPU read of those registers inside a banded line sees the band's value.)
    private bool bandOn;
    private byte bSavLcdc, bSavScx, bSavScy, bSavWx, bAppLcdc, bAppScx, bAppScy, bAppWx;

    private void ButcherBandsLine()
    {
        if (bandOn)
        {
            bandOn = false;
            if (Lcdc == bAppLcdc) Lcdc = bSavLcdc; if (Scx == bAppScx) Scx = bSavScx; if (Scy == bAppScy) Scy = bSavScy; if (Wx == bAppWx) Wx = bSavWx;
        }
        var bb = Butcher;
        if (bb is not { BandsActive: true } || ly >= Height) return;
        var o = bb.BandLineEx(ly);
        if (!o.Any && bb.TallXor == 0) return;
        bSavLcdc = Lcdc; bSavScx = Scx; bSavScy = Scy; bSavWx = Wx;
        Scx = (byte)(Scx + o.Shift);
        Scy = (byte)(Scy - o.YOffset);
        if (o.PatternSwap) Lcdc ^= 0x10;
        if (o.MapSwap) Lcdc ^= 0x08;
        if ((o.LayersOff & 1) != 0) Lcdc &= unchecked((byte)~0x01);
        if ((o.LayersOff & 2) != 0) Lcdc &= unchecked((byte)~0x02);
        if (bb.TallXor != 0) Lcdc ^= 0x04;
        if ((o.Extras & 1) != 0) Lcdc &= unchecked((byte)~0x20);   // window off
        if ((o.Extras & 2) != 0) Wx = (byte)(Wx + o.Extra2);       // window shift
        if ((o.Extras & 4) != 0) Lcdc ^= 0x40;                     // window map swap
        bAppLcdc = Lcdc; bAppScx = Scx; bAppScy = Scy; bAppWx = Wx;
        bandOn = true;
    }

    private void NextLine()
    {
        if (ly < Height && windowRendered) windowLine++;
        windowRendered = false;
        firstLine = false;
        lineSerial++;
        bgpWriteDot = obp0WriteDot = obp1WriteDot = lcdcWriteDot = -1;
        ly++;
        if (bandOn || Butcher is { BandsActive: true }) ButcherBandsLine();
        lyReadsZero = false;
        if (ly == Lines) { ly = 0; windowLine = 0; windowYTriggered = false; }
        if (ly < Height) LineStarted?.Invoke(ly);
        if (ly != 0) lyCmpVis = -1;   // LY has read 0 since early line 153: line 0 keeps matching
        if (ly <= Height) visMode = 0;
        if (ly == Height)
        {
            if (skipFrame) { skipFrame = false; Array.Fill(FrameBuffer, Cgb ? 0xFFFFFFFF : DmgColors[0]); }
            FrameCount++;
        }
        UpdateLyc();
    }

    private void UpdateLyc()
    {
        lycEqual = lyCmpVis == Lyc;
        lycIrq = lyCmpIrq == Lyc;
    }

    /// <summary>Re-evaluate the STAT interrupt line; a rising edge requests the interrupt. An interrupt raised in the
    /// last half of the M-cycle being run is flagged late (a halted CPU only notices it one M-cycle later).</summary>
    private void UpdateStatLine()
    {
        bool line = (lycIrq && (statEnable & 0x40) != 0)
            || (src0 && (statEnable & 0x08) != 0)
            || (src1 && (statEnable & 0x10) != 0)
            || (src2 && (statEnable & 0x20) != 0);
        if (line && !statLine)
        {
            InterruptLate = tickEnd - dot < tickHalf;
            RequestInterrupt?.Invoke(1);
            InterruptLate = false;
        }
        statLine = line;
    }

    // =================================================================================== drawing (mode 3)
    // Objects found by the OAM scan, sorted by X (OAM order breaks ties): the order they are fetched in.
    private readonly int[] lineSprites = new int[10];
    private readonly byte[] spriteX = new byte[10];
    private int lineSpriteCount, nextSprite;
    private bool windowRendered;

    private int m;                    // dots since drawing started
    private int lcdX;                 // next screen pixel to output
    private int discard;              // fine-scroll pixels still to drop
    private bool scxLatched;
    private int fineScroll;           // SCX & 7 as latched when the first tile was pushed
    // Background/window fetcher.
    private int fetchDots;            // dots spent on the current tile, 6 = fetched and waiting to push
    private bool dummyFetch;          // the first fetch of a line is thrown away
    private int fetchX;               // background tile column counter
    private bool fetchWindow, windowActive;
    private int winFetchX;
    private const int WinHead = 1;       // a window started mid-line stalls the output 5 dots, not 6
    private int winSkip;              // window pixels left of the screen edge (WX < 7), dropped at the first push
    private byte tileIdx, tileAttr, tileLo, tileHi;
    // Background FIFO: it only ever holds one tile's pixels (a tile is pushed when it is empty).
    private int bgCount;
    private byte bgLo, bgHi, bgAttr;
    // Object FIFO: 8 slots relative to the output position. Colour 0 = transparent / empty.
    private readonly byte[] objColor = new byte[8], objAttr = new byte[8], objIndex = new byte[8];
    private int objHead;
    // Object fetch.
    private int spriteFetchDots;      // >0 while fetching an object
    private int spriteWait = -1;      // dots an object that is due still waits for the background fetch (-1: not due)
    private bool leftTileSeen;        // an object hanging off the left edge has already paid for its tile

    private void StartDrawing()
    {
        if (ly == Wy) windowYTriggered = true;
        if (firstLine) lineSpriteCount = 0; else SelectSprites();
        nextSprite = 0;
        drawing = true;
        m = 0; lcdX = 0; discard = 0; scxLatched = false; fineScroll = 0;
        fetchDots = 0; fetchStage = 0; dummyFetch = true; fetchX = 0; fetchWindow = false; windowActive = false; winFetchX = 0;
        bgCount = 0;
        Array.Clear(objColor); objHead = 0;
        spriteFetchDots = 0; spriteWait = -1; leftTileSeen = false;
    }

    // OAM scan. Mode 2 reads one entry (its Y and X) every 2 dots, and while an OAM DMA transfer runs the scan does
    // not see OAM: every entry reads $FF (not on the line). The entries are latched all at once when drawing starts,
    // except that a DMA starting or ending first latches the entries the scan had already passed.
    // (gambatte oamdma late_sp00 / 01 / 02 / 39, x = transfer start and y = transfer end, pairs one M-cycle apart.)
    private readonly byte[] scanY = new byte[40], scanX = new byte[40];
    private int scanCount;            // entries latched so far for line scanLine
    private int scanLine, lineSerial; // lineSerial counts lines (and LCD switch-ons)
    private bool oamHidden;
    /// <summary>Dot of the line at which the scan reads entry 0 (entry n: 2n dots later), as seen from the start of the M-cycle in
    /// which the DMA state changes; negative = in the last dots of the line before. Set by the 30 late_sp tests: -2 and -1 pass
    /// all of them (single and double speed), -3 and 0 fail several.</summary>
    private const int ScanStart = -2;

    /// <summary>The board's OAM DMA: true from the M-cycle of byte 0 to the M-cycle after the last byte.</summary>
    public void SetOamHidden(bool hidden)
    {
        if (hidden == oamHidden) return;
        if (LcdOn) ScanCatchUp();
        oamHidden = hidden;
    }

    private void ScanCatchUp()
    {
        // Before drawing on a visible line the scan in progress is this line's; after it, the next line's.
        bool thisLine = !drawing && (phase == PhDot4 || phase == PhDraw);
        int line = thisLine ? lineSerial : lineSerial + 1, rel = (thisLine ? dot : dot - DotsPerLine) - ScanStart;
        if (scanLine != line) { scanLine = line; scanCount = 0; }
        int n = rel <= 0 ? 0 : Math.Min(40, (rel + 1) >> 1);
        while (scanCount < n) ScanEntry();
    }

    private void ScanEntry()
    {
        scanY[scanCount] = oamHidden ? (byte)0xFF : Oam[scanCount * 4];
        scanX[scanCount] = oamHidden ? (byte)0xFF : Oam[scanCount * 4 + 1];
        scanCount++;
    }

    private void SelectSprites()
    {
        if (scanLine != lineSerial) { scanLine = lineSerial; scanCount = 0; }
        while (scanCount < 40) ScanEntry();
        lineSpriteCount = 0;
        int h = (Lcdc & 0x04) != 0 ? 16 : 8;
        for (int i = 0; i < 40 && lineSpriteCount < 10; i++)
        {
            int y = scanY[i] - 16;
            if (ly >= y && ly < y + h) { lineSprites[lineSpriteCount] = i; spriteX[lineSpriteCount] = scanX[i]; lineSpriteCount++; }
        }
        // Fetch order: by X, OAM order breaking ties (stable insertion sort).
        for (int i = 1; i < lineSpriteCount; i++)
        {
            int s = lineSprites[i]; byte x = spriteX[i]; int j = i - 1;
            while (j >= 0 && spriteX[j] > x) { lineSprites[j + 1] = lineSprites[j]; spriteX[j + 1] = spriteX[j]; j--; }
            lineSprites[j + 1] = s; spriteX[j + 1] = x;
        }
    }

    /// <summary>One dot of mode 3. <see cref="dot"/> is the dot being processed.</summary>
    private void StepDraw()
    {
        m++;
        if (dot == 83) visMode = 3;     // STAT reads mode 3 from dot 84

        // WX 0-6: the window starts before the first pixel, while the first tile is being fetched; its pixels
        // left of the screen edge are then dropped along with the fine-scroll ones.
        if (!scxLatched && !windowActive && Wx < 7 && m >= 6 + Wx && (Lcdc & 0x20) != 0 && windowYTriggered)
        {
            StartWindow();
            dummyFetch = false; winSkip = Math.Max(0, 13 - m);
        }

        // Object fetch in progress: the background fetcher and the output are stalled.
        if (spriteFetchDots > 0)
        {
            if (++spriteFetchDots > 6) { FetchSprite(); spriteFetchDots = 0; }
            else return;
        }

        // Push a fetched tile into an empty background FIFO.
        if (fetchDots >= 6 && bgCount == 0)
        {
            FinishFetch();
            fetchDots = 0;
            if (dummyFetch) dummyFetch = false;
            else
            {
                bgLo = tileLo; bgHi = tileHi; bgAttr = tileAttr; bgCount = 8;
                if (fetchWindow) winFetchX++; else fetchX++;
                if (!scxLatched) { scxLatched = true; fineScroll = Scx & 7; discard = fineScroll + winSkip + (winSkip > 0 && fineScroll > 0 ? 1 : 0); winSkip = 0; }
            }
        }

        // An object at the output position: wait for the background fetch to get far enough, then fetch it.
        // The wait is 5 dots minus how far the fetch of the tile under the object's left edge has got; objects
        // hanging off the left edge (X < 8) count against a virtual tile before the first one (the real fetcher
        // does not move meanwhile).
        // Objects are matched against the position of the pixel about to leave the FIFO, fine-scroll pixels included.
        while (bgCount > 0 && nextSprite < lineSpriteCount && spriteX[nextSprite] <= lcdX - discard + 8)
        {
            if ((Lcdc & 0x02) == 0 && !Cgb) { nextSprite++; continue; }
            int x = spriteX[nextSprite];
            bool virtualTile = x - 8 + fineScroll < 0;
            if (spriteWait < 0)
            {
                if (!virtualTile) spriteWait = Math.Max(0, 5 - fetchDots);
                else
                {
                    spriteWait = leftTileSeen ? 0 : x == 0 ? 5 : Math.Max(0, 5 - ((x - 8 + fineScroll) & 7));
                    leftTileSeen = true;
                }
            }
            if (spriteWait > 0) { spriteWait--; if (!virtualTile) BgFetchStep(); return; }
            spriteWait = -1;
            spriteFetchDots = 1;
            return;
        }

        BgFetchStep();

        if (bgCount == 0) return;

        if (discard > 0) { bgHi <<= 1; bgLo <<= 1; bgCount--; discard--; return; }

        // Window start: throw away the background and fetch the window instead.
        if (!windowActive && (Lcdc & 0x20) != 0 && windowYTriggered && lcdX + 7 == Wx)
        {
            StartWindow();
            fetchDots = WinHead;
            return;
        }

        // Shift one pixel out.
        int bc = (bgHi >> 6 & 2) | (bgLo >> 7 & 1);
        bgHi <<= 1; bgLo <<= 1; bgCount--;
        int oh = objHead;
        int t = (pendHead + pendCount) & 7;
        pendBc[t] = (byte)bc; pendOc[t] = objColor[oh]; pendOa[t] = objAttr[oh]; pendAttr[t] = bgAttr;
        pendX[t] = (byte)lcdX; pendDue[t] = dot + PaletteDelay; pendCount++;
        objColor[oh] = 0; objHead = (oh + 1) & 7;
        if (++lcdX == Width) drawing = false;
    }

    // ----------------------------------------------------------------------------- palette stage
    // A pixel's colour is looked up a few dots after it leaves the FIFO; a palette written in that very dot is
    // seen OR-ed with its old value (DMG).
    private const int PaletteDelay = 5;
    private readonly byte[] pendBc = new byte[8], pendOc = new byte[8], pendOa = new byte[8], pendAttr = new byte[8], pendX = new byte[8];
    private readonly int[] pendDue = new int[8];
    private int pendHead, pendCount;
    private byte bgpOld, obp0Old, obp1Old;
    private int bgpWriteDot = -1, obp0WriteDot = -1, obp1WriteDot = -1;
    private byte lcdcOld; private int lcdcWriteDot = -1;

    private void ResolveDue()
    {
        while (pendCount != 0 && pendDue[pendHead] <= dot)
        {
            int h = pendHead;
            OutputPixel(pendX[h], pendBc[h], pendOc[h], pendOa[h], pendAttr[h]);
            pendHead = (h + 1) & 7; pendCount--;
        }
    }

    // The fetcher's reads happen late in its 8-dot tile slot: the tile index 5 dots in, both data bytes just
    // before the push (or at the push when the fetch has no slack, as for the first tile of a line).
    private const int IdxAt = 6, LoAt = 8, HiAt = 8;
    private int fetchStage;           // reads done for the current tile: 0 none, 1 index, 2 low, 3 high

    private void StartWindow()
    {
        windowActive = true; windowRendered = true; fetchWindow = true; winFetchX = 0;
        fetchDots = 0; fetchStage = 0; bgCount = 0;
    }

    private void BgFetchStep()
    {
        if (fetchDots >= 8) return;
        fetchDots++;
        if (fetchStage == 0 && fetchDots >= IdxAt) { FetchTileIndex(); fetchStage = 1; }
        if (fetchStage == 1 && fetchDots >= LoAt) { tileLo = FetchTileData(0); fetchStage = 2; }
        if (fetchStage == 2 && fetchDots >= HiAt) { tileHi = FetchTileData(1); fetchStage = 3; }
    }

    private void FinishFetch()
    {
        if (fetchStage == 0) FetchTileIndex();
        if (fetchStage <= 1) tileLo = FetchTileData(0);
        if (fetchStage <= 2) tileHi = FetchTileData(1);
        fetchStage = 0;
    }

    private void FetchTileIndex()
    {
        int addr;
        if (fetchWindow)
        {
            int map = (Lcdc & 0x40) != 0 ? 0x1C00 : 0x1800;
            addr = map + (windowLine >> 3) * 32 + (winFetchX & 31);
        }
        else
        {
            int map = (Lcdc & 0x08) != 0 ? 0x1C00 : 0x1800;
            addr = map + (((ly + Scy) & 0xFF) >> 3) * 32 + (((Scx >> 3) + fetchX) & 31);
        }
        tileIdx = VR(addr);
        tileAttr = Cgb ? VR(0x2000 + addr) : (byte)0;
    }

    private byte FetchTileData(int plane)
    {
        int row = fetchWindow ? windowLine & 7 : (ly + Scy) & 7;
        if ((tileAttr & 0x40) != 0) row = 7 - row;
        int addr = (Lcdc & 0x10) != 0 ? tileIdx * 16 : 0x1000 + (sbyte)tileIdx * 16;
        if ((tileAttr & 0x08) != 0) addr += 0x2000;
        byte b = VR(addr + row * 2 + plane);
        if ((tileAttr & 0x20) != 0) b = Reverse(b);
        return b;
    }

    private static byte Reverse(byte b)
    {
        b = (byte)((b & 0xF0) >> 4 | (b & 0x0F) << 4);
        b = (byte)((b & 0xCC) >> 2 | (b & 0x33) << 2);
        return (byte)((b & 0xAA) >> 1 | (b & 0x55) << 1);
    }

    private void FetchSprite()
    {
        int k = nextSprite++;
        int s = lineSprites[k], o = s * 4;
        int h = (Lcdc & 0x04) != 0 ? 16 : 8;
        int sy = Oam[o] - 16, tile = Oam[o + 2]; byte flags = Oam[o + 3];
        int line = (ly - sy) & 15;
        if ((flags & 0x40) != 0) line = h - 1 - line;
        if (h == 16) tile &= 0xFE;
        line &= h - 1;
        int addr = tile * 16 + line * 2;
        if (Cgb && (flags & 0x08) != 0) addr += 0x2000;
        byte lo = VR(addr), hi = VR(addr + 1);
        if ((flags & 0x20) != 0) { lo = Reverse(lo); hi = Reverse(hi); }
        int x = spriteX[k];
        int skip = x < 8 ? 8 - x : 0;
        bool cgbPri = Cgb && opri == 0;
        for (int px = skip; px < 8; px++)
        {
            int c = (hi >> (7 - px) << 1 & 2) | (lo >> (7 - px) & 1);
            if (c == 0) continue;
            int slot = (objHead + px - skip) & 7;
            if (objColor[slot] != 0)
            {
                if (!cgbPri || objIndex[slot] < s) continue;
            }
            objColor[slot] = (byte)c; objAttr[slot] = flags; objIndex[slot] = (byte)s;
        }
    }

    private void OutputPixel(int x, int bc, int oc, byte oa, byte attr)
    {
        int i = ly * Width + x;
        if ((uint)i >= (uint)FrameBuffer.Length) return;   // a pixel still queued when the line ended past the screen (bent LCDC writes can do it): dropped, not a crash
        uint color; byte shade;
        if (Cgb)
        {
            bool objWins = oc != 0 && (Lcdc & 0x02) != 0
                && ((Lcdc & 0x01) == 0 || bc == 0 || ((oa & 0x80) == 0 && (attr & 0x80) == 0));
            if (objWins) { color = CC(ObjPalRam, oa & 7, oc); shade = (byte)oc; }
            else { color = CC(BgPalRam, attr & 7, bc); shade = (byte)bc; }
        }
        else
        {
            // The enable bits are sampled a dot before the colour lookup.
            byte lcdc = dot == lcdcWriteDot ? lcdcOld : Lcdc;
            if ((lcdc & 0x01) == 0) bc = 0;
            bool objWins = oc != 0 && (lcdc & 0x02) != 0 && ((oa & 0x80) == 0 || bc == 0);
            if (objWins)
            {
                byte pal = (oa & 0x10) != 0
                    ? (dot == obp1WriteDot ? (byte)(Obp1 | obp1Old) : Obp1)
                    : (dot == obp0WriteDot ? (byte)(Obp0 | obp0Old) : Obp0);
                shade = (byte)(pal >> (oc * 2) & 3);
                color = CompatMode ? CC(ObjPalRam, (oa & 0x10) != 0 ? 1 : 0, shade) : DmgColors[shade];
            }
            else
            {
                byte pal = dot == bgpWriteDot ? (byte)(Bgp | bgpOld) : Bgp;
                shade = (byte)(pal >> (bc * 2) & 3);
                color = CompatMode ? CC(BgPalRam, 0, shade) : DmgColors[shade];
            }
        }
        FrameBuffer[i] = color;
        ShadeBuffer[i] = shade;
    }

    // Butchering mode's palette bus: the Color palette RAM read through the bent lines (6 index, 8 data).
    private uint CC(byte[] pal, int palette, int index)
    {
        if (Butcher?.PaletteBusFaults == null) return CgbColor(pal, palette, index);
        return BentColor(pal, palette, index);
    }

    // Apart from CC on purpose: its lambdas capture a parameter, so the method they are in makes an object at every call, used or
    // not. Inside CC that was one object per pixel (23,040 a frame, 550 KB).
    private uint BentColor(byte[] pal, int palette, int index)
    {
        int o = palette * 8 + index * 2;
        byte lo = (byte)Butcher!.PaletteRead(o, 6, x => pal[x & 63]), hi = (byte)Butcher.PaletteRead(o + 1, 6, x => pal[x & 63]);
        var tmp = new byte[2] { lo, hi };
        return CgbColor(tmp, 0, 0);
    }

    private static uint CgbColor(byte[] pal, int palette, int index)
    {
        int o = palette * 8 + index * 2;
        int c = pal[o] | pal[o + 1] << 8;
        int r = c & 0x1F, g = c >> 5 & 0x1F, b = c >> 10 & 0x1F;
        return 0xFF000000u | (uint)((r << 3 | r >> 2) << 16 | (g << 3 | g >> 2) << 8 | (b << 3 | b >> 2));
    }

    // =================================================================================== whole tiles (the lazy board)
    /// <summary>How many dots can pass with certainty before the next line event (interrupt, mode change, HBlank DMA, frame end):
    /// what BOARD_GB may let the picture chip fall behind while the CPU does not look at it. A lower bound while drawing (objects
    /// and the window only make a line longer): the board asks again when it is used up.</summary>
    internal int QuietDots()
    {
        if (!LcdOn) return DotsPerLine * Lines - offDots - 1;
        // No pixel leaves the FIFO in the first 12 dots of drawing, then one per dot at most; the last one ends the drawing.
        if (drawing) return (m < 12 ? 12 - m : 0) + discard + Width - 1 - lcdX;
        return nextEvent - dot - 1;
    }

    private readonly uint[] tileColor = new uint[4];
    private readonly byte[] tileShade = new byte[4];

    /// <summary>
    /// Whole background tiles at once, with exactly the state <see cref="StepDraw"/> would leave dot by dot. Only when nothing can
    /// disturb them: the FIFO is empty and the next tile is fetched and waiting (8 dots and 8 pixels a tile from here), no object is
    /// due, the window does not start, the line's last pixel is not among them, and all their dots are in the Tick being run, so no
    /// CPU access can land between them (a Tick of one M-cycle never gets here). Returns false when not even one tile qualifies.
    /// </summary>
    private bool DrawTiles(int target)
    {
        int tiles = Math.Min((target - dot) >> 3, (Width - 1 - lcdX) >> 3);
        if (nextSprite < lineSpriteCount) tiles = Math.Min(tiles, (spriteX[nextSprite] - lcdX - 8) >> 3);
        if (!windowActive && (Lcdc & 0x20) != 0 && windowYTriggered && Wx - 7 >= lcdX) tiles = Math.Min(tiles, (Wx - 7 - lcdX) >> 3);
        if (tiles <= 0 || spriteFetchDots != 0 || dummyFetch || discard != 0 || !scxLatched || fetchStage != 3 || dot <= 83 || Butcher != null
            || dot == bgpWriteDot || dot == obp0WriteDot || dot == obp1WriteDot || dot == lcdcWriteDot) return false;

        // The pixels still in the palette stage all come out within these dots. (An LCD switched off in mid-line leaves pixels with that
        // line's later dots in there, which hold up the next line's: gekido.gbc. Those lines go dot by dot.)
        if (pendCount > 8) return false;
        for (int i = 0; i < pendCount; i++) if (pendDue[(pendHead + i) & 7] >= dot + 8) return false;
        while (pendCount != 0)
        {
            int h = pendHead;
            OutputPixel(pendX[h], pendBc[h], pendOc[h], pendOa[h], pendAttr[h]);
            pendHead = (h + 1) & 7; pendCount--;
        }

        bool cgb = Cgb;
        uint[] colors = tileColor; byte[] shades = tileShade;
        int shownAttr = -1;
        for (int t = 0; t < tiles; t++)
        {
            int lo = tileLo, hi = tileHi; byte attr = tileAttr;
            if (fetchWindow) winFetchX++; else fetchX++;
            FetchTileIndex(); tileLo = FetchTileData(0); tileHi = FetchTileData(1);

            bool objects = false;
            if (t == 0) for (int i = 0; i < 8; i++) if (objColor[i] != 0) { objects = true; break; }
            // The last tile's last 5 pixels stay in the palette stage: a register write after this Tick still reaches them.
            int shown = t == tiles - 1 ? 8 - PaletteDelay : 8;
            if (objects)
            {
                for (int i = 0; i < shown; i++)
                    OutputPixel(lcdX + i, (hi << i >> 6 & 2) | (lo << i >> 7 & 1), objColor[(objHead + i) & 7], objAttr[(objHead + i) & 7], attr);
            }
            else
            {
                if (shownAttr != attr)
                {
                    shownAttr = attr;
                    for (int c = 0; c < 4; c++)
                    {
                        if (cgb) { colors[c] = CgbColor(BgPalRam, attr & 7, c); shades[c] = (byte)c; }
                        else
                        {
                            int shade = Bgp >> (((Lcdc & 0x01) == 0 ? 0 : c) * 2) & 3;
                            shades[c] = (byte)shade; colors[c] = CompatMode ? CgbColor(BgPalRam, 0, shade) : DmgColors[shade];
                        }
                    }
                }
                int o = ly * Width + lcdX;
                var fb = new Span<uint>(FrameBuffer, o, 8); var sb = new Span<byte>(ShadeBuffer, o, 8);
                if (shown == 8 && (lo | hi) == 0) { fb.Fill(colors[0]); sb.Fill(shades[0]); }
                else for (int i = 0; i < shown; i++)
                {
                    int c = (hi << i >> 6 & 2) | (lo << i >> 7 & 1);
                    fb[i] = colors[c]; sb[i] = shades[c];
                }
            }
            if (t == tiles - 1)
            {
                // The palette stage's ring as 8 single pushes leave it (the tiles before moved it by whole turns).
                for (int i = 0; i < 8; i++)
                {
                    int s = (pendHead + i) & 7, oh = (objHead + i) & 7;
                    pendBc[s] = (byte)((hi << i >> 6 & 2) | (lo << i >> 7 & 1)); pendOc[s] = objects ? objColor[oh] : (byte)0; pendOa[s] = objAttr[oh];
                    pendAttr[s] = attr; pendX[s] = (byte)(lcdX + i); pendDue[s] = dot + i + PaletteDelay;
                }
                pendHead = (pendHead + 8 - PaletteDelay) & 7; pendCount = PaletteDelay;
                bgAttr = attr;
            }
            if (objects) Array.Clear(objColor);
            lcdX += 8; dot += 8; m += 8;
        }
        bgLo = bgHi = 0;
        return true;
    }

    // =================================================================================== CPU access
    // The CPU loses VRAM reads as soon as drawing has started (a few dots before STAT says mode 3) and writes
    // from mode 3; OAM reads from the line change (the scan starts before STAT says mode 2), OAM writes during
    // modes 2 and 3 except for the M-cycle in which drawing starts.
    /// <summary>VRAM (and CGB palette RAM) writes are ignored.</summary>
    public bool VramBlocked => LcdOn && visMode == 3;
    private bool VramReadBlocked => LcdOn && (visMode == 3 || (drawing && m > 0));
    /// <summary>OAM reads return .</summary>
    public bool OamBlocked => LcdOn && (visMode >= 2 || (ly < Height && phase == PhDot4 && !firstLine));
    private bool OamWriteBlocked => LcdOn && (visMode == 3 || (visMode == 2 && !drawing));

    /// <summary>For the hardware checks (D4): the blocking the CPU's VRAM reads and OAM writes see now.</summary>
    public bool DebugVramReadBlocked => VramReadBlocked;
    public bool DebugOamWriteBlocked => OamWriteBlocked;

    /// <summary>Butchering mode (corruption/Butcher.cs): its VRAM-bus pin faults. Null when off: one null test per fetch.</summary>
    public Butcher? Butcher;
    private byte VR(int a) => Butcher == null ? Vram[a] : Butcher.PictureRead(Vram, a);

    public byte ReadVram(ushort a) => VramReadBlocked ? (byte)0xFF : Vram[(a & 0x1FFF) | (Cgb || Model == GbModel.Cgb ? (vbk & 1) << 13 : 0)];
    public void WriteVram(ushort a, byte v) { if (!VramBlocked) { int i = (a & 0x1FFF) | (Model == GbModel.Cgb ? (vbk & 1) << 13 : 0); if (Butcher == null) Vram[i] = v; else Butcher.PictureWrite(Vram, i, v); } }
    /// <summary>Direct VRAM write for CGB HDMA (the transfer happens in HBlank, so blocking does not apply).</summary>
    public void DmaWriteVram(int offset, byte v) => Vram[(offset & 0x1FFF) | (Model == GbModel.Cgb ? (vbk & 1) << 13 : 0)] = v;
    public byte ReadOam(ushort a) => OamBlocked ? (byte)0xFF : a < 0xFEA0 ? Oam[a - 0xFE00] : Model == GbModel.Cgb ? OamHigh[(a & ~0x18) - 0xFEA0] : (byte)0x00;
    public void WriteOam(ushort a, byte v) { if (OamWriteBlocked) return; if (a < 0xFEA0) Oam[a - 0xFE00] = v; else if (Model == GbModel.Cgb) OamHigh[(a & ~0x18) - 0xFEA0] = v; }

    public byte ReadRegister(int reg)
    {
        switch (reg)
        {
            case 0x40: return Lcdc;
            case 0x41:
                // Round 2 integration: t011's double-speed read rule (mode 0 one dot early) is not kept. The speed-switch
                // dot offset (t013; since t016 the half-dot phase, BOARD_GB HalfDotsTo*) already puts the double-speed CPU on the other half of the dot
                // pair; with both, the m3stat _ds_1 twins fail (one dot too early). Without it 68 of t011's 70 ROMs still pass.
                return (byte)(0x80 | statEnable | (lycEqual ? 4 : 0) | (LcdOn ? visMode : 0));
            case 0x42: return Scy;
            case 0x43: return Scx;
            case 0x44: return (byte)(!LcdOn ? 0 : lyReadsZero ? 0 : ly);
            case 0x45: return Lyc;
            case 0x47: return Bgp;
            case 0x48: return Obp0;
            case 0x49: return Obp1;
            case 0x4A: return Wy;
            case 0x4B: return Wx;
            case 0x4F: return Model == GbModel.Cgb ? (byte)(0xFE | vbk) : (byte)0xFF;
            case 0x68: return Model == GbModel.Cgb ? (byte)(bcps | 0x40) : (byte)0xFF;
            // With a monochrome cartridge the Color's palette data ports are closed: they read $FF and ignore writes (unused_hwio-C).
            case 0x69: return Cgb ? (VramBlocked ? (byte)0xFF : BgPalRam[bcps & 0x3F]) : (byte)0xFF;
            case 0x6A: return Model == GbModel.Cgb ? (byte)(ocps | 0x40) : (byte)0xFF;
            case 0x6B: return Cgb ? (VramBlocked ? (byte)0xFF : ObjPalRam[ocps & 0x3F]) : (byte)0xFF;
            case 0x6C: return Model == GbModel.Cgb ? (byte)(0xFE | opri) : (byte)0xFF;
            default: return 0xFF;
        }
    }

    public void WriteRegister(int reg, byte v)
    {
        switch (reg)
        {
            case 0x40:
            {
                bool wasOn = LcdOn;
                lcdcOld = Lcdc; lcdcWriteDot = dot;
                Lcdc = v;
                if (wasOn && !LcdOn)
                {
                    ly = 0; dot = 0; visMode = 0; drawing = false; lyReadsZero = false; offDots = 0;
                    // The LY=LYC flag and the interrupt line keep their last state while the LCD is off.
                    src0 = src1 = src2 = false;
                    Array.Fill(FrameBuffer, Cgb ? 0xFFFFFFFF : DmgColors[0]);
                }
                else if (!wasOn && LcdOn)
                {
                    // The first line starts one M-cycle in (4 dots single speed, 2 dots double speed: the line counter starts
                    // with the M-cycle that writes LCDC), without an OAM scan (STAT reads mode 0 until drawing).
                    // Proof (t015): gambatte enable_display frame0/frame1_m2irq_count_ds_1/_2, m2stat_count_ds_1,
                    // m0irq_count_scx2/3_ds_1, ly0_late_*_ds_1, ly0_m0irq_scx0/1_ds_1 (all CGB, double speed).
                    lineSerial++;
                    ly = 0; dot = DoubleSpeedClock ? 2 : 4; visMode = 0; drawing = false; firstLine = true; skipFrame = true; lyReadsZero = false;
                    windowLine = 0; windowYTriggered = false; windowRendered = false;
                    src0 = src1 = src2 = false; lyCmpVis = lyCmpIrq = 0;
                    phase = PhDraw; nextEvent = DrawStart + 2;   // drawing starts 2 dots later on this line
                    UpdateLyc(); UpdateStatLine();
                }
                break;
            }
            case 0x41:
                // DMG quirk: for an instant the write enables every source, so HBlank, VBlank or LY=LYC being
                // active at that moment raises a STAT interrupt whatever value is written.
                if (Model == GbModel.Dmg && LcdOn && !statLine && ((visMode == 0 && !(firstLine && phase == PhDraw)) || visMode == 1 || lycEqual))
                {
                    statLine = true;
                    RequestInterrupt?.Invoke(1);
                }
                statEnable = (byte)(v & 0x78);
                if (LcdOn) UpdateStatLine();
                break;
            case 0x42: Scy = v; break;
            case 0x43: Scx = v; break;
            case 0x44: break;   // read-only
            case 0x45: Lyc = v; if (LcdOn) { UpdateLyc(); UpdateStatLine(); } break;
            case 0x47: bgpOld = Bgp; Bgp = v; if (Model == GbModel.Dmg) bgpWriteDot = dot; break;
            case 0x48: obp0Old = Obp0; Obp0 = v; if (Model == GbModel.Dmg) obp0WriteDot = dot; break;
            case 0x49: obp1Old = Obp1; Obp1 = v; if (Model == GbModel.Dmg) obp1WriteDot = dot; break;
            case 0x4A: Wy = v; break;
            case 0x4B: Wx = v; break;
            case 0x4F: if (Model == GbModel.Cgb) vbk = (byte)(v & 1); break;
            case 0x68: if (Model == GbModel.Cgb) bcps = (byte)(v & 0xBF); break;
            case 0x69:
                if (!Cgb) break;
                if (!VramBlocked) BgPalRam[bcps & 0x3F] = v;
                if ((bcps & 0x80) != 0) bcps = (byte)(0x80 | ((bcps + 1) & 0x3F));
                break;
            case 0x6A: if (Model == GbModel.Cgb) ocps = (byte)(v & 0xBF); break;
            case 0x6B:
                if (!Cgb) break;
                if (!VramBlocked) ObjPalRam[ocps & 0x3F] = v;
                if ((ocps & 0x80) != 0) ocps = (byte)(0x80 | ((ocps + 1) & 0x3F));
                break;
            case 0x6C: if (Cgb) opri = (byte)(v & 1); break;
        }
    }

    /// <summary>Load the DMG-on-CGB compatibility palettes (what the CGB boot ROM would have picked), BGR555 x 4 each.</summary>
    public void SetCompatPalettes(ushort[] bg, ushort[] obj0, ushort[] obj1)
    {
        for (int i = 0; i < 4; i++)
        {
            BgPalRam[i * 2] = (byte)bg[i]; BgPalRam[i * 2 + 1] = (byte)(bg[i] >> 8);
            ObjPalRam[i * 2] = (byte)obj0[i]; ObjPalRam[i * 2 + 1] = (byte)(obj0[i] >> 8);
            ObjPalRam[8 + i * 2] = (byte)obj1[i]; ObjPalRam[8 + i * 2 + 1] = (byte)(obj1[i] >> 8);
        }
    }

    // =================================================================================== savestate
    public void SaveState(BinaryWriter w)
    {
        w.Write(Vram); w.Write(Oam); w.Write(BgPalRam); w.Write(ObjPalRam);
        w.Write(Lcdc); w.Write(Scy); w.Write(Scx); w.Write(Lyc); w.Write(Bgp); w.Write(Obp0); w.Write(Obp1); w.Write(Wy); w.Write(Wx);
        w.Write(statEnable); w.Write(vbk); w.Write(bcps); w.Write(ocps); w.Write(opri); w.Write(CompatMode); w.Write(FrameCount);
        w.Write(ly); w.Write(dot); w.Write(visMode); w.Write(nextEvent); w.Write(phase); w.Write(drawing); w.Write(lyCmpVis); w.Write(lyCmpIrq); w.Write(lycEqual); w.Write(lycIrq);
        w.Write(lyReadsZero); w.Write(src0); w.Write(src1); w.Write(src2); w.Write(statLine); w.Write(firstLine); w.Write(skipFrame);
        w.Write(offDots); w.Write(windowLine); w.Write(windowYTriggered); w.Write(windowRendered);
        w.Write(lineSpriteCount); w.Write(nextSprite);
        for (int i = 0; i < 10; i++) { w.Write(lineSprites[i]); w.Write(spriteX[i]); }
        w.Write(m); w.Write(lcdX); w.Write(discard); w.Write(scxLatched); w.Write(fineScroll); w.Write(fetchDots); w.Write(dummyFetch); w.Write(fetchX);
        w.Write(fetchWindow); w.Write(windowActive); w.Write(winFetchX); w.Write(fetchStage); w.Write(winSkip); w.Write(tileIdx); w.Write(tileAttr); w.Write(tileLo); w.Write(tileHi);
        w.Write(bgCount); w.Write(bgLo); w.Write(bgHi); w.Write(bgAttr);
        w.Write(objColor); w.Write(objAttr); w.Write(objIndex); w.Write(objHead); w.Write(spriteFetchDots); w.Write(spriteWait); w.Write(leftTileSeen);
        w.Write(pendBc); w.Write(pendOc); w.Write(pendOa); w.Write(pendAttr); w.Write(pendX); for (int i = 0; i < 8; i++) w.Write(pendDue[i]);
        w.Write(pendHead); w.Write(pendCount); w.Write(bgpOld); w.Write(obp0Old); w.Write(obp1Old); w.Write(bgpWriteDot); w.Write(obp0WriteDot); w.Write(obp1WriteDot);
    }

    /// <summary>The OAM scan state (the board appends it to the state, version 8 on).</summary>
    public void SaveScanState(BinaryWriter w) { w.Write(scanY); w.Write(scanX); w.Write(scanCount); w.Write(scanLine); w.Write(lineSerial); w.Write(oamHidden); }
    public void LoadScanState(BinaryReader r)
    {
        r.ReadBytes(40).CopyTo(scanY, 0); r.ReadBytes(40).CopyTo(scanX, 0);
        scanCount = r.ReadInt32(); scanLine = r.ReadInt32(); lineSerial = r.ReadInt32(); oamHidden = r.ReadBoolean();
    }
    /// <summary>A state from before version 8: nothing latched yet, hidden as the board's DMA says.</summary>
    public void ResetScanState(bool hidden) { scanCount = 0; scanLine = -1; lineSerial = 0; oamHidden = hidden; }

    public void LoadState(BinaryReader r)
    {
        bandOn = false;   // a Butchering band in progress belongs to the old timeline (see SmsVdp.LoadState)
        r.ReadBytes(Vram.Length).CopyTo(Vram, 0); r.ReadBytes(Oam.Length).CopyTo(Oam, 0);
        r.ReadBytes(64).CopyTo(BgPalRam, 0); r.ReadBytes(64).CopyTo(ObjPalRam, 0);
        Lcdc = r.ReadByte(); Scy = r.ReadByte(); Scx = r.ReadByte(); Lyc = r.ReadByte(); Bgp = r.ReadByte(); Obp0 = r.ReadByte(); Obp1 = r.ReadByte(); Wy = r.ReadByte(); Wx = r.ReadByte();
        statEnable = r.ReadByte(); vbk = r.ReadByte(); bcps = r.ReadByte(); ocps = r.ReadByte(); opri = r.ReadByte(); CompatMode = r.ReadBoolean(); FrameCount = r.ReadInt64();
        ly = r.ReadInt32(); dot = r.ReadInt32(); visMode = r.ReadInt32(); nextEvent = r.ReadInt32(); phase = r.ReadInt32(); drawing = r.ReadBoolean(); lyCmpVis = r.ReadInt32(); lyCmpIrq = r.ReadInt32(); lycEqual = r.ReadBoolean(); lycIrq = r.ReadBoolean();
        lyReadsZero = r.ReadBoolean(); src0 = r.ReadBoolean(); src1 = r.ReadBoolean(); src2 = r.ReadBoolean(); statLine = r.ReadBoolean(); firstLine = r.ReadBoolean(); skipFrame = r.ReadBoolean();
        offDots = r.ReadInt32(); windowLine = r.ReadInt32(); windowYTriggered = r.ReadBoolean(); windowRendered = r.ReadBoolean();
        lineSpriteCount = r.ReadInt32(); nextSprite = r.ReadInt32();
        for (int i = 0; i < 10; i++) { lineSprites[i] = r.ReadInt32(); spriteX[i] = r.ReadByte(); }
        m = r.ReadInt32(); lcdX = r.ReadInt32(); discard = r.ReadInt32(); scxLatched = r.ReadBoolean(); fineScroll = r.ReadInt32(); fetchDots = r.ReadInt32(); dummyFetch = r.ReadBoolean(); fetchX = r.ReadInt32();
        fetchWindow = r.ReadBoolean(); windowActive = r.ReadBoolean(); winFetchX = r.ReadInt32(); fetchStage = r.ReadInt32(); winSkip = r.ReadInt32(); tileIdx = r.ReadByte(); tileAttr = r.ReadByte(); tileLo = r.ReadByte(); tileHi = r.ReadByte();
        bgCount = r.ReadInt32(); bgLo = r.ReadByte(); bgHi = r.ReadByte(); bgAttr = r.ReadByte();
        r.ReadBytes(8).CopyTo(objColor, 0); r.ReadBytes(8).CopyTo(objAttr, 0); r.ReadBytes(8).CopyTo(objIndex, 0);
        objHead = r.ReadInt32(); spriteFetchDots = r.ReadInt32(); spriteWait = r.ReadInt32(); leftTileSeen = r.ReadBoolean();
        r.ReadBytes(8).CopyTo(pendBc, 0); r.ReadBytes(8).CopyTo(pendOc, 0); r.ReadBytes(8).CopyTo(pendOa, 0); r.ReadBytes(8).CopyTo(pendAttr, 0); r.ReadBytes(8).CopyTo(pendX, 0);
        for (int i = 0; i < 8; i++) pendDue[i] = r.ReadInt32();
        pendHead = r.ReadInt32(); pendCount = r.ReadInt32(); bgpOld = r.ReadByte(); obp0Old = r.ReadByte(); obp1Old = r.ReadByte(); bgpWriteDot = r.ReadInt32(); obp0WriteDot = r.ReadInt32(); obp1WriteDot = r.ReadInt32();
    }
}
