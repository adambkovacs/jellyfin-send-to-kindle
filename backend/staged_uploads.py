# SPDX-License-Identifier: GPL-3.0-or-later
"""Private, user-owned upload review and durable import reconciliation."""
from contextlib import contextmanager
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3
import time
import uuid

MAX_BYTES = 100 * 1024**2
MAX_STAGED_BYTES = 512 * 1024**2
LIFETIME = 86400
TERMINAL = {'imported', 'already_in_library'}


class UploadError(ValueError):
    def __init__(self, status, code, *, matches=None):
        self.status, self.code = status, code
        self.matches = matches
        super().__init__(code)


def identifier(value):
    try:
        parsed = uuid.UUID(value)
        if parsed.version != 4 or str(parsed) != value:
            raise ValueError
    except (ValueError, TypeError, AttributeError):
        raise UploadError(400, 'invalid_request') from None
    return value


def manual_fields(manual):
    if (not isinstance(manual, dict) or not manual.keys() <= {'title', 'author', 'kind'}
            or any(not isinstance(v, str) or len(v) > 180 for v in manual.values())):
        raise UploadError(400, 'invalid_request')
    result = {k: v.strip() for k, v in manual.items() if v.strip()}
    if 'kind' in result and result['kind'] not in {'book', 'companion_journal', 'workbook', 'unknown'}:
        raise UploadError(400, 'invalid_request')
    return result


