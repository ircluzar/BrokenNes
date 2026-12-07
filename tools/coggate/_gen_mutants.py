# Writes mutants.json (run by hand when the list changes; the JSON is what the tools read).
#   python -I tools/coggate/_gen_mutants.py
import json, os, collections
W = 'Windows/NesEmulator/'
M = []
def op(id, fam, scope, file, find, repl, why, nth=0, expect='', raw=False):
    M.append(dict(id=id, family=fam, kind='operator', scope=scope, file=(file if raw else W + file), find=find, replace=repl, nth=nth, why=why, expect=expect))
def rev(id, fam, scope, commit, why, expect=''):
    M.append(dict(id=id, family=fam, kind='revert', scope=scope, commit=commit, why=why, expect=expect))

# ---------------- controls
M.append(dict(id='ctl-null', family='control', kind='null', scope='all+x86', why='unmutated source through the mutant builder: must kill 0', expect='0 kills'))
op('ctl-equiv', 'control', 'all+x86', 'cpus/CPU_FIX.cs', '\tpublic void SetZN(byte value) {', '\tpublic void SetZN(byte value) { int mutantDeadLocal = 0; _ = mutantDeadLocal;', 'a dead local: no semantic change, must kill 0', expect='0 kills')
op('ctl-gross', 'control', 'all+x86', 'Workshop/RomTestCli.cs', 'ulong h = 14695981039346656037UL;', 'ulong h = 14695981039346656038UL;', 'romtest picture hash seed changed: must kill every romtest case', expect='every romtest case', raw=True)

