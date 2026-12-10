"""Exercise the unbound shot entry, expiry, and activity flag release on the native holder table."""
from pathlib import Path
import os
import subprocess
import tempfile

root = Path(__file__).resolve().parents[3]
src = (root / "native/KCDMP/npc_drive.cpp").read_text()
def part(start, end):
    i=src.index(start)
    return src[i:src.index(end,i)]
code = """
#include "holder_rules.h"
#include <atomic>
#include <unordered_set>
#include <string>
using namespace kcdmp;
namespace kcdmp::holders {
Table table;
Holder of(uint32_t eid){return table.owner(eid);}
bool forget(uint32_t eid){return table.forget(eid);}
bool handover(uint32_t eid,const char*,Holder h,double now){return table.select(eid,h,now).selected;}
"""
if "shot.receipt" in src:
    code += """
uint64_t acquire_standalone(uint32_t eid,Holder h,double now){return table.acquire_standalone(eid,h,now);}
bool finish_standalone(uint32_t eid,Holder h,uint64_t token){return table.finish_standalone(eid,h,token);}
"""
code += """
}
void* current;
namespace engine { void* entity_by_id(uint32_t){return current;} }
namespace wo216 {uint64_t lifecycle_observation_stamp(){return 1;}}
double now_s(){return 0;}
bool action_owns_pose(uint32_t){return false;}
bool is_bound_eid(uint32_t){return false;}
std::unordered_set<uint32_t> g_driftBlocked;
void logf(const char*,...){}
""" + part("std::unordered_map<uint32_t, holders::Holder> g_activityHeld","bool activity_held") + """
bool start(uint32_t eid,void* entity,uint16_t holdMs){
    auto owner=holders::of(eid);
""" + part("    if (owner != holders::Holder::None && owner != holders::Holder::OneShot)", "bool parse_bind") + """
void expire(double now){
""" + part("    for (auto shot = g_unboundShots.begin();","    for (auto it = g_bound.begin();") + """
}
int main(int argc,char**argv){
    using namespace holders;
    std::string which=argv[1]; int a,b;current=&a;
    synchronize_activity_scope();table.synchronize({1,1},1);
    if(which=="activity"){
        set_activity_hold(42,true);
        table.select(42,Holder::Seat,0,7);
        set_activity_hold(42,false);
        return table.owner(42)!=Holder::Seat || !g_activityHeld.empty();
    }
    if(!start(42,&a,100))return 2;
    auto old=g_unboundShots.at(42);
    if(which=="successor"){
        current=&b;
        if(!start(42,&b,100))return 2;
        g_unboundShots.at(42)=old; // deliver the saved expiry callback of A
    }
    expire(2);
    return table.owner(42)!=(which=="successor"?Holder::OneShot:Holder::None);
}
"""
with tempfile.TemporaryDirectory() as tmp:
    exe=Path(tmp)/"standalone"
    subprocess.run([os.environ.get("CXX","c++"),"-std=c++17","-I",str(root/"native/KCDMP"),"-x","c++","-","-o",str(exe)],input=code,text=True,check=True)
    failed=[s for s in ("own","successor","activity") if subprocess.run([exe,s]).returncode]
    print("Standalone cleanup:",failed or "3/3 passed")
    raise SystemExit(bool(failed))
