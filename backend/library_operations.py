# SPDX-License-Identifier: GPL-3.0-or-later
"""Recoverable Books mutations under the canonical writer lock."""

import hashlib
import json
import re
import secrets
import stat
import time
from datetime import datetime, timezone
from pathlib import Path
from uuid import UUID, uuid4

from importer import CONVERSION_RECEIPT, CONVERT_FORMATS, DIRECT_FORMATS, sha256
from library_writer import rename_noreplace, require_same_mount, sync_directory

RECEIPT = "library_operation"
CONFIRMATION = "library_confirmation"
PUBLIC_FIELDS = (
    "receiptId", "bookId", "title", "author", "operation", "status", "indexing", "updatedAt",
)
SIDECARS = {"metadata.opf", "cover.jpg", "cover.jpeg", "cover.png", CONVERSION_RECEIPT}
TRANSIENT = {"moving", "restoring"}


class OperationError(ValueError):
    def __init__(self, code, status):
        super().__init__(code)
        self.code = code
        self.status = status


def book_id(value):
    if not isinstance(value, str) or not re.fullmatch("[0-9a-f]{32}", value):
        raise OperationError("invalid_request", 400)
    return value


def uuid4_string(value):
    try:
        parsed = UUID(value)
        if parsed.version == 4 and str(parsed) == value:
            return value
    except (AttributeError, TypeError, ValueError):
        pass
    raise OperationError("invalid_request", 400)


def digest(*values):
    return hashlib.sha256(json.dumps(values, ensure_ascii=True).encode()).hexdigest()


def timestamp(seconds):
    return datetime.fromtimestamp(seconds, timezone.utc).isoformat(timespec="microseconds").replace("+00:00", "Z")


def public(record, restored=None):
    view = {field: record[field] for field in PUBLIC_FIELDS}
    if restored is not None:
        view.update({field: restored[field] for field in ("status", "updatedAt", "indexing")})
    return view


def checked_path(root, relative):
    if not isinstance(relative, str) or not relative or len(relative) > 4096:
        raise OperationError("unavailable", 404)
    parts = relative.split("/")
    if any(part in {"", ".", ".."} for part in parts) or "\\" in relative or "\x00" in relative:
        raise OperationError("unavailable", 404)
    path = root
    for part in parts[:-1]:
        path = path / part
        if not stat.S_ISDIR(path.lstat().st_mode):
            raise OperationError("unavailable", 404)
    return path / parts[-1]


def entry_stat(path):
    try:
        return path.lstat()
    except FileNotFoundError:
        return None


def file_manifest(path):
    identity = ("st_dev", "st_ino", "st_size", "st_mode", "st_nlink", "st_mtime_ns", "st_ctime_ns")
    # On CIFS, the first open can refresh attributes cached before a rename.
    # Take a fresh hash and require a stable identity across that entire read.
    for _ in range(2):
        before = path.lstat()
        if not stat.S_ISREG(before.st_mode) or before.st_nlink != 1:
            raise OperationError("unsupported_layout", 422)
        content = sha256(path).hex()
        after = path.lstat()
        if all(getattr(before, field) == getattr(after, field) for field in identity):
            return [after.st_ino, after.st_size, after.st_mtime_ns, content], after.st_ctime_ns
    raise OperationError("stale_confirmation", 409)


def manifest(path, bundle):
    if not bundle:
        content, changed = file_manifest(path)
        return {"": content}, {"": changed}
    if not stat.S_ISDIR(path.lstat().st_mode):
        raise OperationError("unsupported_layout", 422)
    data, changes = {}, {}
    for child in sorted(path.iterdir()):
        data[child.name], changes[child.name] = file_manifest(child)
    return data, changes


