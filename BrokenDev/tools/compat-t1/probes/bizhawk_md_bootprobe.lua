-- per-frame exec counts of chosen PCs + $FFFE0C, Genplus-gx in BizHawk
local out = os.getenv("BNT1_OUT")
if emu.framecount() ~= 0 then client.reboot_core() end
if client.ispaused() then client.unpause() end
local pcs = {0x266,0x268,0x33E,0x340,0x300ECE,0x2EC0DE,0x2EC03C,0x302EE2,0x300162,0xFFFFF0}
local cnt = {}
local f = io.open(out .. "/probe.txt", "w")
local ok, err = pcall(function()
  for _, a in ipairs(pcs) do
    cnt[a] = 0
    event.onmemoryexecute(function() cnt[a] = cnt[a] + 1 end, a, "p" .. a)
  end
  f:write("domains " .. table.concat(memory.getmemorydomainlist(), ",") .. "\n")
  for fr = 1, 40 do
    emu.frameadvance()
    local s = "f" .. emu.framecount() .. " cnt=" .. memory.read_u32_be(0xFE0C, "68K RAM")
    for _, a in ipairs(pcs) do s = s .. string.format(" %X:%d", a, cnt[a]); cnt[a] = 0 end
    f:write(s .. "\n"); f:flush()
  end
end)
if not ok then f:write("ERR " .. tostring(err) .. "\n") end
f:close()
client.exitCode(0)
