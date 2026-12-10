"""Explicit offline negative replay. Exit 1 means an old release touched its successor."""
from pathlib import Path
import subprocess
import tempfile

here = Path(__file__).resolve().parent
native = here.parents[2] / "native" / "KCDMP"
source = (native / "npc_drive.cpp").read_text()
# Extract the same main-thread operations as the Windows TU. Missing boundaries
# are a harness error, never a passing regression.
def between(start, end, after=0):
    begin = source.index(start, after)
    return source[begin:source.index(end, begin)]

parts = {
    "@DROP@": between("bool stop_movement(", "// WO-110 R6"),
    "@RETRY@": between("    for (auto it = g_bound.begin();", "    const uint64_t loadStamp", source.index("void tick()")),
}
code = (here / "replay.cpp.in").read_text()
for token, part in parts.items():
    if code.count(token) != 1:
        raise ValueError(token)
    code = code.replace(token, part)
with tempfile.TemporaryDirectory() as tmp:
    exe = Path(tmp) / "replay"
    subprocess.run(["c++", "-std=c++17", "-I", str(native), "-x", "c++", "-", "-o", str(exe)],
                   input=code, text=True, check=True)
    raise SystemExit(subprocess.run([exe]).returncode)
