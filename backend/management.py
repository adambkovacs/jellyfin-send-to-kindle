# SPDX-License-Identifier: GPL-3.0-or-later
"""Books storage diagnostics and recoverable Trash operations."""

import os

from flask import Blueprint, g, request

from library_operations import OperationError, book_id, uuid4_string
from library_writer import require_same_mount
from uploads import backend

management = Blueprint("management", __name__)


def body(*fields):
    values = request.get_json(silent=True)
    if (request.args or not isinstance(values, dict) or values.keys() != set(fields)
            or any(not isinstance(value, str) for value in values.values())):
        raise OperationError("invalid_request", 400)
    return values


def query(name, *, required=False, validate=uuid4_string):
    if set(request.args) == {name} and len(request.args.getlist(name)) == 1:
        return validate(request.args[name])
    if required or request.args:
        raise OperationError("invalid_request", 400)
    return None


def label(value, limit=512):
    if not isinstance(value, str):
        return ""
    return value.strip()[:limit]


@management.get("/v1/library/capabilities")
def capabilities():
    return {"capabilities": backend().capabilities(g.actor)}


@management.get("/v1/library/upload-storage")
def upload_storage():
    service = backend()
    selected = query("libraryId", required=True, validate=book_id)
    if selected != service.catalog.shelf:
        raise OperationError("storage_mapping_mismatch", 409)
    service.catalog.require_mapping()
    roots = (service.writer.books, service.writer.stage, service.operations.trash_root)
    if any(root.is_symlink() or not root.is_dir()
           or not os.access(root, os.R_OK | os.W_OK | os.X_OK) for root in roots):
        raise OperationError("unavailable", 503)
    require_same_mount(*roots)
    return {"libraryId": selected, "catalogMappingMatches": True, "gatewayReadable": True, "writerReady": True}


@management.post("/v1/books/<book>/trash-preview")
def preview(book):
    body()
    service = backend()
    path, item = service.catalog.resolve(g.actor, book_id(book), service.writer.books)
    people = item.get("People") or []
    authors = ", ".join(
        label(person.get("Name")) for person in people
        if isinstance(person, dict) and person.get("Type") == "Author"
    ) if isinstance(people, list) else ""
    return service.operations.preview(g.actor, book, path.relative_to(service.writer.books).as_posix(),
                                      label(item.get("Name")) or path.stem, label(authors))


@management.post("/v1/books/<book>/trash")
def trash(book):
    values = body("confirmationToken", "idempotencyKey")
    token, key = values["confirmationToken"], uuid4_string(values["idempotencyKey"])
    if not 1 <= len(token) <= 256:
        raise OperationError("invalid_request", 400)
    book_id(book)
    service = backend()
    try:
        service.operations.lookup(g.actor, key)
    except OperationError as error:
        if error.status != 404:
            raise
    else:
        # After a successful move the original Book may already be gone from
        # Jellyfin. The writer checks the exact book and confirmation binding.
        return service.operations.trash(g.actor, book, token, key)
    path, _ = service.catalog.resolve(g.actor, book, service.writer.books)
    return service.operations.trash(g.actor, book, token, key, path.relative_to(service.writer.books).as_posix())


@management.get("/v1/trash")
def list_trash():
    return backend().operations.list(query("cursor"))


@management.get("/v1/trash/<receipt>")
def get_trash(receipt):
    if request.args:
        raise OperationError("invalid_request", 400)
    return backend().operations.get(uuid4_string(receipt))


@management.get("/v1/library/operations")
def lookup():
    return backend().operations.lookup(g.actor, query("key", required=True))


@management.post("/v1/library/operations/settle-trash")
def settle_trash():
    values = body("bookId", "idempotencyKey")
    return backend().operations.settle_trash(g.actor, book_id(values["bookId"]),
                                              uuid4_string(values["idempotencyKey"]))


@management.post("/v1/trash/<receipt>/restore")
def restore(receipt):
    values = body("idempotencyKey")
    return backend().operations.restore(g.actor, uuid4_string(receipt), uuid4_string(values["idempotencyKey"]))
