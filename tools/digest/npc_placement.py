# SPDX-License-Identifier: GPL-3.0-only
"""Check one authored Soul against objects_mission0.xml in the supplied level.pak."""
import argparse
import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET
import zipfile
import zlib


class Invalid(ValueError):
    pass


class Rows:
    """Stream XML, retaining only the current Soul or Entity start attributes."""
    def __init__(self, name, guid=None):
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
        if self.guid is not None:
            if tag == "Entity":
                named = attrs.get("Name") == self.name
                ref = attrs.get("EntityGuid") == self.guid
                self.names += named
                self.refs += ref
                self.matches += named and ref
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
            if any(item.text == self.name for item in names):
                self.names += 1
                refs = row.findall("EntityGuid")
                if len(names) != 1 or len(names[0]) or len(refs) != 1 or len(refs[0]):
                    raise Invalid("ambiguous-soul-fields")
                self.selected = refs[0].text


def scan(stream, rows, limit):
    parser = ET.XMLParser(target=rows)
    while chunk := stream.read(65536):
        limit -= len(chunk)
        if limit < 0:
            raise Invalid("xml-size-limit")
        parser.feed(chunk)
    parser.close()


def verify(layer, pak, name):
    souls = Rows(name)
    with layer.open("rb") as stream:
        scan(stream, souls, 8 << 20)
    if souls.names != 1:
        raise Invalid("layer-name-count")
    guid = souls.selected or ""
    if not re.fullmatch(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}", guid) or int(guid.replace("-", ""), 16) == 0:
        raise Invalid("invalid-entity-guid")
    objects = Rows(name, guid)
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


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("layer", type=Path)
    parser.add_argument("pak", type=Path)
    parser.add_argument("name")
    args = parser.parse_args()
    result = {"scope": "static-placement-only", "live_binding": "unverified"}
    try:
        result["entity_guid"] = verify(args.layer, args.pak, args.name)
    except Invalid as error:
        result["reason"] = str(error)
    except (OSError, ET.ParseError, LookupError, zipfile.BadZipFile, RuntimeError, EOFError, zlib.error):
        result["reason"] = "invalid-input"
    print(json.dumps(result))
    return int("reason" in result)


if __name__ == "__main__":
    raise SystemExit(main())
