"""Replay the native avatar-event ingress and both queue stages, without the engine."""
from pathlib import Path
import os
import subprocess
import tempfile

root = Path(__file__).resolve().parents[3]
src = (root / "native/KCDMP/motion.cpp").read_text()
def part(start, end):
    i = src.index(start)
    return src[i:src.index(end, i)]

server = (root / "native/KCDMP/pipe_server.cpp").read_text()
stamp = server.split("f.loadStamp = loadsequence::stamp();", 1)[1].split("if (f.type == kNpcSamples", 1)[0]
dispatch = server.split("case kAvatarEvent: {", 1)[1].split("send_result", 1)[0]
code = """
#include "motion_remote_rules.h"
#include "pipe_control_reader.h"
#include <cstring>
#include <mutex>
#include <string>
using namespace kcdmp;
namespace remote=kcdmp::motion::remote;
uint64_t token=1, connection=1;
namespace kcdmp::pipe {uint64_t observation_connection(){return connection;}}
int calls=0;
int entity, actor;
namespace engine { void* entity_by_id(uint32_t){return &entity;} }
uint64_t life=1;
uint64_t GetTickCount64(){return 1;}
namespace wo216 { uint64_t lifecycle_observation_stamp(){return 3;} uint64_t lifecycle_generation(){return 1;} bool lifecycle_gameplay(){return true;} }
namespace p4 { uint64_t life_edge_tick(){return life;} }
constexpr uint8_t kAvatarEvent=0x17,kWo143=0x28,kWo163=0x2b;
namespace wo218rules {constexpr uint8_t kBatch=0x2d;}
namespace wo215 { uint64_t binding_watermark(){return token;} uint64_t published_binding(uint32_t){return token;} }
namespace npcdrive {
double now_s(){return 1;}
uint64_t activity_binding(const char*,uint32_t& eid){eid=42;return token;}
}
namespace kcdmp::holders {Holder owner=Holder::Driver; Holder of(uint32_t){return owner;}}
struct Body {std::string key="kcd2mp_1"; bool avatar=true; void* ent=&entity;void* actor=&::actor;};
std::unordered_map<uint32_t,Body> g_bodies;
bool g_moves=true,g_cfgMoves=true;
void rearm_nudge(uint32_t,const char*){}
void mark_fresh(uint32_t){}
remote::JumpScope jump_scope(uint32_t,void*){return {&entity,&actor,1,1,1};}
void launch_stream_jump(Body&,void*,double,uint64_t accepted=0){if(!accepted || accepted==token)++calls;}
""" + part("struct PendingEvent","// ---- captured actions") + part("uint8_t on_avatar_event","void body_frame")
if "static bool current_jump_binding" in src:
    code += part("static bool current_jump_binding","bool figure_jump_hold")
code += "void tick(){\n" + part("    std::vector<PendingEvent> evs;","    if (!g_freshPending.empty())") + """
}
int main(int argc,char**argv){
    std::string scenario=argv[1];
    g_bodies[42]=Body{};
    uint8_t frame[]={1,42,0,0,0};
    if(scenario=="missing")token=0;
    pipecontrol::Reader reader;
    auto stamp=[](pipecontrol::Frame& f){ """ + stamp + """ };
    auto control=[](pipecontrol::Frame&){return false;};
    uint8_t header[]={kAvatarEvent,5,0};
    if(!reader.feed(header,1,control,stamp))return 1;
    if(scenario=="reader-life")++life;
    if(scenario=="partial-bind")++token;
    if(!reader.feed(header+1,2,control,stamp) || !reader.feed(frame,5,control,stamp))return 1;
    if(scenario=="queued-bind")++token;
    pipecontrol::Frame incoming;
    if(!reader.pop(&incoming))return 1;
    auto body=incoming.body.data();auto len=incoming.body.size();
    uint64_t generation=0;
    """ + dispatch.replace("kcdmp::motion::","") + """
    auto result=r;
    bool stale=scenario=="reader-life" || scenario=="partial-bind" || scenario=="queued-bind";
    if(stale && result && g_events.empty())return 0;
    if(scenario=="missing")return !result || !g_events.empty();
    if(result || g_events.size()!=1)return 1;
    if(scenario=="connection")++connection;
    if(scenario=="before-main")++token;
    tick();
    if(scenario=="before-main" || scenario=="connection")return !g_deferredJumps.empty() || calls;
    if(g_deferredJumps.size()!=1 || calls)return 1;
    if(scenario=="before-submit")++token;
    holders::owner=holders::Holder::Writer;
    tick();tick();
    return !g_deferredJumps.empty() || calls!=(scenario=="own"?1:0);
}
"""
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp)/"jump"
    subprocess.run([os.environ.get("CXX","c++"),"-std=c++17","-I",str(root/"native/KCDMP"),"-x","c++","-","-o",str(exe)],input=code,text=True,check=True)
    failures=[s for s in ("own","before-main","before-submit","missing","connection","reader-life","partial-bind","queued-bind") if subprocess.run([exe,s]).returncode]
    print("Jump queue:", failures or "8/8 passed")
    raise SystemExit(bool(failures))