class StagedUploads:
    def __init__(self, root):
        self.root = Path(root)
        self.root.mkdir(mode=0o700, parents=True, exist_ok=True)
        (self.root / 'locks').mkdir(mode=0o700, exist_ok=True)
        with self.database() as db:
            db.execute('BEGIN IMMEDIATE')
            db.execute('''CREATE TABLE IF NOT EXISTS uploads (
                id TEXT PRIMARY KEY, owner TEXT NOT NULL, stage_key TEXT NOT NULL,
                digest TEXT NOT NULL, filename TEXT NOT NULL, publication TEXT NOT NULL,
                created REAL NOT NULL, status TEXT NOT NULL, result TEXT, stage_manual TEXT NOT NULL,
                commit_manual TEXT, active_key TEXT,
                UNIQUE(owner,stage_key))''')
            db.execute('''CREATE TABLE IF NOT EXISTS commits (
                owner TEXT NOT NULL, key TEXT NOT NULL, upload TEXT NOT NULL,
                manual TEXT NOT NULL, keep_both INTEGER NOT NULL DEFAULT 0,
                publication TEXT, PRIMARY KEY(owner,key))''')
            if "active_key" not in {column["name"] for column in db.execute("PRAGMA table_info(uploads)")}:
                db.execute("ALTER TABLE uploads ADD COLUMN active_key TEXT")
            columns = {column["name"] for column in db.execute("PRAGMA table_info(commits)")}
            if "keep_both" not in columns:
                db.execute("ALTER TABLE commits ADD COLUMN keep_both INTEGER NOT NULL DEFAULT 0")
            if "publication" not in columns:
                db.execute("ALTER TABLE commits ADD COLUMN publication TEXT")

    @contextmanager
    def database(self):
        db = sqlite3.connect(self.root / 'uploads.db', timeout=30)
        db.row_factory = sqlite3.Row
        try:
            with db:
                yield db
        finally:
            db.close()

    @contextmanager
    def lock(self, name):
        with (self.root / 'locks' / (name + '.lock')).open('a') as lock:
            fcntl.flock(lock.fileno(), fcntl.LOCK_EX)
            try:
                yield
            finally:
                fcntl.flock(lock.fileno(), fcntl.LOCK_UN)

    def row(self, owner, upload, now=None, *, allow_expired=False):
        identifier(upload)
        with self.database() as db:
            row = db.execute('SELECT * FROM uploads WHERE id=? AND owner=?', (upload, owner)).fetchone()
        if row is None:
            raise UploadError(404, 'unavailable')
        if not allow_expired and self.expired(row, now):
            raise UploadError(410, 'expired')
        return row

    @staticmethod
    def expired(row, now):
        return row['status'] not in TERMINAL and row['created'] + LIFETIME < (time.time() if now is None else now)

    @staticmethod
    def public(row):
        result = json.loads(row['result']) if row['result'] else {}
        # Placement, hashes and identity are internal. Authorized item resolution is a later gateway step.
        return {'uploadId': row['id'], 'status': row['status'],
                'publication': json.loads(row['publication']),
                'indexing': result.get('indexing', 'pending'),
                **({'copy': result['copy']} if result.get('copy') else {})}

    def get(self, owner, upload, now=None, *, lookup=None):
        if lookup is None:
            return self.public(self.row(owner, upload, now))
        identifier(upload)
        with self.lock(upload):
            return self.public(self._reconcile(self.row(owner, upload, allow_expired=True), lookup, now))

    def reviewed_publication(self, owner, upload):
        row = self.row(owner, upload)
        if row['status'] in TERMINAL or not row['active_key']:
            return None
        with self.database() as db:
            attempt = self._attempt(db, owner, row['active_key'])
        return json.loads(attempt['publication']) if attempt and attempt['publication'] else None

    def stage(self, owner, key, filename, stream, identify, overrides=None, now=None, *, lookup=None):
        from importer import safe_name, DIRECT_FORMATS, CONVERT_FORMATS
        identifier(key)
        if not re.fullmatch('[a-f0-9]{32}', owner):
            raise UploadError(400, 'invalid_request')
        try:
            name = safe_name(Path(filename).name)
        except (ValueError, TypeError):
            raise UploadError(400, 'invalid_request') from None
        if Path(name).suffix.lower() not in DIRECT_FORMATS | CONVERT_FORMATS:
            raise UploadError(400, 'unsupported_format')
        manual = manual_fields(overrides or {})
        upload = str(uuid.uuid4())
        directory = self.root / upload
        with self.lock('staging'):
            self.expire(now)
            used = sum(path.stat().st_size for directory in self.root.iterdir()
                       if directory.name != "locks" and not directory.is_symlink() and directory.is_dir()
                       for path in directory.iterdir() if path.is_file() and not path.is_symlink())
            directory.mkdir(mode=0o700)
            source = directory / name
            digest = hashlib.sha256()
            size = 0
            try:
                with source.open('xb') as output:
                    while chunk := stream.read(1024 * 1024):
                        size += len(chunk)
                        if size > MAX_BYTES:
                            raise UploadError(413, 'too_large')
                        if size + used > MAX_STAGED_BYTES:
                            raise UploadError(503, 'staging_full')
                        digest.update(chunk)
                        output.write(chunk)
                    output.flush()
                    os.fsync(output.fileno())
                if not size:
                    raise UploadError(400, 'empty_upload')
                with self.database() as db:
                    previous = db.execute('SELECT * FROM uploads WHERE owner=? AND stage_key=?', (owner, key)).fetchone()
                if previous:
                    if previous['digest'] != digest.hexdigest() or json.loads(previous['stage_manual']) != manual:
                        raise UploadError(409, 'key_conflict')
                    return self.get(owner, previous['id'], now, lookup=lookup)
                publication = identify(source, manual)
                with self.database() as db:
                    db.execute('''INSERT INTO uploads
                        (id,owner,stage_key,digest,filename,publication,created,status,stage_manual)
                        VALUES (?,?,?,?,?,?,?,?,?)''',
                               (upload, owner, key, digest.hexdigest(), name, json.dumps(publication),
                                time.time() if now is None else now, 'needs_review', json.dumps(manual)))
                # Keep the stage after successful persistence, even if review is required.
                source = None
                return self.get(owner, upload, now)
            finally:
                if source is not None:
                    source.unlink(missing_ok=True)
                    directory.rmdir()

    def commit(self, owner, upload, key, manual, identify, committer, *,
               permit_duplicate_check=False, keep_both=False, lookup=None):
        identifier(key)
        identifier(upload)
        manual = manual_fields(manual)
        if type(keep_both) is not bool:
            raise UploadError(400, 'invalid_request')
        encoded = json.dumps(manual, sort_keys=True)
        with self.lock(upload):
            row = self._reconcile(self.row(owner, upload, allow_expired=True), lookup)
            with self.database() as db:
                db.execute('BEGIN IMMEDIATE')
                previous = self._attempt(db, owner, key)
                if previous and (previous['upload'] != upload or previous['manual'] != encoded
                                 or previous['keep_both'] != keep_both):
                    raise UploadError(409, 'key_conflict')
                if row['status'] in TERMINAL:
                    completed = self._attempt(db, owner, row['active_key'])
                    completed_keep_both = bool(completed and completed['keep_both'])
                    if manual != json.loads(row['commit_manual']) or keep_both != completed_keep_both:
                        raise UploadError(409, 'key_conflict')
                db.execute('INSERT OR IGNORE INTO commits (owner,key,upload,manual,keep_both) VALUES (?,?,?,?,?)',
                           (owner, key, upload, encoded, keep_both))
            if row['status'] in TERMINAL:
                return self.public(row)
            source = self.root / upload / row['filename']
            if not source.is_file() or source.is_symlink():
                raise UploadError(503, 'unavailable')
            merged_manual = json.loads(row['stage_manual']) | manual
            if previous and previous['publication']:
                publication = json.loads(previous['publication'])
            else:
                publication = identify(source, merged_manual) if manual else json.loads(row['publication'])
            if publication.get('status') != 'identified' and not permit_duplicate_check:
                raise UploadError(422, 'review_required')
            with self.database() as db:
                db.execute('UPDATE commits SET publication=? WHERE owner=? AND key=?',
                           (json.dumps(publication), owner, key))
                db.execute('UPDATE uploads SET active_key=? WHERE id=?', (key, upload))
            try:
                result = committer(source, publication, owner + ':' + key)
            except UploadError as error:
                if error.status < 500 and error.code != "probable_duplicate":
                    with self.database() as db:
                        db.execute('UPDATE uploads SET active_key=NULL WHERE id=?', (upload,))
                raise
            return self.public(self._finish_commit(row, publication, encoded, result))

    @staticmethod
    def _attempt(db, owner, key):
        return db.execute('SELECT * FROM commits WHERE owner=? AND key=?', (owner, key)).fetchone()

    def _reconcile(self, row, lookup, now=None):
        # The writer can finish before the web process records its receipt.
        if row['active_key'] and lookup:
            with self.database() as db:
                attempt = self._attempt(db, row['owner'], row['active_key'])
            result = lookup(row['owner'] + ':' + row['active_key'])
            if result:
                return self._finish_commit(row, json.loads(attempt['publication']), attempt['manual'], result)
        if self.expired(row, now):
            raise UploadError(410, 'expired')
        return row

    def _finish_commit(self, row, publication, encoded, result):
        if result.get('status') not in TERMINAL:
            raise UploadError(503, 'unavailable')
        with self.database() as db:
            db.execute('UPDATE uploads SET publication=?,status=?,result=?,commit_manual=? WHERE id=?',
                       (json.dumps(publication), result['status'], json.dumps(result), encoded, row['id']))
        # Only remove the private temporary input after a durable successful receipt.
        (self.root / row['id'] / row['filename']).unlink(missing_ok=True)
        return self.row(row['owner'], row['id'])

    def expire(self, now=None):
        # The caller holds the staging lock. Bound deletion work and retain
        # database receipts for replay even after the temporary source expires.
        cutoff = (time.time() if now is None else now) - LIFETIME
        removed = 0
        with self.database() as db:
            for directory in self.root.iterdir():
                if directory.is_symlink() or not directory.is_dir():
                    continue
                try:
                    upload = identifier(directory.name)
                except UploadError:
                    continue
                row = db.execute("SELECT filename,created FROM uploads WHERE id=?", (upload,)).fetchone()
                if row and row["created"] >= cutoff:
                    continue
                with self.lock(upload):
                    if not directory.is_dir():
                        continue
                    if row:
                        (directory / row["filename"]).unlink(missing_ok=True)
                    elif row is None and directory.stat().st_mtime < cutoff:
                        files = list(directory.iterdir())
                        if len(files) > 1 or any(file.is_symlink() or not file.is_file() for file in files):
                            continue
                        for file in files:
                            file.unlink()
                    else:
                        continue
                    if not any(directory.iterdir()):
                        directory.rmdir()
                    removed += 1
                    if removed == 100:
                        break
