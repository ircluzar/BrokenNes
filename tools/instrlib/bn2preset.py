"""Read / write the SNES parts of a .bn2preset (format: Plugin/BrokenNes2.Plugin/Presets/PresetFile.cs, InstrumentCodec.cs)."""
import json, struct, zlib, hashlib

FIELDS = ["env.adsr", "env.ar", "env.dr", "env.sl", "env.sr", "gain.mode", "gain.curve", "gain.rate",
          "vol.l", "vol.r", "tune.cents", "mix.echo", "mix.noise", "mix.pmod", "loop.addr"]

def _varint(b, p):
    v = s = 0
    while True:
        x = b[p]; p += 1; v |= (x & 0x7F) << s; s += 7
        if not x & 0x80: return v, p

def _put(o, v):
    while v >= 0x80: o.append(v & 0x7F | 0x80); v >>= 7
    o.append(v)

def unpack_ins(b):
    if b[:3] != b"INS": raise ValueError("not an instrument")
    if zlib.crc32(b[:-4]) != struct.unpack_from("<I", b, len(b) - 4)[0]: raise ValueError("instrument checksum")
    console, kind = b[4], b[5]
    index, origin = struct.unpack_from("<ii", b, 6)
    p = 14; f = {}
    for name in FIELDS:
        v, p = _varint(b, p); f[name] = (v >> 1) ^ -(v & 1)
    n, p = _varint(b, p); brr = b[p:p + n]
    return dict(console=console, kind=kind, index=index, origin=origin, fields=f, brr=bytes(brr))

def pack_ins(i):
    o = bytearray(b"INS"); o += bytes([1, i["console"], i["kind"]]); o += struct.pack("<ii", i["index"], i["origin"])
    for name in FIELDS:
        v = i["fields"][name]; _put(o, ((v << 1) ^ (v >> 31)) & 0xFFFFFFFF)
    _put(o, len(i["brr"])); o += i["brr"]
    o += struct.pack("<I", zlib.crc32(bytes(o)))
    return bytes(o)

def read(path):
    b = open(path, "rb").read()
    if b[:4] != b"BN2P": raise ValueError("not a preset")
    if zlib.crc32(b[:-4]) != struct.unpack_from("<I", b, len(b) - 4)[0]: raise ValueError("preset checksum")
    n = struct.unpack_from("<I", b, 8)[0]
    head = json.loads(b[12:12 + n]); p = 12 + n
    cnt = struct.unpack_from("<H", b, p)[0]; p += 2; blobs = []
    for _ in range(cnt):
        tag = b[p:p + 4].decode("latin1"); ln = struct.unpack_from("<I", b, p + 4)[0]
        blobs.append([tag, bytes(b[p + 8:p + 8 + ln])]); p += 8 + ln
    d = dict(head=head, blobs=blobs, raw_header=bytes(b[12:12 + n]), version=b[4:8])
    ins = next((x[1] for x in blobs if x[0] == "INS1"), None)
    d["ins"] = unpack_ins(ins) if ins else None
    return d

def write(path, d):
    """write d back (d['head'] re-serialized if changed; INS1/CLN1 from d['ins'] when given)"""
    hb = json.dumps(d["head"], separators=(",", ":"), ensure_ascii=True).encode() if d.get("head_dirty") else d["raw_header"]
    blobs = [list(x) for x in d["blobs"]]
    if d.get("ins_dirty"):
        pk = pack_ins(d["ins"])
        for x in blobs:
            if x[0] in ("INS1", "CLN1"): x[1] = pk
            if x[0] == "HIS1": x[1] = _his_replace(x[1], pk)
    o = bytearray(b"BN2P") + d["version"] + struct.pack("<I", len(hb)) + hb + struct.pack("<H", len(blobs))
    for tag, data in blobs: o += tag.encode("latin1") + struct.pack("<I", len(data)) + data
    o += struct.pack("<I", zlib.crc32(bytes(o)))
    open(path, "wb").write(o)

def brr_sha1(brr): return hashlib.sha1(brr).hexdigest()

def _his_replace(his, ins_bytes):
    """HIS1 (InstrumentHistory.Serialize): magic, version, pad, clean (len + bytes), final (len + bytes), ops..., CRC: both copies -> ins_bytes"""
    cl = struct.unpack_from("<i", his, 6)[0]; p = 10 + cl
    fl = struct.unpack_from("<i", his, p)[0]; rest = his[p + 4 + fl:-4]
    o = his[:6] + struct.pack("<i", len(ins_bytes)) + ins_bytes + struct.pack("<i", len(ins_bytes)) + ins_bytes + rest
    return o + struct.pack("<I", zlib.crc32(o))

def set_root(d, midi, why):
    """moves a rip's root to `midi` (FL key, C5 = 60) and re-bakes the tuning so FL key K still sounds concert K;
    header, XMD1 copy, INS1 / CLN1 / HIS1 all follow. Only for an unedited rip (history with no steps)."""
    h = d["head"]; old = h["root"]["midi"]; delta = midi - old
    if h.get("steps"): raise ValueError("an edited preset: its history would not replay")
    hz = round(440.0 * 2 ** ((midi - 69) / 12.0), 3)
    def fix(j):
        j["root"]["midi"] = round(midi, 2); j["root"]["hz"] = hz
        r = j.get("rip") or {}
        for k in ("playedLo", "playedHi"):
            if isinstance(r.get(k), (int, float)): r[k] = round(r[k] + delta, 2)
    fix(h)
    h["notes"] = h.get("notes", "") + f" Root moved {delta*100:+.0f} cents to {midi:.2f} by the rip gate: {why}"
    d["ins"]["fields"]["tune.cents"] = int(round((60 - midi) * 100))
    for x in d["blobs"]:
        if x[0] == "XMD1":
            j = json.loads(x[1]); fix(j); x[1] = json.dumps(j, separators=(",", ":")).encode()
    d["head_dirty"] = d["ins_dirty"] = True
    return d
