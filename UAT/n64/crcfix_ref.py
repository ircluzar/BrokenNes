# [UAT/n64] Independent Python reference of the IPL3 header checksum (6101/6102/7101/7102, 6103, 6106; 6105 not done),
# used to check SessionProbe crcfix (CrcFixGate.cs expected values) and to list stale-CRC dumps:
#   python -I UAT/n64/crcfix_ref.py <rom.z64> ...   -> "<file>: cic=.. header=.. calc=.. OK|MISMATCH" (z64 byte order only)
import sys, zlib
def rol(v, n): n &= 31; return ((v << n) | (v >> (32 - n))) & 0xFFFFFFFF if n else v
def calc(d):
    c = zlib.crc32(d[0x40:0x1000]) & 0xFFFFFFFF
    cic = {0x6170A4A1: "6101", 0x009E9EA3: "7102", 0x90BB6CB5: "6102", 0x0B050EE0: "6103", 0x98BC2C86: "6105", 0xACC8580A: "6106"}.get(c, "?")
    seed = {"6103": 0xA3886759, "6106": 0x1FEA617A}.get(cic, 0xF8CA4DDC)
    t1 = t2 = t3 = t4 = t5 = t6 = seed; M = 0xFFFFFFFF
    for i in range(0x1000, 0x101000, 4):
        x = int.from_bytes(d[i:i+4], 'big')
        if (t6 + x) & M < t6: t4 = (t4 + 1) & M
        t6 = (t6 + x) & M; t3 ^= x; r = rol(x, x & 31); t5 = (t5 + r) & M
        t2 = t2 ^ r if t2 > x else t2 ^ t6 ^ x
        t1 = (t1 + (t5 ^ x)) & M
    if cic == "6103": c1, c2 = ((t6 ^ t4) + t3) & M, ((t5 ^ t2) + t1) & M
    elif cic == "6106": c1, c2 = (t6 * t4 + t3) & M, (t5 * t2 + t1) & M
    else: c1, c2 = t6 ^ t4 ^ t3, t5 ^ t2 ^ t1
    return cic, c1, c2
for f in sys.argv[1:]:
    d = open(f, 'rb').read()
    cic, c1, c2 = calc(d)
    h1, h2 = int.from_bytes(d[0x10:0x14], 'big'), int.from_bytes(d[0x14:0x18], 'big')
    print(f"{f}: cic={cic} header={h1:08X} {h2:08X} calc={c1:08X} {c2:08X} {'OK' if (h1,h2)==(c1,c2) else 'MISMATCH'}")
