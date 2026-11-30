# SPDX-License-Identifier: GPL-3.0-or-later
"""Read an accepted publication from the current writer-authored import bundle."""

from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import stat

from .catalog import normalize
from .local import KINDS, identifier, isbn13

IMPORT_MARKER = ".jellyfin-book-import.json"
MAX_MARKER_BYTES = 1024**2


def is_publication(value):
    return (
        isinstance(value, dict) and value.get("status") == "identified"
        and isinstance(value.get("title"), str) and bool(value["title"].strip())
        and isinstance(value.get("authors"), list)
        and all(isinstance(name, str) and name.strip() for name in value["authors"])
        and isinstance(value.get("kind"), str) and value["kind"] in KINDS - {"unknown"}
        and isinstance(value.get("identifiers"), dict)
        and all(isinstance(key, str) and isinstance(item, str) for key, item in value["identifiers"].items())
        and isinstance(value.get("evidence"), list)
        and isinstance(value.get("conflicts"), list) and not value["conflicts"]
        and "related_work" in value
    )


def strong_identifiers(publication):
    result = {}
    for scheme in ("isbn", "doi", "asin"):
        value = publication.get("identifiers", {}).get(scheme)
        if value and (parsed := identifier(value, scheme)) and parsed[0] == scheme:
            result[scheme] = isbn13(parsed[1]) if scheme == "isbn" else parsed[1]
    return result


def match_key(publication):
    """Return publication kind, credited authors, and strong identifiers."""
    if not is_publication(publication):
        return None
    identifiers = strong_identifiers(publication)
    authors = {normalize(name) for name in publication["authors"]} - {"", "unknown", "unknown author"}
    if not identifiers or not authors:
        return None
    return publication["kind"], frozenset(authors), identifiers


@contextmanager
def regular_file(path):
    flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
    fd = os.open(path, flags)
    with os.fdopen(fd, "rb") as stream:
        if not stat.S_ISREG(os.fstat(stream.fileno()).st_mode):
            raise ValueError("not a regular import file")
        yield stream


def fingerprint(info):
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns


def read(path, *, expected_operation=None, expected_sha256=None):
    """Return accepted identity only while its writer marker and media still agree."""
    path = Path(path)
    marker_path = path.parent / IMPORT_MARKER
    try:
        if ".." in path.parts or any(parent.is_symlink() for parent in path.parents):
            return None
        with regular_file(marker_path) as marker_file:
            marker_stat = fingerprint(os.fstat(marker_file.fileno()))
            raw = marker_file.read(MAX_MARKER_BYTES + 1)
        if len(raw) > MAX_MARKER_BYTES:
            return None
        marker = json.loads(raw)
        if not isinstance(marker, dict) or marker.get("media") != path.name:
            return None
        stored = marker.get("stored")
        operation = marker.get("operation")
        publication = marker.get("publication")
        if (not isinstance(stored, str) or not re.fullmatch("[a-f0-9]{64}", stored)
                or not isinstance(operation, str) or not re.fullmatch("[a-f0-9]{32}", operation)
                or (expected_operation is not None and operation != expected_operation)
                or (expected_sha256 is not None and stored != expected_sha256)
                or not is_publication(publication)):
            return None
        with regular_file(path) as media:
            media_stat = fingerprint(os.fstat(media.fileno()))
            if hashlib.file_digest(media, "sha256").hexdigest() != stored:
                return None
        if (fingerprint(path.lstat()) != media_stat or fingerprint(marker_path.lstat()) != marker_stat):
            return None
        return publication
    except (OSError, ValueError):
        return None
