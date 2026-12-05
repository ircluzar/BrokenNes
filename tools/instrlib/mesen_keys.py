"""The cross-check emulator: Mesen 2 (headless --testRunner) plays a SNES ROM with the same pad script as the rip and logs
every S-DSP key-on (voice, SRCN, pitch, envelope registers), each sample's loudest ENVX after a key-on, and the audio RAM +
DSP registers at the last frame. Same approach as SNES_Album_dev/tests/mesen_dsp_check.py (write callbacks on $F2/$F3)."""
import json, os, shutil, subprocess, hashlib

MESEN = os.environ.get("MESEN_EXE") or r"C:\BrokenNes-tools\supervrun\Mesen2\Mesen.exe"
FPS = 60.0988
KEYS = {"a": "a", "b": "b", "x": "x", "y": "y", "l": "l", "r": "r", "up": "up", "down": "down", "left": "left",
        "right": "right", "start": "start", "select": "select"}

LUA = r'''
local frame, IN, dsp_addr, kon, envmax = 0, {}, 0, {}, {}
local cur = {}
local hcache = {}
local RAM = emu.memType.spcRam
local function hashsample(s)
  -- FNV-1a 32 of the sample's BRR from its directory start to its END block (the rip's brrSha1 span), cached 30 frames
  local d = emu.read(0x5D, emu.memType.spcDspRegisters) * 256 + s * 4
  local start = emu.read(d & 0xFFFF, RAM) + 256 * emu.read((d + 1) & 0xFFFF, RAM)
  local key = s .. ":" .. start .. ":" .. (frame // 30)
  local c = hcache[key]
  if c then return c end
  local h, a, n = 2166136261, start, 0
  while a + 9 <= 0x10000 and n < 7300 do
    for i = 0, 8 do h = ((h ~ emu.read(a + i, RAM)) * 16777619) & 0xFFFFFFFF end
    n = n + 1
    if emu.read(a, RAM) & 1 == 1 then break end
    a = a + 9
  end
  c = string.format("%d %08x %d", start, h, n * 9)
  hcache[key] = c
  return c
end
emu.addEventCallback(function() emu.setInput(IN, 0) end, emu.eventType.inputPolled)
local function R(r) return emu.read(r, emu.memType.spcDspRegisters) end
emu.addMemoryCallback(function(address, value)
  local a = address & 0xFFFF
  if a == 0xF2 then dsp_addr = value
  elseif a == 0xF3 and (dsp_addr & 0x7F) == 0x4C and value ~= 0 and frame >= FA then
    for v = 0, 7 do
      if (value >> v) & 1 == 1 then
        local b = v * 16
        local s = R(b + 4)
        cur[v] = s
        kon[#kon + 1] = string.format("%d %d %d %d %d %d %d %d %d %s", frame, v, s, R(b + 2) + 256 * R(b + 3), R(b + 5), R(b + 6), R(b + 7), R(b), R(b + 1), hashsample(s))
      end
    end
  end
end, emu.callbackType.write, 0xF2, 0xF3, emu.cpuType.spc, emu.memType.spcMemory)
emu.addEventCallback(function()
  frame = frame + 1
  for _, s in ipairs(SESSION) do
    if s[1] == frame then IN = {}; for _, k in ipairs(s[2]) do IN[k] = true end end
  end
  if frame >= FA then
    local st = emu.getState()
    for v = 0, 7 do
      local s = cur[v]
      if s ~= nil then
        local e = st["spc.dsp.voices[" .. v .. "].envVolume"] or 0
        local k = tostring(s)
        local m = envmax[k] or {0, 0}
        if e > m[1] then m[1] = e end
        if e >= 64 then m[2] = m[2] + 1 end
        envmax[k] = m
      end
    end
  end
  if frame == LAST then
    local f = io.open(OUT .. "/aram.bin", "wb")
    local ch = {}
    for a = 0, 0xFFFF do ch[#ch + 1] = string.char(emu.read(a, emu.memType.spcRam)) end
    f:write(table.concat(ch)); f:close()
    local d = io.open(OUT .. "/dsp.bin", "wb")
    for r = 0, 127 do d:write(string.char(R(r))) end
    d:close()
    local g = io.open(OUT .. "/kon.txt", "w"); g:write(table.concat(kon, "\n")); g:write("\n"); g:close()
    local e = {}
    for k, m in pairs(envmax) do e[#e + 1] = k .. " " .. m[1] .. " " .. m[2] end
    local h = io.open(OUT .. "/env.txt", "w"); h:write(table.concat(e, "\n")); h:write("\n"); h:close()
    emu.stop(0)
  end
end, emu.eventType.endFrame)
'''

def session(pad):
    """'frame:Btn+Btn,frame:' (the rip's --pad) -> [(frame, [mesen keys])]"""
    out = []
    for part in filter(None, (pad or "").split(",")):
        f, _, b = part.partition(":")
        out.append((int(f), [KEYS[x.lower()] for x in b.split("+") if x]))
    return out

