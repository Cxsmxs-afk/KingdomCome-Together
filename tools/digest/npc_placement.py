# SPDX-License-Identifier: GPL-3.0-only
"""Check one authored Soul against objects_mission0.xml in the supplied level.pak."""
import argparse
import json
import os
from pathlib import Path
import re
import xml.etree.ElementTree as ET
import zipfile
import zlib

from npc_provenance import scan as scan_native


class Invalid(ValueError):
    pass


class Rows:
    """Stream XML, retaining only the current Soul or Entity start attributes."""
    def __init__(self, name, guid=None, *, mission=False):
        self.mission = mission
        self.name = name
        self.guid = guid
        self.tree = None
        self.names = self.refs = self.matches = self.depth = 0
        self.selected = None

    def doctype(self, *args):
        raise Invalid("unsupported-doctype")

    def start(self, tag, attrs):
        self.depth += 1
        if self.depth > 128:
            raise Invalid("xml-depth-limit")
        if self.mission:
            if tag == "Entity":
                named = attrs.get("Name", "").casefold() == self.name.casefold()
                ref = attrs.get("EntityGuid", "").lower() == self.guid.lower()
                self.names += named
                self.refs += ref
                self.matches += attrs.get("Name") == self.name and ref
            return
        if tag == "Soul":
            if self.tree is not None:
                raise Invalid("nested-soul")
            self.tree = ET.TreeBuilder()
        if self.tree is not None:
            self.tree.start(tag, attrs)

    def data(self, value):
        if self.tree is not None:
            self.tree.data(value)

    def end(self, tag):
        self.depth -= 1
        if self.tree is None:
            return
        row = self.tree.end(tag)
        if tag == "Soul":
            self.tree.close()
            self.tree = None
            names = row.findall("Name")
            refs = row.findall("EntityGuid")
            if self.guid:
                self.refs += sum((item.text or "").lower() == self.guid.lower() for item in refs)
            if any((item.text or "").casefold() == self.name.casefold() for item in names):
                self.names += 1
                if len(names) != 1 or len(names[0]) or len(refs) != 1 or len(refs[0]):
                    raise Invalid("ambiguous-soul-fields")
                if names[0].text == self.name:
                    self.selected = refs[0].text


def scan(stream, rows, limit):
    parser = ET.XMLParser(target=rows)
    while chunk := stream.read(65536):
        limit -= len(chunk)
        if limit < 0:
            raise Invalid("xml-size-limit")
        parser.feed(chunk)
    parser.close()


def layer_inventory(layer, pak):
    root = next((p for p in layer.resolve().parents if p.name.casefold() == "layers"), None)
    if root is None:
        raise Invalid("layer-inventory-unknown")
    if root.parent != pak.resolve().parent:
        raise Invalid("different-level-roots")

    def fail(error):
        raise error

    files = []
    for directory, dirs, names in os.walk(root, onerror=fail):
        if any((Path(directory) / d).is_symlink() for d in dirs):
            raise Invalid("linked-layer-directory")
        files.extend(Path(directory) / n for n in names if n.lower().endswith(".lyr"))
    if layer.resolve() not in files:
        raise Invalid("layer-outside-inventory")
    return "level-layers", files


def verify(layer, pak, name, inventory):
    souls = Rows(name)
    with layer.open("rb") as stream:
        scan(stream, souls, 8 << 20)
    if souls.names != 1:
        raise Invalid("layer-name-count")
    guid = souls.selected or ""
    if not re.fullmatch(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}", guid) or int(guid.replace("-", ""), 16) == 0:
        raise Invalid("invalid-entity-guid")
    authored = Rows(name, guid)
    for item in inventory:
        with item.open("rb") as stream:
            scan(stream, authored, 8 << 20)
    if (authored.names, authored.refs) != (1, 1):
        raise Invalid("layer-placement-not-unique")
    objects = Rows(name, guid, mission=True)
    with zipfile.ZipFile(pak) as archive:
        members = [i for i in archive.infolist() if i.filename.lower() == "objects_mission0.xml"]
        if len(members) != 1:
            raise Invalid("mission-member-count")
        if members[0].file_size > 128 << 20:
            raise Invalid("xml-size-limit")
        with archive.open(members[0]) as stream:
            scan(stream, objects, 128 << 20)
    if (objects.names, objects.refs, objects.matches) != (1, 1, 1):
        raise Invalid("placement-not-unique-or-missing")
    return guid


