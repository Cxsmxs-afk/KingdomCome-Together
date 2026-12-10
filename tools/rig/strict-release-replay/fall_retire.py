"""Run the actual WO210 state owner across a confirmed local retirement."""
from pathlib import Path
import os
import subprocess
import tempfile

native = Path(__file__).resolve().parents[3] / "native/KCDMP"
src = (native / "wo210_kd.cpp").read_text()
def section(a, b):
    start = src.index(a)
    return src[start:src.index(b, start)]

drive=(native/"npc_drive.cpp").read_text()
retire=drive[drive.index("void erase_local_binding("):drive.index("bool drop(")]
start=drive.index("    auto replaced = g_bound.end();",drive.index("uint8_t bind_main("))
binding_entry=drive[start:drive.index("    Puppet& p = g_bound[key];",start)]
route=(native/"wo215.cpp").read_text()
publication=route[route.index("bool publish_route_binding("):route.index("bool retire_replaced_binding(")]
code = r"""
#include "wo210_rules.h"
#include <atomic>
#include <string>
#include <mutex>
#include "holder_rules.h"
#include <unordered_map>
using namespace kcdmp::wo210rules;
unsigned engineCalls=0;
unsigned char manager[2]{};
void* manager_of(uint32_t){return manager;}
bool isDown(void*){return false;}
void request(void*,int){++engineCalls;}
struct {bool armed=true; decltype(&isDown) isRagdoll=isDown; decltype(&request) requestRagdoll=request, requestStandUp=request; int suppressOff=1;} A;
bool buff_holds(uint32_t){return false;}
bool take_fall(uint32_t,const char*,double,uint64_t){return true;}
namespace holders {enum class Holder {Fall}; enum class Claim {Held}; bool on(){return true;}
struct Permit {operator bool()const{return true;} void wrote(){}};
Permit may_place(uint32_t,Holder,const char*,Claim,uint64_t){return {};}}
namespace wo217 {bool on(int){return true;}}
namespace wo217rules {constexpr int kBitKdFollow=1; bool refall(bool,bool,bool,bool,double,int){return false;}}
namespace wo210 {bool on(int){return true;}}
namespace wo172 {bool copy_dead(uint32_t){return false;}}
namespace fault {template<class F>bool guarded(int,F f){f();return true;}}
int g_siteRm,g_siteFall,g_siteIs,g_siteUp;
void logf(const char*,...){}
void count_line(const char*,const char*,double,std::atomic<uint32_t>&){}
""" + section("std::unordered_map<uint32_t, KdState>", "struct BuffPose") + section("bool copy_tick(", "// A hold lasts") + section("uint64_t follow_binding(", "void forget(") + """
struct Puppet { uint32_t eid; void* ent; uint64_t acquiredWuid, playoutBinding; uint64_t wuid=100, acquiredLoad=1;bool superseded=false; };
std::unordered_map<std::string,Puppet> g_bound;
bool openLease=false,driverBusy=false,publishBusy=false;
uint64_t g_lastPlayoutBinding=10;
namespace loadsequence {uint64_t stamp(){return 1;}bool old_generation(uint64_t a,uint64_t b){return a!=b;}}
namespace wo210kd {using ::retire_fall;
using ::follow_binding;void clear_buff_pose(uint32_t){}}
namespace bodydrive {bool ready_for_rebind(uint32_t){return !driverBusy;}bool can_retire_local(uint32_t,uint64_t){return true;}}
namespace wo215 {bool retire_replaced_binding(uint32_t,uint64_t){return !openLease;}}
namespace holders {
kcdmp::holders::Table table;
bool supersede_route(uint32_t e,uint64_t t){return table.supersede_route(e,t,false);}
bool forget_replaced_fall(uint32_t e,uint64_t t){return table.forget_replaced_fall(e,t);}
}
namespace wo215 {
std::mutex g_ordMu;
struct Slot {uint64_t generation=0;bool inCall=false;};
struct Lease {uint64_t binding=0;};
struct Route {uint64_t binding=0;bool active=false;int pendingSeq=0;};
std::unordered_map<uint32_t,Slot> g_routeBindings;
std::unordered_map<uint32_t,Lease> g_leases;
std::unordered_map<uint32_t,Route> g_routes;
std::unordered_map<uint32_t,int> g_ended;
std::atomic<uint64_t> g_bindingWatermark{0};
""" + publication + """
}
void supersede_previous_rows(const std::string&,uint32_t){}
enum {kOwnerBusy,kTableFull,kUnbound};
struct Playout {uint64_t binding;};
std::unordered_map<uint32_t,Playout> g_playoutByEid;
namespace maps {void forget(uint32_t,uint64_t){}}
namespace rptimeline=maps;namespace rpctrl=maps;namespace rpmeasure=maps;namespace timelineactions=maps;
""" + retire + """
bool drop(decltype(g_bound)::iterator,int,bool){return false;}
bool admit(void* e,uint64_t nativeWuid,const std::string& key){
    struct {uint32_t eid=42;} req;
    auto refuse=[](int,const char*){return false;};
    auto wuid=nativeWuid;
""" + binding_entry + """
    return true;
}
int main(int argc,char**argv){
    std::string test=argv[1];
    int a,b;
    g_bound.emplace("A",Puppet{42,&a,100,10});
    if(!copy_tick(42,"A",true,1,10) || !g_follow.at(42).suppressed || engineCalls!=1) return 2;
    openLease=test=="open";
    if(openLease)wo215::g_leases[42]={10};
    wo215::g_routeBindings[42]={10,test=="publish"};
    wo215::g_routes[42]={10,false,0};
    holders::table.synchronize({1,1},1);
    if(!holders::table.select(42,kcdmp::holders::Holder::Fall,0,10).selected)return 2;
    void* body=test=="same" ? &a : test=="null" ? nullptr : &b;
    driverBusy=test=="driver";
    publishBusy=test=="publish";
    bool admitted=admit(body,body==&a?100:200,body==&a?"A":"B");
    if(test=="same") return !admitted || !copy_tick(42,"A",true,2,10) || engineCalls!=1;
    if(test=="null" || openLease || driverBusy || publishBusy)
        return admitted || wo215::g_routeBindings.at(42).generation!=10 || !wo215::g_routes.count(42) || holders::table.owner(42)!=kcdmp::holders::Holder::Fall || !copy_tick(42,"A",true,2,10) || !g_bound.count("A") || g_follow.at(42).binding!=10 || engineCalls!=1;
    if(!admitted || wo215::g_routeBindings.at(42).generation!=11 || wo215::g_routes.count(42) || g_bound.count("A") || engineCalls!=1)return 1;
    if(!copy_tick(42,"B",true,3,11) || engineCalls!=2) return 1;
    if(copy_tick(42,"A",true,4,10) || engineCalls!=2)return 1;
    retire_fall(42,10);
    return g_follow.at(42).binding!=11 || !g_kd.at(42).held || engineCalls!=2;
}
"""
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp) / "state"
    subprocess.run([os.environ.get("CXX","c++"), "-std=c++17", "-I", str(native), "-x","c++","-","-o",str(exe)],input=code,text=True,check=True)
    failures=[c for c in ("same","null","open","driver","publish","replace") if subprocess.run([exe,c]).returncode]
    print("Follow replacement:", failures or "6/6 passed")
    raise SystemExit(bool(failures))
