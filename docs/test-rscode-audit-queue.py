"""Tests for the deterministic offline rscode audit queue."""

import contextlib
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import sqlite3
import unittest

spec = importlib.util.spec_from_file_location('rscode_audit_queue', Path(__file__).with_name('rscode-audit-queue.py'))
queue_tool = importlib.util.module_from_spec(spec)
spec.loader.exec_module(queue_tool)


class AuditQueueTests(unittest.TestCase):
    def setUp(self):
        self.db = sqlite3.connect(':memory:')
        self.addCleanup(self.db.close)
        self.db.executescript('''
            CREATE TABLE metadata (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE commits (sha TEXT PRIMARY KEY, date TEXT NOT NULL, subject TEXT NOT NULL,
                diff_status TEXT NOT NULL, performance_signal INTEGER NOT NULL, topics TEXT NOT NULL);
            CREATE TABLE details (sha TEXT PRIMARY KEY, files TEXT NOT NULL);
        ''')
        self.rows = [
            ('a', '2020-01-01T00:00:00Z', 'first', 'unreviewed', 0, ''),
            ('b', '2020-01-01T00:00:00Z', 'partial', 'key_hunks_reviewed', 1, 'editor'),
            ('c', '2020-01-01T00:00:00Z', 'full', 'fully_reviewed', 0, ''),
            ('d', '2020-01-02T00:00:00Z', 'next', 'unreviewed', 0, ''),
        ]
        self.db.executemany('INSERT INTO commits VALUES (?, ?, ?, ?, ?, ?)', self.rows)
        self.db.execute('INSERT INTO metadata VALUES (?, ?)', ('snapshot', 'fixture'))
        self.db.execute('INSERT INTO details VALUES (?, ?)', ('b', json.dumps(list(range(300)))))

    def read_page(self, after_date='', after_sha=''):
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            queue_tool.queue(self.db, 1, after_date, after_sha)
        return [json.loads(line) for line in output.getvalue().splitlines()]

    def test_tied_dates_neither_skip_nor_repeat_and_partial_is_queued(self):
        first = self.read_page()[0]
        second = self.read_page(first['date'], first['sha'])[0]
        last = self.read_page(second['date'], second['sha'])[0]
        self.assertEqual([first['sha'], second['sha'], last['sha']], ['a', 'b', 'd'])
        self.assertEqual(second['diff_status'], 'key_hunks_reviewed')
        self.assertEqual(self.read_page(last['date'], last['sha']), [])
        self.assertEqual(self.read_page(self.rows[2][1], 'c')[0]['sha'], 'd')

    def test_nonexistent_cursor_fails_instead_of_indicating_completion(self):
        with self.assertRaises(ValueError):
            self.read_page('2030-01-01T00:00:00Z', 'unknown')

    def test_missing_and_possibly_truncated_file_lists_are_distinct(self):
        first = self.read_page()[0]
        second = self.read_page(first['date'], first['sha'])[0]
        self.assertIsNone(first['file_list_reached_300'])
        self.assertEqual(second['file_list_size'], 300)
        self.assertTrue(second['file_list_reached_300'])

    def test_missing_or_changed_snapshot_is_rejected(self):
        data = ''.join(json.dumps(list(row[:3]), ensure_ascii=False, separators=(',', ':')) + '\n'
                       for row in self.rows).encode('utf-8')
        digest = hashlib.sha256(data).hexdigest()
        queue_tool.validate_snapshot(self.db, 'fixture', 4, digest)
        with self.assertRaises(ValueError):
            queue_tool.validate_snapshot(self.db, 'fixture', 3, digest)
        self.db.execute("UPDATE commits SET subject = 'altered' WHERE sha = 'a'")
        with self.assertRaises(ValueError):
            queue_tool.validate_snapshot(self.db, 'fixture', 4, digest)


if __name__ == '__main__':
    unittest.main()
