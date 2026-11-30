# SPDX-License-Identifier: GPL-3.0-or-later
"""Reconcile a captured Books-only indexing batch through Jellyfin."""

import http.client
import json
from pathlib import PurePosixPath
import re
import sqlite3
from time import monotonic, sleep
from unicodedata import category, normalize
from urllib.error import HTTPError
from urllib.parse import urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener

MAX_RESPONSE = 4 * 1024 * 1024
ITEM_ID = re.compile(r"[0-9a-f]{32}")
# Char.IsWhiteSpace in the pinned .NET OPF reader.
OPF_WHITESPACE = (
    "\t\n\v\f\r \x85\xa0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006"
    "\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000"
)
UNAVAILABLE = (OSError, ValueError, KeyError, TypeError, AttributeError, http.client.HTTPException, sqlite3.OperationalError)


def read_json(response):
    raw = response.read(MAX_RESPONSE + 1)
    if len(raw) > MAX_RESPONSE:
        raise ValueError("indexing response exceeded its limit")
    return json.loads(raw)


class StorageMappingMismatch(ValueError):
    pass


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class Jellyfin:
    def __init__(self, url, shelf, root, token):
        address = urlsplit(url)
        self.root = PurePosixPath(root)
        if (
            address.scheme != "https" or not address.hostname or address.username or address.password
            or address.query or address.fragment or not self.root.is_absolute() or self.root == PurePosixPath("/")
            or not ITEM_ID.fullmatch(shelf.replace("-", ""))
            or not re.fullmatch(r'[A-Za-z0-9_-]+', token)
        ):
            raise ValueError("invalid Jellyfin indexing configuration")
        self.url = url.rstrip("/")
        self.shelf = shelf.replace("-", "")
        self.headers = {"Authorization": (
            'MediaBrowser Client="Books to Kindle", Device="Backend", '
            'DeviceId="books-to-kindle-backend", Version="1", Token="' + token + '"'
        )}
        self.opener = build_opener(ProxyHandler({}), NoRedirect())

    def _open(self, method, endpoint):
        request = Request(self.url + endpoint, method=method, headers=self.headers)
        try:
            return self.opener.open(request, timeout=10)
        except HTTPError as error:
            error.close()
            raise

    def verify_shelf(self):
        with self._open("GET", "/Library/VirtualFolders") as response:
            folders = read_json(response)
        if not isinstance(folders, list) or not all(isinstance(item, dict) for item in folders):
            raise OSError("invalid Jellyfin library response")
        shelves = [item for item in folders if item.get("ItemId") == self.shelf]
        if (
            len(shelves) != 1 or shelves[0].get("CollectionType") != "books"
            or shelves[0].get("Locations") != [str(self.root)]
        ):
            raise StorageMappingMismatch("configured Books shelf was not found")

    def refresh(self, book_id=None):
        if book_id is not None and not ITEM_ID.fullmatch(book_id):
            raise ValueError("invalid Book ID for refresh")
        endpoint = f"/Items/{book_id or self.shelf}/Refresh?" + urlencode({
            "MetadataRefreshMode": "FullRefresh" if book_id else "Default",
            "ImageRefreshMode": "None" if book_id else "Default",
        })
        with self._open("POST", endpoint) as response:
            if response.status != 204:
                raise OSError("Books refresh returned an unexpected response")

    def items_by_path(self):
        observed, ids = {}, set()
        total_expected = None
        for _ in range(100):
            query = urlencode({
                "ParentId": self.shelf, "Recursive": "true", "IncludeItemTypes": "Book",
                "Fields": "Path,People,ProviderIds", "SortBy": "Id", "Limit": 100, "StartIndex": len(ids),
                "EnableTotalRecordCount": "true",
            })
            with self._open("GET", "/Items?" + query) as response:
                page = read_json(response)
            total = page["TotalRecordCount"]
            if total_expected is None:
                total_expected = total
            if type(total) is not int or total < 0 or total != total_expected:
                raise ValueError("Books catalog changed while listing")
            for item in page["Items"]:
                identifier = item["Id"]
                path = PurePosixPath(item["Path"])
                relative = path.relative_to(self.root)
                if (
                    not ITEM_ID.fullmatch(identifier) or identifier in ids or relative.as_posix() in observed
                    or item.get("Type") != "Book" or relative == PurePosixPath(".") or ".." in relative.parts
                ):
                    raise ValueError("unexpected Books item")
                ids.add(identifier)
                observed[relative.as_posix()] = item
            if len(ids) == total:
                return observed
            if len(ids) > total or not page["Items"]:
                raise ValueError("incomplete Books catalog")
        raise ValueError("Books catalog exceeded indexing limit")

    def refresh_ticks(self, book_id):
        try:
            if not ITEM_ID.fullmatch(book_id):
                return None
            with self._open("GET", f"/BooksManagement/{book_id}/IndexState") as response:
                if response.status != 200:
                    return None
                state = read_json(response)
            ticks = state["refreshTicks"]
            if state["bookId"].replace("-", "").lower() == book_id and type(ticks) is int and ticks >= 0:
                return ticks
        except UNAVAILABLE:
            pass
        return None


