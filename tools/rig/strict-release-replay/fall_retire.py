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

code = r"""
#include "wo210_rules.h"
#include <atomic>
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
""" + section("std::unordered_map<uint32_t, KdState>", "struct BuffPose") + section("bool copy_tick(", "// A hold lasts") + section("void retire_fall(", "void forget(") + """
int main(){
    if(!copy_tick(42,"npc",true,1,10) || !g_follow.at(42).suppressed || engineCalls!=1) return 1;
    if(copy_tick(42,"npc",true,2,11) || engineCalls!=1) return 1;
    retire_fall(42,11);
    if(!g_kd.at(42).held || !g_heldAt.count(42)) return 1;
    retire_fall(42,10);
    if(g_kd.count(42) || g_follow.count(42) || g_heldAt.count(42) || engineCalls!=1) return 1;
    if(!copy_tick(42,"npc",true,3,11) || engineCalls!=2) return 1;
    retire_fall(42,10);
    return g_follow.at(42).binding!=11 || !g_kd.at(42).held || engineCalls!=2;
}
"""
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp) / "state"
    subprocess.run([os.environ.get("CXX","c++"), "-std=c++17", "-I", str(native), "-x","c++","-","-o",str(exe)],input=code,text=True,check=True)
    subprocess.run([exe],check=True)
