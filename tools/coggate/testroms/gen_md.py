#!/usr/bin/env python
"""RIG-GATE t104: a tiny Genesis test program, generated (hand-encoded 68000; the ROM is written, never committed).

  python -I tools/coggate/testroms/gen_md.py <outdir>

vdp_plane128_sat.bin: H40, plane size 128 x 32 cells (R16 = $03), plane A at $C000, sprite table at $FC00 (R5 = $7E: in H40 bit 0 is
  ignored, bit 1 is used). Plane A gets tile 1 (white) at row 1 column 0 ($C000 + 1 * 256) and tile 2 (green) at row 0 column 64
  ($C080): with 128-cell rows the screen shows white at row 1; a VDP that took the rows as 64 cells would show the green tile there
  instead. Sprite 0 (tile 2, 8 x 8) at (100, 100) lives only in the table at $FC00; a VDP that dropped bit 1 of R5 would read $F800 (zeros).
"""
import os, struct, sys


def w(*v): return b''.join(struct.pack('>H', x) for x in v)
def l(x): return struct.pack('>I', x)


def vram_w(addr): return 0x40000000 | ((addr & 0x3FFF) << 16) | (addr >> 14)


def program():
    c = b''
    c += w(0x1039) + l(0xA10001) + w(0x0200, 0x000F) + w(0x670A) + w(0x23FC) + l(0x53454741) + l(0xA14000)   # TMSS
    c += w(0x43F9) + l(0xC00004) + w(0x41F9) + l(0xC00000)                                                 # lea VDP ctrl,a1 / data,a0
    regs = {0: 0x04, 1: 0x54, 2: 0x30, 3: 0x00, 4: 0x02, 5: 0x7E, 7: 0x00, 10: 0xFF, 11: 0x00, 12: 0x81, 13: 0x3C, 15: 0x02, 16: 0x03, 17: 0x00, 18: 0x00}
    for r, v in regs.items():
        c += w(0x32BC, 0x8000 | r << 8 | v)                                                                # move.w #,(a1)
    def setaddr(cmd): return w(0x22BC) + l(cmd)                                                            # move.l #,(a1)
    def data_w(v): return w(0x30BC, v)                                                                     # move.w #,(a0)
    def data_l(v): return w(0x20BC) + l(v)                                                                 # move.l #,(a0)
    c += setaddr(0xC0000000) + data_w(0x0000) + data_w(0x0EEE) + data_w(0x00E0)                            # CRAM 0-2: black, white, green
    c += setaddr(vram_w(0x0020)) + b''.join(data_l(0x11111111) for _ in range(8)) + b''.join(data_l(0x22222222) for _ in range(8))
    c += setaddr(vram_w(0xC000 + 256)) + data_w(0x0001)
    c += setaddr(vram_w(0xC080)) + data_w(0x0002)
    c += setaddr(vram_w(0xFC00)) + data_w(128 + 100) + data_w(0x0000) + data_w(0x0002) + data_w(128 + 100)
    c += w(0x60FE)                                                                                         # bra.s *
    return c


def rom():
    r = bytearray(0x10000)
    r[0:8] = l(0x00FFFE00) + l(0x00000200)
    for v in range(2, 64):
        r[v * 4:v * 4 + 4] = l(0x00000200)
    r[0x100:0x110] = b'SEGA MEGA DRIVE '
    r[0x120:0x130] = b'RIG-GATE VDP    '
    r[0x1A0:0x1A8] = l(0) + l(0xFFFF)
    r[0x1F0:0x1F3] = b'JUE'
    p = program()
    r[0x200:0x200 + len(p)] = p
    return bytes(r)


if __name__ == '__main__':
    out = sys.argv[1]
    os.makedirs(out, exist_ok=True)
    open(os.path.join(out, 'vdp_plane128_sat.bin'), 'wb').write(rom())
    print('vdp_plane128_sat.bin')
