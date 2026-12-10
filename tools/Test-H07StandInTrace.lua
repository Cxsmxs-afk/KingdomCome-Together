-- SPDX-License-Identifier: GPL-3.0-only
-- Run from repository root: texlua tools/Test-H07StandInTrace.lua
-- Execute the production spawn and manual trace functions with local engine doubles.
local compile = loadstring or load
local f = assert(io.open("kdcmp/Data/Scripts/Startup/kdcmp.lua","r"))
local source = f:read("*a"); f:close()
for _, name in ipairs({"KCD2MP_W131StandIn", "KCD2MP_NpcTrace"}) do
    local body = assert(source:match("(function " .. name .. "%b().-\nend)"))
    assert(compile(body))()
end
local scope = {session="test-session",generation="3",revision=1,enabled=true,phase=5,flags=0}
local entity, last
local lease = {id=4,state="owned"}
KCD2MP = {w131={standIn=true,standins={},standinMax=4,standinLastAt=-10,parked={}},
    w136={loadSequence=scope,stats={exact=0}},w137={active=true,host=false,joiner=true},
    npcPuppets={Guard={idHex="ab",nativeSent=true,nativeOwned=true}},_npcNative={leases={Guard=lease}}}
mp_log = function(line) last=line end
KCD2MP_W131IsActive = function() return true end
mp_is_excluded_npc_name = function() return false end
w131_body = function() return entity end
KCD2MP_W136StandInSpec = function() return "soul","NPC","exact" end
mp_set_no_save = function() end
System = {GetEntityByName=function() return entity end,GetEntity=function() return entity end}
local returnsBody=true
XGenAIModule = {SpawnEntity=function()
    entity={id="ab",GetGUID=function() return {value0=1,value1=2,value2=3,value3=4} end,
        soul={GetSharedSoulGuid=function() return "01234567-1234-1234-1234-123456789abc" end}}
    if returnsBody then return entity end
end}
local function sample(expected, arm)
    assert(KCD2MP_NpcTrace(arm and "identity Guard ab" or "identity Guard"))
    assert(last:find("standin="..expected,1,true),last)
end
assert(KCD2MP_W131StandIn("Guard",0,0,0,0,0))
sample("exact-owned",true)
local original=entity
local copy={}
for k,v in pairs(original) do copy[k]=v end
entity=copy; sample("unknown"); entity=original
local token=entity.kcdmpStandIn
entity.kcdmpStandIn="other"; sample("unknown"); entity.kcdmpStandIn=token
local entry=KCD2MP.w131.standins.Guard
entry.id="ac"; sample("unknown"); entry.id="ab"
lease.state="release"; sample("unknown"); lease.state="owned"
KCD2MP._npcNative.leases.Guard={id=5,state="owned"}; sample("unknown")
KCD2MP._npcNative.leases.Guard=lease
scope.generation="4"
assert(not KCD2MP_NpcTrace("identity Guard") and last:find("refused=scope",1,true))
sample("unknown",true)
KCD2MP_NpcTrace("identity-off"); entity=nil; KCD2MP.w131.standins={}; KCD2MP.w131.standinLastAt=-10
returnsBody=false
assert(KCD2MP_W131StandIn("Guard",0,0,0,0,0))
sample("unknown",true)
print("H07 stand-in trace controls passed")

-- Distinct opaque userdata with deterministic engine-style display text.
-- Closed test files supply userdata on both Lua 5.1 and later interpreters.
local function testHandle(text)
    local handle = assert(io.tmpfile())
    handle:close()
    debug.setmetatable(handle, {__tostring=function() return "userdata: " .. text end})
    return handle
end
local handle, alias = testHandle("ab"), testHandle("ac")
assert(type(handle)=="userdata" and not rawequal(handle,alias))
local function handleCase(mode, expected)
    KCD2MP_NpcTrace("identity-off")
    entity=nil; KCD2MP.w131.standins={}; KCD2MP.w131.standinLastAt=-10
    local oldSpawn=XGenAIModule.SpawnEntity
    XGenAIModule.SpawnEntity=function()
        oldSpawn()
        entity.id=handle
        if mode=="alias" or mode=="wrong" or mode=="unresolved" then return alias end
        return handle
    end
    local calls=0
    System.GetEntity=function(id)
        calls=calls+1
        if rawequal(id,handle) then return entity end
        if mode=="alias" then return entity end
        if mode=="wrong" then return {id=alias} end
    end
    assert(KCD2MP_W131StandIn("Guard",0,0,0,0,0))
    assert(calls==1,"spawn handle must be resolved directly once")
    local eid=assert(tostring(handle):match("(%x+)%s*$"))
    KCD2MP.npcPuppets.Guard.idHex=eid
    assert(KCD2MP_NpcTrace("identity Guard "..eid))
    assert(last:find("standin="..expected,1,true),last)
    XGenAIModule.SpawnEntity=oldSpawn
end
handleCase("valid","exact-owned")
handleCase("wrong","unknown")
handleCase("unresolved","unknown")
handleCase("alias","unknown")
print("Opaque handle and alias controls passed")

local calls = 0
KCD2MP_EmitEvent = function(name, arg)
    assert(name == "npc_host_probe" and arg == scope.session.." "..scope.revision.." "..scope.generation.." 12345678-90ab-cdef")
    calls = calls + 1
end
local command = "host-probe 12345678-90ab-cdef"
assert(not KCD2MP_NpcTrace(command)) -- still the guest
KCD2MP.w137.active = false -- the real solo host has no quest-mirror partner
KCD2MP.w137.host, KCD2MP.w137.joiner = false, false
assert(not KCD2MP_NpcTrace(command))
KCD2MP.w137.host = true
scope.phase = 2; assert(not KCD2MP_NpcTrace(command)); scope.phase = 5
-- A delayed publication must never restore Play over a newer load.
assert(compile(assert(source:match("(function KCD2MP_LoadSequence%b().-\nend)"))))()
scope.session = string.rep("a",32)
scope.revision = 4
scope.phase = 2
assert(not KCD2MP_LoadSequence(scope.session,3,scope.generation,5,0))
assert(not KCD2MP_NpcTrace(command))
scope.phase = 5
assert(not KCD2MP_NpcTrace("host-probe 12345678-90ab"))
scope.flags = 1; assert(not KCD2MP_NpcTrace(command)); scope.flags = 0
assert(calls == 0 and KCD2MP_NpcTrace(command) and calls == 1)
print("H07 manual host probe dispatch controls passed")
