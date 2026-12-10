// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include "load_sequence_rules.h"
#include <atomic>
#include <cstddef>
#include <charconv>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string_view>

namespace kcdmp::npcprov {
class HostProbeBudget {
    std::atomic<unsigned> attempts{0};
    std::atomic<unsigned> reported{0};
public:
    // Reserve before posting. A timeout after Main started cannot return its slot:
    // that probe can still finish after the reader has replied.
    template<class Dispatch, class Report>
    bool dispatch(unsigned selectedNames, Dispatch run, Report report) {
        const bool selected = selectedNames == 1;
        auto used = attempts.load(std::memory_order_relaxed);
        while (selected && used < 8) {
            if (!attempts.compare_exchange_weak(used, used + 1, std::memory_order_relaxed)) continue;
            bool started = false;
            const bool ran = run(started);
            if (!ran && !started) attempts.fetch_sub(1, std::memory_order_relaxed);
            return ran;
        }
        const unsigned bit = selected ? 2 : 1;
        if (!(reported.fetch_or(bit, std::memory_order_relaxed) & bit))
            report(selected ? "budget" : "selection");
        return false;
    }
};
struct Selection {
    char names[4][64]{};
    unsigned count = 0;
    int index(std::string_view name) const {
        for (unsigned i = 0; i < count; ++i)
            if (name == names[i]) return static_cast<int>(i);
        return -1;
    }
    bool parse(std::string_view list) {
        count = 0;
        Selection next{};
        for (;;) {
            auto comma = list.find(',');
            auto token = list.substr(0, comma);
            if (next.count == 4 || token.empty() || token.size() >= sizeof names[0] ||
                token.find_first_not_of("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-") != token.npos ||
                next.index(token) >= 0) return false;
            std::memcpy(next.names[next.count++], token.data(), token.size());
            if (comma == list.npos) break;
            list.remove_prefix(comma + 1);
        }
        *this = next;
        return true;
    }
};

constexpr size_t envCapacity = 256; // four 63-byte names, three commas, terminator
enum class Config { Off, Invalid, TooLong, Armed };
inline Config configure(Selection& s, const char* buffer, size_t returned) {
    s.count = 0;
    if (!returned) return Config::Off;
    // GetEnvironmentVariableA returns required capacity on overflow; ignore buffer contents then.
    if (returned >= envCapacity) return Config::TooLong;
    return s.parse({buffer, returned}) ? Config::Armed : Config::Invalid;
}
inline void format_load(uint64_t stamp, char (&out)[32]) {
    const auto gate = loadsequence::gate(stamp);
    const auto serial = loadsequence::generation_stamp(stamp);
    if (serial && (gate == loadsequence::Gate::Play || gate == loadsequence::Gate::Setup))
        std::snprintf(out, sizeof out, "%llu", static_cast<unsigned long long>(serial));
    else std::snprintf(out, sizeof out, "missing");
}

// Main-thread only. A process-lifetime ceiling also bounds repeated successful rebinds.
struct Window {
    unsigned used = 0;
    uint64_t lastContext = 0;
    uint32_t lastEntity = 0;
    bool take(uint64_t context, uint32_t entity, bool newBind) {
        if (used == 8 || (used && !newBind && context == lastContext && entity == lastEntity)) return false;
        ++used;
        lastContext = context;
        lastEntity = entity;
        return true;
    }
};
inline void format_body(uint64_t body, char (&out)[32]) {
    if (!body) { std::snprintf(out, sizeof out, "missing"); return; }
    std::snprintf(out, sizeof out, "%08x-%04x-%04x", static_cast<unsigned>(body),
                  static_cast<unsigned>((body >> 32) & 0xffff), static_cast<unsigned>(body >> 48));
}
inline uint64_t parse_body(std::string_view text) {
    if (text.size() != 18 || text[8] != '-' || text[13] != '-') return 0;
    uint64_t out = 0;
    for (auto field : {text.substr(0, 8), text.substr(9, 4), text.substr(14, 4)}) {
        uint64_t n = 0;
        auto end = field.data() + field.size();
        auto result = std::from_chars(field.data(), end, n, 16);
        if (result.ec != std::errc{} || result.ptr != end) return 0;
        size_t offset = field.data() - text.data();
        out |= n << (offset == 0 ? 0 : offset == 9 ? 32 : 48);
    }
    return out;
}

// All callbacks run synchronously on Main. No engine object escapes the measurement.
template<class Current, class Resolve, class Guid, class Id, class ById>
uint32_t host_probe(uint64_t guid, Current current, Resolve resolve, Guid readGuid, Id readId, ById byId) {
    if (!guid || !current()) return 0;
    auto body = resolve(guid);
    if (!body || readGuid(body) != guid) return 0;
    auto eid = readId(body);
    return eid && byId(eid) == body && resolve(guid) == body && current() ? eid : 0;
}
struct Sample {
    const char* name; // immutable selected name; never an engine pointer
    uint32_t eid;
    uint64_t guid, wuid, context;
    int byGuid;
};
// The host calls this after row admission, the receiver after committing a new bind.
template<class Stamp, class Read>
bool capture_selected(const Selection& selection, Window (&windows)[4], bool newBind,
                      const char* name, uint32_t eid, Sample& sample, Stamp stamp, Read read) {
    if (!selection.count) return false;
    const int slot = selection.index(name);
    if (slot < 0) return false;
    const auto revision = stamp();
    if (!windows[slot].take(revision, eid, newBind)) return false;
    sample = read();
    sample.name = selection.names[slot];
    sample.eid = eid;
    sample.context = revision;
    return stamp() == revision;
}
struct PackedNotes {
    struct Item { size_t row; Sample sample; };
    Item items[32]; // four selected names, eight observations each for the whole process
    unsigned count = 0, emitted = 0;
    void add(size_t row, Sample s) {
        if (count < 32) items[count++] = {row, s};
    }
    template<class Log> void packed(size_t row, Log log) {
        if (emitted < count && items[emitted].row == row) log(items[emitted++].sample);
    }
};
}