# ---------------- NES, operators
c = 'cpus/CPU_FIX.cs'
op('nes-cpu-adc-vflag', 'nes', 'nesx', c, 'SetFlag(FLAG_V, (~(A ^ m) & (A ^ sum) & 0x80) != 0);', 'SetFlag(FLAG_V, (~(A ^ m) & (A ^ sum) & 0x40) != 0);', 'ADC overflow flag from bit 6', nth=1)
op('nes-cpu-bit-vflag', 'nes', 'nesx', c, 'SetFlag(FLAG_V, (value & 0x40) != 0);', 'SetFlag(FLAG_V, (value & 0x20) != 0);', 'BIT copies bit 5 into V', nth=1)
op('nes-cpu-php-bflag', 'nes', 'nesx', c, 'StackPush((byte)(status | (1 << FLAG_B) | (1 << FLAG_UNUSED)));', 'StackPush((byte)(status | (1 << FLAG_UNUSED)));', 'PHP pushes without the B flag', nth=1)
op('nes-cpu-cmp-carry', 'nes', 'nesx', c, 'SetFlag(FLAG_C, r >= M);', 'SetFlag(FLAG_C, r > M);', 'compare: carry clear on equal', nth=1)
op('nes-cpu-adc-imm-cycles', 'nes', 'nesx', c, 'case 0x69: return ADC(Immediate, 2);', 'case 0x69: return ADC(Immediate, 3);', 'ADC #imm takes 3 cycles (timing only)')
op('nes-cpu-sax-unofficial', 'nes', 'nesx', c, 'bus.Write(addr.address, (byte)(A & X));', 'bus.Write(addr.address, (byte)(A | X));', 'unofficial SAX stores A|X', nth=1, expect='hole: unofficial opcodes')
p = 'ppus/PPU_FIX.cs'
op('nes-ppu-oddframe-skip', 'nes', 'nesx', p, 'if (scanline == 261 && scanlineCycle == 340 && oddFrame && (PPUMASK & 0x18) != 0)', 'if (scanline == 261 && scanlineCycle == 340 && !oddFrame && (PPUMASK & 0x18) != 0)', 'the skipped dot falls on even frames')
op('nes-ppu-finex', 'nes', 'nesx', p, 'fineX = (byte)(value & 0x07);', 'fineX = (byte)(value & 0x03);', 'fine X scroll loses bit 2')
op('nes-ppu-status-overflow-bit', 'nes', 'nesx', p, 'result = (byte)((status & 0xE0) | (ReadPpuOpenBus() & 0x1F));', 'result = (byte)((status & 0xC0) | (ReadPpuOpenBus() & 0x3F));', '$2002 no longer drives the sprite overflow bit')
# t104: re-targeted. The Workshop defines NES_TWIN, so the #else line t101 changed is not compiled there (an equivalent mutant in every gate run); the #if NES_TWIN copy is the live one.
op('nes-ppu-sprite0-x255', 'nes', 'nesx', p, 'if (i == 0 && sprZeroOnLine && bgPix != 0 && x != 255)', 'if (i == 0 && sprZeroOnLine && bgPix != 0)', 'sprite 0 hit allowed at x=255', nth=1)
op('nes-ppu-vbl-suppress-dot', 'nes', 'nesx', p, 'if (scanline == 241 && scanlineCycle == 1) suppressVblank = true;', 'if (scanline == 241 && scanlineCycle == 0) suppressVblank = true;', '$2002 race: suppression one dot early')
op('nes-ppu-8sprite-limit', 'nes', 'nesx', p, 'if (nSprCount == 8)', 'if (nSprCount == 9)', 'nine sprites per line', expect='maybe hole')
op('nes-state-ppu-oddframe', 'nes', 'nesx', p, ' staticFrameCounter=s.staticFrameCounter; oddFrame=s.oddFrame; RefreshColorMask();', ' staticFrameCounter=s.staticFrameCounter; RefreshColorMask();', 'save state load forgets the odd-frame flag')
a = 'apus/APU_FIX.cs'
op('nes-apu-duty-index', 'nes', 'nesx', a, 'var pattern = PulseDutyTable[duty & 3]; int bit = pattern[seqIndex];', 'var pattern = PulseDutyTable[duty & 1]; int bit = pattern[seqIndex];', 'pulse duty 2 and 3 sound as 0 and 1', expect='hole: NES sound is not hashed')
op('nes-apu-noise-period', 'nes', 'nesx', a, '{ 4,8,16,32,64,96,128,160,202,254,380,508,762,1016,2034,4068 }', '{ 4,8,16,32,64,96,128,160,200,254,380,508,762,1016,2034,4068 }', 'noise period 8 is 200', expect='hole: NES sound is not hashed')
op('nes-apu-length-table', 'nes', 'nesx', a, '{ 10,254,20,2,40,4,80,6,160,8,', '{ 10,254,20,2,40,4,80,8,160,8,', 'length counter entry 7 is 8', expect='maybe hole')
op('nes-apu-frame-length', 'nes', 'nesx', a, 'frameCycle -= 29830;', 'frameCycle -= 29828;', '4-step frame sequence is 2 cycles short (frame IRQ drifts)', nth=1)
op('nes-apu-dmc-irq', 'nes', 'nesx', a, 'else if(dmc_irqEnable){ dmc_irqFlag = true; UpdateIrqLine(); }', 'else if(dmc_irqEnable){ dmc_irqFlag = false; UpdateIrqLine(); }', 'DMC end-of-sample IRQ never raised')
op('nes-map4-irq-reload', 'nes', 'nes', 'mappers/Mapper4.cs', 'if (irqCounter == 0 || irqReloadPending) {', 'if (irqCounter == 0) {', 'MMC3 ignores a pending reload')
op('nes-map1-prg-mask', 'nes', 'nes', 'mappers/Mapper1.cs', 'prgBank = (byte)(shiftRegister & 0x0F);', 'prgBank = (byte)(shiftRegister & 0x07);', 'MMC1 PRG bank loses bit 3')
op('nes-map2-prg-mask', 'nes', 'nes', 'mappers/Mapper2.cs', 'prgBank = (byte)(val & 0x0F);', 'prgBank = (byte)(val & 0x07);', 'UNROM PRG bank loses bit 3', expect='hole unless a 256K UNROM game is in the suite')
op('nes-map7-nametable', 'nes', 'nes', 'mappers/Mapper7.cs', 'highNametable = (value & 0x10) != 0;', 'highNametable = (value & 0x20) != 0;', 'AxROM one-screen select from the wrong bit')
op('nes-map66-chr-mask', 'nes', 'nes', 'mappers/Mapper66.cs', 'SetChr8(value & 0x03);', 'SetChr8(value & 0x01);', 'GxROM CHR bank loses bit 1')
op('nes-map33-mirroring', 'nes', 'nes', 'mappers/Mapper33.cs', 'if ((value & 0x40) != 0) cart.SetMirroring(Mirroring.Horizontal); else cart.SetMirroring(Mirroring.Vertical);', 'if ((value & 0x40) == 0) cart.SetMirroring(Mirroring.Horizontal); else cart.SetMirroring(Mirroring.Vertical);', 'mapper 33 mirroring inverted', expect='hole: no mapper 33 case')
op('nes-cpufmc-cmp-carry', 'nes', 'nesx', 'cpus/CPU_FMC.cs', 'SetFlag(FLAG_C, r >= M);', 'SetFlag(FLAG_C, r > M);', 'CPU_FMC compare carry (a non-default core)', nth=1)
# ---------------- NES, reverts of known fixes
rev('rev-nes-mmc3-e000-ack', 'nes', 'nesx', '32bc1c0be', 'MMC3 $E000 releases the latched IRQ (Rampart, R.B.I. 3)', 'nesfix-deeprun-rampart/rbi3')
rev('rev-nes-mmc6', 'nes', 'nesx', '94658ec07', 'MMC6 for StarTropics', 'nesfix-deeprun-startropics2-mmc6')
rev('rev-nes-mmc3-sprite-fetch-clock', 'nes', 'nesx', '7f5fe9c78', 'MMC3 clocks on the first sprite fetch (Hunt for Red October)', 'nesfix-r6-hro')
rev('rev-nes-2004-render-write', 'nes', 'nesx', '388f70233', '$2004 writes while rendering, precise OAM DMA (Spot)', 'no Spot case: maybe hole')
rev('rev-nes-4015-dmc-irq', 'nes', 'nesx', '6a4aae134', '$4015 write drops the IRQ only when it clears the DMC IRQ (NWC)', 'nesfix-r5-nwc')
rev('rev-nes-oamaddr-render-off', 'nes', 'nesx', 'bf917ff67', 'rendering off mid sprite evaluation (T&C Surf)', 'nesfix-r5-tcsurf')
rev('rev-nes-map71-firehawk', 'nes', 'nes', '68552cdf3', 'mapper 71 BF9097 one-screen select (Fire Hawk)', 'nesfix-r4-firehawk')
rev('rev-nes-2007-render-bus', 'nes', 'nesx', 'b1494c7a6', '$2007 write during rendering (Commando)', 'nesfix-r4-commando')
rev('rev-nes-fourscreen', 'nes', 'nesx', '70df4fe3a', 'four-screen nametables (Rad Racer II)', 'nesfix-r3-radracer2')
rev('rev-nes-machrider-mirroring', 'nes', 'nesx', 'c0fd92406', 'Mach Rider / Hogan mirroring by table', 'nesfix-r3-machrider/hogan')
rev('rev-nes-2002-vbl-race', 'nes', 'nesx', '9ee3e909e', '$2002 VBlank race', '')
rev('rev-nes-mmc5-inframe', 'nes', 'nesx', '3b0fc1a7c', 'MMC5 in-frame flag drops at line 240; 64K work RAM', 'nesfix-m005-nobunaga2')
rev('rev-nes-mmc1-consecutive', 'nes', 'nesx', 'd32233e71', 'MMC1 ignores consecutive-cycle writes; SUROM', 'nesfix-m001-billted/dw4')
rev('rev-nes-mmc5-irq-restart', 'nes', 'nes', '11e9ae30b', 'MMC5 scanline IRQ counter restarts every frame (Castlevania III)', 'corpus-m005-mmc5-cv3')
rev('rev-nes-map33-90', 'nes', 'nes', '682f62c21', 'mappers 33/90 CHR bits and IRQ', 'hole: no case (noted untested when made)')
rev('rev-nes-2002-3dots', 'nes', 'nesx', 'a547661c5', 'PPUSTATUS reads see the PPU 3 dots later', '')
# t104: the revert of e7aa2cfb8 no longer compiles (Read4016's signature moved on); the same fix taken out as an operator
op('rev-nes-4016-openbus', 'nes', 'nesx', 'board/Input.cs', 'result |= (byte)(openBus & 0xC0);', 'result |= 0;', '$4016/$4017 open-bus bits 6-7 (e7aa2cfb8, as an operator)')
rev('rev-nes-state-undo', 'nes', 'nesx', '5eb468c37', 'save states: CPU_FIX interrupt bookkeeping rides in the state', 'savestate cases')
rev('rev-nes-poweron-state', 'nes', 'nesx', 'e180872df', 'a power-on state carries its pending reset sequence', 'maybe hole (timeflow replay only)')

