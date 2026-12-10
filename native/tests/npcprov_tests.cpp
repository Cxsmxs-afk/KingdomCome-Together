// SPDX-License-Identifier: GPL-3.0-only
#include "npcprov_rules.h"
#include <cstdio>
#include <string>
using namespace kcdmp::npcprov;
int npcprov_tests(int* passed) {
    int failures = 0;
    auto check = [&](bool ok) { if (ok) ++*passed; else ++failures; };
    HostProbeBudget budget;
    unsigned dispatches = 0, selections = 0, exhausted = 0;
    auto attempt = [&](unsigned names, bool onMain, bool completed) {
        return budget.dispatch(names, [&](bool& started) {
            ++dispatches;
            started = onMain;
            return completed;
        }, [&](std::string_view reason) {
            selections += reason == "selection";
            exhausted += reason == "budget";
        });
    };
    check(!attempt(0, true, true));
    check(!attempt(2, true, true));
    check(dispatches == 0 && selections == 1);
    for (int i = 0; i < 12; ++i) check(!attempt(1, false, false)); // queue cancelled before Main
    check(!attempt(1, true, false)); // caller timed out while Main was already running
    for (int i = 0; i < 7; ++i) check(attempt(1, true, true));
    check(!attempt(1, true, true));
    check(!attempt(1, true, true));
    check(dispatches == 20 && exhausted == 1);
    Selection selection{};
    for (auto bad : {"", "a,,b", ",a", "a,", "a,b,c,d,e", "a,a", "a b", "a*b"})
        check(!selection.parse(bad) && selection.index("a") < 0);
    check(!selection.parse(std::string(64, 'a')));
    check(selection.parse("A,b,c,d") && selection.index("A") == 0 && selection.index("a") < 0);
    check(selection.parse("target") && selection.index("d") < 0);
    check(configure(selection, "", 0) == Config::Off && !selection.count);
    check(configure(selection, "A", 1) == Config::Armed && selection.count == 1);
    check(configure(selection, "A,", 2) == Config::Invalid && !selection.count);
    check(configure(selection, "", 256) == Config::TooLong && !selection.count);
    check(configure(selection, "", 300) == Config::TooLong && !selection.count);
    char load[32];
    using namespace kcdmp::loadsequence;
    format_load(0, load); check(std::string(load) == "missing");
    auto play = advance(0, Gate::Play, true);
    format_load(play, load); check(std::string(load) == "1");
    format_load(advance(play, Gate::Setup, true), load); check(std::string(load) == "2");
    format_load(advance(play, Gate::Hold), load); check(std::string(load) == "missing");
    format_load(advance(play, Gate::Legacy), load); check(std::string(load) == "missing");
    Window window{};
    check(window.take(2, 7, false));
    check(!window.take(2, 7, false));
    check(window.take(3, 7, false));
    check(window.take(3, 8, false));
    check(window.take(3, 8, true));
    for (int i = 4; i < 8; ++i) check(window.take(3, 8, true));
    check(!window.take(4, 8, true));
    char out[32];
    format_body(0, out); check(std::string(out) == "missing");
    format_body(0x483a28af7286bff6ULL, out); check(std::string(out) == "7286bff6-28af-483a");
    Window slots[4]{};
    Selection names{};
    Sample sample{};
    int reads = 0;
    uint64_t stamp = 3;
    auto collect = [&](const char* name, bool changed = false) {
        return capture_selected(names, slots, false, name, 42, sample, [&] { return stamp; }, [&] {
            ++reads;
            if (changed) ++stamp;
            return Sample{nullptr, 0, 99, 10, 0, 1};
        });
    };
    check(!collect("A") && reads == 0);
    check(names.parse("A,B"));
    check(!collect("a") && reads == 0);
    check(collect("A") && reads == 1 && sample.eid == 42 && sample.guid == 99 && sample.context == 3);
    check(!collect("A") && reads == 1);
    check(!collect("B", true) && reads == 2);
    check(collect("B") && reads == 3);
    PackedNotes notes;
    int logs = 0;
    notes.packed(0, [&](const Sample&) { ++logs; });
    check(logs == 0);
    notes.add(4, Sample{});
    notes.packed(3, [&](const Sample&) { ++logs; });
    check(logs == 0);
    notes.packed(4, [&](const Sample&) { ++logs; });
    notes.packed(4, [&](const Sample&) { ++logs; });
    check(logs == 1);
    check(parse_body("7286bff6-28AF-483a") == 0x483a28af7286bff6ULL);
    check(!parse_body("7286bff6-28af-483x") && !parse_body("00000000-0000-0000"));
    int body = 1, other = 2, calls = 0;
    void* resolved = &body;
    bool current = true, change = false;
    auto runProbe = [&](uint64_t requested) {
        return host_probe(requested, [&] { return current; },
            [&](uint64_t) { ++calls; return resolved; },
            [](void*) { return uint64_t{9}; }, [](void*) { return 42u; },
            [&](uint32_t) -> void* { if (change) current = false; return &body; });
    };
    check(runProbe(9) == 42);
    check(!runProbe(8));
    resolved = nullptr; check(!runProbe(9));
    resolved = &other; check(!runProbe(9));
    resolved = &body; change = true; check(!runProbe(9));
    calls = 0; check(!runProbe(9) && !calls);
    return failures;
}
