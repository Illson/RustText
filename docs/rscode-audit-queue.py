"""Inspect an existing rscode audit database without changing review status.

The queue is a deterministic walk over every snapshot record not explicitly
marked fully_reviewed. A title, path or selected hunk is not a full diff review.
"""

import argparse
import hashlib
import json
from pathlib import Path
import sqlite3
import sys


SNAPSHOT = '81f1d378361e72dcac24887955e49ff033910338'
EXPECTED_COUNT = 175208
METADATA_SHA256 = '802841cc1285e4e00c19363378b3969a00728ce4a98f8348ad2e29f6bb654182'


def validate_snapshot(db, snapshot=SNAPSHOT, count=EXPECTED_COUNT, digest=METADATA_SHA256):
    found = db.execute("SELECT value FROM metadata WHERE key='snapshot'").fetchone()
    if found is None or found[0] != snapshot:
        raise ValueError('unexpected or missing snapshot')
    hasher = hashlib.sha256()
    actual_count = 0
    for row in db.execute('SELECT sha, date, subject FROM commits ORDER BY sha'):
        hasher.update((json.dumps(list(row), ensure_ascii=False,
                                  separators=(',', ':')) + '\n').encode('utf-8'))
        actual_count += 1
    if actual_count != count or hasher.hexdigest() != digest:
        raise ValueError('commit index does not match the verified snapshot')


def connect_readonly(path):
    resolved = Path(path).resolve(strict=True)
    return sqlite3.connect(resolved.as_uri() + '?mode=ro', uri=True)


def summary(db):
    print(json.dumps({
        'snapshot': dict(db.execute('SELECT key, value FROM metadata')).get('snapshot'),
        'commits': db.execute('SELECT count(*) FROM commits').fetchone()[0],
        'verified_metadata_sha256': METADATA_SHA256,
        'statuses': dict(db.execute('SELECT diff_status, count(*) FROM commits GROUP BY diff_status')),
        'file_lists_only': db.execute('SELECT count(*) FROM details').fetchone()[0],
        'file_lists_at_least_300': db.execute(
            'SELECT count(*) FROM details WHERE json_array_length(files) >= 300'
        ).fetchone()[0],
        'distinct_path_history': db.execute('SELECT count(DISTINCT sha) FROM path_history').fetchone()[0],
        'integrity': db.execute('PRAGMA quick_check').fetchone()[0],
    }, ensure_ascii=False, sort_keys=True))


def queue(db, limit, after_date, after_sha):
    if after_date and not db.execute(
        'SELECT 1 FROM commits WHERE date = ? AND sha = ?', (after_date, after_sha)
    ).fetchone():
        raise ValueError('cursor does not identify a commit in this database')
    # Use a strict two-column cursor: timestamps alone can have ties. Do not
    # filter on performance words or paths: those filters miss useful commits.
    sql = '''SELECT c.sha, c.date, c.subject, c.diff_status, c.performance_signal,
                    c.topics, (SELECT json_array_length(d.files) FROM details d WHERE d.sha=c.sha)
             FROM commits c
             WHERE c.diff_status <> 'fully_reviewed'
               AND (c.date > ? OR (c.date = ? AND c.sha > ?))
             ORDER BY c.date, c.sha LIMIT ?'''
    for sha, date, subject, status, perf, topics, details in db.execute(
        sql, (after_date, after_date, after_sha, limit)
    ):
        print(json.dumps({'sha': sha, 'date': date, 'subject': subject,
                          'diff_status': status, 'performance_signal': bool(perf),
                          'topics': topics, 'file_list_size': details,
                          'file_list_reached_300': None if details is None else details >= 300},
                         ensure_ascii=False))


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--db', required=True, help='Path to existing audit.sqlite3')
    commands = parser.add_subparsers(dest='command', required=True)
    commands.add_parser('summary')
    query = commands.add_parser('queue', help='Walk all not fully reviewed commits')
    query.add_argument('--limit', type=int, default=100)
    query.add_argument('--after-date', default='')
    query.add_argument('--after-sha', default='')
    args = parser.parse_args(argv)
    if args.command == 'queue':
        if args.limit < 1:
            parser.error('--limit must be positive')
        if bool(args.after_date) != bool(args.after_sha):
            parser.error('--after-date and --after-sha must be provided together')
    try:
        with connect_readonly(args.db) as db:
            db.execute('BEGIN')  # Validate and read the same SQLite snapshot.
            validate_snapshot(db)
            if args.command == 'summary':
                summary(db)
            else:
                queue(db, args.limit, args.after_date, args.after_sha)
    except (OSError, sqlite3.Error, ValueError) as error:
        print(f'audit error: {error}', file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