# ---------------- SNES
s = 'snes/'
op('snes-cpu-adc8-carry', 'snes', 'console', s+'CPU_SFC.cs', 'if (!dec) result = a + (int)data + c;', 'if (!dec) result = a + (int)data;', '65816 8-bit binary ADC ignores carry', nth=1)
op('snes-cpu-xba-flags', 'snes', 'console', s+'CPU_SFC.cs', 'A = (ushort)(A >> 8 | A << 8); NZ8(A); break;', 'A = (ushort)(A >> 8 | A << 8); break;', 'XBA sets no flags')
op('snes-cpu-clc-cycles', 'snes', 'console', s+'CPU_SFC.cs', 'case 0x18: Io(); SetFlag(FC, false); break;', 'case 0x18: SetFlag(FC, false); break;', 'CLC without its internal cycle (timing only)')
op('snes-ppu-mosaic-size', 'snes', 'console', s+'PPU_SFC.cs', 'case 0x06: mosaic = v; break;', 'case 0x06: mosaic = (byte)(v & 0x0F); break;', 'mosaic size always 1', expect='maybe hole')
op('snes-ppu-m7-center', 'snes', 'console', s+'PPU_SFC.cs', 'case 0x1F: m7x = (short)(((v << 8) | m7Latch) << 19 >> 19); m7Latch = v; break;', 'case 0x1F: m7x = (short)(((v << 8) | m7Latch) << 20 >> 20); m7Latch = v; break;', 'mode 7 centre X is 12 bits')
op('snes-board-rdnmi-clear', 'snes', 'console', s+'BOARD_SFC.cs', '| (mdr & 0x70) | 0x02); nmiFlag = false; return v; }', '| (mdr & 0x70) | 0x02); return v; }', '$4210 read does not clear the NMI flag')
op('snes-board-mul-rddiv', 'snes', 'console', s+'BOARD_SFC.cs', 'rdmpy = (ushort)(wrmpya * value); rddiv = value; break;', 'rdmpy = (ushort)(wrmpya * value); break;', 'multiply leaves RDDIV alone', expect='maybe hole')
op('snes-dsp-gauss-shift', 'snes', 'console', s+'DSP_SFC.cs', 'int out0 = (Gauss[fwd] * v.Buf[p]) >> 11;', 'int out0 = (Gauss[fwd] * v.Buf[p]) >> 10;', 'S-DSP first Gaussian tap twice as loud (sound only)')
op('snes-dsp-kon-delay', 'snes', 'console', s+'DSP_SFC.cs', 'if ((kon & bit) != 0) { v.KonDelay = 5; v.Mode = EnvMode.Attack; }', 'if ((kon & bit) != 0) { v.KonDelay = 4; v.Mode = EnvMode.Attack; }', 'key-on delay one sample short (sound only)')
op('snes-smp-mov-y-flags', 'snes', 'console', s+'SMP_SFC.cs', 'case 0x8D: Y = NZ(Fetch()); break;', 'case 0x8D: Y = Fetch(); break;', 'SPC700 MOV Y,#imm sets no flags')
op('snes-gsu-alt1', 'snes', 'console', s+'GSU_SFC.cs', 'case 13: sfr = (ushort)((sfr & ~(FB | FALT2)) | FALT1); return;', 'case 13: sfr = (ushort)((sfr & ~FB) | FALT1); return;', 'Super FX ALT1 keeps ALT2', expect='Star Fox / Yoshi')
op('snes-sa1-mul-clear', 'snes', 'console', s+'SA1_SFC.cs', 'case 0x2250: mcnt = v; if ((v & 2) != 0) mr = 0; break;', 'case 0x2250: mcnt = v; break;', 'SA-1 arithmetic control does not clear the sum', expect='Kirby Super Star, maybe hole')
op('snes-dsp1-multiply', 'snes', 'console', s+'DSP1_SFC.cs', 'private static short Multiply(short a, short b) => (short)((a * b) >> 15);', 'private static short Multiply(short a, short b) => (short)((a * b) >> 14);', 'DSP-1 multiply shift', expect='Super Mario Kart')
op('snes-state-cpu-dbr', 'snes', 'console', s+'CPU_SFC.State.cs', 'DBR = r.ReadByte(); PBR = r.ReadByte();', 'r.ReadByte(); PBR = r.ReadByte();', 'state load forgets the data bank register', expect='rewind cases')
rev('rev-snes-nmi-midvblank', 'snes', 'console', 'dfe2e038f', 'NMI raised by enabling NMITIMEN mid-vblank (War 3010)', 'hole: no War 3010 case')
rev('rev-snes-autojoy-shift', 'snes', 'console', '6a2ea9b77', 'auto-joypad leaves the shift registers exhausted (NHL 94)', 'hole: no NHL 94 case')
rev('rev-snes-exhirom', 'snes', 'console', '7f3e727f3', 'ExHiROM cartridges', 'hole: no ExHiROM case')
rev('rev-snes-dsp1-inverse', 'snes', 'console', 'f1a36c1b4', 'DSP-1 Inverse hang', 'hole (fuzz found it)')

