local compile = loadstring or load
-- SPDX-License-Identifier: GPL-3.0-only
-- Run from repository root: texlua tools/Test-H07ReleaseFence.lua
-- Only the Lua-side receipt boundary; native unbind and AI halt are not simulated.
local file = assert(io.open("kdcmp/Data/Scripts/Startup/kdcmp.lua", "r"))
local source = file:read("*a"); file:close()
for _, name in ipairs({"KCD2MP_NpcNativeLeaseRelease", "KCD2MP_NpcNativeAck"}) do
    assert(compile(assert(source:match("(function " .. name .. "%b().-\nend)"))))()
end
local p = { nativeOwned=true, nativeSent=true }
local n = { leases={Guard={id=8,state="owned"}}, acks=0, nacks=0, unbinds=0 }
KCD2MP = { _npcNative=n, npcPuppets={Guard=p} }
TUNE = { NPC_NATIVE_UNBIND_HOLD_S=10, NPC_NATIVE_RETRY_S=1 }
System = { GetEntityByName=function() return nil end }
local sent={}
KCD2MP_EmitEvent=function(kind, payload) sent[#sent+1]=kind.." "..payload end
assert(KCD2MP_NpcNativeLeaseRelease("Guard", p, "fixture"))
assert(not p.nativeOwned and n.leases.Guard.state=="release")
assert(sent[1]=="npc_native Guard off fixture 8" and #sent==1)
for _, reply in ipairs({{0,8,true},{1,7,true},{1,8,false}}) do
    KCD2MP_NpcNativeAck("Guard",reply[1],"fixture",reply[2],reply[3])
    assert(n.leases.Guard and n.leases.Guard.state=="release")
end
KCD2MP_NpcNativeAck("Guard",1,"fixture",8,true)
assert(n.leases.Guard==nil)
n.leases.Guard={id=9,state="owned"}
p.nativeOwned,p.nativeSent=true,true
KCD2MP_NpcNativeAck("Guard",1,"fixture",8,true)
assert(n.leases.Guard.id==9 and n.leases.Guard.state=="owned" and p.nativeOwned and p.nativeSent)
print("Lua release receipt: pending, missing/negative, wrong lease, wrong phase, matching, late duplicate OK")
