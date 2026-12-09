// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include "npcprov_rules.h"
#include "engine.h"
#include "load_sequence.h"
#include "log.h"
#include "respawn_actions.h"

namespace kcdmp::npcprov {
inline const Selection& selected() {
    static const Selection immutable = [] {
        char value[envCapacity]{};
        Selection s{};
        DWORD n = GetEnvironmentVariableA("KCDMP_TEST_NPCPROV", value, sizeof value);
        const auto result = configure(s, value, n);
        if (result != Config::Off) {
            deferred_log::Scope defer;
            if (result == Config::Armed) logf("MP-NPCPROV armed names=%s", value);
            else logf("MP-NPCPROV disabled reason=%s", result == Config::TooLong ? "too-long" : "invalid-selection");
        }
        return s;
    }();
    return immutable;
}
inline bool capture(bool guest, const char* name, uint32_t eid, void* entity, uint64_t bindWuid, Sample& out) {
    static Window windows[2][4]; // both call sites run on Main
    return capture_selected(selected(), windows[guest], guest, name, eid, out,
        [] { return loadsequence::stamp(); },
        [&] {
            const auto guid = engine::entity_guid(entity);
            const int resolved = guid ? static_cast<int>(engine::entity_by_guid(guid) == entity) : -1;
            return Sample{nullptr, 0, guid, guest ? bindWuid : actions::entity_wuid(entity), 0, resolved};
        });
}
inline void record(const Sample& s, bool guest, bool rebind, bool hostProbe = false) {
    char body[32], raw[24] = "missing", wuid[24] = "missing";
    char load[32];
    format_load(s.context, load);
    format_body(s.guid, body);
    if (s.guid) std::snprintf(raw, sizeof raw, "%016llx", static_cast<unsigned long long>(s.guid));
    if (s.wuid) std::snprintf(wuid, sizeof wuid, "%016llx", static_cast<unsigned long long>(s.wuid));
    deferred_log::Scope defer;
    logf("MP-NPCPROV stage=%s name=%s eid=0x%X wuid=%s body_guid=%s body_guid_str=%s by_guid_ok=%s "
         "entity_guid=missing shared_soul=missing origin=missing world_epoch=missing load_gen=%s "
         "bind_gen=missing local_control_stamp=%llu rebind=%s",
         hostProbe ? "host-probe" : guest ? "accepted-bind" : "batch-row", s.name, s.eid, wuid, raw, body,
         s.byGuid < 0 ? "missing" : (s.byGuid ? "1" : "0"), load, static_cast<unsigned long long>(s.context),
         guest ? (rebind ? "1" : "0") : "missing");
}
}