# ---------------- Game Boy / Color
g = 'gb/'
op('gb-cpu-daa', 'gb', 'console', g+'CPU_GB.cs', 'if ((F & FC) != 0 || a > 0x99) { a += 0x60; F |= FC; }', 'if ((F & FC) != 0 || a > 0x9F) { a += 0x60; F |= FC; }', 'DAA high-digit threshold')
op('gb-cpu-jr-cycles', 'gb', 'console', g+'CPU_GB.cs', 'case 0x18: { sbyte e = (sbyte)Fetch(); PC = (ushort)(PC + e); bus.Idle(); return; }', 'case 0x18: { sbyte e = (sbyte)Fetch(); PC = (ushort)(PC + e); return; }', 'JR without its internal cycle (timing only)')
op('gb-ppu-scx-fine', 'gb', 'console', g+'PPU_GB.cs', 'fineScroll = Scx & 7;', 'fineScroll = Scx & 3;', 'fine scroll loses bit 2')
op('gb-ppu-window-x', 'gb', 'console', g+'PPU_GB.cs', '&& lcdX + 7 == Wx)', '&& lcdX + 8 == Wx)', 'window starts one pixel early', expect='maybe hole: does the one GB game use the window?')
op('gb-timer-reload', 'gb', 'console', g+'BOARD_GB.cs', 'if (timaState == 1) { tima = tma; iflag |= 0x04; timaState = 2; }', 'if (timaState == 1) { tima = 0; iflag |= 0x04; timaState = 2; }', 'TIMA reloads 0, not TMA')
op('gb-apu-duty', 'gb', 'console', g+'APU_GB.cs', '{ 0x80, 0x81, 0xE1, 0x7E }', '{ 0x80, 0x81, 0xE1, 0x7F }', 'pulse duty 3 pattern (sound only)')
op('gb-mbc-rombank-mask', 'gb', 'console', g+'GbCartridge.cs', 'case 1: romBank = v & 0x7F; if (romBank == 0) romBank = 1; break;', 'case 1: romBank = v & 0x3F; if (romBank == 0) romBank = 1; break;', 'MBC3 ROM bank loses bit 6', nth=2, expect='hole: no MBC3 case')
op('gbc-wram-bank', 'gbc', 'console', g+'BOARD_GB.cs', 'wramBank = v & 7; if (wramBank == 0) wramBank = 1;', 'wramBank = v & 3; if (wramBank == 0) wramBank = 1;', 'GBC work RAM bank loses bit 2', expect='hole: no GBC case')
op('gbc-vram-bank', 'gbc', 'console', g+'PPU_GB.cs', 'case 0x4F: if (Model == GbModel.Cgb) vbk = (byte)(v & 1); break;', 'case 0x4F: if (Model == GbModel.Cgb) vbk = 0; break;', 'GBC VRAM bank 1 never selected', expect='hole: no GBC case')
rev('rev-gb-lyc-dot454', 'gb', 'console', '31f874319', 'interrupt-side LYC comparison changes line at dot 454', '')
rev('rev-gb-wx-0-6', 'gb', 'console', '95ed7fe20', 'WX 0-6 window start', 'maybe hole')
rev('rev-gb-postboot-div', 'gb', 'console', 'c2074b106', 'post-boot joypad select and DIV phase', '')

