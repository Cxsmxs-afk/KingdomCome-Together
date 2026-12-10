#pragma once
#include <cstdint>
#include <cstddef>
#include <cstring>

namespace kcdmp::receiptdiscovery {
constexpr char offer[] = "w211 receipt_offer=2 ";
constexpr uint8_t query[] = {'R','C','P','?',2};
constexpr uint8_t ack[] = {'R','C','P','!',2};
constexpr size_t nonceBytes = 16;

constexpr uint8_t confirm[] = {'R','C','P','C',2};
constexpr uint8_t accepted[] = {'R','C','P','A',2};

// One instance owned by the registered Main status handler. A later queued
// frame always carries its original reader connection into this decision.
class Consent {
    uint64_t pendingConnection_{}, pendingAt_{}, agreedConnection_{};
    uint8_t pendingNonce_[nonceBytes]{};
public:
    bool agreed(uint64_t reader, uint64_t live) const {
        return reader && reader == live && reader == agreedConnection_;
    }

    bool answer(uint64_t reader, uint64_t live, uint64_t now, const uint8_t* body,
                size_t len, uint8_t* out, size_t cap, size_t* used) {
        if (!reader || reader != live || agreed(reader, live) || len != 1 + sizeof query + nonceBytes ||
            cap < sizeof ack + nonceBytes) return false;
        const auto* nonce = body + 1 + sizeof query;
        const uint8_t* response;
        if (!std::memcmp(body + 1, query, sizeof query)) {
            pendingConnection_ = reader;
            pendingAt_ = now;
            std::memcpy(pendingNonce_, nonce, nonceBytes);
            response = ack;
        } else if (!std::memcmp(body + 1, confirm, sizeof confirm) &&
                   pendingConnection_ == reader && now >= pendingAt_ && now - pendingAt_ < 5000 &&
                   !std::memcmp(pendingNonce_, nonce, nonceBytes)) {
            pendingConnection_ = 0;
            agreedConnection_ = reader;
            response = accepted;
        } else return false;
        std::memcpy(out, response, sizeof ack);
        std::memcpy(out + sizeof ack, nonce, nonceBytes);
        *used = sizeof ack + nonceBytes;
        return true;
    }
};
}
