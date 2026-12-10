"""Compile the WO215 reservation, bind publication and AI stop branch against engine doubles."""
from pathlib import Path
import os
import subprocess
import tempfile

here = Path(__file__).resolve().parent
native = here.parents[2] / "native/KCDMP"
source = (native / "wo215.cpp").read_text()
stop = source.index("if (stop_order(o.kind)) {", source.index("void ai_drain()"))
sections = {
    "@STOP@": source[stop:source.index(" else if (o.kind == kOrdCancelAny)", stop)],
    "@RESERVATIONS@": source[source.index("struct RouteBindingSlot"):source.index("bool stop_order(")],
    "@PUBLICATION@": source[source.index("static std::atomic<uint64_t> g_bindingWatermark"):source.index("RouteOut route_frame_inner(const RouteIn& in);")],
}
def run(template, replacements):
    code = (here / template).read_text()
    for marker, section in replacements.items():
        assert code.count(marker) == 1
        code = code.replace(marker, section)
    with tempfile.TemporaryDirectory() as tmp:
        exe = Path(tmp) / "replay"
        subprocess.run([os.environ.get("CXX", "c++"), "-std=c++17", "-I", str(native),
                        "-x", "c++", "-", "-o", str(exe)], input=code, text=True, check=True)
        subprocess.run([exe], check=True)


run("stop.cpp.in", sections)
run("ended.cpp.in", {
    "@RESERVATIONS@": sections["@RESERVATIONS@"],
    "@LIVE@": source[source.index("struct LiveOrder"):source.index("std::mutex g_ordMu")],
    "@RETIRE@": source[source.index("bool retire_lease("):source.index("bool motion_pending(")],
    "@ENDED@": source[source.index("void ended_ai(double now) {"):source.index("bool take_ended(")],
})
driver = (native / "body_drive.cpp").read_text()
run("driver.cpp.in", {
    "@DRIVER@": driver[driver.index("bool ready_for_rebind("):driver.index("bool driven(")],
    "@ROUTE_RELEASE@": source[source.index("bool route_release("):source.index("bool routed(")],
})
