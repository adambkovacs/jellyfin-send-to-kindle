# SPDX-License-Identifier: GPL-3.0-or-later
"""Single-host Books storage coordination and recoverable bundle publication."""

import ctypes
import errno
import fcntl
import hashlib
import json
import os
import shutil
import sys
import tempfile
from contextlib import ExitStack, contextmanager
from dataclasses import dataclass
from pathlib import Path
from uuid import uuid4

from importer import (
    CONVERSION_RECEIPT, DIRECT_FORMATS, prepare_book, safe_name, sha256,
    validate_source, write_metadata,
)


class WriterConflict(ValueError):
    """A stable conflict code suitable for translation at the IPC boundary."""


@dataclass(frozen=True)
class ImportReceipt:
    status: str
    relative_path: str
    copy: str
    source_sha256: str
    stored_sha256: str
    indexing: str


def sync_directory(path):
    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def _linux_mount_id(path):
    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
    try:
        for line in Path(f"/proc/self/fdinfo/{fd}").read_text().splitlines():
            if line.startswith("mnt_id:"):
                return line.split(":", 1)[1].strip()
    finally:
        os.close(fd)
    raise OSError(errno.ENOTSUP, "cannot verify writer mount ID")


def require_same_mount(*paths):
    """Check mount identity on Linux, where sibling binds may share st_dev."""
    if len({path.stat().st_dev for path in paths}) != 1 or (
        sys.platform == "linux" and len({_linux_mount_id(path) for path in paths}) != 1
    ):
        raise OSError(errno.EXDEV, "writer directories must share one effective mount")


def rename_noreplace(source, target):
    """Atomically publish on a verified filesystem, failing closed on unsupported mounts."""
    libc = ctypes.CDLL(None, use_errno=True)
    old, new = os.fsencode(source), os.fsencode(target)
    if sys.platform == "linux" and hasattr(libc, "renameat2"):
        result = libc.renameat2(-100, old, -100, new, 1)  # AT_FDCWD, RENAME_NOREPLACE
    elif sys.platform == "darwin" and hasattr(libc, "renamex_np"):
        result = libc.renamex_np(old, new, 4)  # RENAME_EXCL
    else:
        raise OSError(errno.ENOTSUP, "exclusive directory rename unavailable")
    if result:
        number = ctypes.get_errno()
        raise OSError(number, os.strerror(number))


class WriterCoordination:
    """Use one persistent local state directory across all backend writer processes."""

    def __init__(self, state):
        self.state = Path(state).resolve(strict=True)

    @contextmanager
    def locked(self):
        with (self.state / "writer.lock").open("a+b") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            yield

    def _record(self, namespace, key):
        if not namespace.isidentifier() or not key or any(
            character not in "0123456789abcdef" for character in key
        ):
            raise ValueError("invalid journal name")
        return self.state / f"{namespace}-{key}.json"

    def read(self, namespace, key):
        try:
            return json.loads(self._record(namespace, key).read_text())
        except FileNotFoundError:
            return None

    def write(self, namespace, key, record):
        """Caller holds the writer lock. Replace only private journal records."""
        target = self._record(namespace, key)
        fd, temporary = tempfile.mkstemp(prefix=".journal-", dir=self.state)
        try:
            with os.fdopen(fd, "w") as stream:
                json.dump(record, stream, sort_keys=True, allow_nan=False)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, target)
            sync_directory(self.state)
        finally:
            Path(temporary).unlink(missing_ok=True)

    def records(self, namespace):
        if not namespace.isidentifier():
            raise ValueError("invalid journal namespace")
        for path in sorted(self.state.glob(f"{namespace}-*.json")):
            key = path.stem.removeprefix(f"{namespace}-")
            yield key, self.read(namespace, key)