# ---------------- Master System / Game Gear (and the Z80 the Genesis shares)
z = 'sega/Z80/'
op('z80-inc8-overflow', 'sms', 'console', z+'Z80.Alu.cs', '(v == 0x7F ? FPV : 0));', '(v == 0x7E ? FPV : 0));', 'INC r overflow flag one early', nth=1)
op('z80-djnz', 'sms', 'console', z+'Z80.Programs.cs', 'if ((Regs[rB] - 1) != 0)', 'if (Regs[rB] != 0)', 'DJNZ tests B before the decrement', nth=1)
op('z80-adc8-carry', 'sms', 'console', z+'Z80.Alu.cs', 'int sum = a + b + (Regs[rF] & FC);', 'int sum = a + b;', 'ADC ignores carry', nth=1)
op('sms-vdp-line-reload', 'sms', 'console', 'sms/SmsVdp.cs', 'if (lineCounter == 0) { lineCounter = Regs[10]; lineIrqPending = true; }', 'if (lineCounter == 0) { lineIrqPending = true; }', 'line counter not reloaded at zero')
op('sms-vdp-sat-base', 'sms', 'console', 'sms/SmsVdp.Render.cs', 'int satBase = (Regs[5] & 0x7E) << 7;', 'int satBase = (Regs[5] & 0x7C) << 7;', 'sprite table base loses a bit')
op('sms-vdp-sprite-limit', 'sms', 'console', 'sms/SmsVdp.Render.cs', 'if (found == 8)', 'if (found == 9)', 'nine sprites per line', nth=1, expect='maybe hole')
op('sms-psg-noise-tap', 'sms', 'console', 'sega/Sn76489.cs', 'int feedback = white ? ((shift ^ (shift >> 3)) & 1) : (shift & 1);', 'int feedback = white ? ((shift ^ (shift >> 2)) & 1) : (shift & 1);', 'white noise tap (sound only)')
# t105: the revert of 89ab48575 only removed a tool setting that is never on in the app (an equivalent mutant: 0 kills in t101-t104);
# re-expressed as the behaviour that setting stands for: the line counter powers up at 0 (the oracle's way), so a game that enables the line
# interrupt before its first status read takes one extra interrupt at its first EI (Shining Force II on the Game Gear)
op('rev-gg-shining-force-boot', 'gg', 'console', 'sms/SmsVdp.cs', 'lineCounter = OracleLineCounterAtPowerOn != 0 ? 0 : 0xFF;', 'lineCounter = 0;', 'Shining Force II (GG) boot interrupt: line counter powers up at 0 (89ab48575 re-expressed)', expect='sega-gg-shining-force-2')
rev('rev-sms-postbios-shadow', 'sms', 'console', 'c6ab26932', 'post-BIOS shadow registers', '')
rev('rev-sms-fm-hotswap-crash', 'sms', 'console', '7cd7e7a88', 'NES-FM:FIX crash after a hot swap', 'sega-sms-sonic-fm-on-nes / hot-swaps')
rev('rev-sms-fm-state', 'sms', 'console', '1912d8dfd', 'Japanese FM keeps instruments across a state load or core swap', '')
# t104: 4760b2733 no longer reverts; its core change (the Genesis PSG variant) taken out of the Genesis sound unit as an operator
op('rev-psg-nuked-verified', 'md', 'console', 'md/MdSoundUnit.cs', 'psg = new Sn76489(t.MasterHz / t.Psg.Divider, machine.SampleRate, PsgVariant.MegaDrive);', 'psg = new Sn76489(t.MasterHz / t.Psg.Divider, machine.SampleRate, PsgVariant.Sega);', 'Genesis PSG variant (period 0/1 flips) lost: the Sega part instead (4760b2733, as an operator)')

