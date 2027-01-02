"""Split and verify the rscode review journal without writing to the audit DB.

Every command requires the verified SQLite index. Parts are determined solely
by the first two SHA characters, so adding a review never moves another SHA.
"""

import argparse
from contextlib import closing
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import shutil
import sqlite3
import sys
import tempfile


_spec = importlib.util.spec_from_file_location('rscode_audit_queue', Path(__file__).with_name('rscode-audit-queue.py'))
queue = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(queue)

SNAPSHOT = queue.SNAPSHOT
PREFIXES = tuple(f'{number:02x}' for number in range(256))
SHA = re.compile(r'^[0-9a-f]{40}$')
STATUSES = ('key_hunks_reviewed', 'fully_reviewed')
MANIFEST = 'manifest.json'
TASK_ROOT = Path(__file__).resolve().parent.parent


def fail(message):
    raise ValueError(message)


def part_name(prefix):
    return f'reviewed-{prefix}.jsonl'


def canonical(value):
    return json.dumps(value, ensure_ascii=False, separators=(',', ':'), sort_keys=True) + '\n'


def open_index(path):
    db = queue.connect_readonly(path)
    try:
        db.execute('BEGIN')
        queue.validate_snapshot(db)
        unknown = db.execute(
            "SELECT sha FROM commits WHERE diff_status IS NULL OR diff_status NOT IN "
            "('unreviewed', 'key_hunks_reviewed', 'fully_reviewed') LIMIT 1"
        ).fetchone()
        if unknown:
            raise ValueError(f'{unknown[0]}: unsupported database status')
        return db
    except BaseException:
        db.close()
        raise


def validate_record(item, db, baseline=False):
    if not isinstance(item, dict):
        fail('journal row is not an object')
    sha = item.get('sha')
    if not isinstance(sha, str) or not SHA.fullmatch(sha):
        fail('invalid SHA')
    status = item.get('diff_status')
    if status not in STATUSES:
        fail(f'{sha}: invalid status')
    note = item.get('note')
    if not isinstance(note, str) or not note.strip():
        fail(f'{sha}: missing note')
    row = db.execute('SELECT subject, diff_status, note FROM commits WHERE sha = ?', (sha,)).fetchone()
    if row is None:
        fail(f'{sha}: unknown commit')
    if item.get('title') != row[0]:
        fail(f'{sha}: title differs from database')
    if not baseline and (status, note) != row[1:]:
        fail(f'{sha}: title, status or note differs from database')
    if status == 'fully_reviewed':
        if item.get('snapshot') != SNAPSHOT:
            fail(f'{sha}: invalid review snapshot')
        parent = item.get('parent_sha')
        if not isinstance(parent, str) or not SHA.fullmatch(parent):
            fail(f'{sha}: invalid parent')
        if item.get('source_url') != f'https://github.com/rokartur/rscode/commit/{sha}':
            fail(f'{sha}: invalid source URL')
        files = item.get('files')
        if not isinstance(files, list) or not files:
            fail(f'{sha}: missing files')
        paths = set()
        for file in files:
            if not isinstance(file, dict) or not isinstance(file.get('path'), str) or not file['path']:
                fail(f'{sha}: invalid file path')
            if file['path'] in paths:
                fail(f'{sha}: duplicate file path')
            paths.add(file['path'])
            for key in ('additions', 'deletions'):
                if type(file.get(key)) is not int or file[key] < 0:
                    fail(f'{sha}: invalid {key}')
    return sha


def scratch_db(path):
    scratch = sqlite3.connect(path)
    scratch.execute('CREATE TABLE entries (sha TEXT PRIMARY KEY, content TEXT NOT NULL)')
    return scratch


def add_entry(scratch, sha, item):
    try:
        scratch.execute('INSERT INTO entries VALUES (?, ?)', (sha, canonical(item)))
    except sqlite3.IntegrityError as error:
        raise ValueError(f'{sha}: duplicate review') from error


def check_coverage(scratch, index):
    # Both databases are read in the same process, without attaching the source
    # database to a writable connection. Index iteration is bounded in memory.
    reviewed = 0
    for (sha,) in index.execute("SELECT sha FROM commits WHERE diff_status IN ('key_hunks_reviewed', 'fully_reviewed')"):
        reviewed += 1
        if scratch.execute('SELECT 1 FROM entries WHERE sha = ?', (sha,)).fetchone() is None:
            fail(f'{sha}: reviewed commit missing from journal')
    count = scratch.execute('SELECT COUNT(*) FROM entries').fetchone()[0]
    if count != reviewed:
        fail('journal and reviewed database counts differ')
    return count


def load_json_line(line, where):
    try:
        return json.loads(line)
    except (ValueError, UnicodeDecodeError) as error:
        raise ValueError(f'{where}: invalid JSON or UTF-8') from error


def split(journal, output, index):
    # mkdir is exclusive: never overwrite or merge with an existing directory.
    output.mkdir()
    try:
        with tempfile.TemporaryDirectory(prefix='rscode-journal-', dir=TASK_ROOT) as tmp:
            with closing(scratch_db(Path(tmp) / 'entries.sqlite3')) as scratch:
                with journal.open('r', encoding='utf-8-sig', newline='') as source:
                    for number, line in enumerate(source, 1):
                        if not line.strip():
                            fail(f'input line {number}: empty line')
                        item = load_json_line(line, f'input line {number}')
                        add_entry(scratch, validate_record(item, index), item)
                total = check_coverage(scratch, index)
                parts = []
                for prefix in PREFIXES:
                    name = part_name(prefix)
                    digest = hashlib.sha256()
                    size = count = 0
                    with (output / name).open('xb') as part:
                        for (content,) in scratch.execute(
                            'SELECT content FROM entries WHERE sha >= ? AND sha < ? ORDER BY sha',
                            (prefix, f'{int(prefix, 16) + 1:02x}' if prefix != 'ff' else 'g'),
                        ):
                            data = content.encode('utf-8')
                            part.write(data)
                            digest.update(data)
                            size += len(data)
                            count += 1
                    parts.append({'prefix': prefix, 'file': name, 'size_bytes': size,
                                  'count': count, 'sha256': digest.hexdigest()})
                manifest = {'format': 1, 'snapshot': SNAPSHOT, 'total': total, 'parts': parts}
                (output / MANIFEST).write_text(canonical(manifest), encoding='utf-8', newline='\n')
    except BaseException:
        shutil.rmtree(output)
        raise


