"""Explicit offline A5 replay. No game DLL or agent imports this policy."""
import os
from pathlib import Path
import subprocess
import tempfile

here = Path(__file__).resolve().parent
hits = (here.parents[2] / "native/KCDMP/hits.cpp").read_text()
def section(start, end):
    offset = hits.index(start)
    return hits[offset:hits.index(end, offset)]

source = (here / "original_target.cpp.in").read_text()
source = source.replace("@VISITOR@", section("struct FindName", "// WO-132: is this NPC"))
source = source.replace("@LOOKUP@", section("uint32_t eid_by_name(", "} // namespace"))
with tempfile.TemporaryDirectory() as temp:
    binary = Path(temp) / "original-target"
    subprocess.run([os.environ.get("CXX", "c++"), "-std=c++17", "-Wall", "-Wextra",
                    "-x", "c++", "-", "-o", str(binary)], input=source, text=True, check=True)
    subprocess.run([binary], check=True)