# ---------------- Genesis
m = 'md/'
op('md-cpu-mulu', 'md', 'console', m+'M68k.Ops2.cs', 'uint result = source * target;', 'uint result = (source * target) & 0x7FFFFFFF;', 'MULU loses bit 31', nth=1)
op('md-vdp-hint-reload', 'md', 'console', m+'MdVdp.cs', 'else hintCounter = Reg[10];', 'else hintCounter = 0;', 'H-int counter outside the picture is 0')
# t104: re-targeted. The t101 site (MdVdp.RenderPlaneDump) is a debugging picture the apps never draw: an equivalent mutant there.
op('md-vdp-plane-width', 'md', 'console', m+'MdVdpRender.cs', 'int wCells = ws == 1 ? 64 : ws == 3 ? 128 : 32;', 'int wCells = ws == 1 ? 64 : ws == 3 ? 64 : 32;', '128-cell planes are 64 wide (picture renderer)', expect='maybe hole')
# t104: re-targeted. The t101 site (MdVdp.RebuildSpriteCache) only runs for tools that set the memories directly: an equivalent mutant there.
op('md-vdp-sat-mask', 'md', 'console', m+'MdVdpRender.cs', 'int sat = (Reg[5] & (H40 ? 0x7E : 0x7F)) << 9;', 'int sat = (Reg[5] & (H40 ? 0x7C : 0x7F)) << 9;', 'sprite table base loses a bit in H40 (sprite line evaluation)', nth=1)
op('md-ym-dac-enable-bit', 'md', 'console', 'sega/Ym2612.cs', 'else if (address == 0x2B) dacEnable = (value & 0x80) != 0;', 'else if (address == 0x2B) dacEnable = (value & 0x40) != 0;', 'DAC enable from the wrong bit (sound only)')
op('md-ym-lfo-enable-bit', 'md', 'console', 'sega/Ym2612.cs', 'bool lfoOn = (regs[0x22] & 8) != 0;', 'bool lfoOn = (regs[0x22] & 4) != 0;', 'LFO enable from the wrong bit (sound only)', expect='maybe hole')
op('md-busreq-polarity', 'md', 'console', m+'BOARD_MD.cs', '(Sound.IsBusGranted(now) ? 0x0000 : 0x0100)', '(Sound.IsBusGranted(now) ? 0x0100 : 0x0000)', 'BUSREQ read polarity', nth=1)
op('md-svp-regwrite', 'md', 'console', m+'MdSvp.cs', 'case 0x04: tmpv = iramRom[pc]; pc = (pc + 1) & 0xFFFF; RegWrite((op & 0xF0) >> 4, tmpv); break;', 'case 0x04: tmpv = iramRom[pc]; pc = (pc + 1) & 0xFFFF; RegWrite((op & 0x70) >> 4, tmpv); break;', 'SVP load-immediate picks the wrong register', expect='Virtua Racing')
op('md-state-hint-counter', 'md', 'console', m+'MdVdpState.cs', 'hintCounter = r.ReadInt32();', 'hintCounter = 0 * r.ReadInt32();', 'state load forgets the H-int counter', expect='maybe hole')
# t104: DROPPED rev-md-titan-refresh (95bb27908): the commit adds an experiment that is off by default (RefreshSkipVdp = false, VdpQuantumPhase = 0); taking it out changes nothing the apps run, so it is an equivalent mutant, not a hole
op('rev-md-hint-pending', 'md', 'console', 'md/MdVdp.cs', 'public static bool HintKeepNonzero = true;', 'public static bool HintKeepNonzero = false;', 'H-int counter zero while disabled stays pending (536387037, its own switch off)')
op('rev-md-flipped-sprite-limit', 'md', 'console', 'md/MdVdpRender.cs', 'public static bool SpriteCutByTile = true;', 'public static bool SpriteCutByTile = false;', 'flipped sprite cut by the per-line limit (9a182b28c, its own switch off)')
op('rev-md-shadow-colour15', 'md', 'console', 'md/MdVdpRender.cs', 'public static int SpriteNormalToColour = 14;', 'public static int SpriteNormalToColour = 15;', 'low-priority sprite colour 15 follows the shadow state (7b5834d82, the old range 14-15)')
rev('rev-md-eeprom-scl-sda', 'md', 'console', 'a45a9aecd', 'EEPROM SCL falling before SDA (NBA Jam)', 'hole: no EEPROM case')
rev('rev-md-busreq-reentry', 'md', 'console', '84852c7b9', 'sound unit re-entry guard during BUSREQ grant latency', '')
rev('rev-md-blst-ch3', 'md', 'console', '83e9143e6', 'BLST YM2612 channel-3 special mode crash', 'hole: harvest sound core')

