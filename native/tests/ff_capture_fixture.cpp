// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only.
// Build against the selected checkout's actual melee/missile hooks and update.
// Engine state, boot clock, native-pipe output and the damage invocation are doubles.
#include <hits.cpp>
#include <string_view>
#include <vector>

namespace {
constexpr uint64_t startTick = 10000;
constexpr uint64_t localWuid = 1777;
constexpr uint64_t initialLife = 73;
uint32_t targetEid = 0x2345;
constexpr uint32_t localEid = 0x7777;
constexpr uint64_t connection = 17;
uint64_t tickMs = startTick - 10;
uint64_t lifeProof = initialLife;
uint64_t lifeEdge = startTick - 100;

struct Vitals { float hp = 200, stamina = 200; };
Vitals target, local;
double downEdge = -1e9;
std::vector<int> damageModes;
struct Contact { uint64_t at; float hp, stamina; bool missile = false; };
constexpr uint64_t effectDelayMs = 20;
size_t causes = 0;
enum class RestoreFault { None, Refused, AcknowledgedWithoutEffect, Partial, AppliedWithoutReceipt };
RestoreFault restoreFault = RestoreFault::None;
uint64_t restoreFaultAt = 0;

void* engine_cause(void*, void* out, const uint8_t*) {
    ++causes;
    return out;
}

template<class T>
void set_field(uint8_t* data, size_t offset, T value) {
    std::memcpy(data + offset, &value, sizeof value);
}

bool contact(const Contact& hit) {
    alignas(8) uint8_t data[0x90]{};
    set_field(data, 0, localWuid);
    set_field(data, 8, localEid);
    set_field(data, 0x18, targetEid);
    data[0x4C] = 3;
    auto hook = hit.missile ? kcdmp::hits::hk_missile : kcdmp::hits::hk_melee;
    return hook(nullptr, &target, data) == &target;
}

void emit_notice(uint32_t victim, float st, float hp, uint8_t flags, uint8_t material,
                 const kcdmp::wo155rules::Observation& observation, uint64_t pipeConnection) {
    if (pipeConnection != connection) std::abort();
    const auto body = kcdmp::wo155rules::encode_notice(victim, st, hp, flags, material, observation);
    std::printf("%02X%02X00", kcdmp::pipe::kPvpHitOut, static_cast<unsigned>(body.size()));
    for (uint8_t value : body) std::printf("%02X", value);
    std::puts("");
}
}

uint64_t GetTickCount64() { return tickMs; }