def verify(directory, index, scratch, baseline=False):
    if baseline and index.execute("SELECT 1 FROM commits WHERE diff_status IS NOT 'unreviewed' LIMIT 1").fetchone():
        fail('baseline requires every database status to be unreviewed')
    manifest_path = directory / MANIFEST
    manifest = load_json_line(manifest_path.read_bytes(), MANIFEST)
    if not isinstance(manifest, dict) or set(manifest) != {'format', 'snapshot', 'total', 'parts'}:
        fail('invalid manifest fields')
    if type(manifest['format']) is not int or manifest['format'] != 1 or manifest['snapshot'] != SNAPSHOT:
        fail('invalid manifest format or snapshot')
    if type(manifest['total']) is not int or manifest['total'] < 0:
        fail('invalid manifest total')
    parts = manifest['parts']
    if not isinstance(parts, list) or len(parts) != len(PREFIXES):
        fail('manifest must describe all 256 parts')
    expected_names = {MANIFEST, *(part_name(prefix) for prefix in PREFIXES)}
    if {p.name for p in directory.iterdir()} != expected_names:
        fail('missing or unexpected journal files')
    for prefix, part in zip(PREFIXES, parts):
        if not isinstance(part, dict) or set(part) != {'prefix', 'file', 'size_bytes', 'count', 'sha256'}:
            fail(f'{prefix}: invalid part metadata')
        if part['prefix'] != prefix or part['file'] != part_name(prefix):
            fail(f'{prefix}: unexpected part name or order')
        if any(type(part[k]) is not int or part[k] < 0 for k in ('size_bytes', 'count')):
            fail(f'{prefix}: invalid part size or count')
        if not isinstance(part['sha256'], str) or not re.fullmatch(r'[0-9a-f]{64}', part['sha256']):
            fail(f'{prefix}: invalid checksum')
        digest = hashlib.sha256()
        size = count = 0
        previous = ''
        with (directory / part['file']).open('rb') as source:
            for raw in source:
                size += len(raw)
                digest.update(raw)
                if not raw.endswith(b'\n'):
                    fail(f'{prefix}: unterminated line')
                item = load_json_line(raw, part['file'])
                sha = validate_record(item, index, baseline=baseline)
                if not sha.startswith(prefix) or sha <= previous:
                    fail(f'{prefix}: invalid prefix, order or duplicate')
                previous = sha
                add_entry(scratch, sha, item)
                count += 1
        if (size, count, digest.hexdigest()) != (part['size_bytes'], part['count'], part['sha256']):
            fail(f'{prefix}: size, count or checksum mismatch')
    total = scratch.execute('SELECT COUNT(*) FROM entries').fetchone()[0] if baseline else check_coverage(scratch, index)
    if manifest['total'] != total:
        fail('manifest total does not match records')
    return total


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='command', required=True)
    create = commands.add_parser('split', help='Create a new directory of verified journal parts')
    create.add_argument('--journal', type=Path, required=True)
    create.add_argument('--output', type=Path, required=True)
    create.add_argument('--db', type=Path, required=True)
    for name in ('verify', 'combine'):
        command = commands.add_parser(name, help='Validate parts' + (' and emit JSONL' if name == 'combine' else ''))
        command.add_argument('--directory', type=Path, required=True)
        command.add_argument('--db', type=Path, required=True)
        command.add_argument('--baseline', action='store_true',
                             help='Validate a journal against an entirely unreviewed recovered index')
    commands.choices['combine'].add_argument('--output', type=Path,
                                             help='Create a new UTF-8 JSONL file after validation')
    args = parser.parse_args(argv)
    try:
        if args.command == 'combine' and args.output is not None:
            if args.output.resolve().is_relative_to(args.directory.resolve(strict=True)):
                raise ValueError('combined output must be outside the journal directory')
        with closing(open_index(args.db)) as index:
            if args.command == 'split':
                split(args.journal, args.output, index)
            else:
                with tempfile.TemporaryDirectory(prefix='rscode-journal-', dir=TASK_ROOT) as tmp:
                    with closing(scratch_db(Path(tmp) / 'entries.sqlite3')) as scratch:
                        total = verify(args.directory, index, scratch, baseline=args.baseline)
                        if args.command == 'combine':
                            if args.output is None:
                                for (content,) in scratch.execute('SELECT content FROM entries ORDER BY sha'):
                                    sys.stdout.write(content)
                            else:
                                # Validate everything before creating an exclusive output.
                                output = args.output.open('x', encoding='utf-8', newline='\n')
                                try:
                                    with output:
                                        for (content,) in scratch.execute('SELECT content FROM entries ORDER BY sha'):
                                            output.write(content)
                                except BaseException:
                                    output.close()
                                    args.output.unlink(missing_ok=True)
                                    raise
                        else:
                            suffix = ' against an unreviewed baseline' if args.baseline else ''
                            print(f'verified {total} records for {SNAPSHOT}{suffix}')
        return 0
    except (OSError, sqlite3.Error, ValueError, UnicodeError) as error:
        print(f'journal error: {error}', file=sys.stderr)
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
