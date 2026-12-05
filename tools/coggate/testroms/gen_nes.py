#!/usr/bin/env python
"""RIG-GATE t104: two tiny NES test programs, generated (no assembler needed; the ROMs are written, never committed).

  python -I tools/coggate/testroms/gen_nes.py <outdir>

sprite0_x255.nes (NROM): an opaque background everywhere, sprite 0 (opaque) at X=255. Every frame the program polls $2002 bit 6 from
  the end of vblank to the next vblank; the background colour it then sets says whether a sprite 0 hit was seen (green) or not (red).
  Hardware: no hit at X=255, so red.
m33_mirror_chr.nes (mapper 33, Taito TC0190): $8000 = $40 (horizontal mirroring), $8002 = 1 (an odd 2 KB CHR bank). Nametable $2000 is
  filled with tile 0 and then $2400 with tile 1: horizontal mirroring makes $2400 the same page, so the screen shows tile 1. Tile 1 of
  2 KB CHR bank n is a solid block of colour (n mod 3) + 1, so the picture also says which CHR bank $8002 selected.
"""
import os, sys


class Asm:
    def __init__(self, org):
        self.org, self.b, self.lab, self.fix = org, bytearray(), {}, []

    def here(self): return self.org + len(self.b)
    def L(self, n): self.lab[n] = self.here()
    def db(self, *v): self.b += bytes(v)
    def lda_i(self, v): self.db(0xA9, v)
    def ldx_i(self, v): self.db(0xA2, v)
    def ldy_i(self, v): self.db(0xA0, v)
    def sta(self, a): self.db(0x8D, a & 0xFF, a >> 8)
    def stx(self, a): self.db(0x8E, a & 0xFF, a >> 8)
    def lda(self, a): self.db(0xAD, a & 0xFF, a >> 8)
    def bit(self, a): self.db(0x2C, a & 0xFF, a >> 8)
    def br(self, op, n): self.db(op, 0); self.fix.append((len(self.b) - 1, n))
    def jmp(self, n): self.db(0x4C, 0, 0); self.fix.append((len(self.b) - 2, n, 'abs'))

    def done(self):
        for f in self.fix:
            t = self.lab[f[1]]
            if len(f) == 3:
                self.b[f[0]] = t & 0xFF; self.b[f[0] + 1] = t >> 8
            else:
                d = t - (self.org + f[0] + 1); assert -128 <= d < 128, f; self.b[f[0]] = d & 0xFF
        return self.b


BPL, BMI, BNE, BEQ, BVS, BVC = 0x10, 0x30, 0xD0, 0xF0, 0x70, 0x50
FF, Z = bytes([0xFF]), bytes([0x00])


def common_init(a):
    a.db(0x78, 0xD8); a.ldx_i(0xFF); a.db(0x9A)            # SEI CLD LDX #$FF TXS
    a.lda_i(0); a.sta(0x2000); a.sta(0x2001)
    for k in range(2):
        a.L('vw%d' % k); a.bit(0x2002); a.br(BPL, 'vw%d' % k)


def ppu_addr(a, addr):
    a.lda(0x2002); a.lda_i(addr >> 8); a.sta(0x2006); a.lda_i(addr & 0xFF); a.sta(0x2006)


def fill(a, addr, value, count, tag):
    """count bytes of value at PPU addr (count a multiple of 256 or under 256 handled as pages + rest)."""
    ppu_addr(a, addr)
    a.lda_i(value)
    pages, rest = divmod(count, 256)
    if pages:
        a.ldy_i(pages); a.L(tag + 'p'); a.ldx_i(0); a.L(tag + 'x'); a.sta(0x2007); a.db(0xE8); a.br(BNE, tag + 'x'); a.db(0x88); a.br(BNE, tag + 'p')
    if rest:
        a.ldx_i(rest); a.L(tag + 'r'); a.sta(0x2007); a.db(0xCA); a.br(BNE, tag + 'r')


