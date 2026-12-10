"""Exercise WO143 op 8, deferred admission/dispatch and the real holder permit."""
import os
from pathlib import Path
import subprocess
import tempfile

root = Path(__file__).resolve().parents[3]
source = (root / "native/KCDMP/wo143.cpp").read_text()
def part(start, end):
    i = source.index(start)
    return source[i:source.index(end, i)]

binding = part("struct ShotBinding {", "struct InFlight") if "struct ShotBinding {" in source else "struct ShotBinding {};"
pose = part("std::optional<holders::Permit> request_pose", "// Play fragment")
code = r"""
#include "holder_rules.h"
#include <atomic>
#include <cstring>
#include <optional>
#include <string>
using namespace std;
using namespace kcdmp;
uint64_t token=1, connection=1;
namespace kcdmp::pipe {uint64_t observation_connection(){return connection;}}
bool pending=true;
uint32_t calls=0;

namespace kcdmp::holders {
using Permit=uint64_t;
Table t;
Holder of(uint32_t eid){return t.owner(eid);}
Permit may_place(uint32_t eid,Holder h,const char* path,Claim c,uint64_t b){return t.acquire(eid,h,path,c,b);}
}
namespace npcdrive {
uint64_t activity_binding(const char*,uint32_t& eid){eid=42;return token;}
bool begin_oneshot(uint32_t,uint16_t,uint64_t&){return false;}
}
namespace engine {void* entity_by_id(uint32_t){return &token;} uint32_t entity_id(void*){return 42;}}
namespace X {void* entity_named(const char*){return &token;}}
namespace wo210rules {const int kBitOneRequest=1;}
namespace wo210 {bool on(int){return true;}}
bool change_pending(uint32_t){return pending;}
double now_s(){return 0;}
void logf(const char*,...){}
""" + binding + pose + """
int start_shot(const string&,const char*,const char*,uint64_t,bool,char*,size_t,bool=false,int=0,ShotBinding b={}){
    auto permit=request_pose(42,1""" + (",b.token" if "uint64_t token" in binding else "") + """);
    if(!permit)return -3;
    ++calls;
    holders::t.finish(42,*permit);
    return 1;
}
""" + part("struct Deferred {", "void synchronize_load") + part("std::atomic<uint32_t> c_deferred", "bool tick_body") + """
int receive(){
    constexpr int kRBadRequest=1,kRNotArmed=2,kRNotFound=3,kROk=0,kRFailed=4;
    bool g_animArmed=true;
    size_t len=3;
    auto name_at=[](int,string* n,size_t* a){*n="a";*a=3;return true;};
    switch(8){
""" + part("        case 8: {   // Stop", "    return kRBadRequest;\n}") + """
    return 1;
}
int main(int argc,char**argv){
    string scenario=argv[1];
    auto h=scenario=="seat"?holders::Holder::Seat:holders::Holder::Activity;
    holders::t.synchronize({1,1},1);
    if(scenario=="missing")token=0;
    holders::t.select(42,h,0,token);
    auto result=receive();
    if(scenario=="missing")return result==0 || !g_deferred.empty();
    if(result || g_deferred.size()!=1)return 1;
    if(scenario=="replacement"){
        holders::t.forget(42);
        holders::t.select(42,h,0,++token);
    }
    if(scenario=="connection")++connection;
    pending=false;
    deferred_tick(1);
    return !g_deferred.empty() || calls!=((scenario=="replacement" || scenario=="connection")?0:1);
}
"""
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp)/"shot"
    subprocess.run([os.environ.get("CXX","c++"),"-std=c++17","-I",str(root/"native/KCDMP"),"-x","c++","-","-o",str(exe)],input=code,text=True,check=True)
    failures=[]
    for case in ("seat","activity","replacement","missing","connection"):
        if subprocess.run([exe,case]).returncode: failures.append(case)
    print("WO143:",failures or "5/5 passed")
    raise SystemExit(bool(failures))