class LibraryWriter:
    def __init__(self, books, stage, state, *, reconcile_storage=None):
        self.reconcile_storage = reconcile_storage
        self.books = Path(books).resolve(strict=True)
        self.stage = Path(stage).resolve(strict=True)
        self.coordination = WriterCoordination(state)
        roots = (self.books, self.stage, self.coordination.state)
        if any(not root.is_dir() for root in roots) or any(
            a == b or a in b.parents for a in roots for b in roots if a is not b
        ):
            raise ValueError("Books, stage and state must be distinct, non-nested directories")
        require_same_mount(self.books, self.stage)

    def import_staged(self, source, identity, request_key):
        """Import a stable private staged file using a trusted caller-scoped request key.

        Identity may be a resolved dict or a lazy resolver taking the staged Path.
        Use import_with_intent for lazy identification with a stable intent binding.
        """
        return self.import_with_intent(source, identity, request_key)

    def import_with_intent(self, source, identity, request_key, *, request_intent=None, keep_both=False):
        source = validate_source(source)
        source_digest = sha256(source).hex()
        key = self._request_id(request_key)
        if callable(identity) and request_intent is None:
            raise ValueError("lazy identification requires stable request intent")
        intent = request_intent if callable(identity) else identity
        if keep_both:
            intent = {"identity": intent, "keepBoth": True}
        binding = hashlib.sha256(json.dumps(
            [source_digest, intent], sort_keys=True, allow_nan=False
        ).encode()).hexdigest()

        with self.coordination.locked():
            result = self._preflight(key, binding, source, source_digest)
            if result:
                return result

        with ExitStack() as preparation:
            try:
                resolved = identity(source) if callable(identity) else identity
                prepared = preparation.enter_context(prepare_book(source, resolved, source_digest))
            except (ValueError, OSError):
                # A competing import may have completed while preparing this file.
                with self.coordination.locked():
                    result = self._preflight(key, binding, source, source_digest)
                    if result:
                        return result
                raise
            with self.coordination.locked():
                result = self._preflight(key, binding, source, source_digest)
                if result:
                    return result
                if not keep_both and self._has_probable_duplicate(resolved):
                    raise WriterConflict("probable_duplicate")
                return self._publish(key, binding, prepared, source_digest, resolved, keep_both)

    @staticmethod
    def _request_id(request_key):
        if not isinstance(request_key, str) or not request_key or len(request_key) > 1024:
            raise ValueError("invalid scoped request key")
        return hashlib.sha256(request_key.encode()).hexdigest()

    def lookup_import(self, request_key):
        """Reconcile a trusted caller's request after its source stage has expired."""
        key = self._request_id(request_key)
        with self.coordination.locked():
            self._reconcile_storage()
            record = self.coordination.read("import", key)
            if record and record["state"] == "done":
                return self._receipt(record)
            if record and record["state"] == "conflict":
                raise WriterConflict("placement_conflict")
            return None

    def _preflight(self, key, binding, source, source_digest):
        record = self.coordination.read("import", key)
        if record and record["binding"] != binding:
            raise WriterConflict("key_conflict")
        self._reconcile_storage()
        record = self.coordination.read("import", key)
        if record:
            if record["state"] == "conflict":
                raise WriterConflict("placement_conflict")
            if record["state"] == "done":
                return self._receipt(record)
        duplicate = self._find_duplicate(source.stat().st_size, source_digest)
        if duplicate:
            candidate, stored_digest = duplicate
            record = {
                "binding": binding, "state": "done", "status": "already_in_library",
                "relative_path": candidate.relative_to(self.books).as_posix(),
                "source_sha256": source_digest, "stored_sha256": stored_digest,
            }
            self.coordination.write("import", key, record)
            return self._receipt(record)
        return None

    def _find_duplicate(self, size, digest):
        def fail(error):
            raise error

        for folder, directories, names in os.walk(self.books, onerror=fail):
            parent = Path(folder)
            directories[:] = sorted(
                name for name in directories
                if not name.startswith(".") and not (parent == self.books and name == "@Recycle")
                and not (parent / name).is_symlink()
            )
            fingerprints = None
            receipt = parent / CONVERSION_RECEIPT
            if CONVERSION_RECEIPT in names and not receipt.is_symlink() and receipt.is_file():
                try:
                    fingerprints = json.loads(receipt.read_text())
                except ValueError:
                    pass
            for name in sorted(names):
                candidate = parent / name
                if (name.startswith(".") or candidate.suffix.lower() not in DIRECT_FORMATS
                        or candidate.is_symlink() or not candidate.is_file()):
                    continue
                conversion = (
                    candidate.suffix.lower() == ".epub" and isinstance(fingerprints, dict)
                    and fingerprints.get("source") == digest
                    and fingerprints.get("media", name) == name
                )
                if conversion or candidate.stat().st_size == size:
                    stored = sha256(candidate).hex()
                    if stored == digest or (conversion and fingerprints.get("epub") == stored):
                        return candidate, stored
        return None

    def _has_probable_duplicate(self, identity):
        if not identity.get("identifiers"):
            return False
        from identification.stored import match_key, read

        expected = match_key(identity)
        if expected is None:
            return False
        kind, authors, identifiers = expected
        for _, record in self.coordination.records("import"):
            if not record or record.get("state") != "done" or record.get("status") != "imported":
                continue
            stored_identity = record.get("publication")
            candidate = match_key(stored_identity)
            if not candidate or candidate[:2] != (kind, authors):
                continue
            if not any(candidate[2].get(scheme) == value for scheme, value in identifiers.items()):
                continue
            relative = Path(record["relative_path"])
            if relative.is_absolute() or ".." in relative.parts:
                continue
            if read(self.books / relative, expected_operation=record["operation"],
                    expected_sha256=record["stored_sha256"]) == stored_identity:
                return True
        return False

    def _publish(self, key, binding, prepared, source_digest, identity, keep_both):
        book, title, authors, package, original = prepared
        author = safe_name(" & ".join(authors))
        if author == "@Recycle":
            raise WriterConflict("placement_conflict")
        placement = safe_name(title)
        parent = self.books / author
        if parent.is_symlink() or (parent.exists() and not parent.is_dir()):
            raise WriterConflict("placement_conflict")
        target = parent / placement
        if keep_both and (target.exists() or target.is_symlink()):
            placement = placement + " - " + source_digest[:16]
        media = placement + book.suffix.lower()
        operation = uuid4().hex
        bundle = self.stage / operation
        record = {
            "binding": binding, "state": "building", "status": "imported",
            "operation": operation, "relative_path": f"{author}/{placement}/{media}",
            "source_sha256": source_digest,
        }
        if "kind" in identity:
            from identification.stored import is_publication

            if is_publication(identity):
                record["publication"] = identity
        self.coordination.write("import", key, record)
        bundle.mkdir(mode=0o755)
        stored = sha256(book).hex()
        if original and stored != source_digest:
            raise OSError("staged source changed")
        shutil.copyfile(book, bundle / media)
        if sha256(bundle / media).hex() != stored:
            raise OSError("copied file failed checksum verification")
        write_metadata(bundle / "metadata.opf", package, title, authors, identity)
        marker = {"operation": operation, "source": source_digest, "stored": stored, "media": media}
        if "publication" in record:
            marker["publication"] = record["publication"]
        if not original:
            marker["epub"] = stored
        (bundle / CONVERSION_RECEIPT).write_text(json.dumps(marker) + "\n")
        for path in bundle.iterdir():
            with path.open("rb") as stream:
                os.fsync(stream.fileno())
        sync_directory(bundle)
        sync_directory(self.stage)
        record.update(
            state="prepared", stored_sha256=stored,
            metadata_sha256=sha256(bundle / "metadata.opf").hex(),
        )
        self.coordination.write("import", key, record)
        self._finish(key, record)
        if record["state"] == "conflict":
            raise WriterConflict("placement_conflict")
        return self._receipt(record)

    def _reconcile_storage(self):
        self.reconcile_imports()
        if self.reconcile_storage is not None:
            self.reconcile_storage()

    def reconcile_imports(self):
        """Caller holds the writer lock. Call before trash/restore mutations too."""
        for key, record in self.coordination.records("import"):
            if record["state"] == "prepared":
                self._finish(key, record)
            elif record["state"] == "building":
                self._discard_stage(record)
                record["state"] = "retry"
                self.coordination.write("import", key, record)
            elif record["state"] == "conflict":
                self._discard_stage(record)

    def _discard_stage(self, record):
        bundle = self.stage / record["operation"]
        if bundle.exists():
            shutil.rmtree(bundle)
            sync_directory(self.stage)

    def _finish(self, key, record):
        path = self.books / record["relative_path"]
        target = path.parent
        bundle = self.stage / record["operation"]
        author = target.parent
        author.mkdir(exist_ok=True)
        if author.is_symlink() or not author.is_dir():
            raise WriterConflict("reconciliation_required")
        require_same_mount(author, self.stage)
        sync_directory(self.books)
        if bundle.exists():
            self._verify_bundle(bundle, path.name, record)
            try:
                rename_noreplace(bundle, target)
            except FileExistsError:
                if not bundle.exists():
                    raise WriterConflict("reconciliation_required")
                record["state"] = "conflict"
                self.coordination.write("import", key, record)
                self._discard_stage(record)
                return
        self._verify_bundle(target, path.name, record)
        sync_directory(author)
        sync_directory(self.stage)
        self.coordination.write("index", self._copy(record), {
            "indexing": "pending", "stored_sha256": record["stored_sha256"],
        })
        record["state"] = "done"
        self.coordination.write("import", key, record)

    @staticmethod
    def _verify_bundle(bundle, media, record):
        paths = [bundle, bundle / CONVERSION_RECEIPT, bundle / media, bundle / "metadata.opf"]
        if any(path.is_symlink() for path in paths):
            raise WriterConflict("reconciliation_required")
        try:
            marker = json.loads(paths[1].read_text())
            valid = (
                marker.get("operation") == record["operation"] and marker.get("media") == media
                and marker.get("source") == record["source_sha256"]
                and marker.get("stored") == record["stored_sha256"]
                and marker.get("publication") == record.get("publication")
                and sha256(paths[2]).hex() == record["stored_sha256"]
                and sha256(paths[3]).hex() == record["metadata_sha256"]
            )
        except (FileNotFoundError, NotADirectoryError, ValueError, AttributeError):
            valid = False
        if not valid:
            raise WriterConflict("reconciliation_required")

    @staticmethod
    def _copy(record):
        return hashlib.sha256(record["relative_path"].encode()).hexdigest()

    def _receipt(self, record):
        copy = self._copy(record)
        index = self.coordination.read("index", copy) or {}
        indexing = (
            index["indexing"] if index.get("stored_sha256") == record["stored_sha256"] else "pending"
        )
        return ImportReceipt(
            record["status"], record["relative_path"], copy, record["source_sha256"],
            record["stored_sha256"], indexing,
        )

    def record_indexing(self, receipt, indexing):
        """Call after refresh using trusted catalog confirmation for 'complete'."""
        if indexing not in {"complete", "failed"}:
            raise ValueError("invalid indexing state")
        with self.coordination.locked():
            current = self.coordination.read("index", receipt.copy) or {}
            if (self.matches_current_copy(receipt) and current != {
                "indexing": "complete", "stored_sha256": receipt.stored_sha256,
            }):
                self.coordination.write("index", receipt.copy, {
                    "indexing": indexing, "stored_sha256": receipt.stored_sha256,
                })

    def matches_current_copy(self, receipt):
        """Check a historical receipt before resolving its path in the caller's catalog."""
        relative = Path(receipt.relative_path)
        if relative.is_absolute() or ".." in relative.parts:
            return False
        path = self.books / relative
        if any((self.books / parent).is_symlink() for parent in [relative, *relative.parents]):
            return False
        try:
            return path.is_file() and sha256(path).hex() == receipt.stored_sha256
        except FileNotFoundError:
            return False
