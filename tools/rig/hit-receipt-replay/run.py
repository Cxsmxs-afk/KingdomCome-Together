"""Compile the WO173 hold/replay control path with a local processor double."""
from pathlib import Path
import os
import subprocess
import tempfile

here = Path(__file__).resolve().parent
native = here.parents[2] / "native/KCDMP"
hit = (native / "wo173.cpp").read_text()
processor = (native / "wo165.cpp").read_text()
def section(text, begin, end):
    start = text.index(begin)
    return text[start:text.index(end, start)]

parts = {
    "@CONTACT@": section(processor, "    if (rq.observeContact &&", "    switch (res.outcome)"),
    "@BINDING@": section((native / "npc_drive.cpp").read_text(), "uint64_t activity_binding(", "bool is_bound_eid("),
    "@HOLD@": section(hit, "    if (mayHold && held", "    p.atkType"),
    "@ENGINE@": section(hit, "    wo165::Result rr{};", "    hits::AttribResult"),
    "@HELD_ENTRY@": section(hit, "            bool held = false;", "            std::memset(out, 0, 33);"),
    "@DRAIN@": section(hit, "void tick_held(double now)", "void tick()"),
    "@INPUT@": section(processor, "    build_hit_in(hitIn,", "    res.seq ="),
    "@CALL@": section(processor, "        ok = call_process(", "        if (stSet)"),
    "@OUTCOME@": section(processor, "    res.outcome = classify(", "    // WO-210 C.1"),
}
# Prototype-only adaptation: preserve the admission subject on each queued request.
# Keep dispatch, engine selection, and result classification from the checkout.
parts["@HELD_ENTRY@"] = parts["@HELD_ENTRY@"].replace("&held, -1.0)", "&held, -1.0, origin)").replace("g_held.push_back(h);", "h.origin = origin; g_held.push_back(h);")
parts["@DRAIN@"] = parts["@DRAIN@"].replace("nullptr, waited)", "nullptr, waited, it->origin)")
parts["@ENGINE@"] = parts["@ENGINE@"].replace("rr = wo165::replay(rq);", "rq.origin = origin; rr = wo165::replay(rq);")
code = (here/"replay.cpp.in").read_text()
for tag, value in parts.items():
    assert code.count(tag) == 1
    code = code.replace(tag, value)
with tempfile.TemporaryDirectory() as tmp:
    binary = Path(tmp)/"receipt"
    subprocess.run([os.environ.get("CXX","c++"),"-std=c++17","-I",str(native),"-x","c++","-","-o",str(binary)],input=code,text=True,check=True)
    subprocess.run([binary],check=True)
