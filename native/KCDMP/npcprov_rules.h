// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include "load_sequence_rules.h"
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string_view>

namespace kcdmp::npcprov {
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
