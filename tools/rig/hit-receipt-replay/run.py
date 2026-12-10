"""Compile the WO173 hold/replay control path with a local processor double."""
from pathlib import Path
import os
import subprocess
import tempfile
import sys

here = Path(__file__).resolve().parent
native = here.parents[2] / "native/KCDMP"
hit = (native / "wo173.cpp").read_text()
processor = (native / "wo165.cpp").read_text()
def section(text, begin, end):
    start = text.index(begin)
    return text[start:text.index(end, start)]

sys.path.insert(0,str(here.parent/"strict-release-replay"))
from reader_probe import header
kd = (native/"wo210_kd.cpp").read_text()
parts = {
    "@POSE@": section(kd,"bool request_finish_pose(", "// The handler"),
    "@APPLY@": section(kd,"bool apply_test_receipt(", "#endif").replace("loadsequence::","fixtureload::"),
    "@ENTRY@": section(hit,"bool apply_result_ticket(", "#endif"),
    "@ASSOCIATION@": section((native/"wo173.h").read_text(),"constexpr uint64_t kReceiptTag", "#ifdef"),
    "@POLL@": section(hit,"            if (len != 5 || cap < 34)", "        }\n        case kOpStatus").replace("loadsequence::","fixtureload::"),
    "@READER@": header(native),
    "@EARLY@": section(hit,"    if (queued &&", "    void* vsoul"),
    "@SUBJECT@": section(hit,"static directreceipt::Subject direct_subject", "struct Held").replace("loadsequence::","fixtureload::"),
    "@CONTACT@": section(processor, "    if (rq.observeContact &&", "    switch (res.outcome)"),
    "@BINDING@": section((native / "npc_drive.cpp").read_text(), "uint64_t activity_binding(", "bool is_bound_eid(").replace("loadsequence::","fixtureload::"),
    "@HOLD@": section(hit, "    if (mayHold && held", "    p.atkType"),
    "@ENGINE@": section(hit, "    wo165::Result rr{};", "    hits::AttribResult"),
    "@HELD_ENTRY@": section(hit, "            bool held = false;", "        }\n        case wo178::kOpHeldResult"),
    "@DRAIN@": section(hit, "void tick_held(double now)", "void tick()"),
    "@INPUT@": section(processor, "    build_hit_in(hitIn,", "    res.seq ="),
    "@CALL@": section(processor, "        ok = call_process(", "        if (stSet)"),
    "@OUTCOME@": section(processor, "    res.outcome = classify(", "    // WO-210 C.1"),
}
# Prototype-only adaptation: preserve the admission subject on each queued request.
# Keep dispatch, engine selection, and result classification from the checkout.
parts["@HELD_ENTRY@"] = parts["@HELD_ENTRY@"].replace("&admission, nullptr, association)", "&admission, nullptr, association, origin)").replace("g_held.push_back(h);", "h.fixtureOrigin = origin; g_held.push_back(h);")
parts["@DRAIN@"] = parts["@DRAIN@"].replace("&it->origin : nullptr, association)", "&it->origin : nullptr, association, it->fixtureOrigin)")
parts["@ENGINE@"] = parts["@ENGINE@"].replace("rr = wo165::replay(rq);", "rq.origin = origin; rr = wo165::replay(rq);")
code = (here/"replay.cpp.in").read_text()
for tag, value in parts.items():
    assert code.count(tag) == 1
    code = code.replace(tag, value)
with tempfile.TemporaryDirectory() as tmp:
    binary = Path(tmp)/"receipt"
    subprocess.run([os.environ.get("CXX","c++"),"-std=c++17","-DKCDMP_TEST_BOUND_RECEIPT_APPLY","-I",str(native),"-x","c++","-","-o",str(binary)],input=code,text=True,check=True)
    subprocess.run([binary],check=True)
    if "--agent-contract" in sys.argv:
        import json
        sdk = Path(os.environ["DOTNET_ROOT"])
        csc = next(sdk.glob("sdk/8.*/Roslyn/bincore/csc.dll"))
        refs = next(sdk.glob("packs/Microsoft.NETCore.App.Ref/8.*/ref/net8.0"))
        dll = Path(tmp)/"agent.dll"
        dll.with_suffix(".runtimeconfig.json").write_text(json.dumps({
            "runtimeOptions":{"tfm":"net8.0","framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}
        }))
        subprocess.run([sdk/"dotnet",csc,"-nologo","-nullable:enable",f"-out:{dll}",
                        *["-r:"+str(r) for r in refs.glob("*.dll")],here/"contract/AgentResult.cs"],check=True)
        subprocess.run([sdk/"dotnet",dll,binary],timeout=15,check=True)
