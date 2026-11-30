# SPDX-License-Identifier: GPL-3.0-or-later
"""Live Jellyfin access and exact Books catalog mapping."""

from functools import lru_cache
from pathlib import Path, PurePosixPath
import stat
from urllib.error import HTTPError
from urllib.parse import urlencode

from identification.catalog import normalize
from identification.local import identify_staged
from identification.stored import fingerprint, read, strong_identifiers
from indexing import ITEM_ID, UNAVAILABLE, Jellyfin, StorageMappingMismatch, read_json
from library_operations import OperationError, checked_path


class Catalog(Jellyfin):
    def get(self, endpoint):
        try:
            with self._open("GET", endpoint) as response:
                return read_json(response)
        except HTTPError as error:
            error.close()
            if error.code in {403, 404}:
                raise OperationError("unavailable", 404) from None
            raise OperationError("unavailable", 503) from None
        except UNAVAILABLE:
            raise OperationError("unavailable", 503) from None

    def policy(self, actor):
        try:
            account = self.get("/Users/" + actor)
        except OperationError as error:
            if error.status == 404:
                raise OperationError("forbidden", 403) from None
            raise
        policy = account.get("Policy") if isinstance(account, dict) else None
        if (not isinstance(policy, dict) or account.get("Id") != actor
                or type(policy.get("IsDisabled")) is not bool):
            raise OperationError("unavailable", 503)
        if policy["IsDisabled"]:
            raise OperationError("forbidden", 403)
        return policy

    def can_access_shelf(self, policy):
        folders = policy.get("EnabledFolders")
        return (policy.get("EnableAllFolders") is True or (
            isinstance(folders, list) and self.shelf in folders
        ))

    def require_mapping(self):
        try:
            self.verify_shelf()
        except StorageMappingMismatch:
            raise OperationError("storage_mapping_mismatch", 409) from None
        except UNAVAILABLE:
            raise OperationError("unavailable", 503) from None

    def relative_path(self, item):
        try:
            raw = item["Path"]
            relative = PurePosixPath(raw).relative_to(self.root).as_posix()
            if relative == "." or raw != str(self.root / relative):
                raise ValueError
            return relative
        except (KeyError, TypeError, ValueError):
            raise OperationError("unavailable", 404) from None

    def resolve(self, actor, item_id, books):
        item = self.get(f"/Users/{actor}/Items/{item_id}?" + urlencode({"Fields": "Path,People,ProviderIds"}))
        if (not isinstance(item, dict) or item.get("Type") != "Book" or item.get("Id") != item_id
                or item.get("IsVirtualItem") is True):
            raise OperationError("unavailable", 404)
        relative = self.relative_path(item)
        try:
            path = checked_path(books, relative)
            if not stat.S_ISREG(path.lstat().st_mode):
                raise OperationError("unavailable", 404)
        except (FileNotFoundError, NotADirectoryError):
            raise OperationError("unavailable", 404) from None
        return path, item

    def visible_books(self, actor, books, relative=None):
        try:
            catalog = self.items_by_path()
        except UNAVAILABLE:
            raise OperationError("unavailable", 503) from None
        candidates = (catalog.get(relative),) if relative is not None else catalog.values()
        for item in candidates:
            if item is None or not ITEM_ID.fullmatch(item["Id"]):
                continue
            try:
                path, current = self.resolve(actor, item["Id"], books)
            except OperationError as error:
                if error.status == 404:
                    continue
                raise
            if relative is None or path.relative_to(books).as_posix() == relative:
                yield path, current

    def probable_matches(self, actor, books, publication):
        kind = publication["kind"]
        expected_ids = strong_identifiers(publication)
        authors = {normalize(author) for author in publication["authors"]}
        if not expected_ids or not authors or kind == "unknown":
            return []
        found = []
        for path, item in self.visible_books(actor, books):
            try:
                identity = read(path) or extract_publication(path, fingerprint(path.lstat()))
            except FileNotFoundError:
                continue
            if (identity["status"] != "identified" or identity["kind"] != kind
                    or {normalize(author) for author in identity["authors"]} != authors
                    or not any(strong_identifiers(identity).get(key) == value for key, value in expected_ids.items())):
                continue
            found.append({"itemId": item["Id"], "title": identity["title"],
                          "author": ", ".join(identity["authors"]), "reason": "same_identifier"})
            if len(found) == 20:
                break
        return found


@lru_cache(maxsize=512)
def extract_publication(path: Path, stamp):
    publication = identify_staged(path)
    if fingerprint(path.lstat()) != stamp:
        raise OperationError("unavailable", 503)
    return publication
