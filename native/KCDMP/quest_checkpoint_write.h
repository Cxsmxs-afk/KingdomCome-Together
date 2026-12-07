// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
#pragma once
#include <windows.h>
#include <cstdint>
#include <cstring>

namespace kcdmp::wo137 {
// The agent closes the permit under the same mutex on a newer observation.
class CheckpointWrite {
    HANDLE gate_ = nullptr;
    bool owned_ = false;
public:
    bool acquire(const uint8_t* id) {
        if (!id) return true;
        constexpr char digits[] = "0123456789ABCDEF";
        char name[47] = "KCT.Q1.";
        for (size_t i = 0; i < 16; ++i) {
            name[7 + 2 * i] = digits[id[i] >> 4];
            name[8 + 2 * i] = digits[id[i] & 15];
        }
        std::memcpy(name + 39, ".gate", 6);
        gate_ = OpenMutexA(SYNCHRONIZE | MUTEX_MODIFY_STATE, FALSE, name);
        if (!gate_) return false;
        const DWORD result = WaitForSingleObject(gate_, 0);
        owned_ = result == WAIT_OBJECT_0 || result == WAIT_ABANDONED;
        if (result != WAIT_OBJECT_0) return false;
        std::memcpy(name + 39, ".permit", 8);
        HANDLE permit = OpenMutexA(SYNCHRONIZE, FALSE, name);
        if (!permit) return false;
        CloseHandle(permit);
        return true;
    }
    ~CheckpointWrite() {
        if (owned_) ReleaseMutex(gate_);
        if (gate_) CloseHandle(gate_);
    }
};

} // namespace kcdmp::wo137
