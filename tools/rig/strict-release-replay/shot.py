"""Exercise WO143 op 8, deferred admission/dispatch and the real holder permit."""
import os
from pathlib import Path
import subprocess
import tempfile
from reader_probe import header

root = Path(__file__).resolve().parents[3]
source = (root / "native/KCDMP/wo143.cpp").read_text()
def part(start, end):
    i = source.index(start)
    return source[i:source.index(end, i)]

binding = part("struct ShotBinding {", "struct InFlight") if "struct ShotBinding {" in source else "struct ShotBinding {};"
pose = part("std::optional<holders::Permit> request_pose", "// Play fragment")
code = r"""
#include "holder_rules.h"
#include "reader_probe.h"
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
namespace X {uint64_t wuid_of(uint64_t){return 0;} void* entity_named(const char*){return &token;}}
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
int receive(const std::vector<uint8_t>& bytes){
    constexpr int kRBadRequest=1,kRNotArmed=2,kRNotFound=3,kROk=0,kRFailed=4;
    bool g_animArmed=true;
    size_t len=bytes.size();
    const uint8_t* body=bytes.data();
    uint8_t out[4]{};size_t cap=4,written=0;auto outLen=&written;
    constexpr unsigned kBitAvatarShots=1,kBitOneShots=2;
    std::atomic<unsigned> g_apply{3},c_shotsIn{0};
""" + part("    auto name_at =", "    if (body[0] == 2") + """
    switch(bytes.at(0)){
""" + part("        case 4: {   // OneShot", "        case 5: {   // Status") + part("        case 8: {   // Stop", "    return kRBadRequest;\n}") + """
    return 1;
}
int main(int argc,char**argv){
    string scenario=argv[1];
    auto h=scenario=="seat"?holders::Holder::Seat:holders::Holder::Activity;
    holders::t.synchronize({1,1},1);
    if(scenario=="missing")token=0;
    if(scenario=="before-read")++token;
    auto frame=scenario=="shot" || scenario=="queued-shot"
        ? readerprobe::read(0x28,{4,1,'a',1,'x',0,0,0,0,0,0,0,0,0,0},token)
        : readerprobe::read(0x28,{8,1,'a'},token,scenario=="batch");
    if(scenario=="queued" || scenario=="queued-shot" || scenario=="batch")++token;
    holders::t.select(42,h,0,token);
    if(scenario=="life")++readerprobe::life;
    readerbinding::Scope scoped(readerprobe::limit(frame));
    auto result=receive(frame.body);
    if(scenario=="missing" || scenario=="queued-shot" || scenario=="queued" || scenario=="life" || scenario=="batch")return result==0 || !g_deferred.empty();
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
    subprocess.run([os.environ.get("CXX","c++"),"-std=c++17","-I",str(root/"native/KCDMP"),"-I",str(Path(__file__).parent),"-x","c++","-","-o",str(exe)],input=code.replace('#include "reader_probe.h"',header(root/"native/KCDMP")),text=True,check=True)
    failures=[]
    for case in ("seat","activity","replacement","missing","connection","queued","life","batch","before-read","shot","queued-shot"):
        if subprocess.run([exe,case]).returncode: failures.append(case)
    print("WO143:",failures or "11/11 passed")
    raise SystemExit(bool(failures))