namespace kcdmp {
namespace engine {
void* game_iface() { return nullptr; }
void* entity_by_id(uint32_t eid) { return eid == localEid ? &local : nullptr; }
uint32_t entity_id(void* entity) { return entity == &local ? localEid : 0; }
const char* entity_name(void*) { return nullptr; }
}
namespace rttr {
void* read_player_soul() { return &local; }
bool soul_state(void* soul, const char* state, float* value) {
    const auto& vitals = *static_cast<Vitals*>(soul);
    *value = std::strcmp(state, "health") == 0 ? vitals.hp : vitals.stamina;
    return true;
}
bool soul_set_state(void* soul, const char* state, float value) {
    auto& vitals = *static_cast<Vitals*>(soul);
    float& current = std::strcmp(state, "health") == 0 ? vitals.hp : vitals.stamina;
    const auto fault = soul == &target && tickMs == restoreFaultAt ? restoreFault : RestoreFault::None;
    if (fault != RestoreFault::None)
        std::fprintf(stderr, "FF-RESTORE tick=%llu state=%s fault=%d before=%.2f target=%.2f\n",
                     static_cast<unsigned long long>(tickMs), state, static_cast<int>(fault), current, value);
    if (fault == RestoreFault::Refused) return false;
    if (fault == RestoreFault::AcknowledgedWithoutEffect) return true;
    if (fault == RestoreFault::Partial) {
        current += (value - current) / 2;
        return false;
    }
    current = value;
    if (fault == RestoreFault::AppliedWithoutReceipt) return false;
    return true;
}
DamageInvocation invoke_damage_soul(void* soul, float stamina, float health, void*, int suppress) {
    if (soul != &local) std::abort();
    damageModes.push_back(suppress);
    local.hp -= health;
    local.stamina -= stamina;
    return DamageInvocation::Acknowledged;
}
bool combat_bool(void*, const char*, bool* out) { *out = true; return true; }
}
namespace fault { void on_fault(Site&) noexcept { std::abort(); } }
namespace motion {
bool local_down_now() { return false; }
double local_last_down_edge_s() { return downEdge; }
void* actor_of(uint32_t) { return nullptr; }
void* player_combat_actor() { return nullptr; }
}
namespace npcdrive { double now_s() { return tickMs / 1000.0; } }
namespace respawn { void note_pvp_hit(bool, uint8_t) {} }
namespace actions { uint64_t entity_wuid(void*) { return localWuid; } }
namespace buffs { void* as_c_soul(void*) { return nullptr; } }
namespace pipe {
void publish_pvp_life() {}
uint64_t observation_connection() { return connection; }
#ifndef KCDMP_FF_LEGACY_SOURCE
void queue_pvp_trace(const hits::PvpTrace& trace) { hits::log_pvp_trace(trace); }
#endif
}
namespace p4 {
uint64_t generation() { return 1; }
uint64_t life_edge_tick() { return lifeEdge; }
uint64_t pvp_life_proof() { return lifeProof; }
bool protected_player(void*) { return false; }
void note_damage(void*, float, const char*, uint8_t) {}
bool pvp_body_matches(void* soul, uint64_t wuid) { return soul == &local && wuid == localWuid; }
bool gameplay() { return true; }
}
namespace loadsequence { uint64_t stamp() { return 19; } }
namespace p6 {
void tick() {}
bool contact(bool, uint32_t, uint32_t, void*, bool) { return false; }
}
namespace wo208 { bool on(uint32_t) { return false; } }
namespace wo210hit { bool visual_gate_ready() { return false; } }
namespace wo166 { void note_local_hit_dropped(uint32_t, float, float) { std::abort(); } }
namespace wo136 {
bool host_target() { return false; }
void note_threat(uint32_t, uint32_t, int, const char*, float) { std::abort(); }
}
namespace wo139 { void host_struck(uint32_t) { std::abort(); } }
}

// The figure ID and soul address survive this transition. Only the native life changes.
static bool verify_recipient_reaction(uint8_t attacker) {
    using namespace kcdmp;
    using wo155rules::HitResult;
    damageModes.clear();
    local = {};
    downEdge = -1e9;
    ++lifeProof;
    lifeEdge = tickMs++;
    uint64_t sequence = 0;
    const auto apply = [&](uint64_t proof) {
        uint8_t body[42]{};
        set_field(body, 0, 2.0f);
        set_field(body, 4, 1.0f);
        body[9] = attacker;
        set_field(body, 10, ++sequence);
        set_field(body, 18, uint64_t{79});
        set_field(body, 26, tickMs);
        set_field(body, 34, proof);
        return hits::apply_pvp_hit(body, sizeof(body), hits::pvp_scope(), tickMs, static_cast<uint8_t>(sequence));
    };
    if (apply(lifeProof) != HitResult::EffectObserved) return false;
    downEdge = (tickMs + 20) / 1000.0;
    tickMs += 300;
    if (apply(lifeProof) != HitResult::EffectObserved) return false;
    const auto formerLife = lifeProof++;
    lifeEdge = tickMs++;
    if (apply(formerLife) != HitResult::RecipientRetired || apply(lifeProof) != HitResult::EffectObserved) return false;
    if (damageModes != std::vector<int>{-1, 1, -1} || local.hp != 197 || local.stamina != 194) {
        std::fprintf(stderr, "FF-REACTION new-life mode=%d calls=%zu hp=%.0f stamina=%.0f (expected -1, 3, 197, 194)\n",
                     damageModes.empty() ? 0 : damageModes.back(), damageModes.size(), local.hp, local.stamina);
        return false;
    }
    std::fprintf(stderr, "FF-REACTION attacker=%u normal=2 suppressed=1 retired=1 calls=3 hp=197 stamina=194\n", attacker);
    return true;
}

