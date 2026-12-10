// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include <cstdint>

namespace kcdmp::readerbinding {
// WO163's synchronous op registry has no context parameter. Limit the proof
// to the dynamic extent of this Main dispatch, including a nested dispatch.
inline thread_local uint64_t limit = 0;
struct HitScope {
    uint64_t connection{}, load{}, lifecycle{};
};
inline thread_local HitScope hit{};
class Scope {
    HitScope previousHit_;
    uint64_t previous_;
public:
    explicit Scope(uint64_t current, HitScope source = {}) : previousHit_(hit), previous_(limit) { limit = current; hit = source; }
    ~Scope() { limit = previous_; hit = previousHit_; }
    Scope(const Scope&) = delete;
    Scope& operator=(const Scope&) = delete;
};
inline bool admits(uint64_t binding) { return binding && binding <= limit; }
}
