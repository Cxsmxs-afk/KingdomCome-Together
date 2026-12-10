"""Run native Op 142 and its write gate with two local actors at one EID."""
from pathlib import Path
import os
import subprocess
import tempfile

src = (Path(__file__).resolve().parents[3] / "native/KCDMP/wo210_kd.cpp").read_text()
def section(start, end):
    i = src.index(start)
    return src[i:src.index(end, i)]

code = r"""
#include <atomic>
#include <cstdint>
#include <cstring>
#include <cstdio>
struct Actor {void** vt; int writes=0;};
Actor a,b; Actor* current=&a; uint64_t binding=0;
bool yes(void*){return true;} void* same(void* p){return p;}
bool state(void* p,uint8_t){return static_cast<Actor*>(p)->writes!=0;}
void write(void* p,bool){++static_cast<Actor*>(p)->writes;}
void* vtable[]={reinterpret_cast<void*>(yes),reinterpret_cast<void*>(same),reinterpret_cast<void*>(state)};
struct Api {bool deadArmed=true;int isDeadSlot=0,modelSlot=8,isStateSlot=16,holderSlot=8,deadState=1;
decltype(&same) expGetter=same;decltype(&write) startDead=write,requestRagdoll=write;} A;
namespace wo215 {uint64_t published_binding(uint32_t){return binding;}bool route_release_standalone(uint32_t,const char*){return true;}}
namespace bodydrive {bool release_standalone(uint32_t,const char*){return true;}}
namespace motion {void* actor_of(uint32_t eid){return eid==42?current:nullptr;}}
namespace engine {void* entity_by_id(uint32_t){return current;} const char* entity_name(void*){return "npc";}}
namespace npcdrive {double now_s(){return 1;}}
namespace holders {enum class Holder{Fall};struct Permit {operator bool(){return true;} void wrote(){}};
Permit may_place(uint32_t,Holder,const char*){return {};} bool handover(uint32_t,const char*,Holder,double,uint64_t){return true;}}
namespace fault {template<class F> bool guarded(int,F f){f();return true;}}
namespace hits {unsigned lookups=0;uint32_t eid_of_name(const char*){++lookups;return current?42:0;}}
namespace wo163 {enum{kROk,kRBadRequest};}
void* manager_of(uint32_t){return nullptr;}bool is_ragdoll(void*){return false;}
void logf(const char*,...){}
int g_siteFall;
#define KCDMP_FAULT_CALL(site,label) int site
""" + section("bool take_standalone_fall(", "bool rp_ragdoll_state(") + section("constexpr uint8_t kFinDone", "} // namespace") + r"""
int main(){
    a.vt=b.vt=vtable;
    uint8_t packet[]={142,0,0,0,0,3,'n','p','c'},out[2];size_t n;
    for(int i=0;i<5;i++){
        current=i==1 || i==3 ? &b : i==2 ? nullptr : &a;
        binding=i==0?11:i==1?12:0;
        // Two explicitly addressed bound targets, absent body, delayed name-only B, explicit standalone A.
        packet[1]=i==3?0:42;
        const int expected=i<2?kFinBound:i==2?kFinNoBody:i==3?7:kFinDone;
        if(op_finish(142,packet,sizeof packet,out,2,&n)!=0 || n!=2 ||
           out[0]!=expected || a.writes!=(i==4) || b.writes || hits::lookups){
            std::printf("case=%d result=%u A=%d B=%d lookups=%u\n",i,out[0],a.writes,b.writes,hits::lookups);
            return 1;
        }
    }
    std::puts("Op 142: 5/5 passed");
}
"""
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp)/"finish"
    subprocess.run([os.environ.get("CXX","c++"),"-std=c++17","-x","c++","-","-o",str(exe)],input=code,text=True,check=True)
    subprocess.run([exe],check=True)
