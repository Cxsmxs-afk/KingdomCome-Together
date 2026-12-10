"""Exercise the production timeline table with deterministic platform services."""
import os
from pathlib import Path
import subprocess
import tempfile

native = Path(__file__).resolve().parents[3] / "native/KCDMP"
source = (native / "rp_timeline.cpp").read_text()
for header in ('"log.h"', '"pipe_server.h"', '"wo216.h"', '<windows.h>'):
    source = source.replace("#include " + header, "")
source = """
#include <cstdint>
static uint64_t GetTickCount64() { return 1; }
namespace kcdmp {
static void logf(const char*, ...) {}
namespace pipe { uint64_t observation_connection() { return 1; } }
namespace wo216 { uint64_t lifecycle_observation_stamp() { return 1; } }
}
""" + source
actions = (native / "rp_timeline_actions.cpp").read_text()
begin = actions.index("rptimeline::Frame matched_frame(")
end = actions.index("\n}", begin) + 2
source += "\nnamespace kcdmp::timelineactions { struct {uint64_t lifecycle=1,connection=1;} g_scope;\n"
source += actions[begin:end] + "\n}\n"
source += """
int main() {
    using namespace kcdmp::rptimeline;
    synchronize({1,1});
    note_target(42, 1, 100 TOKEN_A);
    Output sample{};
    sample.appliedHostMs = 99;
    sample.targetHostMs = 100;
    note_pose(42, 1, sample TOKEN_A);
    using kcdmp::timelineactions::matched_frame;
    if (matched_frame(42,1 READ_B).appliedHostMs || matched_frame(42,1 READ_B).targetHostMs) return 2;
    note_target(42, 2, 200 TOKEN_A);
    sample.appliedHostMs = 299;
    sample.targetHostMs = 300;
    note_pose(42, 1, sample TOKEN_B);
    forget(42 TOKEN_A);
    if (matched_frame(42,1 READ_B).appliedHostMs != 299 || matched_frame(42,1 READ_B).targetHostMs != 300 || frame(42,2 READ_A).targetHostMs) return 1;
    forget(42 TOKEN_B);
    return frame(42,1 READ_B).targetHostMs != 0;
}
"""
# Compile against the checkout's API so the same scenario reproduces the old erase.
scoped = "uint64_t binding" in (native / "rp_timeline.h").read_text()
source = source.replace(" TOKEN_A", ", 11" if scoped else "").replace(" TOKEN_B", ", 12" if scoped else "")
read_scoped = "Frame frame(uint32_t eid, uint8_t peer, uint64_t binding)" in source
source = source.replace(" READ_A", ", 11" if read_scoped else "").replace(" READ_B", ", 12" if read_scoped else "")
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp) / "timeline"
    subprocess.run([os.environ.get("CXX","c++"), "-std=c++17", "-I", str(native),
                    "-x", "c++", "-", "-o", str(exe)], input=source, text=True, check=True)
    raise SystemExit(subprocess.run([exe]).returncode)
