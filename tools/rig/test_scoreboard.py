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

    def test_native_frame_requires_one_containing_scene_per_role(self):
        host = Path(self.bundle('frames-A', 100))
        guest = Path(self.bundle('frames-B', 101))
        run = {'host': host, 'joiner': guest}
        (host / 'kcdmp-native.log').write_text(
            '[00:01:30.000] FRAME window_s=60 frames=3600 fps=60 ours_us_mean=100 ours_us_p95=150 '
            'frame_ms_worst=71.5 slow_frames=2 ours_us_max=4000\n', encoding='utf-8')
        split = scoreboard.cost(run, [('walk', 0, 40), ('walk', 60, 100)])
        self.assertIsNone(split['host'])
        self.assertEqual([0, 0], split['scene_windows']['host'])
        self.assertEqual(1, split['transitions']['host']['windows'])
        full = scoreboard.cost(run, [('walk', 0, 100)])
        self.assertEqual([1], full['scene_windows']['host'])
        self.assertEqual(0, full['transitions']['host']['windows'])
        self.assertIsNone(full['joiner'])
        row = full['host']
        self.assertEqual((60, 71.5, 2, 4000), (row['fps'], row['frame_ms_worst'], row['slow_frames'], row['ours_us_max']))

    def test_frame_after_last_scene_is_reported_separately(self):
        host = Path(self.bundle('tail-A', 100))
        guest = Path(self.bundle('tail-B', 101))
        samples = [('01:00', 45, 0, 200), ('02:00', 80, 1, 500), ('03:00', 2310, 2, 900)]
        (host / 'kcdmp-native.log').write_text(''.join(
            f'[00:{end}.000] FRAME window_s=60 frames=3000 fps=50 ours_us_mean=90 '
            f'frame_ms_worst={worst} slow_frames={slow} ours_us_max={mod}\n'
            for end, worst, slow, mod in samples), encoding='utf-8')
        cost = scoreboard.cost({'host': host, 'joiner': guest}, [('walk', 0, 60), ('pause', 80, 100)])
        self.assertEqual([1, 0], cost['scene_windows']['host'])
        self.assertEqual(45, cost['host']['frame_ms_worst'])
        self.assertEqual(1, cost['transitions']['host']['windows'])
        self.assertEqual(80, cost['transitions']['host']['frame_ms_worst'])
        self.assertEqual({'windows': 1, 'frame_ms_worst': 2310, 'slow_frames': 2, 'ours_us_max': 900},
                         cost['after_last_scene']['host'])
        self.assertEqual(0, cost['after_last_scene']['joiner']['windows'])
        self.assertIsNone(cost['after_last_scene']['joiner']['frame_ms_worst'])

    def test_window_p95_is_an_unweighted_role_local_mean(self):
        host = Path(self.bundle('walk-A', 100))
        guest = Path(self.bundle('walk-B', 101))
        def frame(second, frames, value):
            field = '' if value is None else f' ours_us_p95={value}'
            return f'[00:01:{second:02d}.000] FRAME window_s=10 frames={frames} fps=50 ours_us_mean=90{field}\n'
        (host / 'kcdmp-native.log').write_text(frame(10, 100, 100) + frame(20, 200, 500)
                                               + frame(25, 100, 900) + frame(40, 100, 800))
        (guest / 'kcdmp-native.log').write_text(frame(10, 100, 50) + frame(20, 100, None))
        rows = scoreboard.cost({'host': host, 'joiner': guest}, [('walk', 60, 80)])
        self.assertEqual(0.3, rows['host']['mean_window_p95_ms'])
        self.assertEqual(0.5, rows['host']['worst_window_p95_ms'])
        self.assertIsNone(rows['joiner']['mean_window_p95_ms'])
        self.assertIsNone(rows['joiner']['worst_window_p95_ms'])
        self.assertEqual([2, 1, 1], [rows['host']['windows'], rows['transitions']['host']['windows'],
                                    rows['after_last_scene']['host']['windows']])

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