def display_key(value):
    return " ".join(normalize("NFC", value).casefold().split())


def opf_author_keys(authors):
    """Project accepted names through Jellyfin 12.4 OpfReader.FindAuthors for comparison."""
    for author in authors:
        for creator in author.split(";"):
            name = creator.strip(OPF_WHITESPACE)
            if not name:
                continue
            parts = iter(name.split(","))
            last = next((part for part in parts if part.strip(OPF_WHITESPACE)), None)
            first = next((part for part in parts if part.strip(OPF_WHITESPACE)), None)
            if first is not None:
                # Split(',', 2, TrimEntries | RemoveEmptyEntries) leaves the
                # rest of the nonempty second entry intact, including commas.
                given = ",".join((first, *parts)).strip(OPF_WHITESPACE)
                name = f"{given} {last.strip(OPF_WHITESPACE)}"
            characters = list(name)
            for index, letter in enumerate(name[1:-1], 1):
                before = name[index - 1]
                # The .NET regex tests a single UTF-16 letter before the dot.
                if (letter == "." and ord(before) <= 0xFFFF and category(before).startswith("L")
                        and name[index + 1] not in OPF_WHITESPACE):
                    characters[index] = ". "
            yield display_key("".join(characters))


def identifier_key(scheme, value):
    value = value.strip().casefold()
    if scheme == "isbn":
        return re.sub(r"[\s-]", "", value)
    if scheme == "doi":
        for prefix in ("https://doi.org/", "http://doi.org/", "doi:"):
            if value.startswith(prefix):
                return value[len(prefix):].strip()
    return value


def publication_matches(item, expected):
    if display_key(item.get("Name", "")) != display_key(expected["title"]):
        return False
    unknown = {"", "unknown", "unknown author"}
    authors = {
        display_key(person["Name"])
        for person in item.get("People", []) if person.get("Type") == "Author"
    } - unknown
    if authors != set(opf_author_keys(expected["authors"])) - unknown:
        return False
    providers = {key.casefold(): value for key, value in (item.get("ProviderIds") or {}).items()}
    for scheme, value in expected["identifiers"].items():
        accepted = identifier_key(scheme, value)
        if scheme == "isbn":
            if identifier_key(scheme, providers.get("isbn", "")) != accepted:
                return False
        elif scheme == "asin":
            if identifier_key(scheme, providers.get("amazon", "")) != accepted:
                return False
            if "asin" in providers and identifier_key(scheme, providers["asin"]) != accepted:
                return False
        elif scheme == "doi":
            # The native Book OPF reader does not project DOI. The verified writer
            # marker remains authoritative, but an observed conflicting DOI blocks.
            observed = providers.get("doi")
            if observed and identifier_key(scheme, observed) != accepted:
                return False
        else:
            return False
    return True


