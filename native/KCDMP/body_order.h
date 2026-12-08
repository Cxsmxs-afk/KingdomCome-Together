// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
#pragma once
// Horse go/stop remain registered for compatible refusal: a name-only order
// cannot identify the personal horse at delayed AI execution. Escort orders
// have their own movement owner.
// Pipe ops (the WO-163 family, registered through wo203.h; numbers 190..199 are WO-221's), main thread:
//   195 Go   [gait:1][name len:1][name][x y z:3f] -> [code:1][order:4]   (gait: 0 walk, 1 jog, 2 run, 3 sprint)
//   196 Stop [name len:1][name]                   -> [code:1]
//   201 EscortGo, 202 EscortStop use the same layouts and a separate movement owner (mp_escort_nav).
// Codes: 1 ordered / stopped, 2 no such body here, 3 the request is not armed, 4 the switch is off, 5 the queue refused the order.
#include <cstdint>

namespace kcdmp::bodyorder {

constexpr uint8_t kOpGo = 195, kOpStop = 196;
constexpr uint8_t kOpEscortGo = 201, kOpEscortStop = 202;
constexpr uint8_t kOk = 1, kNoBody = 2, kNotArmed = 3, kOff = 4, kRefused = 5;

} // namespace kcdmp::bodyorder
