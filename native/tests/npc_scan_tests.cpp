// SPDX-License-Identifier: GPL-3.0-only
// Run scan() with a synthetic module image, registry and entity iterator.
#include <algorithm>
#include <cstdlib>
#include <chrono>
#include <cstring>
#include <cstdio>
#include <vector>
#include "log.h"
#include "wo217.h"

namespace {
alignas(void*) unsigned char entityModule[0x150000]{}, scriptModule[0x90000]{};
HMODULE scan_module(const char* name) {
    return reinterpret_cast<HMODULE>(!std::strcmp(name, "CryEntitySystem.dll") ? entityModule : scriptModule);
}
namespace scan_flags { bool on(uint32_t) { return false; } }
}
#define GetModuleHandleA scan_module
#define wo217 scan_flags
#include "npc_scan.cpp"
#undef wo217
#undef GetModuleHandleA

namespace {
using namespace kcdmp::npcscan;
struct Object { void** vtable; };
void* iterMethods[7]{}, *systemMethods[23]{}, *registryMethods[4]{};
Object iterator{iterMethods}, systemObject{systemMethods}, registry{registryMethods};
alignas(void*) unsigned char environment[0xb0]{}, entity[0xf0]{};
int position, population, anchorTotal;
bool reverseOrder, mixedNames;
char entityName[60];
template<class T> void field(unsigned char* base, size_t offset, T value) {
    std::memcpy(base + offset, &value, sizeof(value));
}
void* noop(void*) { return nullptr; }
void* get_iterator(void*) { return &iterator; }
void* get_registry(void*) { return &registry; }
int npcClass;
void* find_class(void*, const void* name) {
    return !std::strcmp(static_cast<const char*>(name), "NPC") ? &npcClass : const_cast<void*>(name);
}
void* get_class(void*) { return &npcClass; }
void* next(void*) {
    if (position == population) return nullptr;
    int index = reverseOrder ? population - 1 - position : position;
    ++position;
    // The four nearest have equal distance, one at each player's anchor.
    float x = (index % anchorTotal) * 1000.f + (index < population - 4 ? 200.f : 1.f);
    field(entity, 0x64, x);
    std::snprintf(entityName, sizeof(entityName), "npc%06d", index);
    if (mixedNames) {
        if (index == population - 1) std::strcpy(entityName, "Z");
        else {
            std::memset(entityName + 9, 'x', 50);
            entityName[59] = 0;
        }
    }
    return entity;
}
}
int npc_scan_tests(int* passed) {
    using namespace kcdmp::npcscan;
    field(scriptModule, 0x8e560, +environment);
    field(environment, 0xa0, &systemObject);
    field(entity, 0, entityModule + 0x14fa18);
    field(entity, 0xe0, +entityName);
    field(entityModule, 0x14fa18, +entityModule);
    field(entityModule, 0x14fa18 + 0x18, &get_class);
    systemMethods[11] = reinterpret_cast<void*>(&get_registry);
    systemMethods[22] = reinterpret_cast<void*>(&get_iterator);
    registryMethods[3] = reinterpret_cast<void*>(&find_class);
    iterMethods[1] = iterMethods[2] = iterMethods[6] = reinterpret_cast<void*>(&noop);
    iterMethods[4] = reinterpret_cast<void*>(&next);
    Anchor anchors[4]{{0,0,0},{1000,0,0},{2000,0,0},{3000,0,0}};
    int failed = 0;
    for (int count : {20, 1034, 50000}) for (int players : {2, 3, 4}) {
        for (bool reverse : {false, true}) {
            position = 0; population = count; anchorTotal = players; reverseOrder = reverse;
            ScanResult result;
            auto start = std::chrono::steady_clock::now();
            bool ok = scan(anchors, players, 300.f, &result);
            auto us = std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now()-start).count();
            size_t bytes = 0;
            int nearbyEntryCount = 0;
            std::vector<int> actual;
            for (const auto& row : result.entries) {
                bytes += 18 + std::strlen(row.name);
                int index = std::atoi(row.name + 3);
                actual.push_back(index);
                if (index >= count - 4) ++nearbyEntryCount;
            }
            std::sort(actual.begin(), actual.end());
            int cap = static_cast<int>(kMaxReplyBytes / 27);
            int kept = (std::min)(cap, count);
            std::vector<int> expected;
            for (int i = 0; i < kept - 4; ++i) expected.push_back(i);
            for (int i = count - 4; i < count; ++i) expected.push_back(i);
            ok = ok && actual == expected && result.totalWalked == unsigned(count) &&
                 result.nameRejects == 0 && result.droppedCount == unsigned(count-kept) &&
                 result.truncated == (count > cap) && bytes == size_t(kept)*27;
            std::printf("NPC scan %s walked=%u anchors=%d reversed=%d near=%d/4 rows=%zu bytes=%zu us=%lld\n",
                ok ? "PASS" : "FAIL",result.totalWalked,players,reverse,nearbyEntryCount,result.entries.size(),bytes,(long long)us);
            if (ok) ++*passed; else ++failed;
        }
    }
    mixedNames = true;
    position = 0; population = 1034; anchorTotal = 2; reverseOrder = false;
    ScanResult mixed;
    bool ok = scan(anchors, anchorTotal, 300.f, &mixed);
    size_t bytes = 0;
    for (const auto& row : mixed.entries) bytes += 18 + std::strlen(row.name);
    // One 19-byte row and 103 rows of 77 bytes fit, leaving 50 bytes.
    ok = ok && mixed.entries.size() == 104 && bytes == 7950 && mixed.truncated &&
         mixed.droppedCount == 930 && std::strcmp(mixed.entries.front().name, "Z") == 0;
    std::printf("NPC scan mixed names %s rows=%zu bytes=%zu dropped=%u\n",
                ok ? "PASS" : "FAIL", mixed.entries.size(), bytes, mixed.droppedCount);
    if (ok) ++*passed; else ++failed;
    mixedNames = false;
    return failed;
}

#ifndef _WIN32
// The portable harness has no SEH backend. A fault in a valid fixture is fatal.
namespace kcdmp::fault { void on_fault(Site&) noexcept { std::abort(); } }
#endif
