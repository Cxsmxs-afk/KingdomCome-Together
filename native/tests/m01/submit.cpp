// SPDX-License-Identifier: GPL-3.0-only
#include "../../KCDMP/combat_construct.cpp"
#include "../../KCDMP/combat_actions.cpp"
#include <cassert>
namespace {
struct Action {
    void** table;
    std::byte beforeStatus[0x28-sizeof(table)]{};
    uint32_t status{};
    std::byte beforeRefs[0x58-0x2c]{};
    LONG refs{};
};
struct Actor {
    void** table;
    std::byte beforeId[0x30-sizeof(table)]{};
    uint32_t eid{7};
    void* entity{};
    std::byte beforeCombat[0x300-0x40]{};
    void* combat{};
} actor;
struct Combat { std::byte pad[0x490]{}; void* manager{}; } combat;
static_assert(sizeof(DWORD)==4 && offsetof(Action,refs)==0x58 && offsetof(Actor,combat)==0x300);
uint64_t life=1, now=100;
unsigned queued=0, releases=0;
bool retireDuringQueue=false;
void queue(void* manager, void** offered, float) {
    assert(manager==combat.manager && static_cast<Action*>(*offered)->refs==3);
    ++queued;
    if (retireDuringQueue) ++life;
}
void release(void* obj) { ++releases; --static_cast<Action*>(obj)->refs; }
}
uint64_t GetTickCount64() { return now; }
namespace kcdmp::motion { void* actor_of(uint32_t id) { return id==actor.eid ? &actor : nullptr; } }
namespace kcdmp::engine { void* entity_by_id(uint32_t id) { return id==actor.eid ? actor.entity : nullptr; } }
namespace kcdmp::loadsequence { uint64_t stamp() { return 1; } }
namespace kcdmp::wo216 { uint64_t lifecycle_observation_stamp() { return life; } }
namespace kcdmp::wo221 { bool on(uint32_t) { return false; } bool add_status(const char*,StatusFn) { return false; } }
namespace kcdmp::wo202 { bool on(uint32_t) { return false; } }
namespace kcdmp::wo203 { bool reg_install(const char*,VoidFn) { return false; } bool reg_tick(const char*,VoidFn) { return false; } }
namespace kcdmp::fault { void on_fault(Site&) noexcept { std::abort(); } }
int main() {
    using namespace kcdmp;
    using namespace combatactions;
    void* actorTable[kActorVtReleaseCombat/8+1]{};
    void* actionTable[kVtCopy]{};
    actorTable[kActorVtReleaseCombat/8]=reinterpret_cast<void*>(&hk_release_combat_actor);
    actionTable[2]=reinterpret_cast<void*>(&release);
    actor.table=actorTable;
    actor.entity=&actorTable;
    actor.combat=&combat;
    combat.manager=&actionTable;
    g_actionVft=actionTable;
    g_armed=true;
    auto body=observe_body(actor.eid);
    const auto submit=[&](Action& action, void* manager) {
        return rttr::submit_combat_action(body, manager, queue, &action, false);
    };
    const auto sweep=[] { for(size_t i=0; i<2*kBuckets; ++i) tick(); };
    Action current{actionTable}, stale{actionTable}, wrongManager{actionTable}, uncertain{actionTable}, rebound{actionTable};
    assert(submit(current,combat.manager)==QueueResult::Submitted && queued==1 && current.refs==3);
    assert(rttr::release_action(&current) && current.refs==2 && releases==1);
    current.status=wo167rules::kStatusFinished;
    now+=kDoneKeepMs;
    sweep();
    assert(!c_live.load() && current.refs==1 && releases==1);
    ++life;
    assert(submit(stale,combat.manager)==QueueResult::Refused && queued==1 && stale.refs==0 && releases==3);
    body=observe_body(actor.eid);
    assert(submit(wrongManager,nullptr)==QueueResult::Refused && queued==1 && wrongManager.refs==0 && releases==5);
    retireDuringQueue=true;
    assert(submit(uncertain,combat.manager)==QueueResult::Uncertain && queued==2 && uncertain.refs==3);
    sweep();
    assert(!c_live.load() && uncertain.refs==3 && releases==5);
    body=observe_body(actor.eid);
    int replacement{};
    actor.entity=&replacement;
    assert(submit(rebound,combat.manager)==QueueResult::Refused && queued==2 && releases==7 && rebound.refs==0);
    std::puts("M01 PASS: current 3/2/1; stale, rebound and wrong manager refused; in-flight retirement uncertain");
}
