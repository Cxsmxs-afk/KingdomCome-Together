# Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
# GPLv3 section 7 additional terms: NOTICE.
import datetime
import json
import os
from pathlib import Path
import tempfile
import unittest

import scoreboard


class ScoreboardBundleTests(unittest.TestCase):
    def setUp(self):
        run = tempfile.TemporaryDirectory()
        self.addCleanup(run.cleanup)
        self.run = Path(run.name)
        (self.run / 'bundles').mkdir()

    def bundle(self, name, sec):
        p = self.run / 'bundles' / name
        p.mkdir()
        os.utime(p, (sec, sec))
        return str(p)

    def test_partial_collection_cannot_pair_with_other_tag(self):
        matched_a = self.bundle('walk-A', 100)
        matched_b = self.bundle('walk-B', 101)
        self.bundle('combat-A', 105)
        result = scoreboard.find_run(self.run)
        stamp = datetime.datetime.now().astimezone().isoformat(timespec='seconds')
        self.assertEqual((matched_a, matched_b), (result['host'], result['joiner']),
                         f'{stamp} scoreboard fixture: a one-sided combat capture cannot replace walk-A')

    def test_no_complete_pair_reports_missing_matching_capture(self):
        self.bundle('walk-A', 100)
        self.bundle('combat-B', 101)
        with self.assertRaisesRegex(SystemExit, 'no matching host/joiner bundles'):
            scoreboard.find_run(self.run)

    def test_newest_complete_normal_capture_and_role_swap(self):
        self.bundle('old-A', 100)
        self.bundle('old-B', 101)
        a = self.bundle('new-A', 102)
        b = self.bundle('new-B', 103)
        self.bundle('fail-latest-A', 104)
        self.bundle('fail-latest-B', 105)
        self.bundle('other-B.packed', 106)
        result = scoreboard.find_run(self.run, host='B')
        self.assertEqual((b, a), (result['host'], result['joiner']))

    def test_complete_failure_capture_is_fallback_to_incomplete_normal(self):
        self.bundle('normal-A', 104)
        a = self.bundle('fail-fight-A', 102)
        b = self.bundle('fail-fight-B', 103)
        result = scoreboard.find_run(self.run)
        self.assertEqual((a, b), (result['host'], result['joiner']))

    def test_score_uses_only_selected_capture_for_measurements(self):
        host = Path(self.bundle('walk-A', 100))
        guest = Path(self.bundle('walk-B', 101))
        wrong = Path(self.bundle('combat-A', 105))
        for bundle, kind, x in [(host, 'npc', 0), (guest, 'copy', 0), (wrong, 'npc', 20)]:
            actors = [{'k': kind, 'n': 'npc', 'p': [x, 0]}]
            if bundle == guest:
                actors.append({'k': 'player', 'p': [0, 0]})
            (bundle / 'kcdmp-anim-session.jsonl').write_text(
                json.dumps({'t': 1000, 'a': actors}) + '\n', encoding='utf-8')
        for bundle, sec in [(host, 100), (guest, 101), (wrong, 105)]:
            os.utime(bundle, (sec, sec))
        result = scoreboard.score(str(self.run), whole=True)
        self.assertEqual(100.0, result['score']['place'])
        self.assertEqual('walk', result['capture_tag'])
        self.assertIn('Bundle tag: walk.', scoreboard.table(result))
