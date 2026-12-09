// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
#include "../../KCDMP/transfer_save_probe.h"
#ifdef NDEBUG
#undef NDEBUG
#endif
#include <cassert>
#include "../../KCDMP/load_sequence_rules.h"
#include <cstring>
int main() {
    using namespace kcdmp;
    const char* nonce = "1234567890abcdef1234567890abcdef";
    unsigned char p[84]{27,255,2,0};
    p[4]=1; p[20]=2; p[24]=3; p[28]=4; p[68]=1;
    std::memcpy(p+36,nonce,32);
    TransferSaveProbe off(nullptr), test(nonce);
    assert(!off.reserve(p,84));
    p[36]='z'; assert(!test.reserve(p,84)); p[36]=nonce[0];
    assert(!test.reserve(p,67) && test.reserve(p,84));
    assert(!test.reserve(p,84));
    p[3]=1; assert(!test.matches(p,84)); // identify/ordinary verb
    p[3]=2; p[68]=0; assert(!test.matches(p,84)); // missing permit
    p[68]=1;
    for (int offset : {4,20,24,28,36,68}) {
        ++p[offset]; assert(!test.matches(p,84)); --p[offset];
    }
    assert(test.matches(p,84));
    assert(!test.submit([](const char* marker) {
        assert(std::strcmp(marker,"kct_jms_1234567890abcdef1234567890abcdef")==0);
        return false;
    }));
    assert(!test.matches(p,84)); // consumed before engine false, throw or lost response
    p[3]=0; TransferSaveProbe fault(nonce); assert(fault.reserve(p,84));
    p[3]=2; assert(fault.matches(p,84));
    try { fault.submit([](const char*) -> bool { throw 1; }); assert(false); } catch(int) {}
    assert(!fault.matches(p,84));
    // A retained request is delivered entirely after a valid native transition.
    loadsequence::State world;
    auto enter = [&](unsigned id, unsigned gen, unsigned conn) {
        return world.apply({loadsequence::Phase::Play, 0, gen, id, 0}, conn, id);
    };
    assert(enter(1,4,10));
    TransferSaveProbe delayed(nonce);
    bool open = false;
    unsigned calls = 0;
    auto dispatch = [&]() {
        return delayed.dispatch(p,sizeof p,[&] { return open; },
            [&](uint64_t expected) { return world.transfer_connection(expected); },
            [&](const char*) { ++calls; open = false; return uint8_t{1}; });
    };
    p[3]=0;
    assert(dispatch()==TransferSaveProbe::rejected); // cancelled before reserve
    open=true; assert(dispatch()==1);
    p[3]=2;
    open=false; assert(dispatch()==TransferSaveProbe::rejected && calls==0);
    open=true; assert(enter(2,5,10));
    assert(dispatch()==TransferSaveProbe::rejected && calls==0);
    assert(enter(1,4,11)); // replacement agent repeats numeric world generation
    assert(dispatch()==TransferSaveProbe::rejected && calls==0);
    TransferSaveProbe admitted(nonce);
    auto send = [&]() {
        return admitted.dispatch(p,sizeof p,[&] { return open; },
            [&](uint64_t expected) { return world.transfer_connection(expected); },
            [&](const char*) { open=false; ++calls; return uint8_t{1}; });
    };
    p[3]=0; assert(send()==1);
    p[3]=2; assert(send()==1 && calls==1); // cancel after admission cannot recall engine call
    open=true; assert(send()==TransferSaveProbe::rejected && calls==1);
}
