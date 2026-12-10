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
""" + source + """
int main() {
    using namespace kcdmp::rptimeline;
    synchronize({1,1});
    note_target(42, 1, 100 TOKEN_A);
    note_target(42, 2, 200 TOKEN_A);
    note_target(42, 1, 300 TOKEN_B);
    forget(42 TOKEN_A);
    if (frame(42,1).targetHostMs != 300 || frame(42,2).targetHostMs) return 1;
    forget(42 TOKEN_B);
    return frame(42,1).targetHostMs != 0;
}
"""
# Compile against the checkout's API so the same scenario reproduces the old erase.
scoped = "uint64_t binding" in (native / "rp_timeline.h").read_text()
source = source.replace(" TOKEN_A", ", 11" if scoped else "").replace(" TOKEN_B", ", 12" if scoped else "")
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp) / "timeline"
    subprocess.run([os.environ.get("CXX","c++"), "-std=c++17", "-I", str(native),
                    "-x", "c++", "-", "-o", str(exe)], input=source, text=True, check=True)
    raise SystemExit(subprocess.run([exe]).returncode)