def ines(prg, chr_, mapper, mirror_v=False):
    h = bytes([0x4E, 0x45, 0x53, 0x1A, len(prg) // 16384, len(chr_) // 8192, ((mapper & 0xF) << 4) | (1 if mirror_v else 0), mapper & 0xF0]) + bytes(8)
    return h + bytes(prg) + bytes(chr_)


def sprite0():
    a = Asm(0xC000)
    common_init(a)
    ppu_addr(a, 0x3F00)
    for v in (0x0F, 0x30, 0x30, 0x30) + (0x0F,) * 12 + (0x0F, 0x30, 0x30, 0x30) + (0x0F,) * 12:
        a.lda_i(v); a.sta(0x2007)
    fill(a, 0x2000, 1, 960, 'nt')                 # tile 1 = opaque everywhere
    fill(a, 0x23C0, 0, 64, 'at')
    a.lda_i(0); a.sta(0x2003)                      # OAM: sprite 0 at (255, 100), tile 1; the others off screen
    for v in (100, 1, 0, 255):
        a.lda_i(v); a.sta(0x2004)
    a.ldx_i(252); a.L('oam'); a.lda_i(0xF8); a.sta(0x2004); a.db(0xCA); a.br(BNE, 'oam')
    a.L('frame')
    a.lda_i(0); a.sta(0x2005); a.sta(0x2005); a.sta(0x2000)
    a.lda_i(0x1E); a.sta(0x2001)                   # rendering on, left columns shown
    a.L('endvb'); a.bit(0x2002); a.br(BVS, 'endvb')   # wait for the hit flag to clear (pre-render line)
    a.ldy_i(0)                                     # Y = 0: no hit seen
    a.L('poll'); a.bit(0x2002); a.br(BMI, 'vb'); a.br(BVC, 'poll'); a.ldy_i(1)
    a.L('wait'); a.bit(0x2002); a.br(BPL, 'wait')
    a.L('vb')
    a.lda_i(0); a.sta(0x2001)                      # in vblank: rendering off, background colour 1 = verdict
    ppu_addr(a, 0x3F01)
    a.db(0x98); a.br(BEQ, 'miss'); a.lda_i(0x2A); a.jmp('set')   # TYA
    a.L('miss'); a.lda_i(0x16)
    a.L('set'); a.sta(0x2007)
    a.jmp('frame')
    code = a.done()
    prg = bytearray(16384); prg[:len(code)] = code
    prg[0x3FFA:0x3FFC] = bytes([0x00, 0xC0]); prg[0x3FFC:0x3FFE] = bytes([0x00, 0xC0]); prg[0x3FFE:] = bytes([0x00, 0xC0])
    chr_ = bytearray(8192)
    chr_[16:24] = FF * 8
    chr_[4096 + 16:4096 + 24] = FF * 8
    return ines(prg, chr_, 0)


def m33():
    a = Asm(0xE000)
    common_init(a)
    a.lda_i(0x40); a.sta(0x8000)                   # bit 6 set: horizontal mirroring; PRG bank 0
    a.lda_i(0x01); a.sta(0x8002)                   # 2 KB CHR bank 1 at $0000
    ppu_addr(a, 0x3F00)
    for v in (0x0F, 0x16, 0x2A, 0x12):
        a.lda_i(v); a.sta(0x2007)
    fill(a, 0x2000, 0, 960, 'n0')
    fill(a, 0x23C0, 0, 64, 'a0')
    fill(a, 0x2400, 1, 960, 'n1')
    fill(a, 0x27C0, 0, 64, 'a1')
    a.L('frame'); a.bit(0x2002); a.br(BPL, 'frame')
    a.lda_i(0); a.sta(0x2005); a.sta(0x2005); a.sta(0x2000)
    a.lda_i(0x0A); a.sta(0x2001)                   # background on
    a.jmp('frame')
    code = a.done()
    prg = bytearray(32768); prg[0x6000:0x6000 + len(code)] = code
    prg[0x7FFA:] = bytes([0x00, 0xE0, 0x00, 0xE0, 0x00, 0xE0])
    chr_ = bytearray(16384)
    for n in range(8):                             # 2 KB bank n: tile 1 solid colour (n % 3) + 1
        c = n % 3 + 1
        base = n * 2048 + 16
        chr_[base:base + 8] = (FF if c & 1 else Z) * 8
        chr_[base + 8:base + 16] = (FF if c & 2 else Z) * 8
    return ines(prg, chr_, 33)


def vwait(a, tag):
    a.L(tag); a.bit(0x2002); a.br(BPL, tag)


def show_colour_from_a(a):
    """A = a colour: background colour 1 (screen full of tile 1) becomes it, rendering on, then spin."""
    a.db(0x48)                                     # PHA
    vwait(a, 'sc_v')
    ppu_addr(a, 0x3F01); a.db(0x68); a.sta(0x2007)  # PLA, STA $2007
    a.lda_i(0); a.sta(0x2005); a.sta(0x2005); a.sta(0x2000); a.lda_i(0x0A); a.sta(0x2001)
    a.L('spin'); a.jmp('spin')


def screen_tile1(a):
    ppu_addr(a, 0x3F00)
    for v in (0x0F, 0x30):
        a.lda_i(v); a.sta(0x2007)
    fill(a, 0x2000, 1, 960, 'nt'); fill(a, 0x23C0, 0, 64, 'at')


def nrom(code, org=0xC000):
    prg = bytearray(16384); prg[:len(code)] = code
    prg[0x3FFA:] = bytes([0x00, 0xC0]) * 3
    chr_ = bytearray(8192); chr_[16:24] = FF * 8
    return ines(prg, chr_, 0)


def apu_len():
    """Pulse 1 length index 7 (6 half-frame clocks on hardware): count the frames until $4015 bit 0 drops; colour $11 + count."""
    a = Asm(0xC000)
    common_init(a); screen_tile1(a)
    a.lda_i(0x00); a.sta(0x4017)                   # 4-step sequence, IRQ allowed off below
    a.lda_i(0x40); a.sta(0x4017)                   # IRQ inhibit
    a.lda_i(0x01); a.sta(0x4015)
    a.lda_i(0x10); a.sta(0x4000)                   # length counting on (halt bit 5 clear), constant volume 0
    vwait(a, 'w0')
    a.lda_i(7 << 3); a.sta(0x4003)                 # length index 7
    a.ldx_i(0)
    a.L('cnt'); vwait(a, 'w1'); a.db(0xE8)          # INX per frame
    a.lda(0x4015); a.db(0x29, 0x01); a.br(BNE, 'cnt')   # AND #1
    a.db(0x8A); a.db(0x18); a.db(0x69, 0x11)       # TXA CLC ADC #$11
    show_colour_from_a(a)
    return nrom(a.done())


def open_bus_4016():
    """LDA $4016 (absolute: the bus last held $40, the high byte): bits 7-6 come from the open bus. Colour = (A & $C0) >> 2."""
    a = Asm(0xC000)
    common_init(a); screen_tile1(a)
    a.lda_i(1); a.sta(0x4016); a.lda_i(0); a.sta(0x4016)
    a.lda(0x4016); a.db(0x29, 0xC0, 0x4A, 0x4A)    # AND #$C0, LSR, LSR
    show_colour_from_a(a)
    return nrom(a.done())


def gxrom_chr2():
    """GxROM (mapper 66), 32 KB CHR: select CHR bank 2 (a bus-conflict-safe write to a ROM byte holding $02); tile 1 of bank n is colour n % 3 + 1."""
    a = Asm(0x8000)
    common_init(a)
    ppu_addr(a, 0x3F00)
    for v in (0x0F, 0x16, 0x2A, 0x12):
        a.lda_i(v); a.sta(0x2007)
    fill(a, 0x2000, 1, 960, 'nt'); fill(a, 0x23C0, 0, 64, 'at')
    a.lda_i(0x02); a.db(0x8D, 0xF0, 0xFF)          # STA $FFF0 (holds $02)
    vwait(a, 'gv')
    a.lda_i(0); a.sta(0x2005); a.sta(0x2005); a.sta(0x2000); a.lda_i(0x0A); a.sta(0x2001)
    a.L('spin'); a.jmp('spin')
    code = a.done()
    prg = bytearray(32768); prg[:len(code)] = code
    prg[0x7FF0] = 0x02
    prg[0x7FFA:] = bytes([0x00, 0x80]) * 3
    chr_ = bytearray(32768)
    for n in range(4):
        c = n % 3 + 1; base = n * 8192 + 16
        chr_[base:base + 8] = (FF if c & 1 else Z) * 8
        chr_[base + 8:base + 16] = (FF if c & 2 else Z) * 8
    return ines(prg, chr_, 66)


if __name__ == '__main__':
    out = sys.argv[1]
    os.makedirs(out, exist_ok=True)
    for name, data in (('sprite0_x255.nes', sprite0()), ('m33_mirror_chr.nes', m33()), ('apu_len7.nes', apu_len()), ('openbus_4016.nes', open_bus_4016()), ('gxrom_chr2.nes', gxrom_chr2())):
        open(os.path.join(out, name), 'wb').write(data)
        print(name, len(data))
