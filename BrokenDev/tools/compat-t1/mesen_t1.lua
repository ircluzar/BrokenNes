-- Tier-1 reference run (Great Compatibility Catalog P3/T1): Mesen 2 plays the same input script BrokenNes played and dumps raw
-- pictures around each checkpoint frame, then quits. No socket: one run per game, started as
--   Mesen.exe <rom> --luaScriptsToLoad mesen_t1.lua --testRunner --timeout=<s>
-- env: BNT1_INPUT  the romtest input script ("600:Start,610:,...": from that frame on, hold these buttons)
--      BNT1_SHOTS  "f1,f2,...": frames whose picture is wanted (frames completed since power-on)
--      BNT1_WIN    pictures from f-WIN..f+WIN are written (the two emulators' first frame can sit a frame or two apart)
--      BNT1_OUT    folder: writes m_<frame>.raw ("<w> <h>\n" + w*h little-endian 0xRRGGBB words)
local script = os.getenv("BNT1_INPUT") or ""
-- BNT1_INPUT_FILE: the script in a file (a 40-minute script is ~55k characters; one environment variable holds 32767)
do
  local fn = os.getenv("BNT1_INPUT_FILE")
  if fn and fn ~= "" then local fh = io.open(fn, "r"); if fh then script = fh:read("*a"):gsub("%s+$", ""); fh:close() end end
end
local outDir = os.getenv("BNT1_OUT")
local win = tonumber(os.getenv("BNT1_WIN") or "2")
if not outDir then emu.log("t1: BNT1_OUT missing"); emu.stop(3); return end
-- BNT1_MAP "a=one,b=two,start=pause": BrokenNes pad names -> this console's Mesen input names (empty = dropped)
local map = {}
for k, v in (os.getenv("BNT1_MAP") or ""):gmatch("(%w+)=(%w*)") do map[k] = v end
local steps = {}
for st in script:gmatch("[^,]+") do
  local f, b = st:match("^%s*(%d+)%s*:(.*)$")
  if f then
    local t = {}
    for n in b:gmatch("[^+%s]+") do
      local k = n:lower()
      if map[k] ~= nil then k = map[k] end
      if k ~= "" then t[k] = true end
    end
    steps[#steps + 1] = { f = tonumber(f), pad = t }
  end
end
table.sort(steps, function(a, b) return a.f < b.f end)
local want, last = {}, 0
for s in (os.getenv("BNT1_SHOTS") or ""):gmatch("%d+") do
  local f = tonumber(s)
  for k = f - win, f + win do if k >= 0 then want[k] = true end end
  if f + win > last then last = f + win end
end
local done, cur, pad = 0, 1, {}
local useHw = os.getenv("BNT1_HW") == "1"   -- t1-3, see below
-- BNT1_BOOT (t1-5): frames Mesen spends before the game's own first frame (its GBC boot without firmware: ~13; measured on Woody
-- Woodpecker Racing / Monster Rancher BC by the frame of each LCDC write, a constant 13-14 apart). Input steps and picture frame
-- numbers are counted from there, so step f and picture m_f mean BrokenNes's frame f.
local boot = tonumber(os.getenv("BNT1_BOOT") or "0") or 0
local function writeShot(path)
  local buf = emu.getScreenBuffer()
  local sz = emu.getScreenSize and emu.getScreenSize() or nil
  local w = sz and sz.width or 256
  local h = sz and sz.height or (#buf // w)
  -- SNES hi-res / interlace (release1 2026-12-12): the buffer can be 512 wide (x 2 high) while getScreenSize still says 256 x h;
  -- writing it as 256-wide rows made a picture 2-4x too tall whose centre crop t1.py compared (Doom / Judge Dredd legal screens
  -- graded Broken). Take the real size from the buffer length.
  if sz and sz.height and #buf == 4 * w * sz.height then w = 2 * w; h = 2 * sz.height
  elseif sz and sz.height and #buf == 2 * w * sz.height then w = 2 * w; h = sz.height
  else h = #buf // w end
  local parts = {}
  for i = 1, w * h, 256 do
    local k = math.min(256, w * h - i + 1)
    local row = {}
    for j = 0, k - 1 do row[j + 1] = (buf[i + j] or 0) & 0xFFFFFF end
    parts[#parts + 1] = string.pack("<" .. string.rep("I4", k), table.unpack(row, 1, k))
  end
  local f = io.open(path, "wb"); f:write(w .. " " .. h .. "\n"); f:write(table.concat(parts)); f:close()
end
-- inputPolled comes at line 241, AFTER this frame's endFrame (line 240) has counted it: the frame being polled is done-1. t1-2 used
-- done here, so every step reached Mesen's pad one frame before it reached BrokenNes's (which latches at the frame's start).
local pollLag = useHw and 1 or 0
emu.addEventCallback(function()
  while cur <= #steps and steps[cur].f <= done - pollLag - boot do pad = steps[cur].pad; cur = cur + 1 end
  emu.setInput(pad, 0)
end, emu.eventType.inputPolled)
local function hwFrame()
  local ok, st = pcall(emu.getState)
  if ok and st then return st["ppu.frameCount"] or st["frameCount"] end
  return nil
end
local logged = false
-- BNT1_HW=1 (t1-3): count frames by Mesen's own PPU frame counter, not by endFrame events since this script loaded: the script
-- can load a few frames after power-on (game-dependent), which put both the input steps and the pictures that many frames late.
emu.addEventCallback(function()
  local hf = useHw and hwFrame() or nil
  if hf and hf > done then done = hf else done = done + 1 end
  if not logged then
    logged = true
    local f = io.open(outDir .. "/start.txt", "w"); f:write("done=" .. done .. " hw=" .. tostring(hwFrame()) .. string.char(10)); f:close()
  end
  -- pictures are numbered from the game's own first frame too (release1 gb2 2026-12-12): before this only the input was shifted, so
  -- m_f was BrokenNes's f-13 on GBC and t1.py's window (f-12..f+8) never reached the matching picture (Pokemon Gold/Silver title
  -- "close but not the same", DKC "title differs", and the deep-run review's "GBC slower than Mesen" growth on static screens)
  local pf = done - boot
  if pf >= 0 and want[pf] then writeShot(outDir .. "/m_" .. pf .. ".raw") end
  if pf >= last then emu.stop(0) end
end, emu.eventType.endFrame)
