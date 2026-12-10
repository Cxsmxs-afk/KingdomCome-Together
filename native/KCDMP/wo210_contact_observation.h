// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include <cstdint>

namespace kcdmp::wo210hit {
// Only observed victim fields from one synchronous dry run. No entity pointer survives it.
struct ContactObservation {
    uint64_t wuid{}, load{}, connection{}, binding{};
    uint32_t eid{};
    uint8_t records{};
    void note(uint32_t id, uint64_t worldId) {
        if (records < 2) ++records;
        eid = id;
        wuid = worldId;
    }
    bool comparable(uint32_t queued, uint64_t nowLoad, uint64_t nowConnection, uint64_t nowBinding) const {
        return records == 1 && eid && eid == queued && wuid && load && connection &&
            binding && binding == nowBinding && load == nowLoad && connection == nowConnection;
    }
};
}