int main(int argc, char** argv) {
    if (argc != 2) return 2;
    const std::string_view scenario = argv[1];
    std::vector<Contact> contacts;
    if (scenario == "melee" || scenario == "missile") {
        contacts = {{0, 1, 2}, {500, 2, 3}, {1000, 3, 4}, {1500, 4, 2}, {2000, 5, 3}};
        for (auto& hit : contacts) hit.missile = scenario == "missile";
    } else if (scenario == "host-proxy" || scenario == "host-proxy-retired") {
        targetEid = 0x1C084D;
        contacts = {{0, 9.36f, 29.76f}, {13000, 6.56f, 29.76f}};
    } else if (scenario == "single") {
        contacts = {{0, 1, 2}};
    } else if (scenario == "boundary") {
        contacts = {{0, 1, 2}, {590, 2, 3, true}};
    } else if (scenario == "continuous") {
        for (unsigned i = 0; i <= 50; ++i)
            contacts.push_back({100 * i, float(1 + i % 5), float(1 + (i + 1) % 5)});
    } else if (scenario == "recovery" || scenario == "native-life") {
        contacts = {{0, 7, 5}, {3000, 1, 2}};
    } else if (scenario == "restore-refused" || scenario == "restore-no-effect" || scenario == "restore-partial") {
        contacts = {{0, 1, 2}};
        restoreFaultAt = startTick + effectDelayMs;
        restoreFault = scenario == "restore-refused" ? RestoreFault::Refused :
                       scenario == "restore-no-effect" ? RestoreFault::AcknowledgedWithoutEffect : RestoreFault::Partial;
    } else if (scenario == "restore-receipt-lost") {
        contacts = {{0, 1, 2}, {10, 2, 3}};
        restoreFaultAt = startTick + effectDelayMs;
        restoreFault = RestoreFault::AppliedWithoutReceipt;
    } else if (scenario == "restore-boundary") {
        contacts = {{0, 1, 2}, {580, 2, 3}, {590, 3, 4}};
        restoreFaultAt = startTick + 600;
        restoreFault = RestoreFault::Refused;
    } else {
        return 2;
    }

    kcdmp::hits::g_origMelee = &engine_cause;
    kcdmp::hits::g_origMissile = &engine_cause;
    kcdmp::hits::note_avatar(targetEid, &target, true);
    kcdmp::hits::set_pvp_callback(&emit_notice);
    kcdmp::hits::tick();

    size_t nextContact = 0, nextEffect = 0;
    for (uint64_t at = 0; at <= contacts.back().at + 800; at += 10) {
        tickMs = startTick + at;
        if ((scenario == "native-life" || scenario == "host-proxy-retired") && at == 100) {
            lifeEdge = tickMs;
            ++lifeProof;
        }
        if (nextContact < contacts.size() && contacts[nextContact].at == at) {
            if (!contact(contacts[nextContact++])) return 1;
        }
        if (nextEffect < contacts.size() && contacts[nextEffect].at + effectDelayMs == at) {
            const auto& hit = contacts[nextEffect++];
            target.hp -= hit.hp;
            target.stamina -= hit.stamina;
        }
        kcdmp::hits::tick();
        if (tickMs != restoreFaultAt && (target.hp != 200 || target.stamina != 200)) {
            std::fprintf(stderr, "FF-RESTORE target not restored at tick=%llu hp=%.2f stamina=%.2f\n",
                         static_cast<unsigned long long>(tickMs), target.hp, target.stamina);
            return 1;
        }
    }
    if (scenario == "melee" && (!verify_recipient_reaction(1) || !verify_recipient_reaction(2))) return 1;
    return causes == contacts.size() && nextEffect == contacts.size() ? 0 : 1;
}
