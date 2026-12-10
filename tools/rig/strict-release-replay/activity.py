"""Compile the WO141 admission, delayed resolver and apply path with local engine doubles."""
import os
from pathlib import Path
import subprocess
import tempfile

here = Path(__file__).resolve().parent
native = here.parents[2] / "native/KCDMP"
source = (native / "wo141.cpp").read_text()
def part(start, end):
    first = source.index(start)
    return source[first:source.index(end, first)]

code = (here / "activity.cpp.in").read_text()
for marker, block in {
    "@DESIRED@": part("struct Desired {", "std::unordered_set<std::string> g_seated"),
    "@ADMIT@": part("bool set_desired(", "\n} // namespace"),
    "@HELPERS@": part("bool current_desired(", "std::atomic<uint64_t> c_rowsSent"),
    "@RESOLVE@": part("        if (!current_desired(d))", "        // WO-200 II.4:"),
    "@CALL@": part("apply_now(d.eid, cur, &dres", ";"),
    "@APPLY@": part("uint8_t apply_now(", "// ----"),
}.items():
    code = code.replace(marker, block)
with tempfile.TemporaryDirectory() as directory:
    executable = Path(directory) / "activity"
    subprocess.run([os.environ.get("CXX", "c++"), "-std=c++17", "-I", str(native),
                    "-x", "c++", "-", "-o", str(executable)], input=code, text=True, check=True)
    raise SystemExit(subprocess.run([executable]).returncode)
