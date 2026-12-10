// SPDX-License-Identifier: GPL-3.0-only
// Standalone portable test: c++ -std=c++17 strict_npc_release_tests.cpp
#include "../KCDMP/npc_strict_release.h"
#include <cstdlib>
#include <string_view>
#include <initializer_list>
using namespace kcdmp::npcdrive;
int main() {
    BindRequest entry{};
    for (bool on : {false, true}) {
        entry.on = on;
        entry.strict = false;
        if (binding_request_admitted(entry, 17) || !binding_request_admitted(entry, 0)) return 1;
        entry.strict = true;
        if (binding_request_admitted(entry, 17) == on || !binding_request_admitted(entry, 0)) return 1;
    }
    bool reported = false;
    int reports = 0;
    auto log = [&](std::string_view detail) {
        if (detail != "strict-binding-active") std::abort();
        ++reports;
    };
    entry.strict = false;
    for (bool on : {true, false}) {
        entry.on = on;
        if (admit_bound_request(entry, 17, reported, log)) return 1;
    }
    entry.strict = true;
    if (!admit_bound_request(entry, 17, reported, log) || reports != 1) return 1;
    bool otherReported = false;
    entry.on = true;
    if (admit_bound_request(entry, 18, otherReported, log) || reports != 2) return 1;
    int first{}, replacement{};
    struct Body {
        uint64_t receipt, receiptLoad, receiptConnection;
        uint32_t eid;
        void* ent;
        Reason pendingDrop;
        bool strictReleasePending;
    } body{17, 3, 4, 42, &first, kOk, false};
    Body* bound = nullptr;
    BindRequest req{};
    req.receipt = 17; req.readerLoad = 3; req.readerConnection = 4; req.eid = 42;
    void* current = &first;
    bool living = true, busy = false;
    int drops = 0;
    auto check = [&](Reason expected, int expectedDrops) {
        auto result = strict_release(req, bound, [&](uint32_t){ return current; },
            [&](void*){ return living; }, [&] { ++drops; if (!busy) bound = nullptr; return !busy; });
        if (result != expected || drops != expectedDrops) std::abort();
    };
    check(kEntityGone, 0);
    bound = &body; current = &replacement; check(kEntityGone, 0);
    current = &first; ++req.readerLoad; check(kEntityGone, 0); --req.readerLoad;
    ++req.readerConnection; check(kEntityGone, 0); --req.readerConnection;
    ++body.receipt; check(kEntityGone, 0); --body.receipt;
    living = false; check(kEntityGone, 0); living = true;
    body.pendingDrop = kFault; check(kOwnerBusy, 0); body.pendingDrop = kOk;
    busy = true; check(kOwnerBusy, 1);
    body.pendingDrop = kUnbound; body.strictReleasePending = true;
    busy = false; check(kOk, 2); check(kEntityGone, 2);
}
