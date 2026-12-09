// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
#pragma once
#include <array>
#include <cstdint>
#include <cstring>

namespace kcdmp {
// Single WO178 Main-thread consumer. Immutable marker storage outlives the request.
class TransferSaveProbe {
    char marker_[41]{};
    std::array<uint8_t,80> binding_{};
    uint64_t connection_ = 0;
    bool reserved_ = false, used_ = false;
    static bool any(const uint8_t* p, size_t n) {
        for (size_t i=0; i<n; ++i) if (p[i]) return true;
        return false;
    }
public:
    explicit TransferSaveProbe(const char* nonce) {
        if (!nonce || std::strlen(nonce) != 32) return;
        bool nonzero = false;
        for (size_t i=0; i<32; ++i) {
            const char c=nonce[i];
            if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return;
            nonzero |= c != '0';
        }
        if (nonzero) {
            std::memcpy(marker_, "kct_jms_", 8);
            std::memcpy(marker_+8, nonce, 32);
        }
    }
    bool reserve(const uint8_t* p, size_t n) {
        if (reserved_ || !marker_[0] || n != 84 || p[1]!=255 || p[2]!=2 || p[3]!=0 ||
            !any(p+4,16) || !any(p+20,4) || !any(p+24,4) || !any(p+28,8) || !any(p+68,16) ||
            std::memcmp(p+36,marker_+8,32)!=0) return false;
        std::memcpy(binding_.data(),p+4,binding_.size());
        reserved_ = true;
        return true;
    }
    bool matches(const uint8_t* p, size_t n) const {
        return reserved_ && !used_ && n==84 && p[1]==255 && p[2]==2 && p[3]==2 &&
            std::memcmp(binding_.data(),p+4,binding_.size())==0 && any(p+68,16);
    }
    static constexpr uint8_t rejected = 255;
    template<class Acquire, class Connection, class Call>
    uint8_t dispatch(const uint8_t* p, size_t n, Acquire acquire, Connection current, Call call) {
        if (n != 84 || (p[3] != 0 && !matches(p,n)) || !acquire()) return rejected;
        uint64_t expected = 0;
        std::memcpy(&expected, p + 28, sizeof expected); // WO178 runs on Windows x64
        const uint64_t connection = current(expected);
        if (!connection) return rejected;
        if (p[3] == 0) {
            if (!reserve(p,n)) return rejected;
            connection_ = connection;
            return 1;
        }
        if (connection != connection_) return rejected;
        return submit(call);
    }
    template<class Submit> auto submit(Submit&& call) {
        used_ = true; // Never reissue after refusal, fault, or an uncertain response.
        return call(marker_);
    }
};
}