def observed_paths(jellyfin, targets, baseline):
    catalog = jellyfin.items_by_path()
    complete, verify_metadata = set(), {}
    for path, target in targets.items():
        item = catalog.get(path)
        if target["present"] != (item is not None):
            continue
        if item is None:
            complete.add(path)
            continue
        publication = target.get("publication")
        if "publication" in target and publication is None:
            continue
        if path not in baseline:
            if publication is None or publication_matches(item, publication):
                complete.add(path)
            continue
        # An existing path proves nothing about replacement bytes until its
        # server-side refresh stamp advances after the captured baseline.
        previous = baseline[path]
        if previous is None:
            continue
        refresh_ticks = jellyfin.refresh_ticks(item["Id"])
        if refresh_ticks is not None and refresh_ticks > previous:
            if publication is None:
                complete.add(path)
            else:
                verify_metadata[path] = (item["Id"], publication)
    if verify_metadata:
        # Fetch metadata after observing the advance. The server changes the
        # refresh stamp during its work, so the catalog can settle later.
        catalog = jellyfin.items_by_path()
        for path, (book_id, publication) in verify_metadata.items():
            item = catalog.get(path)
            if item is not None and item["Id"] == book_id and publication_matches(item, publication):
                complete.add(path)
    return complete


def reconcile(writer, jellyfin, *, wait_seconds=90, poll_seconds=3):
    pending = writer.snapshot()["entries"]
    if not pending:
        return 0

    try:
        jellyfin.verify_shelf()
        targets = {entry["relativePath"]: entry for entry in pending}
        baseline = {}
        existing = {}
        if any(entry["present"] for entry in pending):
            catalog = jellyfin.items_by_path()
            existing = {
                path: catalog[path]["Id"]
                for path, target in targets.items() if target["present"] and path in catalog
            }
            baseline = {
                path: jellyfin.refresh_ticks(book_id) for path, book_id in existing.items()
            }
        jellyfin.refresh()
        # A shelf scan may skip an unchanged, already indexed Book. Force
        # metadata refresh only for pending paths with a committed baseline.
        for path, book_id in existing.items():
            if baseline[path] is not None:
                try:
                    jellyfin.refresh(book_id)
                except OSError:
                    # A Book can disappear between listing it and queueing its
                    # refresh. Continue observing the rest of the batch.
                    pass
        deadline = monotonic() + wait_seconds
        while True:
            try:
                paths = observed_paths(jellyfin, targets, baseline)
            except UNAVAILABLE:
                # Changing pagination or temporary unavailability proves nothing.
                pass
            else:
                complete = [entry for entry in pending if entry["relativePath"] in paths]
                if complete:
                    acknowledge(writer, complete, "complete")
                    pending = [entry for entry in pending if entry not in complete]
                    for path in paths:
                        targets.pop(path)
                if not pending:
                    return 0
            remaining = deadline - monotonic()
            if remaining <= 0:
                break
            sleep(min(poll_seconds, remaining))
    except UNAVAILABLE:
        pass
    acknowledge(writer, pending, "failed")
    return len(pending)


def acknowledge(queue, entries, indexing):
    observations = [
        {key: entry[key] for key in ("kind", "id", "generation")} | {"indexing": indexing}
        for entry in entries
    ]
    queue.acknowledge(observations)


def maintain(queue, jellyfin, staged, logger):
    next_cleanup = 0
    while True:
        try:
            remaining = reconcile(queue, jellyfin)
            if remaining:
                logger.warning("Books indexing will retry %d outstanding entries", remaining)
        except UNAVAILABLE:
            logger.warning("Books indexing queue is unavailable")
        if monotonic() >= next_cleanup:
            try:
                with staged.lock("staging"):
                    staged.expire()
            except UNAVAILABLE:
                logger.warning("Temporary upload cleanup is unavailable")
            next_cleanup = monotonic() + 600
        sleep(12)