# ---------------- x86 (battery self-checks only; the golden suite has no x86 case)
x = 'x86/'
op('x86-parity-table', 'x86', 'x86', x+'I386.cs', '(byte)((System.Numerics.BitOperations.PopCount((uint)i) & 1) == 0 ? 1 : 0)', '(byte)((System.Numerics.BitOperations.PopCount((uint)i) & 1) == 0 ? 0 : 1)', 'parity flag inverted')
op('x86-daa-threshold', 'x86', 'x86', x+'I386.Exec.cs', 'if (al > 0x99 || cf != 0) { S8(0, L8(0) + 0x60); Flags |= CF; }', 'if (al > 0x9f || cf != 0) { S8(0, L8(0) + 0x60); Flags |= CF; }', 'DAA high-digit threshold')
op('x86-cwde', 'x86', 'x86', x+'I386.Exec.cs', 'else R[0] = Sext16(L16(0)); return OK;', 'else R[0] = L16(0); return OK;', 'CWDE zero-extends')
op('x86-ata-count-zero', 'x86', 'x86', x+'Ata.cs', '_left = _count == 0 ? 256 : _count;', '_left = _count == 0 ? 255 : _count;', 'sector count 0 reads 255 sectors', nth=1, expect='maybe hole')
op('rev-x86-pit-missed-periods', 'x86', 'x86', 'x86/Pit8254.cs', 'public static bool NoTickDrop = Environment.GetEnvironmentVariable("X86_NOTICKDROP") == "1";', 'public static bool NoTickDrop = true;', 'PIT periods missed while IRQ 0 was masked are dropped (9be5d42de, its own switch on)')
rev('rev-x86-bios-63h', 'x86', 'x86', '088c431ad', 'fixed 63h byte at F000:FFE0 (Win98 VMM)', 'hole: needs Win98')

ids = [m_['id'] for m_ in M]
assert len(ids) == len(set(ids))
about = ('RIG-GATE Stage B mutants. kind operator: one text replacement in one file (nth=0: find must occur exactly once; nth=N: the Nth occurrence). '
         'kind revert: the commit is reverted (its .cs files under Windows/NesEmulator). kind null: nothing changes. '
         'scope: nes = NES ROM cases; nesx = those plus the console cases that name a NES chip; console = session / sega-run cases + walls; all = both; x86 = the battery x86 self-checks. Edit through _gen_mutants.py.')
json.dump(dict(_about=about, mutants=M), open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'mutants.json'), 'w', encoding='utf-8'), indent=1)
print(len(M), 'mutants', dict(collections.Counter(m_['family'] for m_ in M)), dict(collections.Counter(m_['kind'] for m_ in M)))
