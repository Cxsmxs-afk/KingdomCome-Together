"""Replay WO208 op 133 admission and its deferred WO210 dispatch, without the game."""
from pathlib import Path
import os
import subprocess
import tempfile
from reader_probe import header

native = Path(__file__).resolve().parents[3] / 'native/KCDMP'
src = (native / 'wo208.cpp').read_text()
row = src[src.index('struct CopyState {'):src.index('// ---- A.2 the owner:')]
dispatch = src[src.index('        bool kdHeld = false;'):src.index('        if (kdHeld)')]
code = r"""
#include "reader_probe.h"
#include <atomic>
#include <vector>
#include <unordered_map>
#include <cstring>
#include <string>
#include <cstdio>
constexpr size_t kWireScope=32;
namespace readerbinding=kcdmp::readerbinding;
namespace wo163 {enum {kROk,kRBadRequest};}
namespace wo210rules {constexpr int kCmDown=1;}
struct Body { const char* name; } a{"npc"}, b{"npc"};
Body* current=&a;
uint64_t binding=10, connection=1;
namespace engine {
Body* entity_by_id(uint32_t eid){return eid==42 ? current : nullptr;}
const char* entity_name(Body* body){return body->name;}
}
namespace npcdrive {uint64_t activity_binding(const char*,uint32_t& id){id=current?42:0;return current?binding:0;}}
namespace pipe {uint64_t observation_connection(){return connection;}}
double qpc_s(){return 1;}
#define KCDMP_FAULT_CALL(site,label) int site=0
namespace fault {template<class Fn> void guarded(int,Fn f){f();}}
int calls=0;
uint64_t seen=0;
namespace wo210kd {bool copy_needs_fall_tick(uint32_t,bool down){return down;} bool copy_tick(uint32_t,const char*,bool down,double,uint64_t token=0){++calls;seen=token;return down;}}
""" + row + """
void tick(){
    uint32_t eid=42; double now=2;
    struct {std::string name="npc";} oc;
    auto& v=g_copyStates.at(eid);
""" + dispatch + """
}
int main(){
    bool all=true;
    for(int n=0;n<9;++n){
        current=&a;binding=n==2?0:10;connection=1;calls=0;seen=0;
        if(n==8){current=&b;++binding;}
        auto frame=readerprobe::read(0x2b,{133,1,42,0,0,0,1,0},binding,n==7);
        if(n==5 || n==7){current=&b;++binding;}
        if(n==6)++readerprobe::life;
        readerbinding::Scope scoped(readerprobe::limit(frame));
        uint8_t out=0; size_t len=0;
        if(op_stream_in(frame.body.data(),frame.body.size(),&out,1,&len)!=wo163::kROk || out!=1) return 2;
        if(n==1){current=&b;binding=11;}
        if(n==2) binding=10;
        if(n==3) ++connection;
        if(n==4) ++binding;
        tick();
        bool pass=n==0 ? calls==1 && seen==10 : n==8 ? calls==1 && seen==11 : calls==0;
        std::printf("case=%d dispatch=%d token=%llu pass=%d\\n",n,calls,(unsigned long long)seen,pass);
        all &= pass;
    }
    return !all;
}
"""
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp) / 'fall'
    subprocess.run([os.environ.get('CXX','c++'), '-std=c++17', '-I',str(native),'-I',str(Path(__file__).parent),'-x','c++','-','-o',str(exe)],input=code.replace('#include "reader_probe.h"',header(native)),text=True,check=True)
    raise SystemExit(subprocess.run([exe]).returncode)
