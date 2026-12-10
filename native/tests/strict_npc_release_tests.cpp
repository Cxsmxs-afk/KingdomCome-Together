// SPDX-License-Identifier: GPL-3.0-only
// Standalone portable test: c++ -std=c++17 strict_npc_release_tests.cpp
#include "../KCDMP/npc_strict_release.h"

using namespace kcdmp::npcdrive;
int strict_npc_release_tests(int* passed) {
    int failed = 0;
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
        if (result == expected && drops == expectedDrops) ++*passed;
        else ++failed;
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
    return failed;
}

#ifndef KCDMP_STRICT_RELEASE_SUITE
int main() {
    int passed = 0;
    return strict_npc_release_tests(&passed);
}
#endif
