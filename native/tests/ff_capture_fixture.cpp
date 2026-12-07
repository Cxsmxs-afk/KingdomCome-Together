// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only.
// Build against the selected checkout's actual melee/missile hooks and update.
// Engine state, boot clock, native-pipe output and the damage invocation are doubles.
#define KCDMP_FF_FIXTURE_QPC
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
int qpcOffsetMs = 0;
uint64_t loadStamp = 19;
bool traceReplay = false;
bool gameplayActive = true;
std::vector<kcdmp::hits::PvpTrace> measurements;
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

bool contact(const Contact& hit, uint32_t victim = targetEid) {
    alignas(8) uint8_t data[0x90]{};
    set_field(data, 0, localWuid);
    set_field(data, 8, localEid);
    set_field(data, 0x18, victim);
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

long long fixture_qpc_ms() { return static_cast<long long>(tickMs) + qpcOffsetMs; }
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
void queue_pvp_trace(const hits::PvpTrace& trace) {
    if (traceReplay && trace.health > 0) measurements.push_back(trace);
    hits::log_pvp_trace(trace);
}
#endif
}
namespace p4 {
uint64_t generation() { return 1; }
uint64_t life_edge_tick() { return lifeEdge; }
uint64_t pvp_life_proof(const char** source) {
    constexpr uint64_t salt = 0x100;
    return p4rules::local_life_proof(lifeProof != 0, gameplayActive, salt, lifeProof ^ salt, source);
}
bool protected_player(void*) { return false; }
void note_damage(void*, float, const char*, uint8_t) {}
bool pvp_body_matches(void* soul, uint64_t wuid) { return soul == &local && wuid == localWuid; }
bool gameplay() { return gameplayActive; }
}
namespace loadsequence { uint64_t stamp() { return loadStamp; } }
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

// GetTickCount64 supplies the three logged ticks. QPC, used for quiet-window expiry,
// was not logged. Exercise both sides of that boundary while retaining the boot ticks.
static bool replay_host_trace(std::string_view scenario) {
    struct Sample { uint32_t eid; uint64_t capture, effect, measured; int frames; bool final; float hp, st; };
    const Sample samples[] = {
        {0x1C084D, 3129343, 3129359, 3129953, 38, false, 9.36f, 29.76f},
        {0x1C084D, 3142140, 3142156, 3142750, 34, false, 6.56f, 29.76f},
        {0xBFF81, 3600500, 3600515, 3601109, 32, true, 21.15f, 40.f},
        {0xBFF81, 3603765, 3603781, 3604375, 29, false, 13.77f, 40.f},
        {0xBFF81, 3615656, 3615671, 3616265, 32, false, 20.59f, 40.f}
    };
    constexpr uint32_t otherEid = 0xC002;
    Vitals bystander, replacement;
    const bool overlap = scenario == "host-trace-overlap";
    const bool disabled = scenario == "host-trace-disabled";
    const bool missingProof = scenario == "host-trace-unbound" || disabled;
    gameplayActive = !disabled;
    const bool replaceWrapper = scenario == "host-trace-wrapper";
    if (missingProof && !disabled) lifeProof = 0;
    traceReplay = true;
    kcdmp::hits::g_origMelee = &engine_cause;
    kcdmp::hits::set_pvp_callback(&emit_notice);
    kcdmp::hits::note_avatar(otherEid, &bystander, true);
    for (const auto& row : samples) {
        // Drain the preceding watch before moving the fixture's target registration.
        tickMs = row.capture - 1;
        kcdmp::hits::tick();
        kcdmp::hits::note_avatar(targetEid, nullptr, false);
        targetEid = row.eid;
        kcdmp::hits::note_avatar(targetEid, &target, true);
        // Cover both admissible load gates. The Windows extracts do not identify the active gate.
        loadStamp = row.eid == samples[0].eid ? 0 : 19;
        tickMs = row.capture;
        if (!contact({0, row.hp, row.st})) return false;
        if (overlap) {
            if (!contact({0, 2, 3}, otherEid)) return false;
            bystander.hp -= 2;
            bystander.stamina -= 3;
        }
        target.hp -= row.hp;
        target.stamina -= row.st;
        const bool retire = scenario == "host-trace-retired" && row.capture == samples[0].capture;
        for (int frame = 1; frame <= row.frames; ++frame) {
            tickMs = row.effect + (row.measured - row.effect) * (frame - 1) / (row.frames - 1);
            qpcOffsetMs = row.final ? 8 * (frame - 1) / (row.frames - 1) : 0;
            if (replaceWrapper && frame == 2)
                kcdmp::hits::note_avatar(targetEid, &replacement, true);
            if (retire && frame == 2) { lifeEdge = tickMs; ++lifeProof; }
            kcdmp::hits::tick();
        }
        if (measurements.size() != (overlap ? 2u : 1u)) return false;
        if (overlap) {
            const auto& other = measurements[1];
            if (other.victim != otherEid || other.health != 2 || other.stamina != 3 ||
                !other.observation.measurementId || other.observation.measurementId == measurements[0].observation.measurementId)
                return false;
        }
        const auto& m = measurements.front();
        const auto& o = m.observation;
        if (replaceWrapper) {
            return m.victim == row.eid && m.firstEffectTick == row.effect && m.frames == 2 &&
                o.measurementId == 0 && std::string_view(m.result) == "avatar gone, dropped";
        }
        const bool dropped = retire || missingProof;
        // Map hits three and four are less than five seconds apart.
        const bool detail = dropped && row.capture != samples[3].capture;
        if ((m.failedCheck != nullptr) != detail) return false;
        if (detail) {
            const std::string_view origin = disabled ? "authority-not-gameplay" : missingProof ? "body-unbound" : "bound-revision";
            if (std::string_view(m.failedCheck) != (retire ? "life-edge-changed" : "local-proof-missing") ||
                m.captureProofSource != origin || m.measuredProofSource != origin ||
                m.measuredProof == missingProof || m.proofChanged != retire ||
                m.captureGameplay == disabled || m.measuredGameplay == disabled) return false;
        }
        if (std::string_view(m.result) != (dropped ? "dropped (capture scope retired)" : "measured for forwarding")) return false;
        if (m.victim != row.eid || m.firstEffectTick != row.effect || o.capturedTick != row.capture ||
            o.measuredTick != row.measured || m.landedAt != 1 || m.frames != row.frames || m.final != row.final ||
            m.restoreIncomplete || std::abs(m.health - row.hp) > 0.001f || std::abs(m.stamina - row.st) > 0.001f ||
            (o.measurementId == 0) != dropped || target.hp != 200 || target.stamina != 200 ||
            bystander.hp != 200 || bystander.stamina != 200) return false;
        if (overlap) return causes == 2;
        measurements.clear();
        qpcOffsetMs = 0;
    }
    return causes == sizeof(samples) / sizeof(samples[0]);
}

int main(int argc, char** argv) {
    if (argc != 2) return 2;
    const std::string_view scenario = argv[1];
    if (scenario == "host-trace" || scenario == "host-trace-retired" ||
        scenario == "host-trace-unbound" || scenario == "host-trace-disabled" || scenario == "host-trace-wrapper" || scenario == "host-trace-overlap")
        return replay_host_trace(scenario) ? 0 : 1;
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