class LibraryOperations:
    def __init__(self, writer, trash, *, clock=time.time):
        self.writer = writer
        self.state = writer.coordination
        self.books = writer.books
        self.trash_root = Path(trash).resolve(strict=True)
        self.clock = clock
        for root in (writer.books, writer.stage, self.state.state):
            if self.trash_root == root or root in self.trash_root.parents or self.trash_root in root.parents:
                raise ValueError("trash must be a distinct non-nested directory")
        if not self.trash_root.is_dir():
            raise ValueError("trash must be a directory")
        require_same_mount(self.books, self.trash_root)

    def _source(self, relative):
        try:
            media = checked_path(self.books, relative)
            if media.suffix.lower() not in DIRECT_FORMATS | CONVERT_FORMATS:
                raise OperationError("unsupported_layout", 422)
            if not stat.S_ISREG(media.lstat().st_mode):
                raise OperationError("unavailable", 404)
        except (FileNotFoundError, NotADirectoryError):
            raise OperationError("unavailable", 404) from None

        bundle = False
        if media.parent != self.books:
            siblings = [entry for entry in media.parent.iterdir() if entry != media]
            if siblings:
                # The canonical writer uses Author/Title/Title.ext. Other layouts
                # do not establish ownership of adjacent sidecars.
                bundle = (
                    len(media.relative_to(self.books).parts) == 3
                    and media.parent.name == media.stem
                    and all(entry.name in SIDECARS for entry in siblings)
                )
                if not bundle:
                    raise OperationError("unsupported_layout", 422)
        source = media.parent if bundle else media
        require_same_mount(self.books, source.parent, self.trash_root, *([source] if bundle else []))
        files, changes = manifest(source, bundle)
        if bundle:
            if files.keys() != {media.name, *(entry.name for entry in siblings)}:
                raise OperationError("unsupported_layout", 422)
            directory = source.lstat()
            changes[""] = [directory.st_ino, directory.st_ctime_ns, directory.st_mtime_ns]
        return source, bundle, files, changes

    def preview(self, actor, book, relative, title, author):
        with self.state.locked():
            self._reconcile()
            source, _, files, changes = self._source(relative)
            expires = self.clock() + 300
            token = secrets.token_urlsafe(32)
            self.state.write(CONFIRMATION, digest(token), {
                "actor": actor, "bookId": book, "title": title, "author": author,
                "relative": relative, "binding": digest(str(source), files, changes),
                "expires": expires,
            })
            return {
                "bookId": book, "title": title, "author": author,
                "confirmationToken": token, "expiresAt": timestamp(expires),
            }

    def _records(self):
        return self.state.records(RECEIPT)

    def _entry(self, receipt_id):
        for _, record in self._records():
            if record["receiptId"] == receipt_id:
                return record
        raise OperationError("unavailable", 404)

    def _view(self, record):
        if record["status"] == "trashed":
            for _, entry in self._records():
                if entry.get("trash_id") == record["receiptId"] and entry["status"] == "restored":
                    return public(record, entry)
        return public(record)

    def _replay(self, key, intent):
        record = self.state.read(RECEIPT, key)
        if record is None:
            return None
        if record["intent"] != intent:
            raise OperationError("key_conflict", 409)
        return self._view(record), 200

    def _ensure_clear(self, placement):
        target = Path(placement)
        for _, record in self._records():
            previous = Path(record["placement"])
            if record["status"] in TRANSIENT | {"unknown"} and (
                target == previous or target in previous.parents or previous in target.parents
            ):
                raise OperationError("reconciliation_required", 409)

    def trash(self, actor, book, token, request_key, relative=None):
        key = digest(actor, request_key)
        token_key = digest(token)
        intent = ["trash", book, token_key]
        with self.state.locked():
            self._reconcile()
            replay = self._replay(key, intent)
            if replay is not None:
                return replay
            if self.state.read("cancelled_trash", key) is not None:
                raise OperationError("stale_confirmation", 409)
            confirmation = self.state.read(CONFIRMATION, token_key)
            if not confirmation or (confirmation["actor"], confirmation["bookId"]) != (actor, book):
                raise OperationError("stale_confirmation", 409)
            if any(record["intent"] == intent for _, record in self._records()):
                raise OperationError("confirmation_used", 409)
            if confirmation["expires"] <= self.clock():
                raise OperationError("expired", 410)
            if relative != confirmation["relative"]:
                raise OperationError("stale_confirmation", 409)
            try:
                source, bundle, files, changes = self._source(relative)
            except OperationError as error:
                raise OperationError("stale_confirmation", 409) from error
            if confirmation["binding"] != digest(str(source), files, changes):
                raise OperationError("stale_confirmation", 409)
            placement = source.relative_to(self.books).as_posix()
            self._ensure_clear(placement)
            record = self._begin(
                key, intent, confirmation, placement=placement, relative=relative,
                bundle=bundle, files=files,
            )
            return public(record), 202

    def settle_trash(self, actor, book, request_key):
        """Return the accepted operation or retire the key before a late retry."""
        key = digest(actor, request_key)
        with self.state.locked():
            self._reconcile()
            record = self.state.read(RECEIPT, key)
            if record is not None:
                if record["bookId"] != book or record["operation"] != "trash":
                    # The existing receipt permanently occupies this actor's key.
                    return {"cancelled": True, "receipt": None}
                return {"cancelled": False, "receipt": self._view(record)}
            if self.state.read("cancelled_trash", key) is None:
                self.state.write("cancelled_trash", key, {"bookId": book})
            return {"cancelled": True, "receipt": None}

    def restore(self, actor, receipt_id, request_key):
        key = digest(actor, request_key)
        intent = ["restore", receipt_id]
        with self.state.locked():
            self._reconcile()
            replay = self._replay(key, intent)
            if replay is not None:
                return replay
            original = self._entry(receipt_id)
            if original["operation"] != "trash" or original["status"] != "trashed":
                raise OperationError("unavailable", 404)
            if any(
                entry["intent"] == intent and entry["status"] == "restored"
                for _, entry in self._records()
            ):
                raise OperationError("restore_conflict", 409)
            self._ensure_clear(original["placement"])
            try:
                target = checked_path(self.books, original["placement"])
            except (FileNotFoundError, OperationError):
                raise OperationError("restore_conflict", 409) from None
            if entry_stat(target) is not None:
                raise OperationError("restore_conflict", 409)
            fields = {name: original[name] for name in ("placement", "relative", "bundle", "files")}
            record = self._begin(key, intent, original, trash_id=receipt_id, **fields)
            return public(record), 202

    def _begin(self, key, intent, metadata, **fields):
        receipt_id = str(uuid4())
        operation = intent[0]
        created = self.clock()
        record = {
            **fields, **{name: metadata[name] for name in ("bookId", "title", "author")},
            "receiptId": receipt_id, "operation": operation, "intent": intent,
            "status": "moving" if operation == "trash" else "restoring",
            "indexing": "pending", "updatedAt": timestamp(created),
        }
        self.state.write(RECEIPT, key, record)
        self._settle(key, record, initiate=True)
        return record

    def _verify(self, path, record):
        if manifest(path, record["bundle"])[0] != record["files"]:
            raise OperationError("reconciliation_required", 409)

    def _settle(self, key, record, *, initiate=False):
        library = checked_path(self.books, record["placement"])
        trashed = self.trash_root / record.get("trash_id", record["receiptId"])
        removing = record["operation"] == "trash"
        source, target = (library, trashed) if removing else (trashed, library)
        require_same_mount(self.books, source.parent, target.parent)
        if record["bundle"]:
            for path in (source, target):
                info = entry_stat(path)
                if info is not None and stat.S_ISDIR(info.st_mode):
                    require_same_mount(self.books, path)
        if initiate:
            self._verify(source, record)
            try:
                rename_noreplace(source, target)
            except FileExistsError:
                if removing:
                    raise OperationError("reconciliation_required", 409) from None
                self._finish(key, record, "failed")
                raise OperationError("restore_conflict", 409) from None
        source_exists, target_exists = entry_stat(source) is not None, entry_stat(target) is not None
        if source_exists == target_exists:
            self._finish(key, record, "unknown")
        elif source_exists:
            self._verify(source, record)
            self._finish(key, record, "failed")
        else:
            self._verify(target, record)
            sync_directory(source.parent)
            sync_directory(target.parent)
            self._finish(key, record, "trashed" if removing else "restored")

    def _finish(self, key, record, status):
        record.update(status=status, updatedAt=timestamp(self.clock()))
        if status in {"failed", "unknown"}:
            record["indexing"] = "failed"
        self.state.write(RECEIPT, key, record)

    def reconcile_locked(self):
        """Recover U6 journals while the caller holds the U2 writer lock."""
        for key, record in self._records():
            if record["status"] in TRANSIENT:
                try:
                    self._settle(key, record)
                except (FileNotFoundError, NotADirectoryError, OperationError):
                    self._finish(key, record, "unknown")
                # Unexpected filesystem errors (including EXDEV) retain the live journal.

    def _reconcile(self):
        self.writer.reconcile_imports()
        self.reconcile_locked()

    def get(self, receipt_id):
        with self.state.locked():
            self._reconcile()
            return self._view(self._entry(receipt_id))

    def lookup(self, actor, request_key):
        with self.state.locked():
            self._reconcile()
            record = self.state.read(RECEIPT, digest(actor, request_key))
            if record is None:
                raise OperationError("unavailable", 404)
            return self._view(record)

    def list(self, cursor=None):
        with self.state.locked():
            self._reconcile()
            records = [record for _, record in self._records()]
            restored = {
                entry["trash_id"]: entry for entry in records if entry["status"] == "restored"
            }
            views = [public(record, restored.get(record["receiptId"])) for record in records]
            views.sort(key=lambda item: (item["updatedAt"], item["receiptId"]), reverse=True)
            start = 0
            if cursor is not None:
                for offset, record in enumerate(views):
                    if record["receiptId"] == cursor:
                        start = offset + 1
                        break
                else:
                    raise OperationError("invalid_request", 400)
            page = views[start:start + 100]
            return {
                "items": page,
                "nextCursor": page[-1]["receiptId"] if len(views) > start + 100 else None,
            }

    def pending_indexing(self):
        with self.state.locked():
            self._reconcile()
            return [
                record["receiptId"] for _, record in self._records()
                if record["status"] in {"trashed", "restored"} and record["indexing"] != "complete"
            ][:100]

    def record_indexing(self, receipt_id, indexing):
        with self.state.locked():
            for key, record in self._records():
                if record["receiptId"] == receipt_id and record["status"] in {"trashed", "restored"}:
                    if record["indexing"] != "complete":
                        # Ordering tracks storage transitions so a late scan result
                        # cannot displace a newer trash/restore for the same Book.
                        record["indexing"] = indexing
                        self.state.write(RECEIPT, key, record)
                    return self._view(record)
            raise OperationError("unavailable", 404)
