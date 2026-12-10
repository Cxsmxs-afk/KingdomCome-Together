-- SPDX-License-Identifier: GPL-3.0-only
-- Explicit offline repro. Run from the checkout root using Lua 5.3+ or texlua.
local source = assert(io.open("dotnet/KcdMp.Client/GameBridge.Wo121.cs", "r"))
local template
for line in source:lines() do
    local literal = line:match('^%s*await ExecLuaAsync%(%$"(.*)"%);%s*$')
    if literal and literal:find("hitReaction", 1, true) then
        assert(not template, "ambiguous hitReaction dispatch")
        template = literal
    end
end
source:close()
assert(template, "hitReaction dispatch missing; review the current source")
local args = {npcName="Same", dec="7", Wo121HitStrength="5", Wo121HitType="1", Wo121TargetMat="5"}
local expression = template:gsub('\\"', '"'):gsub("{([%w_]+)}", function(key)
    return assert(args[key], "unknown interpolation: " .. key)
end)

local failures = 0
for _, case in ipairs({"current", "replacement", "reload", "new-lease"}) do
    local hitBody = {this={id=17}}
    local current, world, lease = hitBody, 1, 1
    local receivers = {}
    local env = {
        pcall = pcall,
        System = {GetEntityByName = function(name)
            assert(name == "Same")
            return current
        end},
        XGenAIModule = {SendMessageToEntity = function(id, message, payload)
            receivers[#receivers + 1] = {id=id, message=message, payload=payload}
        end},
    }
    local dispatch = assert(load(expression, "WO121 hitReaction", "t", env))
    if case == "replacement" then current = {this={id=18}} end
    if case == "reload" then current, world = {this={id=17}}, 2 end
    if case == "new-lease" then lease = 2 end
    dispatch()
    for _, receiver in ipairs(receivers) do
        assert(receiver.id == current.this.id and receiver.message == "hitReaction"
            and receiver.payload == "attacker(7),hitStrength(5),hitType(1),targetOrigMat(5)",
            "unexpected dispatch; check fixture compatibility")
    end
    local expected = case == "current" and 1 or 0
    print(string.format("%s world=%d lease=%d calls=%d expected=%d receiver=%s",
        case, world, lease, #receivers, expected, receivers[1] and receivers[1].id or "-"))
    if case == "current" then assert(#receivers == 1, "positive control failed") end
    if #receivers ~= expected then failures = failures + 1 end
end
os.exit(failures == 0 and 0 or 1)
