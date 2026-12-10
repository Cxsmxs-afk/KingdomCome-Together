"""Compile the controller and measurement producers with local clock/receiver doubles."""
import os
from pathlib import Path
import subprocess
import tempfile

native = Path(__file__).resolve().parents[3] / "native/KCDMP"
code = """
#include <cstdint>
struct LARGE_INTEGER { int64_t QuadPart; };
int QueryPerformanceCounter(LARGE_INTEGER* q) { q->QuadPart=1; return 1; }
unsigned GetEnvironmentVariableA(const char*, char* p, unsigned) { *p='1'; return 1; }
uint64_t GetTickCount64() { return 100; }
namespace kcdmp {
void logf(const char*, ...) {}
namespace wo216 { uint64_t revision=1; uint64_t lifecycle_observation_stamp(){return revision;}
uint64_t lifecycle_generation(){return revision;} }
namespace pipe { uint64_t observation_connection(){return 1;} }
namespace wo221 { constexpr int kBitRemoteController=1; bool on(int){return true;} }
}
"""
for name in ("rp_controller", "rp_measure"):
    source = (native / (name + ".cpp")).read_text()
    for header in ('"log.h"', '"pipe_server.h"', '"wo216.h"', '"wo221.h"', '<windows.h>'):
        source = source.replace("#include " + header, "")
    code += source
code += """
int main(){
    using namespace kcdmp;
    rpctrl::synchronize(true,{1,1});
    rpctrl::request(42,3 @A@,true,1);
    rpctrl::request(42,3 @B@,true,1);
    rpctrl::forget(42 @A@);
    if(rpctrl::g_bodies[3].eid!=42 || rpctrl::g_bodies[3].counts.req_ok!=1) return 1;
    rpctrl::forget(42 @B@);
    if(rpctrl::g_bodies[3].eid) return 2;
    rpmeasure::SampleScope source{10,{1,1}};
    rpmeasure::note_pose(3,42 @A@,source,10,11,0,false);
    rpmeasure::note_pose(4,42 @B@,source,11,12,0,false);
    rpmeasure::forget(42 @A@);
    if(!rpmeasure::g_ledger.has_body(4,42) || rpmeasure::g_ledger.has_body(3)) return 3;
    rpmeasure::forget(42 @B@);
    if(rpmeasure::g_ledger.has_body(4)) return 4;
    wo216::revision=2;
    rpctrl::request(42,3 @A@,true,1);
    rpmeasure::note_pose(3,42 @A@,source,10,11,0,false);
    if(rpmeasure::g_ledger.has_body(3) || rpctrl::g_bodies[3].eid) return 5;
}
"""
scoped = "uint64_t binding" in (native / "rp_controller.h").read_text()
code = code.replace(" @A@", ",11" if scoped else "").replace(" @B@,", ",12," if scoped else ",").replace(" @B@)", ",12)" if scoped else ")")
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp) / "measure"
    subprocess.run([os.environ.get("CXX", "c++"), "-std=c++17", "-I", str(native),
                    "-x", "c++", "-", "-o", str(exe)], input=code, text=True, check=True)
    raise SystemExit(subprocess.run([exe]).returncode)
