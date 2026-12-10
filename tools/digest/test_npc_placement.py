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
            ("case-shadow", soul, entity + entity.replace("Test_A", "test_a").replace(guid, "12345678-90ab-cdee"), False),
            ("guid-shadow", soul, entity + entity.replace("Test_A", "Other").replace(guid, guid.upper()), False),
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
            layers = Path(temp, "Layers")
            layers.mkdir()
            layer, pak = layers / "test.lyr", Path(temp, "level.pak")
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

    def test_other_authored_layer(self):
        with tempfile.TemporaryDirectory() as temp:
            level = Path(temp)
            layers = level / "Layers"
            layers.mkdir()
            layer = layers / "a.lyr"
            guid = "12345678-90ab-cdef"
            row = f"<Soul><Name>Test_A</Name><EntityGuid>{guid}</EntityGuid></Soul>"
            layer.write_text(row)
            pak = level / "level.pak"
            with zipfile.ZipFile(pak, "w") as archive:
                archive.writestr("objects_mission0.xml", f'<Entity Name="Test_A" EntityGuid="{guid}"/>')
            nested = layers / "village"
            nested.mkdir()
            for other, success in [(row.replace("Test_A", "Other").replace(guid, "12345678-90ab-cdee"), True),
                                   (row.replace("Test_A", "test_a").replace(guid, "12345678-90ab-cdee"), False),
                                   (row.replace("Test_A", "Other").replace(guid, guid.upper()), False)]:
                (nested / "B.LYR").write_text(other)
                run = subprocess.run([sys.executable, Path(__file__).with_name("npc_placement.py"),
                                      layer, pak, "Test_A"], capture_output=True, text=True)
                self.assertEqual(run.returncode == 0, success)
                self.assertEqual(json.loads(run.stdout)["layer_scope"], "level-layers")

    def test_flat_competing_layer_has_no_proven_inventory(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            guid = "12345678-90ab-cdef"
            soul = f"<Soul><Name>Bandit_A</Name><EntityGuid>{guid}</EntityGuid></Soul>"
            (root / "a.lyr").write_text(soul)
            (root / "b.lyr").write_text(soul.replace("Bandit_A", "bandit_a"))
            with zipfile.ZipFile(root / "level.pak", "w") as archive:
                archive.writestr("objects_mission0.xml", f'<Entity Name="Bandit_A" EntityGuid="{guid}"/>')
            run = subprocess.run([sys.executable, Path(__file__).with_name("npc_placement.py"),
                                  root / "a.lyr", root / "level.pak", "Bandit_A"], capture_output=True)
            self.assertEqual(run.returncode, 1)
            self.assertEqual(json.loads(run.stdout)["reason"], "layer-inventory-unknown")

    def test_solo_host_reload(self):
        from test_npc_provenance import log
        guid = "22221111-3333-4444"
        with tempfile.TemporaryDirectory() as temp:
            layer, pak, native = [Path(temp, n) for n in ("a.lyr", "level.pak", "native.log")]
            layers = Path(temp, "Layers")
            layers.mkdir()
            layer = layers / layer.name
            layer.write_text(f"<Soul><Name>Bandit_A</Name><EntityGuid>{guid}</EntityGuid></Soul>")
            with zipfile.ZipFile(pak, "w") as archive:
                archive.writestr("objects_mission0.xml", f'<Entity Name="Bandit_A" EntityGuid="{guid}"/>')
            first = log("batch-row").replace("stamp=19", "stamp=8589934595")
            next_row = first.splitlines()[-1].replace("load_gen=2", "load_gen=3").replace("8589934595", "12884901891")
            for suffix, reason in [
                (next_row, None),
                (next_row.replace("batch-row", "accepted-bind"), "selected-line-wrong-stage"),
                (next_row.replace("load_gen=3", "load_gen=missing"), "invalid-load-stamp"),
                (first.splitlines()[-1], "no-new-generation"),
                (next_row.replace("by_guid_ok=1", "by_guid_ok=0"), "roundtrip-unconfirmed"),
                (next_row.replace("4444333322221111", "4444333322221112").replace("22221111-", "22221112-"), "placement-mismatch"),
                (first + next_row, "process-changed"),
            ]:
                with self.subTest(reason=reason):
                    native.write_text(first + suffix)
                    proc = subprocess.run([sys.executable, Path(__file__).with_name("npc_placement.py"),
                                           layer, pak, "Bandit_A", "--host-log", native, "--host-lines",
                                           "3", str(len(native.read_text().splitlines()))], capture_output=True, text=True)
                    result = json.loads(proc.stdout)
                    self.assertEqual(result.get("reason"), reason)
                    self.assertEqual(proc.returncode == 0, reason is None)
                    self.assertEqual(result["live_binding"], "unverified")
                    if reason is None:
                        self.assertEqual(result["host_observation"]["load_generations"], [2, 3])

            native.write_text((first + next_row).replace("batch-row", "host-probe"))
            args = [sys.executable, Path(__file__).with_name("npc_placement.py"), layer, pak, "Bandit_A",
                    "--host-log", native, "--host-lines", "3", "4"]
            self.assertEqual(subprocess.run(args, capture_output=True).returncode, 1)
            probe = subprocess.run(args + ["--host-probe"], capture_output=True)
            self.assertEqual(probe.returncode, 2)
            self.assertIn(b"--host-probe requires --batch-lines", probe.stderr)
            # Native batch rows must independently report the same local body in each load.
            batch1, batch2 = first.splitlines()[-1], next_row.strip()
            for changed, matches in [(batch2, True), (batch2.replace("eid=0xE", "eid=0xF"), False),
                                     (batch2.replace("stamp=12884901891", "stamp=12884901895"), False),
                                     (batch2.replace("by_guid_ok=1", "by_guid_ok=missing"), False)]:
                native.write_text(first.replace("batch-row", "host-probe") + batch1 + "\n"
                                  + next_row.rstrip().replace("batch-row", "host-probe") + "\n" + changed + "\n")
                paired = subprocess.run(args[:-1] + ["5", "--host-probe", "--batch-lines", "4", "6"], capture_output=True)
                self.assertEqual(paired.returncode, 0 if matches else 1, paired.stdout)
                if matches:
                    self.assertEqual(json.loads(paired.stdout)["host_observation"]["batch_lines"], [4, 6])
