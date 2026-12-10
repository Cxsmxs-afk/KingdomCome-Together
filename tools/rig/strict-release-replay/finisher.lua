-- Execute the installed-script fallback with a delayed name now resolving to B.
local f = assert(io.open("kdcmp/Data/Scripts/Startup/kdcmp.lua", "r"))
local src = f:read("*a")
f:close()
local fn = assert(src:match("(    function KCD2MP_W202DeathFall%([^\n]+.-\n    end)"))
local reads, writes = 0, 0
function KCD2MP_W202On() return true end
function mp_log() end
System = {GetEntityByName = function()
    reads = reads + 1
    return {actor = {IsDead = function() return true end},
            RagDollize = function() writes = writes + 1 end}
end}
assert((loadstring or load)(fn))()
local result = KCD2MP_W202DeathFall("same_name")
assert(result == false and reads == 0 and writes == 0,
       string.format("legacy fallback reads=%d writes=%d", reads, writes))
