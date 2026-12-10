#pragma once
#include <cstdint>

namespace kcdmp::wo173::directreceipt {
struct Subject {
    uint64_t load{}, life{}, connection{}, binding{}, wuid{};
    uint32_t eid{};
    void* entity{};
    bool valid() const { return load && (life & 1) && connection && binding && wuid && eid && entity; }
    bool matches(const Subject& other) const {
        return valid() && load == other.load && life == other.life && connection == other.connection &&
            binding == other.binding && wuid == other.wuid && eid == other.eid && entity == other.entity;
    }
};
struct Slot {
    Subject subject{};
    uint64_t id{}, issuedAt{};
    // Local review budget. Use a monotonic millisecond clock; no timer or frame work.
    bool current(uint64_t candidate, uint64_t now, const Subject& live) const {
        return candidate && candidate == id && now >= issuedAt && now - issuedAt < 2000 && subject.matches(live);
    }
    // A newer receipt invalidates the previous one. Pointers are identity values only.
    bool issue(const Subject& before, const Subject& after, void* contact, uint64_t wuid, uint64_t now) {
        if (!before.matches(after) || contact != before.entity || wuid != before.wuid || id == UINT64_MAX) return false;
        subject = before;
        issuedAt = now;
        ++id;
        return true;
    }
};
}
