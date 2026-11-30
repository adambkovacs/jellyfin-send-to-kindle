# SPDX-License-Identifier: GPL-3.0-or-later
"""Deployment configuration for one Books library."""

from dataclasses import dataclass
import os
from pathlib import Path, PurePosixPath
import re

from indexing import ITEM_ID

TOKEN = re.compile(r"[A-Za-z0-9_-]{32,256}")


def credential(env, name):
    value = env.get(name, "")
    source = env.get(name + "_FILE")
    if source:
        if value:
            raise ValueError(f"set only {name} or {name}_FILE")
        with Path(source).open(encoding="ascii") as file:
            value = file.read(258).rstrip("\r\n")
    if value and TOKEN.fullmatch(value) is None:
        raise ValueError(f"invalid {name}")
    return value


def grants(value, name):
    users = value.split(",") if value else []
    if any(ITEM_ID.fullmatch(user) is None for user in users):
        raise ValueError(f"invalid Jellyfin user ID in {name}")
    return frozenset(users)


@dataclass(frozen=True)
class Config:
    url: str
    library_id: str
    catalog_root: str
    jellyfin_key: str
    upload_key: str
    management_key: str
    upload_users: frozenset
    management_users: frozenset
    storage: Path
    state: Path

    @classmethod
    def from_env(cls, env=None):
        env = os.environ if env is None else env
        key = credential(env, "JELLYFIN_API_KEY")
        upload = credential(env, "BOOKS_UPLOAD_TOKEN")
        management = credential(env, "BOOKS_MANAGEMENT_TOKEN")
        secrets = [secret for secret in (key, upload, management) if secret]
        if not key or len(secrets) != len(set(secrets)):
            raise ValueError("configure a Jellyfin API key and distinct service credentials")
        library_id = env["JELLYFIN_BOOKS_LIBRARY_ID"]
        catalog_root = env["JELLYFIN_BOOKS_ROOT"]
        root = PurePosixPath(catalog_root)
        if (ITEM_ID.fullmatch(library_id) is None or not root.is_absolute() or root.anchor != "/"
                or root == PurePosixPath("/") or ".." in root.parts or str(root) != catalog_root):
            raise ValueError("configure one Jellyfin Books library ID and canonical absolute path")
        return cls(
            env["JELLYFIN_URL"], library_id, catalog_root, key, upload, management,
            grants(env.get("BOOKS_UPLOAD_USERS", ""), "BOOKS_UPLOAD_USERS"),
            grants(env.get("BOOKS_MANAGEMENT_USERS", ""), "BOOKS_MANAGEMENT_USERS"),
            Path(env.get("BOOKS_STORAGE", "/shelf")), Path(env.get("BOOKS_STATE", "/state")),
        )
