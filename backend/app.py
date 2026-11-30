# SPDX-License-Identifier: GPL-3.0-or-later
"""Private, plugin-facing API and the only Books writer."""

from hmac import compare_digest
import logging
import sqlite3
from threading import Thread

from flask import Flask, g, request
from werkzeug.exceptions import HTTPException

from config import Config
from indexing import maintain
from indexing_queue import IndexingQueue
from jellyfin import Catalog
from library_operations import LibraryOperations, OperationError, book_id
from library_writer import LibraryWriter, WriterConflict
from management import management
from staged_uploads import MAX_BYTES, StagedUploads, UploadError
from uploads import uploads


class Backend:
    def __init__(self, config, catalog):
        self.config = config
        self.catalog = catalog
        self.grants = {"books.upload": config.upload_users, "books.manage": config.management_users}
        books, stage, trash = (config.storage / name for name in ("Books", "stage", "trash"))
        roots = (books, stage, trash, config.state)
        if any(root.is_symlink() or not root.is_dir() for root in roots):
            raise ValueError("create the Books, stage, trash and state directories before starting")
        if config.state.resolve().is_relative_to(config.storage.resolve()):
            raise ValueError("keep writer state outside the shared storage directory")
        self.writer = LibraryWriter(books, stage, config.state)
        self.operations = LibraryOperations(self.writer, trash)
        self.writer.reconcile_storage = self.operations.reconcile_locked
        self.staged = StagedUploads(config.state / "uploads")
        self.queue = IndexingQueue(self.operations)

    def capabilities(self, actor):
        enabled = {"books.upload": self.config.upload_key, "books.manage": self.config.management_key}
        return [name for name, users in self.grants.items() if enabled[name] and actor in users]


def create_app(config=None, *, catalog=None, start_indexer=False):
    config = Config.from_env() if config is None else config
    catalog = Catalog(config.url, config.library_id, config.catalog_root, config.jellyfin_key) if catalog is None else catalog
    service = Backend(config, catalog)
    app = Flask(__name__)
    app.extensions["books_backend"] = service
    app.config.update(MAX_CONTENT_LENGTH=8192, MAX_FORM_MEMORY_SIZE=128 * 1024, MAX_FORM_PARTS=8)
    app.register_blueprint(uploads, url_prefix="/v1")
    app.register_blueprint(management)

    @app.before_request
    def authorize():
        scope = request.blueprint
        if scope not in {"uploads", "management"}:
            return
        secret = config.upload_key if scope == "uploads" else config.management_key
        presented = request.headers.get("Authorization", "").encode()
        if not secret or not compare_digest(presented, f"Bearer {secret}".encode()):
            raise OperationError("unauthorized", 401)
        g.actor = book_id(request.headers.get("X-Jellyfin-User"))
        if request.endpoint == "management.settle_trash":
            # The trusted plugin can retire a previously accepted key even
            # after its actor loses access. This route cannot start a move.
            catalog.require_mapping()
        elif request.endpoint == "management.upload_storage":
            policy = catalog.policy(g.actor)
            if policy.get("IsAdministrator") is not True:
                raise OperationError("forbidden", 403)
        else:
            policy = catalog.policy(g.actor)
            granted = service.capabilities(g.actor)
            required = "books.upload" if scope == "uploads" else "books.manage"
            allowed = bool(granted) if request.endpoint == "management.capabilities" else required in granted
            if not allowed or not catalog.can_access_shelf(policy):
                raise OperationError("forbidden", 403)
            catalog.require_mapping()

        if request.endpoint == "uploads.stage":
            request.max_content_length = MAX_BYTES + 1024**2
        if request.content_length and request.content_length > request.max_content_length:
            if request.endpoint == "uploads.stage":
                raise OperationError("too_large", 413)
            raise OperationError("invalid_request", 400)
        if request.method in {"GET", "HEAD"} and request.get_data():
            raise OperationError("invalid_request", 400)
        if scope == "uploads" and request.args:
            raise OperationError("invalid_request", 400)

    @app.after_request
    def no_cache(response):
        response.headers["Cache-Control"] = "private, no-store"
        return response

    @app.errorhandler(OperationError)
    @app.errorhandler(UploadError)
    def rejected(error):
        payload = {"error": error.code}
        if getattr(error, "matches", None):
            payload["probableMatches"] = error.matches
        return payload, error.status

    @app.errorhandler(WriterConflict)
    def conflict(_):
        return {"error": "reconciliation_required"}, 409

    @app.errorhandler(OSError)
    @app.errorhandler(sqlite3.OperationalError)
    def storage_unavailable(_):
        return {"error": "unavailable"}, 503

    @app.errorhandler(HTTPException)
    def http_error(error):
        if error.code in {400, 413, 415}:
            if request.endpoint == "uploads.stage" and error.code == 413:
                return {"error": "too_large"}, 413
            return {"error": "invalid_request"}, 400
        return {"error": "unavailable"}, error.code

    if start_indexer:
        logger = logging.getLogger("gunicorn.error")
        Thread(target=maintain, args=(service.queue, catalog, service.staged, logger),
               name="books-indexer", daemon=True).start()
    return app
