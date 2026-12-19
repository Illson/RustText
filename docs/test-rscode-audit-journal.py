import contextlib
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import sqlite3
import tempfile
import unittest
from unittest import mock


spec = importlib.util.spec_from_file_location('rscode_audit_journal', Path(__file__).with_name('rscode-audit-journal.py'))
journal = importlib.util.module_from_spec(spec)
spec.loader.exec_module(journal)


class JournalTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='rscode-journal-test-', dir=journal.TASK_ROOT)
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.db = self.root / 'index.sqlite3'
        self.source = self.root / 'reviews.jsonl'
        self.parts = self.root / 'parts'
        self.first = '00' + '1' * 38
        self.second = 'ff' + '2' * 38
        self.third = '00' + '3' * 38
        self.rows = [
            {'sha': self.first, 'title': 'First', 'diff_status': 'key_hunks_reviewed', 'note': 'Checked hunks.'},
            {'sha': self.second, 'title': 'Second', 'diff_status': 'fully_reviewed', 'note': 'Checked diff.',
             'parent_sha': '3' * 40, 'snapshot': journal.SNAPSHOT,
             'source_url': f'https://github.com/rokartur/rscode/commit/{self.second}',
             'files': [{'path': 'file.txt', 'additions': 2, 'deletions': 1}]},
        ]
        with contextlib.closing(sqlite3.connect(self.db)) as db, db:
            db.execute('CREATE TABLE commits (sha TEXT PRIMARY KEY, subject TEXT, diff_status TEXT, note TEXT)')
            db.executemany('INSERT INTO commits VALUES (?, ?, ?, ?)',
                           [(row['sha'], row['title'], row['diff_status'], row['note']) for row in self.rows])
            db.execute('INSERT INTO commits VALUES (?, ?, ?, ?)', (self.third, 'Third', 'unreviewed', ''))
        self.write_rows()
        # Unit tests use a tiny synthetic index. Production invokes the real
        # pinned count/digest validator, tested separately below.
        patcher = mock.patch.object(journal.queue, 'validate_snapshot')
        patcher.start()
        self.addCleanup(patcher.stop)

    def write_rows(self):
        self.source.write_text(''.join(journal.canonical(row) for row in self.rows), encoding='utf-8', newline='\n')

    def run_main(self, *args):
        stdout, stderr = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            result = journal.main(list(args))
        return result, stdout.getvalue(), stderr.getvalue()

    def create_parts(self):
        result, _, error = self.run_main('split', '--db', str(self.db), '--journal', str(self.source), '--output', str(self.parts))
        self.assertEqual(result, 0, error)

    def rehash(self, prefix):
        path = self.parts / journal.MANIFEST
        manifest = json.loads(path.read_text(encoding='utf-8'))
        entry = manifest['parts'][int(prefix, 16)]
        data = (self.parts / entry['file']).read_bytes()
        entry['size_bytes'] = len(data)
        entry['count'] = len(data.splitlines())
        entry['sha256'] = hashlib.sha256(data).hexdigest()
        manifest['total'] = sum(part['count'] for part in manifest['parts'])
        path.write_text(journal.canonical(manifest), encoding='utf-8', newline='\n')

    def verify_fails(self):
        result, stdout, stderr = self.run_main('verify', '--db', str(self.db), '--directory', str(self.parts))
        self.assertEqual(result, 1)
        self.assertEqual(stdout, '')
        self.assertIn('journal error:', stderr)

    def test_round_trip_and_database_unchanged(self):
        before = hashlib.sha256(self.db.read_bytes()).digest()
        self.create_parts()
        self.assertEqual(len(list(self.parts.glob('reviewed-*.jsonl'))), 256)
        result, stdout, error = self.run_main('combine', '--db', str(self.db), '--directory', str(self.parts))
        self.assertEqual(result, 0, error)
        self.assertEqual([json.loads(line) for line in stdout.splitlines()], self.rows)
        self.assertEqual(hashlib.sha256(self.db.read_bytes()).digest(), before)

    def test_existing_output_directory_is_not_touched(self):
        self.parts.mkdir()
        marker = self.parts / 'keep.txt'
        marker.write_text('keep', encoding='utf-8')
        result, _, _ = self.run_main('split', '--db', str(self.db), '--journal', str(self.source), '--output', str(self.parts))
        self.assertEqual(result, 1)
        self.assertEqual(marker.read_text(encoding='utf-8'), 'keep')

    def test_missing_part_and_corruption_fail(self):
        self.create_parts()
        (self.parts / 'reviewed-01.jsonl').unlink()
        self.verify_fails()
        (self.parts / 'reviewed-01.jsonl').write_bytes(b'')
        with (self.parts / 'reviewed-00.jsonl').open('ab') as part:
            part.write(b'corrupted\n')
        self.verify_fails()
        result, stdout, _ = self.run_main('combine', '--db', str(self.db), '--directory', str(self.parts))
        self.assertEqual(result, 1)
        self.assertEqual(stdout, '')

    def test_duplicate_rejected_even_when_manifest_is_rehashed(self):
        self.create_parts()
        part = self.parts / 'reviewed-00.jsonl'
        part.write_bytes(part.read_bytes() * 2)
        self.rehash('00')
        self.verify_fails()

    def test_missing_record_rejected_even_when_manifest_is_rehashed(self):
        self.create_parts()
        (self.parts / 'reviewed-00.jsonl').write_bytes(b'')
        self.rehash('00')
        self.verify_fails()

    def test_unknown_sha_and_wrong_prefix_rejected(self):
        self.create_parts()
        unknown = dict(self.rows[0], sha='00' + '9' * 38)
        (self.parts / 'reviewed-00.jsonl').write_text(journal.canonical(unknown), encoding='utf-8', newline='\n')
        self.rehash('00')
        self.verify_fails()
        (self.parts / 'reviewed-00.jsonl').write_text(journal.canonical(self.rows[1]), encoding='utf-8', newline='\n')
        self.rehash('00')
        self.verify_fails()

    def test_downgrade_and_changed_note_rejected(self):
        self.create_parts()
        row = dict(self.rows[1], diff_status='key_hunks_reviewed')
        (self.parts / 'reviewed-ff.jsonl').write_text(journal.canonical(row), encoding='utf-8', newline='\n')
        self.rehash('ff')
        self.verify_fails()
        row = dict(self.rows[1], note='Changed after review.')
        (self.parts / 'reviewed-ff.jsonl').write_text(journal.canonical(row), encoding='utf-8', newline='\n')
        self.rehash('ff')
        self.verify_fails()

    def test_full_review_fields_are_required(self):
        self.rows[1]['files'][0]['additions'] = -1
        self.write_rows()
        result, _, _ = self.run_main('split', '--db', str(self.db), '--journal', str(self.source), '--output', str(self.parts))
        self.assertEqual(result, 1)
        self.assertFalse(self.parts.exists())

    def test_new_sha_does_not_move_existing_sha(self):
        self.create_parts()
        before = (self.parts / 'reviewed-ff.jsonl').read_bytes()
        row = {'sha': self.third, 'title': 'Third', 'diff_status': 'key_hunks_reviewed', 'note': 'Checked third.'}
        with contextlib.closing(sqlite3.connect(self.db)) as db, db:
            db.execute('UPDATE commits SET diff_status=?, note=? WHERE sha=?', (row['diff_status'], row['note'], self.third))
        self.rows.append(row)
        self.write_rows()
        new = self.root / 'new-parts'
        result, _, error = self.run_main('split', '--db', str(self.db), '--journal', str(self.source), '--output', str(new))
        self.assertEqual(result, 0, error)
        self.assertEqual((new / 'reviewed-ff.jsonl').read_bytes(), before)
        self.assertEqual([json.loads(line)['sha'] for line in (new / 'reviewed-00.jsonl').read_text(encoding='utf-8').splitlines()], [self.first, self.third])

    def test_snapshot_verification_failure_never_creates_output(self):
        with mock.patch.object(journal.queue, 'validate_snapshot', side_effect=ValueError('bad index')):
            result, _, _ = self.run_main('split', '--db', str(self.db), '--journal', str(self.source), '--output', str(self.parts))
        self.assertEqual(result, 1)
        self.assertFalse(self.parts.exists())

    def test_baseline_verify_and_combine_are_read_only(self):
        self.create_parts()
        with contextlib.closing(sqlite3.connect(self.db)) as db, db:
            db.execute("UPDATE commits SET diff_status='unreviewed', note=''")
        before = hashlib.sha256(self.db.read_bytes()).digest()
        result, stdout, error = self.run_main('verify', '--db', str(self.db), '--directory', str(self.parts))
        self.assertEqual(result, 1)
        self.assertEqual(stdout, '')
        for command in ('verify', 'combine'):
            result, stdout, error = self.run_main(command, '--baseline', '--db', str(self.db), '--directory', str(self.parts))
            self.assertEqual(result, 0, error)
            if command == 'combine':
                self.assertEqual([json.loads(line) for line in stdout.splitlines()], self.rows)
            else:
                self.assertIn('verified 2 records', stdout)
        with contextlib.closing(journal.open_index(self.db)) as db:
            with self.assertRaises(sqlite3.OperationalError):
                db.execute("UPDATE commits SET note='must fail'")
        self.assertEqual(hashlib.sha256(self.db.read_bytes()).digest(), before)

    def test_baseline_rejects_partially_reviewed_index(self):
        self.create_parts()
        with contextlib.closing(sqlite3.connect(self.db)) as db, db:
            db.execute("UPDATE commits SET diff_status='unreviewed', note='' WHERE sha=?", (self.first,))
        before = hashlib.sha256(self.db.read_bytes()).digest()
        for command in ('verify', 'combine'):
            result, stdout, error = self.run_main(command, '--baseline', '--db', str(self.db), '--directory', str(self.parts))
            self.assertEqual(result, 1)
            self.assertEqual(stdout, '')
            self.assertIn('every database status', error)
        self.assertEqual(hashlib.sha256(self.db.read_bytes()).digest(), before)

    def test_baseline_checks_title_and_checksums(self):
        self.create_parts()
        with contextlib.closing(sqlite3.connect(self.db)) as db, db:
            db.execute("UPDATE commits SET diff_status='unreviewed', note=''")
        part = self.parts / 'reviewed-00.jsonl'
        part.write_text(journal.canonical(dict(self.rows[0], title='Wrong')), encoding='utf-8', newline='\n')
        self.rehash('00')
        result, stdout, error = self.run_main('combine', '--baseline', '--db', str(self.db), '--directory', str(self.parts))
        self.assertEqual(result, 1)
        self.assertEqual(stdout, '')
        self.assertIn('title differs', error)
        part.write_text(journal.canonical(self.rows[0]), encoding='utf-8', newline='\n')
        self.rehash('00')
        with part.open('ab') as stream:
            stream.write(b' ')
        result, stdout, _ = self.run_main('combine', '--baseline', '--db', str(self.db), '--directory', str(self.parts))
        self.assertEqual(result, 1)
        self.assertEqual(stdout, '')

    def test_split_stays_strict_against_baseline(self):
        with contextlib.closing(sqlite3.connect(self.db)) as db, db:
            db.execute("UPDATE commits SET diff_status='unreviewed', note=''")
        result, _, _ = self.run_main('split', '--db', str(self.db), '--journal', str(self.source), '--output', str(self.parts))
        self.assertEqual(result, 1)
        self.assertFalse(self.parts.exists())

    def test_baseline_rejects_rehashed_unknown_and_duplicate(self):
        self.create_parts()
        with contextlib.closing(sqlite3.connect(self.db)) as db, db:
            db.execute("UPDATE commits SET diff_status='unreviewed', note=''")
        part = self.parts / 'reviewed-00.jsonl'
        for data in (journal.canonical(dict(self.rows[0], sha='00' + '9' * 38)),
                     journal.canonical(self.rows[0]) * 2):
            part.write_text(data, encoding='utf-8', newline='\n')
            self.rehash('00')
            result, stdout, _ = self.run_main('combine', '--baseline', '--db', str(self.db), '--directory', str(self.parts))
            self.assertEqual(result, 1)
            self.assertEqual(stdout, '')

    def test_baseline_always_validates_pinned_snapshot(self):
        self.create_parts()
        with contextlib.closing(sqlite3.connect(self.db)) as db, db:
            db.execute("UPDATE commits SET diff_status='unreviewed', note=''")
        with mock.patch.object(journal.queue, 'validate_snapshot', side_effect=ValueError('bad pinned hash')) as validate:
            result, stdout, error = self.run_main('combine', '--baseline', '--db', str(self.db), '--directory', str(self.parts))
        validate.assert_called_once()
        self.assertEqual(result, 1)
        self.assertEqual(stdout, '')
        self.assertIn('bad pinned hash', error)


    def test_combine_output_is_utf8_and_never_overwrites(self):
        self.create_parts()
        output = self.root / 'out.jsonl'
        result, stdout, error = self.run_main('combine', '--db', str(self.db), '--directory', str(self.parts), '--output', str(output))
        self.assertEqual(result, 0, error)
        self.assertEqual(stdout, '')
        self.assertFalse(output.read_bytes().startswith(b'\xef\xbb\xbf'))
        self.assertEqual([json.loads(line) for line in output.read_text(encoding='utf-8').splitlines()], self.rows)
        before = output.read_bytes()
        result, _, _ = self.run_main('combine', '--db', str(self.db), '--directory', str(self.parts), '--output', str(output))
        self.assertEqual(result, 1)
        self.assertEqual(output.read_bytes(), before)

    def test_combine_does_not_create_output_when_validation_fails(self):
        self.create_parts()
        (self.parts / 'reviewed-01.jsonl').unlink()
        output = self.root / 'bad.jsonl'
        result, _, _ = self.run_main('combine', '--db', str(self.db), '--directory', str(self.parts), '--output', str(output))
        self.assertEqual(result, 1)
        self.assertFalse(output.exists())


    def test_combine_rejects_output_inside_journal_directory(self):
        self.create_parts()
        output = self.parts / 'unexpected.jsonl'
        result, _, error = self.run_main('combine', '--db', str(self.db), '--directory', str(self.parts), '--output', str(output))
        self.assertEqual(result, 1)
        self.assertIn('outside the journal directory', error)
        self.assertFalse(output.exists())
        result, _, error = self.run_main('verify', '--db', str(self.db), '--directory', str(self.parts))
        self.assertEqual(result, 0, error)


    def test_unknown_database_status_is_not_silently_excluded(self):
        with sqlite3.connect(self.db) as db:
            db.execute("UPDATE commits SET diff_status = 'unexpected' WHERE sha = ?", (self.third,))
        result, _, error = self.run_main('split', '--db', str(self.db), '--journal', str(self.source), '--output', str(self.parts))
        self.assertEqual(result, 1)
        self.assertIn('unsupported database status', error)
        self.assertFalse(self.parts.exists())


if __name__ == '__main__':
    unittest.main()
