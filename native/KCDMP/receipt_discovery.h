#pragma once
#include <cstdint>
#include <cstddef>
#include <cstring>

namespace kcdmp::receiptdiscovery {
constexpr char offer[] = "w211 receipt_offer=1 ";
constexpr uint8_t query[] = {'R','C','P','?',1};
constexpr uint8_t ack[] = {'R','C','P','!',1};
constexpr size_t nonceBytes = 16;

// Called exclusively inside registered WO211 status, with the opcode still in body[0].
inline bool answer(const uint8_t* body, size_t len, uint8_t* out, size_t cap, size_t* used) {
    if (len != 1 + sizeof query + nonceBytes || cap < sizeof ack + nonceBytes ||
        std::memcmp(body + 1, query, sizeof query)) return false;
    std::memcpy(out, ack, sizeof ack);
    std::memcpy(out + sizeof ack, body + 1 + sizeof query, nonceBytes);
    *used = sizeof ack + nonceBytes;
    return true;
}
}
