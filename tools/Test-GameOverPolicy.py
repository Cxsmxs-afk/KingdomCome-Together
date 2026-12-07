# Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
"""Compile the production policy and hook bodies against observable engine reads and original Start."""
from pathlib import Path
import os
import subprocess
import tempfile

src = Path(__file__).resolve().parents[1] / "native/KCDMP"
respawn = (src / "respawn.cpp").read_text()
hook = (src / "gameover_hook.cpp").read_text()
policy = respawn.split("// --- the Game Over policy (C2)", 1)[1].split("\n", 1)[1].split("// --- opt-in test trigger", 1)[0]
dispatch = hook[hook.index("void hooked_start("):hook.index("} // namespace")]
fixture = r'''
#include "gameover_hook.h"
#include <atomic>
#include <cstdio>
#include <cstdarg>
#include <cstring>
#include <cstdlib>
#include <cstdint>
using namespace kcdmp;
std::atomic<bool> g_session{true}, g_enabled{true}, g_busy{false}, g_recoveryTail{false};
std::atomic<uint64_t> g_cancelEpoch{1}, g_pendingEpoch{}, g_pendingGeneration{};
std::atomic<int> g_pendingGameOver{-1};
bool gameplay=true, soul=true, readable=true, dead=false, change=false, faulted=false, recovering=false;
uint64_t gen=1;
int reads=0, calls=0, failures=0, cases=0;
char line[256];
void logf(const char* fmt, ...) { va_list a; va_start(a, fmt); vsnprintf(line,sizeof line,fmt,a); va_end(a); }
namespace p4 { uint64_t generation(){return gen;} bool gameplay(){return ::gameplay;} bool recovery_policy(){return recovering;} }
namespace rttr {
void* read_player_soul(){++reads;return soul ? &reads : nullptr;}
bool soul_bool(void*, const char*,bool* out){if(change) ++g_cancelEpoch; *out=dead;return readable;}
}
#define KCDMP_FAULT_CALL(site, label) int site=0
namespace fault { template<class F> bool guarded(int, F f){if(faulted)return false; f();return true;} }
'''
driver = r'''
using gameover::Policy;
using StartFn = void(*)(void*,int);
std::atomic<Policy> g_policy{&policy};
int wantedId; void* wantedSelf = &wantedId;
void original(void* self,int id){if(self!=wantedSelf || id!=wantedId) std::abort(); ++calls;}
std::atomic<StartFn> g_original{&original};
'''
checks = r'''
void check(int id, const char* reason, int engineReads) {
    wantedId=id; calls=reads=0; line[0]=0; ++cases; g_pendingGameOver=-1;
    hooked_start(wantedSelf,id);
    if(calls!=(reason?1:0) || reads!=engineReads ||
       (reason && (!strstr(line,"decision=pass") || !strstr(line,reason))) ||
       (!reason && !strstr(line,"decision=swallow"))) {
        printf("FAIL id=%d expected=%s calls=%d reads=%d log=%s\n",id,reason?reason:"swallow",calls,reads,line); ++failures;
    }
}
int main(){
    gameplay=false; dead=true; check(1,"reason=gameplay-unconfirmed",0);
    g_session=false; g_enabled=false; check(1,"reason=session-off",0);
    g_session=true; check(1,"reason=respawn-off",0); g_enabled=true;
    gen=0; check(1,"reason=no-generation",0); gen=1; gameplay=true;
    check(39,"reason=unhandled-id",0); check(1,"reason=already-dead",1);
    soul=false; check(1,"reason=soul-unavailable",1); soul=true;
    readable=false; check(1,"reason=isdead-unreadable",1); readable=true; dead=false;
    change=true; check(1,"reason=context-changed",1); change=false;
    check(1,nullptr,1); if(g_pendingGameOver!=1 || g_pendingEpoch!=g_cancelEpoch.load() || g_pendingGeneration!=gen) ++failures;
    dead=true; check(44,nullptr,0); if(g_pendingGameOver!=44) ++failures;
    dead=false; recovering=true; check(26,nullptr,1); if(!g_recoveryTail || g_pendingGameOver!=-1) ++failures;
    recovering=false; g_busy=true; check(1,nullptr,1); if(g_pendingGameOver!=-1) ++failures;
    faulted=true; check(1,"reason=policy-fault",0); faulted=false;
    g_policy=nullptr; check(1,"reason=no-policy",0);
    printf("GameOver cases=%d failures=%d\n",cases,failures); return failures!=0;
}
'''
with tempfile.TemporaryDirectory() as directory:
    source = Path(directory) / "gameover.cpp"
    binary = source.with_suffix(".test")
    source.write_text(fixture + policy + driver + dispatch + checks)
    subprocess.run([os.environ.get("CXX", "c++"), "-std=c++17", "-Wall", "-Wextra", "-Werror",
                    "-I", str(src), str(source), "-o", str(binary)], check=True)
    raise SystemExit(subprocess.run([str(binary)]).returncode)