def run(rom, frames, pad, out, listen_s=30.0, margin=300, mesen=MESEN):
    """runs (or reuses) one Mesen pass; returns the parsed result"""
    os.makedirs(out, exist_ok=True)
    key = json.dumps([os.path.basename(rom), frames, pad, listen_s, margin, 2])
    done = os.path.join(out, "done.json")
    if os.path.isfile(done) and json.load(open(done)).get("key") == key:
        return parse(out)
    for f in ("aram.bin", "dsp.bin", "kon.txt", "env.txt", "done.json"):
        if os.path.exists(os.path.join(out, f)): os.remove(os.path.join(out, f))
    fa = max(1, frames - int(listen_s * FPS) - margin)
    lua = os.path.join(out, "run.lua")
    with open(lua, "w", encoding="utf-8") as f:
        f.write("SESSION = {%s}\n" % ", ".join("{%d, {%s}}" % (fr + 1, ", ".join('"%s"' % k for k in ks)) for fr, ks in session(pad)))
        f.write("FA = %d\nLAST = %d\nOUT = %s\n" % (fa, frames, json.dumps(out.replace(os.sep, "/"))))
        f.write(LUA)
    romc = os.path.join(out, "rom" + os.path.splitext(rom)[1].lower())
    shutil.copyfile(rom, romc)
    for attempt in range(3):          # Mesen 2 --testRunner sometimes dies at start (0xC0000409); a retry runs it clean
        r = subprocess.run([mesen, romc, "--luaScriptsToLoad", lua, "--testRunner", "--timeout=900"],
                           stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace", timeout=1200)
        if os.path.isfile(os.path.join(out, "aram.bin")): break
    os.remove(romc)
    if not os.path.isfile(os.path.join(out, "aram.bin")):
        raise RuntimeError(f"Mesen did not finish ({r.returncode}): {r.stdout[-300:]}")
    json.dump({"key": key, "fa": fa, "rc": r.returncode}, open(done, "w"))
    return parse(out)

def sample_bytes(aram, dsp, srcn):
    """the sample's BRR from its directory start to its END block (the rip's brrSha1 span), and its loop address"""
    d = dsp[0x5D] * 256 + srcn * 4
    start = aram[d] | aram[d + 1] << 8; loop = aram[d + 2] | aram[d + 3] << 8
    a = start
    while a + 9 <= 0x10000:
        if aram[a] & 1: return bytes(aram[start:a + 9]), start, loop
        a += 9
    return None, start, loop

def fnv(b):
    """FNV-1a 32 as the Lua script hashes a keyed sample"""
    h = 2166136261
    for x in b: h = ((h ^ x) * 16777619) & 0xFFFFFFFF
    return "%08x" % h

def grid(pitches):
    """how well the pitch registers sit on one semitone grid: |mean of exp(2 pi i cents/100)| (1 = every note on the grid)"""
    import cmath, math
    p = [x for x in pitches if x > 0]
    if len(set(p)) < 2: return None
    z = sum(cmath.exp(2j * math.pi * (1200 * math.log2(x / 4096.0) % 100) / 100) for x in p) / len(p)
    return round(abs(z), 3)

def parse(out):
    aram = open(os.path.join(out, "aram.bin"), "rb").read(); dsp = open(os.path.join(out, "dsp.bin"), "rb").read()
    fa = json.load(open(os.path.join(out, "done.json")))["fa"]
    kons = []
    for ln in open(os.path.join(out, "kon.txt")):
        if ln.strip():
            x = ln.split(); f, v, s, p, a1, a2, g, vl, vr, st = map(int, x[:10])
            kons.append(dict(frame=f, voice=v, srcn=s, pitch=p, adsr1=a1, adsr2=a2, gain=g, vl=vl, vr=vr, start=st, fnv=x[10], length=int(x[11])))
    env = {}
    for ln in open(os.path.join(out, "env.txt")):
        if ln.strip():
            s, m, n = map(int, ln.split()); env[s] = (m, n)
    by = {}
    for k in kons:
        e = by.setdefault(k["srcn"], dict(keys=0, pitches=set(), frames=[], fnv=set(), plist=[]))
        e["keys"] += 1; e["pitches"].add(k["pitch"]); e["frames"].append(k["frame"]); e["fnv"].add(k["fnv"]); e["plist"].append(k["pitch"])
    samples = {}
    for s, e in by.items():
        b, start, loop = sample_bytes(aram, dsp, s)
        samples[s] = dict(keys=e["keys"], pitches=len(e["pitches"]), first=min(e["frames"]), last=max(e["frames"]),
                          env_max=env.get(s, (0, 0))[0], env_frames=env.get(s, (0, 0))[1],
                          sha1=hashlib.sha1(b).hexdigest() if b else None, start=start, loop=loop, brr=b, fnv=e["fnv"], grid=grid(e["plist"]))
    return dict(fa=fa, kons=kons, samples=samples, aram=aram, dsp=dsp)