def compare_host(log, lines, name, guid, stage, batch_lines=None):
    if not 0 < lines[0] < lines[1]:
        raise Invalid("invalid-line-order")
    generations = []
    launch = None
    with log.open(encoding="utf-8-sig", errors="replace") as stream:
        for index, number in enumerate(lines):
            stream.seek(0)
            row, error = scan_native(stream, stage, name, number, include_launch=True)
            if error:
                raise Invalid(error)
            if not row["armed"] or not row["build"]:
                raise Invalid("missing-armed-process")
            if launch is not None and launch != row["launch_line"]:
                raise Invalid("process-changed")
            launch = row["launch_line"]
            if row["by_guid_ok"] != "1":
                raise Invalid("roundtrip-unconfirmed")
            stamp = row["local_control_stamp"]
            if not re.fullmatch(r"[0-9]{1,20}", stamp):
                raise Invalid("invalid-load-stamp")
            value = int(stamp)
            generation = value >> 32
            if not 0 < generation < 2**32 or value & 3 not in (2, 3) or str(generation) != row["load_gen"]:
                raise Invalid("invalid-load-stamp")
            raw = row["body_guid"]
            if not re.fullmatch(r"[0-9a-fA-F]{16}", raw):
                raise Invalid("invalid-body-guid")
            rendered = f"{raw[8:]}-{raw[4:8]}-{raw[:4]}".lower()
            if rendered != row["body_guid_str"].lower() or rendered != guid.lower():
                raise Invalid("placement-mismatch")
            if batch_lines:
                stream.seek(0)
                batch, error = scan_native(stream, "batch-row", name, batch_lines[index], include_launch=True)
                if error:
                    raise Invalid(error)
                keys = ("launch_line", "build", "eid", "body_guid", "body_guid_str",
                        "local_control_stamp", "load_gen", "by_guid_ok")
                if (not batch["armed"] or not re.fullmatch(r"0x[1-9A-Fa-f][0-9A-Fa-f]{0,7}", row["eid"])
                        or any(row[key] != batch[key] for key in keys)):
                    raise Invalid("batch-probe-scope-mismatch")
            generations.append(generation)
    if generations[1] <= generations[0]:
        raise Invalid("no-new-generation")
    result = {"relation": "equal", "lines": lines, "load_generations": generations}
    if batch_lines:
        result["batch_lines"] = batch_lines
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("layer", type=Path)
    parser.add_argument("pak", type=Path)
    parser.add_argument("name")
    parser.add_argument("--host-log", type=Path, help="completed native host log for a solo reload comparison")
    parser.add_argument("--host-lines", type=int, nargs=2, metavar=("BEFORE", "AFTER"))
    parser.add_argument("--host-probe", action="store_true", help="select explicit solo probe rows instead of batch rows")
    parser.add_argument("--batch-lines", type=int, nargs=2, metavar=("BEFORE", "AFTER"),
                        help="corroborate each explicit host probe with an independently packed row in the same local scope")
    args = parser.parse_args()
    if args.host_probe and not args.batch_lines:
        parser.error("--host-probe requires --batch-lines")
    if args.batch_lines and (not args.host_probe or not 0 < args.batch_lines[0] < args.batch_lines[1]):
        parser.error("--batch-lines requires --host-probe and increasing positive line numbers")
    if args.host_probe and args.host_log is None:
        parser.error("--host-probe requires --host-log")
    if (args.host_log is None) != (args.host_lines is None):
        parser.error("--host-log and --host-lines must be supplied together")
    result = {"scope": "static-placement-only", "live_binding": "unverified"}
    try:
        result["layer_scope"], inventory = layer_inventory(args.layer, args.pak)
        result["layers_checked"] = len(inventory)
        result["entity_guid"] = verify(args.layer, args.pak, args.name, inventory)
        if args.host_log is not None:
            result["scope"] = "solo-host-body-observation"
            result["host_observation"] = compare_host(args.host_log, args.host_lines, args.name, result["entity_guid"],
                                                      "host-probe" if args.host_probe else "batch-row", args.batch_lines)
    except Invalid as error:
        result["reason"] = str(error)
    except (OSError, ET.ParseError, LookupError, zipfile.BadZipFile, RuntimeError, EOFError, zlib.error):
        result["reason"] = "invalid-input"
    print(json.dumps(result))
    return int("reason" in result)


if __name__ == "__main__":
    raise SystemExit(main())
