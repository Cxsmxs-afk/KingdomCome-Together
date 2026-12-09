# SPDX-License-Identifier: GPL-3.0-only
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import zipfile


class PlacementCliTests(unittest.TestCase):
    def test_cli(self):
        guid = "12345678-90ab-cdef"
        soul = f"<Soul><Name>Test_A</Name><Guid>other</Guid><EntityGuid>{guid}</EntityGuid></Soul>"
        entity = f'<Entity Name="Test_A" EntityClass="NPC" EntityId="42" EntityGuid="{guid}" EditorLayer="test"/>'
        cases = [
            ("unique", soul, entity, True),
            ("same-name-wrong-guid", soul, entity.replace(guid, "12345678-90ab-cdee"), False),
            ("same-guid-wrong-name", soul, entity.replace("Test_A", "Other"), False),
            ("duplicate-guid", soul, entity + entity.replace("Test_A", "Other"), False),
            ("duplicate-name", soul, entity + entity.replace(guid, "12345678-90ab-cdee"), False),
            ("duplicate-soul", soul * 2, entity, False),
            ("duplicate-field", soul.replace("</Soul>", f"<EntityGuid>{guid}</EntityGuid></Soul>"), entity, False),
            ("no-entity", soul, "", False),
            ("broken-tail", soul, entity + "<broken>", False),
        ]
        with tempfile.TemporaryDirectory() as temp:
            layer, pak = Path(temp, "test.lyr"), Path(temp, "level.pak")
            for label, souls, entities, success in cases:
                with self.subTest(label=label):
                    layer.write_text(f"<Layer>{souls}</Layer>", encoding="utf-8")
                    with zipfile.ZipFile(pak, "w", zipfile.ZIP_DEFLATED) as archive:
                        archive.writestr("objects_mission0.xml", f"<Objects>{entities}</Objects>")
                    proc = subprocess.run([sys.executable, Path(__file__).with_name("npc_placement.py"),
                                           layer, pak, "Test_A"], capture_output=True, text=True)
                    report = json.loads(proc.stdout)
                    self.assertEqual(proc.returncode == 0, success)
                    self.assertEqual(report["scope"], "static-placement-only")
                    self.assertEqual(report["live_binding"], "unverified")
                    self.assertEqual(report.get("entity_guid"), guid if success else None)
