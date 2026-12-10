# SPDX-License-Identifier: GPL-3.0-only
"""Compare H07a native log observations without claiming NPC provenance.

Supply one uncollapsed native log per role from the same test. If a name has
multiple observations, pass the physical line numbers chosen during review.
Matching build and role metadata do not establish a shared session.
Exit 1: provenance is unproven; exit 2: conflicting evidence or invalid input.
"""
import argparse
import json
from pathlib import Path
import re

BUILD = re.compile(r"\bKCDMP\.dll attached, pid=[0-9]+ build=(\S+)$")
MARKER = re.compile(r"(?<!\S)MP-NPCPROV ")
NAME = re.compile(r"[a-zA-Z0-9_-]{1,63}")
GUID = re.compile(r"[0-9a-f]{16}")
LUA_EXPECTED = re.compile(r"([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})/([0-9a-f]{16})")
MISSING = "missing"
OBSERVED_FIELDS = ("eid", "wuid", "body_guid", "body_guid_str", "by_guid_ok",
                   "load_gen", "local_control_stamp", "rebind")
ROW_FIELDS = frozenset((*OBSERVED_FIELDS, "stage", "name", "entity_guid",
                        "shared_soul", "origin", "world_epoch", "bind_gen"))


def tokens(payload):
    fields = {}
    for token in payload.split():
        key, sep, value = token.partition("=")
        if not sep or not value or key in fields:
            return {}
        fields[key] = value
    return fields


def scan(lines, stage, name, chosen_line, *, include_launch=False):
    """Match only stage/name within a role; never correlate rows across roles."""
    launch_line = None
    build = None
    armed = False
    count = 0
    observation = None
    for number, line in enumerate(lines, 1):
        chosen = number == chosen_line
        line = line.rstrip()
        launch = BUILD.search(line)
        if launch:
            build, armed = launch[1], False
            launch_line = number
        marker = MARKER.search(line)
        payload = line[marker.end():] if marker else ""
        if payload.startswith("armed names="):
            armed = name in payload.removeprefix("armed names=").split(",")
            payload = ""
        elif payload.startswith("disabled "):
            armed = False
            payload = ""
        if not payload:
            if chosen:
                return None, "selected-line-not-observation"
            continue
        if chosen_line is not None and not chosen:
            continue
        parts = payload.split()
        if not chosen and (f"stage={stage}" not in parts or f"name={name}" not in parts):
            continue
        fields = tokens(payload)
        if not ROW_FIELDS.issubset(fields):
            return None, "selected-line-malformed" if chosen else "malformed-observation"
        if fields["stage"] != stage:
            return None, "selected-line-wrong-stage"
        if fields["name"] != name:
            return None, "selected-line-wrong-name"
        count += 1
        if count == 1:
            observation = {key: fields[key] for key in OBSERVED_FIELDS}
            observation.update(line=number, build=build, armed=armed)
            if include_launch:
                observation["launch_line"] = launch_line
        if chosen:
            return observation, None
    if chosen_line is not None:
        return None, "selected-line-not-found"
    reason = "no-observation" if count == 0 else "multiple-observations"
    return (observation, None) if count == 1 else (None, reason)


