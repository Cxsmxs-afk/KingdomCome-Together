# SPDX-License-Identifier: GPL-3.0-only
import io
import json
from pathlib import Path
import tempfile
import unittest
from contextlib import redirect_stdout

from npc_provenance import main


def log(stage, body="4444333322221111", by_guid="1", *, build="kct-test", name="Bandit_A",
        wuid="0000000000003333", load_gen="2", rendered=None, armed=True):
    prefix = f"[10:00:00.001] t1 L1 KCDMP.dll attached, pid=42 build={build}\n"
    if armed:
        prefix += f"[10:00:00.002] t1 L2 MP-NPCPROV armed names={name},Bandit_B\n"
    if rendered is None:
        rendered = (f"{body[8:]}-{body[4:8]}-{body[:4]}" if body != "missing" else body)
    return prefix + (
        f"[10:00:00.003] t1 L3 MP-NPCPROV stage={stage} name={name} eid=0xE "
        f"wuid={wuid} body_guid={body} body_guid_str={rendered} by_guid_ok={by_guid} "
        "entity_guid=missing shared_soul=missing origin=missing world_epoch=missing "
        f"load_gen={load_gen} bind_gen=missing local_control_stamp=19 rebind={'missing' if stage == 'batch-row' else '0'}\n"
    )


