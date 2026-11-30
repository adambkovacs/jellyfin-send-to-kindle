# SPDX-License-Identifier: GPL-3.0-or-later
"""Private catalog reconciliation for completed storage mutations."""

import hashlib
import json
import os
import re
import stat
from time import time

from identification.stored import IMPORT_MARKER, fingerprint, read, regular_file, strong_identifiers
from library_operations import RECEIPT, OperationError, checked_path, digest, file_manifest

COMPLETE_STORAGE = {"trashed", "restored"}
IMPORT_ACK = "import_indexing_ack"


class IndexingQueue:
    def __init__(self, operations):
        self.operations = operations
        self.writer = operations.writer
        self.state = operations.state

    def _records(self):
        for key, record in self.state.records(RECEIPT):
            if record["status"] in COMPLETE_STORAGE:
                yield "operation", key, record["receiptId"], record["relative"], record
        for key, record in self.state.records("import"):
            if record["state"] == "done" and record["status"] in {"imported", "already_in_library"}:
                yield "import", key, key, record["relative_path"], record

    def _progress(self, kind, key, record):
        if kind == "operation":
            return record
        if record["status"] == "already_in_library" and self.writer._receipt(record).indexing == "complete":
            return {"indexing": "complete"}
        return self.state.read(IMPORT_ACK, key) or {}

    def _placement(self, relative, records):
        operations = [record for kind, _, _, _, record in records if kind == "operation"]
        try:
            media = checked_path(self.writer.books, relative)
            information = media.lstat()
            if not stat.S_ISREG(information.st_mode):
                return None
            physical = [information.st_ino, information.st_size, information.st_mtime_ns, information.st_ctime_ns]
        except FileNotFoundError:
            # A missing import or restoration without a committed trash is
            # inconsistent storage, rather than an indexed removal.
            last = max(operations, key=lambda record: record["updatedAt"], default=None)
            if last is None or last["status"] != "trashed":
                return None
            physical = None
        except (NotADirectoryError, OperationError):
            return None
        mutations = sorted(
            (kind, item_id) for kind, _, item_id, _, record in records
            if kind == "operation" or record["status"] == "imported"
        )
        generation = digest(relative, physical, mutations)
        return physical is not None, generation

    def _publication(self, relative, records):
        media = self.writer.books / relative
        # The marker is private, and only the currently present, verified
        # bundle can supply expected catalog metadata for this placement.
        candidates = [record for kind, _, _, _, record in records if kind == "import" and "publication" in record]
        for record in candidates:
            expected = record["publication"]
            observed = read(media, expected_operation=record["operation"], expected_sha256=record["stored_sha256"])
            if observed == expected:
                return {"publication": {
                    "title": expected["title"], "authors": expected["authors"],
                    "identifiers": strong_identifiers(expected),
                }}
        marker = media.parent / IMPORT_MARKER
        if candidates and self._restored_legacy(media, marker, records):
            return {}
        if candidates or marker.is_symlink():
            # A known accepted publication without a verified current marker
            # cannot settle a previously indexed path on tick evidence alone.
            return {"publication": None}
        return {}

    @staticmethod
    def _restored_legacy(media, marker, records):
        restored = []
        for kind, _, _, _, record in records:
            if kind == "operation" and record["status"] == "restored":
                name = media.name if record["bundle"] else ""
                restored.append((record["files"][name], record["files"].get(IMPORT_MARKER)))
        if not restored:
            return False
        # The same placement and even the same bytes can be reused. The
        # completed restore ties the older copy to this inode.
        try:
            current, _ = file_manifest(media)
        except (OSError, OperationError):
            return False
        markers = [saved_marker for saved, saved_marker in restored
                   if saved[:2] == current[:2] and saved[3] == current[3]]
        if not markers:
            return False
        try:
            marker.lstat()
        except FileNotFoundError:
            return None in markers
        return IndexingQueue._legacy_conversion_marker(marker, markers, current[3])

    @staticmethod
    def _legacy_conversion_marker(marker, saved, media_sha256):
        try:
            with regular_file(marker) as stream:
                before = os.fstat(stream.fileno())
                raw = stream.read(1025)
                if len(raw) > 1024 or fingerprint(os.fstat(stream.fileno())) != fingerprint(before):
                    return False
            if fingerprint(marker.lstat()) != fingerprint(before):
                return False
            observed = json.loads(raw)
            if (
                not isinstance(observed, dict) or observed.keys() != {"source", "epub"}
                or not isinstance(observed["source"], str) or re.fullmatch("[a-f0-9]{64}", observed["source"]) is None
                or observed["epub"] != media_sha256
            ):
                return False
            checksum = hashlib.sha256(raw).hexdigest()
            return any(
                identity and identity[:2] == [before.st_ino, before.st_size] and identity[3] == checksum
                for identity in saved
            )
        except (OSError, ValueError):
            return False

    @staticmethod
    def _by_path(records):
        grouped = {}
        for entry in records:
            grouped.setdefault(entry[3], []).append(entry)
        return grouped

    def snapshot(self):
        with self.state.locked():
            self.operations._reconcile()
            records = list(self._records())
            paths = self._by_path(records)
            pending = []
            for kind, key, item_id, relative, record in records:
                progress = self._progress(kind, key, record)
                if progress.get("indexing") != "complete":
                    pending.append((progress.get("indexAttempt", 0), kind, item_id, relative))
            entries, placements, publications = [], {}, {}
            for _, kind, item_id, relative in sorted(pending):
                if relative not in placements:
                    placements[relative] = self._placement(relative, paths[relative])
                placement = placements[relative]
                if placement is None:
                    continue
                present, generation = placement
                if present and relative not in publications:
                    publications[relative] = self._publication(relative, paths[relative])
                entries.append({
                    "kind": kind, "id": item_id, "relativePath": relative,
                    "present": present, "generation": generation,
                    **publications.get(relative, {}),
                })
                if len(entries) == 100:
                    break
            return {
                "receiptIds": [entry["id"] for entry in entries if entry["kind"] == "operation"],
                "importReceiptIds": [entry["id"] for entry in entries if entry["kind"] == "import"],
                "entries": entries,
            }

    def acknowledge(self, observations):
        with self.state.locked():
            self.operations._reconcile()
            records = list(self._records())
            paths = self._by_path(records)
            known = {(entry[0], entry[2]): entry for entry in records}
            updated, placements = 0, {}
            for observation in observations:
                entry = known.get((observation["kind"], observation["id"]))
                if entry is None:
                    continue
                kind, key, _, relative, record = entry
                progress = self._progress(kind, key, record)
                if progress.get("indexing") == "complete":
                    continue
                if relative not in placements:
                    placements[relative] = self._placement(relative, paths[relative])
                placement = placements[relative]
                if placement is None or placement[1] != observation["generation"]:
                    continue

                progress.update(indexing=observation["indexing"], indexAttempt=time())
                if kind == "import":
                    receipt = self.writer._receipt(record)
                    if placement[0] and self.writer.matches_current_copy(receipt):
                        current = self.state.read("index", receipt.copy) or {}
                        if current.get("stored_sha256") != receipt.stored_sha256 or current.get("indexing") != "complete":
                            self.state.write("index", receipt.copy, {
                                "indexing": progress["indexing"], "stored_sha256": receipt.stored_sha256,
                            })
                    self.state.write(IMPORT_ACK, key, progress)
                else:
                    self.state.write(RECEIPT, key, progress)
                updated += 1
            return {"updated": updated}
