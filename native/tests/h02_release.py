# SPDX-License-Identifier: GPL-3.0-only
"""Exercise native cleanup decisions with synthetic souls, readbacks and bindings."""
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1] / "KCDMP"


def function(file, name):
    source = (ROOT / file).read_text()
    start = source.rindex("\n", 0, source.index(" " + name + "("))
    return source[start:source.index("\n}", start) + 2]


def check(src):
    with tempfile.TemporaryDirectory() as tmp:
        cpp = Path(tmp) / "fixture.cpp"
        exe = cpp.with_suffix("")
        cpp.write_text(src)
        subprocess.run(["c++", "-std=c++17", str(cpp), "-o", str(exe)], check=True)
        subprocess.run([str(exe)], check=True)


class ReleaseTests(unittest.TestCase):
    def test_pin_removal_and_counter(self):
        src = """
#include <atomic>
#include <cassert>
#include <cstdint>
#include <map>
#include <string>
enum class Opp { LocalPlayer, Figure };
constexpr int kPlayerEntity=1,kLogFirst=5,kUnreadable=255;
struct Wish { bool pinned=false,ownsPin=false; void *pinFrom=nullptr,*pinTo=nullptr;
              Opp kind=Opp::Figure; unsigned target=2; };
std::map<unsigned,Wish> g_wishes;
bool live; int onResult,offResult,clears;
namespace hits { int slots[4]; void* soul_of_eid(unsigned e){return slots+e;} }
namespace sctx {int set_soul_relation(void*,void*,const char*,bool on){
 if(on)return onResult; ++clears; return offResult;}}
bool scope_current(unsigned,const Wish&){return live;}
void logf(const char*,...){} const char* name_of(unsigned){return "npc";}
std::string who(unsigned){return "target";}
namespace wo195rules {enum {kHeldEngage=1,kHeldGuard=2,kHeldWish=4,kHeldPin=8,kHeldCombat=16};}
using namespace wo195rules;
std::atomic<int> c_pinned{},c_dropped{},c_releases{},c_releasedEngage{},c_releasedGuard{},c_releasedWish{},c_releasedPin{},c_releasedCombat{};
namespace wo132 {bool release_dead(unsigned){return false;}}
namespace motion {int drop_fight_holds(unsigned,const char*){return 0;}}
void read_body(unsigned,uint8_t*,uint8_t*){}
std::string mask_text(int){return {};}
namespace wo187 {
"""
        for name in ("unpin", "pin_now", "drop_wish"):
            src += function("wo187.cpp", name)
        src += "\n}\n" + function("wo195.cpp", "release")
        check(src + """
int main(){
 for(int i=0;i<7;++i){
   live=true; onResult=i==0?0:1; offResult=i==2?-1:i==3?0:1; clears=0; c_releasedPin=0;
   Wish& w=g_wishes[1]; wo187::pin_now(1,w,2,"test");
   if(i==4) live=false;
   if(i==5) w.pinFrom=hits::slots+3;
   if(i==6) w.pinTo=hits::slots+3;
   assert(release(1,"drop")== (kHeldWish|kHeldPin));
   assert(g_wishes.empty());
   assert(clears==(i==1||i==2||i==3));
   assert(c_releasedPin==(i==1));
 }
}
""")

    def test_pending_bind(self):
        source = (ROOT / "npc_drive.cpp").read_text()
        start = source.index("    // WO-214 B (one_bind)")
        end = source.index("    p.key = key;", start)
        check("""
#include <cassert>
#include <cstdint>
#include <map>
enum {kOk,kOwnerBusy,kUnbound};
struct Puppet {int eid;void* ent;int wuid;double poseBoundAt;int pendingDrop;};
std::map<int,Puppet> g_bound;
bool enabled;
namespace wo214rules {constexpr int kBitOneBind=1;
bool bind_noop(bool on,bool,int a,void* x,int b,void* y){return on&&a==b&&x==y;}}
namespace wo214 {bool on(int){return enabled;}void note_rebind_noop(){}}
void logf(const char*,...){} int refuse(int reason,const char*){return reason;}
bool drop(std::map<int,Puppet>::iterator,int,bool){return false;}
struct Stream {double lastSampleAt;};std::map<int,Stream> g_streams;
int bind(int eid,void* e){
struct {int eid;const char* name;} req{eid,"npc"};
const int key=1,wuid=123; const double now=5;
""" + source[start:end] + """
return kOk;}
int main(){int entity;
for(bool mode:{false,true}){
 enabled=mode;g_bound[1]={2,&entity,123,3,kUnbound};
 assert(bind(2,&entity)==kOwnerBusy && g_bound[1].pendingDrop==kUnbound);
 assert(bind(3,&entity)==kOwnerBusy && g_bound[1].pendingDrop==kUnbound);
 g_bound[1].pendingDrop=kOk;assert(bind(2,&entity)==kOk);
}}
""")


if __name__ == "__main__":
    unittest.main()