class AuditTests(unittest.TestCase):
    def run_audit(self, host, guest, *args):
        with tempfile.TemporaryDirectory() as directory:
            paths = [Path(directory, role) for role in ("host", "guest")]
            for path, data in zip(paths, (host, guest)):
                path.write_text(data, encoding="utf-8-sig")
            output = io.StringIO()
            with redirect_stdout(output):
                code = main([*(str(p) for p in paths), "Bandit_A", *args])
            return code, json.loads(output.getvalue())

    def test_guest_lua_witness_stays_separate(self):
        row = ("[KCD2-MP] MP-NPC-DIST role=guest session=1 gen=2 rev=3 npc=Bandit_A "
               "expected=abc/123 state=readable sample_eid=E tracked_name=0 "
               "puppet_eid_match=1 parked_name_record=0 standin=exact-owned token=sample")
        with tempfile.TemporaryDirectory() as directory:
            lua = Path(directory, "kcd.log")
            for line, expected in ((row, "exact-owned"), (row.replace("guest", "host"), "unconfirmed"),
                                   (row.replace("token=sample", "token=-"), "unconfirmed"),
                                   (row.replace("Bandit_A", "Bandit_B"), "unconfirmed")):
                with self.subTest(line=line):
                    lua.write_text(line, encoding="utf-8")
                    code, result = self.run_audit(log("batch-row"), log("accepted-bind"),
                                                  "--guest-lua", str(lua), "--lua-line", "1")
                    self.assertEqual(code, 1)
                    self.assertEqual(result["guest_lua"]["reported_standin"], expected)
                    self.assertEqual(result["stand_in"], "insufficient")
                    self.assertEqual(result["shared_session"], "not-verified")

    def test_equal_bodies_are_observations_not_origin(self):
        code, result = self.run_audit(log("batch-row"), log("accepted-bind", load_gen="7"))
        self.assertEqual(code, 1)
        self.assertEqual(result["origin"], "insufficient")
        self.assertEqual(result["body_guid_relation"], "equal")
        self.assertEqual(result["host"]["load_gen"], "2")
        self.assertEqual(result["guest"]["load_gen"], "7")

    def test_unscoped_body_is_not_compared(self):
        for role, stage in (("guest", "accepted-bind"), ("host", "batch-row")):
            for generation in ("missing", "0", "bad"):
                with self.subTest(role=role, generation=generation):
                    rows = {"host": log("batch-row"), "guest": log("accepted-bind")}
                    rows[role] = log(stage, load_gen=generation)
                    code, result = self.run_audit(rows["host"], rows["guest"])
                    self.assertEqual(code, 1)
                    self.assertEqual(result["body_guid_relation"], "not-compared")
                    self.assertIn(role + ":unconfirmed-load-generation", result["reasons"])

    def test_different_guid_not_a_proven_stand_in(self):
        code, result = self.run_audit(log("batch-row"), log("accepted-bind", "4444333322221112"))
        self.assertEqual(code, 1)
        self.assertEqual(result["body_guid_relation"], "different")
        self.assertEqual(result["stand_in"], "insufficient")

    def test_name_and_local_scope_are_not_force_matched(self):
        good = log("accepted-bind")
        two = good + good.splitlines(keepends=True)[-1]
        code, result = self.run_audit(log("batch-row"), two)
        self.assertEqual(code, 1)
        self.assertIn("guest:multiple-observations", result["reasons"])
        self.assertEqual(result["body_guid_relation"], "not-compared")
        _, selected = self.run_audit(log("batch-row"), two, "--guest-line", "4")
        self.assertEqual(selected["guest"]["line"], 4)
        self.assertEqual(selected["origin"], "insufficient")

    def test_implicit_selection_cannot_hide_a_malformed_candidate(self):
        guest = log("accepted-bind")
        broken = guest.splitlines(keepends=True)[-1].replace("rebind=0", "rebind=0 eid=0x9")
        code, result = self.run_audit(log("batch-row"), guest + broken)
        self.assertEqual(code, 2)
        self.assertEqual(result["evidence"], "invalid-input")
        self.assertIn("guest:malformed-observation", result["reasons"])
        self.assertEqual(result["body_guid_relation"], "not-compared")

    def test_selected_physical_line_errors_are_precise(self):
        host = log("batch-row")
        guest = log("accepted-bind")
        cases = [
            (guest, "19", "selected-line-not-found"),
            (guest, "1", "selected-line-not-observation"),
            (log("batch-row"), "3", "selected-line-wrong-stage"),
            (log("accepted-bind", name="Bandit_B"), "3", "selected-line-wrong-name"),
            (guest.replace("rebind=0", "rebind=0 eid=0x9"), "3", "selected-line-malformed"),
            (guest.replace(" rebind=0", ""), "3", "selected-line-malformed"),
        ]
        for data, line, reason in cases:
            with self.subTest(reason=reason):
                code, result = self.run_audit(host, data, "--guest-line", line)
                self.assertEqual(code, 2)
                self.assertEqual(result["evidence"], "invalid-input")
                self.assertIn(f"guest:{reason}", result["reasons"])

    def test_build_mismatch_and_local_guid_lookup_failure(self):
        code, result = self.run_audit(log("batch-row"), log("accepted-bind", build="other"))
        self.assertEqual(code, 2)
        self.assertEqual(result["evidence"], "contradiction")
        self.assertEqual(result["body_guid_relation"], "not-compared")
        code, result = self.run_audit(log("batch-row"), log("accepted-bind", by_guid="0"))
        self.assertEqual(code, 2)
        self.assertIn("guest:guid-lookup-failed", result["reasons"])

    def test_missing_values_and_inconsistent_format(self):
        code, result = self.run_audit(log("batch-row"), log("accepted-bind", "missing", "missing"))
        self.assertEqual(code, 1)
        self.assertEqual(result["body_guid_relation"], "not-compared")
        code, result = self.run_audit(log("batch-row"), log("accepted-bind", rendered="00000000-0000-0000"))
        self.assertEqual(code, 2)
        self.assertIn("guest:guid-format-mismatch", result["reasons"])

    def test_arming_is_local_to_selected_process(self):
        host = log("batch-row") + log("batch-row", armed=False)
        _, result = self.run_audit(host, log("accepted-bind"), "--host-line", "5")
        self.assertIn("host:not-armed", result["reasons"])
        self.assertEqual(result["body_guid_relation"], "not-compared")


if __name__ == "__main__":
    unittest.main()
