"""Run the actual dry-run hook branch and observation lifetime against portable doubles."""
from pathlib import Path
import os
import subprocess
import tempfile

native = Path(__file__).resolve().parents[3] / "native/KCDMP"
hits = (native / "hits.cpp").read_text()
start = hits.index("    if (t_dryRun)", hits.index("void* hit_common("))
hook = hits[start:hits.index("    (missile ?", start)]
start = hits.index("void dry_run_begin(")
lifetime = hits[start:hits.index("\n", hits.index("t_dryRun = false; }", start))]
src = r'''
#include "wo210_contact_observation.h"
#include <atomic>
#include <cassert>
#include <cstring>
#include <cstdio>
using namespace kcdmp;
thread_local wo210hit::ContactObservation* t_contactObservation = nullptr;
thread_local bool t_dryRun = false;
std::atomic<unsigned> c_dryRunHits{};
int calls=0, reads=0;
bool readable=true;
#define KCDMP_FAULT_READ(site, name) constexpr int site = 0
namespace fault { template<class F> bool guarded(int,F fn){
    ++reads;if(!readable)return false;fn();return true;
}}
void* orig(void*,void* out,const unsigned char*){++calls;return out;}
void* hook(bool missile,void* self,void* out,const unsigned char* data){
''' + hook + 'return nullptr;\n}\n' + lifetime + r'''
int main(){
    unsigned char data[32]{};
    uint32_t id=42;uint64_t wuid=123;
    std::memcpy(data+0x10,&wuid,8);std::memcpy(data+0x18,&id,4);
    for(int scenario=0;scenario<13;++scenario){
        wo210hit::ContactObservation sample{};
        sample.binding=scenario==10?0:17;sample.load=7;sample.connection=11;
        dry_run_begin(scenario==1?nullptr:&sample);
        reads=calls=0;readable=scenario!=3;
        if(scenario!=2)assert(hook(scenario==4,nullptr,data,data)==data);
        if(scenario==5)hook(false,nullptr,data,data);
        if(scenario==9){dry_run_begin(nullptr);dry_run_end();}
        dry_run_end();
        assert(!t_contactObservation && !t_dryRun);
        assert(calls==(scenario==2?0:scenario==5?2:1));
        if(scenario==1)assert(reads==0);
        assert(sample.comparable(scenario==6?43:42,scenario==7?8:7,scenario==8?12:11,scenario==11?18:scenario==12?0:17)==(scenario==0));
    }
    std::puts("13/13 dry-contact controls");
}
'''
with tempfile.TemporaryDirectory() as tmp:
    binary = Path(tmp) / "contact"
    subprocess.run([os.environ.get("CXX", "c++"), "-std=c++17", "-I", str(native),
                    "-x", "c++", "-", "-o", str(binary)], input=src, text=True, check=True)
    subprocess.run([binary], check=True)
