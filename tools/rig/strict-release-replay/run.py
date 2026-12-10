"""Explicit offline negative replay. Exit 1 means an old release touched its successor."""
import os
from pathlib import Path
import sys
import subprocess
import tempfile

def main():
    import argparse
    parser = argparse.ArgumentParser()
    parser.add_argument("--published-bind", action="store_true", help="Model a successor accepted by the mod before cleanup")
    published = parser.parse_args().published_bind
    here = Path(__file__).resolve().parent
    native = here.parents[2] / "native" / "KCDMP"
    source = (native / "npc_drive.cpp").read_text()
    # Extract the same main-thread operations as the Windows TU. Missing boundaries
    # are a harness error, never a passing regression.
    def between(start, end, after=0):
        begin = source.index(start, after)
        return source[begin:source.index(end, begin)]

    route = (native / "wo215.cpp").read_text()
    parts = {
        "@ROUTE_ACQUIRE@": route[route.index("        const Holder current = holders::of(eid);"):route.index("        g_leases[eid] =")],
        "@HELD@": between("holders::handover(p.eid, p.name.c_str(), hold,", ") { ++it;"),
        "@POSE@": between("holders::handover(p.eid, p.name.c_str(), who,", ") { ++it;"),
        "@PERMIT@": between("holders::may_place(p.eid, who,", ";"),
        "@SHOT_SELECT@": between("holders::handover(eid, body.name.c_str(), holders::Holder::OneShot", ")\n            return false;"),
        "@SILENCE@": between("        const double silentS = sIt", "        if (oneBind && silentS"),
        "@ENTITY@": between("        void* e = engine::entity_by_id(p.eid);", "        const Stream& s = sIt", source.index("        const double silentS = sIt")),
        "@REBIND@": between("    const auto existing = g_bound.find(key);", "    p.key = key;", source.index("uint8_t bind_main(")),
        "@LOAD@": between("            if (body.superseded) continue;", "    if (!loadsequence::allowed(loadStamp", source.index("    if (previousLoadStamp != loadStamp)")),
        "@PLAYOUT_STORE@": between("        g_playoutByEid[p.eid] =", "        float pose[4];"),
        "@DROP@": between("void supersede_previous_rows(", "// WO-110 R6"),
        "@RETRY@": between("    for (auto it = g_bound.begin();", "    const uint64_t loadStamp", source.index("void tick()")),
    }
    code = (here / "replay.cpp.in").read_text()
    for token, part in parts.items():
        if code.count(token) != 1:
            raise ValueError(token)
        code = code.replace(token, part)
    with tempfile.TemporaryDirectory() as tmp:
        exe = Path(tmp) / "replay"
        subprocess.run([os.environ.get("CXX", "c++"), "-std=c++17", "-I", str(native), "-x", "c++", "-", "-o", str(exe)],
                       input=code, text=True, check=True)
        failed = False
        for case in ("scope-before-stop", "scope-in-driver", "scope-in-route", "drop-race", "orphan-replacement", "orphan-route", "orphan-null", "bound-shot", "active-seat", "foreign-route", "seat-pose", "seat-hold", "activity-hold", "normal-other-token", "normal-unscoped", "replaced-own-slot", "replaced-new-slot", "refresh-active", "refresh-idle", "own", "load-with-old-route", "lost-terminal", "late-after-load", "late-after-connection", "disconnect", "missing-stream", "stale-stream", "entity-gone", "rebind", "load-drain"):
            result = subprocess.run([exe, case, "published" if published else "engine-only"]).returncode
            if result not in (0, 1):
                raise ValueError(f"{case} replay failed with status {result}")
            if result == 1: print(f"{case}: failed", file=sys.stderr)
            failed |= result == 1
        return int(failed)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, subprocess.CalledProcessError) as exc:
        print(f"strict-release replay setup failed: {exc}", file=sys.stderr)
        sys.exit(2)