def audit(host, guest, name, host_line=None, guest_line=None):
    rows = {
        "host": scan(host, "batch-row", name, host_line),
        "guest": scan(guest, "accepted-bind", name, guest_line),
    }
    result = {
        "name": name, "origin": "insufficient", "stand_in": "insufficient",
        "body_guid_relation": "not-compared",
        "shared_session": "not-verified",
    }
    missing, conflicts, invalid = [], [], []
    for role, (row, error) in rows.items():
        result[role] = row
        if error:
            reasons = missing if error in ("no-observation", "multiple-observations") else invalid
            reasons.append(f"{role}:{error}")
            continue
        if not row["build"]:
            missing.append(f"{role}:missing-build")
        if not row["armed"]:
            missing.append(f"{role}:not-armed")
        body = row["body_guid"]
        if not GUID.fullmatch(body) or body == "0" * 16:
            missing.append(f"{role}:missing-body-guid")
        elif row["body_guid_str"] == MISSING:
            missing.append(f"{role}:missing-rendered-guid")
        elif row["body_guid_str"] != f"{body[8:]}-{body[4:8]}-{body[:4]}":
            conflicts.append(f"{role}:guid-format-mismatch")
        if row["by_guid_ok"] == "0":
            conflicts.append(f"{role}:guid-lookup-failed")
        elif row["by_guid_ok"] != "1":
            missing.append(f"{role}:missing-guid-lookup")
    a, b = result["host"], result["guest"]
    if a and b and a["build"] and b["build"] and a["build"] != b["build"]:
        conflicts.append("build-mismatch")
    if not (missing or conflicts or invalid):
        result["body_guid_relation"] = "equal" if a["body_guid"] == b["body_guid"] else "different"
    result["evidence"] = "invalid-input" if invalid else "contradiction" if conflicts else "insufficient"
    result["reasons"] = invalid + conflicts + missing + ["no-shared-provenance-key"]
    return (2 if invalid or conflicts else 1), result


def lua_observation(lines, number, name):
    """Report the producer's local observation without joining it to either native row."""
    for index, line in enumerate(lines, 1):
        if index != number:
            continue
        _, marker, payload = line.partition("[KCD2-MP] MP-NPC-DIST ")
        fields = tokens(payload) if marker else {}
        required = {"role": "guest", "npc": name, "state": "readable",
                    "puppet_eid_match": "1", "standin": "exact-owned"}
        # readIdentity emits a nonzero shared Soul plus the four nonzero-as-a-group
        # body words. Matching their format only validates the local log record.
        identity = LUA_EXPECTED.fullmatch(fields.get("expected", ""))
        eid = fields.get("sample_eid", "")
        exact = (identity is not None and identity[1].replace("-", "").strip("0")
                 and identity[2].strip("0") and re.fullmatch(r"[0-9a-fA-F]+", eid)
                 and eid.strip("0") and all(fields.get(key) == value for key, value in required.items())
                 and all(fields.get(key) not in (None, "-", "missing", "nil")
                         for key in ("token", "session", "gen", "rev", "expected", "sample_eid")))
        return {"line": number, "reported_standin": "exact-owned" if exact else "unconfirmed"}
    return {"line": number, "reported_standin": "line-not-found"}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host_native_log", type=Path)
    parser.add_argument("guest_native_log", type=Path)
    parser.add_argument("name")
    parser.add_argument("--host-line", type=int)
    parser.add_argument("--guest-line", type=int)
    parser.add_argument("--guest-lua", type=Path, help="guest kcd.log for a separate local observation")
    parser.add_argument("--lua-line", type=int, help="physical MP-NPC-DIST line in the guest log")
    args = parser.parse_args(argv)
    if (args.guest_lua is None) != (args.lua_line is None):
        parser.error("--guest-lua and --lua-line must be supplied together")
    if not NAME.fullmatch(args.name) or any(
        number is not None and number < 1 for number in (args.host_line, args.guest_line, args.lua_line)
    ):
        parser.error("use an exact ASCII NPC name and positive physical line numbers")
    try:
        if args.host_native_log.samefile(args.guest_native_log):
            parser.error("host and guest must be different native logs")
        with (args.host_native_log.open(encoding="utf-8-sig", errors="replace") as host,
              args.guest_native_log.open(encoding="utf-8-sig", errors="replace") as guest):
            code, result = audit(host, guest, args.name, args.host_line, args.guest_line)
        if args.guest_lua is not None:
            if any(args.guest_lua.samefile(path) for path in (args.host_native_log, args.guest_native_log)):
                parser.error("guest Lua evidence requires a separate game log")
            with args.guest_lua.open(encoding="utf-8-sig", errors="replace") as lua:
                result["guest_lua"] = lua_observation(lua, args.lua_line, args.name)
    except OSError:
        code, result = 2, {"evidence": "invalid-input", "reasons": ["unreadable-input-log"]}
    print(json.dumps(result, sort_keys=True))
    return code


if __name__ == "__main__":
    raise SystemExit(main())
