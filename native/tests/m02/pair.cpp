// SPDX-License-Identifier: GPL-3.0-only
#include "../m01/platform/windows.h"
// Compile-only declarations for the module resolver. The fixture uses resolved functions.
constexpr unsigned IMAGE_DIRECTORY_ENTRY_IMPORT=1;
constexpr uint64_t IMAGE_ORDINAL_FLAG64=uint64_t{1}<<63;
struct IMAGE_IMPORT_DESCRIPTOR { DWORD OriginalFirstThunk, TimeDateStamp, ForwarderChain, Name, FirstThunk; };
struct IMAGE_THUNK_DATA64 { union { uint64_t AddressOfData, Ordinal, Function; } u1; };
struct IMAGE_IMPORT_BY_NAME { WORD Hint; char Name[1]; };
#include "../../KCDMP/wo197.cpp"
#include "../../KCDMP/combat_construct.cpp"
#include "../../KCDMP/holders.cpp"
#include <cassert>
namespace {
using namespace kcdmp;
int bodies[3]{};
void* entities[]{nullptr,&bodies[1],&bodies[2]};
uint64_t now=100, life=1, load=1;
unsigned calls=0;
uint32_t master=1, slave=2;
bool clinching=false, reciprocal=true, accept=true;
bool start(int32_t type, void* a, void* b, void* fourth, void* fifth) {
    assert(type==1 && a==&bodies[master] && b==&bodies[slave] && !fourth && !fifth);
    ++calls;
    return accept;
}
void command(int expected) {
    char why[256]{};
    int result=wo197::start_sync_guard(1,master,slave,why,sizeof why);
    assert(result==expected);
    wo197::note_pair_request(master,slave,914,result);
}
void expect(const char* stage) {
    deferred_log::Record record{};
    assert(deferred_log::queue.pop(record) && std::strstr(record.text,stage));
}
void quiet() {
    deferred_log::Record record{};
    assert(!deferred_log::queue.pop(record));
}
void poll(bool readable=true) {
    now+=50;
    wo197::observe_pair(clinching ? wo197rules::Clinch::Idle : wo197rules::Clinch::None,readable);
}
}
uint64_t GetTickCount64() { return now; }
namespace kcdmp::engine { void* entity_by_id(uint32_t id) { return id<3 ? entities[id] : nullptr; } }
namespace kcdmp::loadsequence { uint64_t stamp() { return load; } }
namespace kcdmp::p4 { uint64_t life_edge_tick() { return life; } }
namespace kcdmp::wo216 { uint64_t lifecycle_observation_stamp() { return life; } }
namespace kcdmp::pipe { uint64_t observation_connection() { return 1; } }
namespace kcdmp::main_thread { unsigned long long frame_count() { return now; } }
namespace kcdmp::wo221 { bool add_status(const char*,StatusFn) { return false; } }
namespace kcdmp::fault { void on_fault(Site&) noexcept { std::abort(); } }
namespace kcdmp::wo210kd { bool held_down(uint32_t) { return false; } }
namespace kcdmp::npcdrive { double now_s() { return now/1000.; } bool begin_oneshot(uint32_t,uint16_t,uint64_t& binding) { binding=0; return true; } }
namespace kcdmp::motion {
bool figure_jump_hold(uint32_t,void*,double) { return false; }
bool combat_parts(uint32_t id,bool,void** actor,void** model) { *actor=*model=&bodies[id]; return true; }
bool read_model(uint32_t id,ModelRead* out) {
    out->opponentEid=reciprocal ? (id==master ? slave : master) : 0;
    return true;
}
}
namespace kcdmp::wo187 {
std::string director_text(void*,int) { return "Guard"; }
DirAction director_scope(void*,int scope) {
    DirAction read{};
    read.ok=true;
    if (scope==1 && clinching) {
        read.act=&bodies[master];
        std::strcpy(read.name,"GuardSyncMovement");
    }
    return read;
}
}
int main() {
    using namespace kcdmp;
    wo197::g_resolved=true;
    wo197::g_ensure=[](void*) -> void* { std::abort(); };
    wo197::g_ssg=start;
    for (int role=0; role<2; ++role) {
        auto before=calls;
        command(1);
        expect("stage=start");
        clinching=true;
        reciprocal=false;
        poll();
        quiet();
        reciprocal=true;
        poll(false);
        quiet();
        poll();
        expect("stage=both");
        poll();
        quiet();
        clinching=false;
        poll();
        expect("stage=end");
        poll();
        quiet();
        assert(calls==before+1);
        std::swap(master,slave);
    }
    command(1);
    expect("stage=start");
    now+=50;
    command(1);
    expect("reason=replaced");
    expect("stage=start");
    assert(calls==4);
    ++load;
    poll();
    expect("reason=scope");
    poll();
    quiet();
    command(1);
    expect("stage=start");
    ++life;
    poll();
    expect("reason=scope");
    command(1);
    expect("stage=start");
    entities[slave]=&bodies[0];
    poll();
    expect("reason=scope");
    accept=false;
    command(0);
    expect("stage=refused");
    poll();
    quiet();
    assert(calls==7);
    std::puts("M02 PASS: two role orders, one start/both/end each; repeated submissions and scope retirement");
}
