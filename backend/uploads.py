# SPDX-License-Identifier: GPL-3.0-or-later
"""Authenticated per-file upload review, commit and retry endpoints."""
from dataclasses import asdict
from functools import partial
from io import BytesIO
import json
from pathlib import Path
import subprocess
import tempfile
from xml.etree.ElementTree import ParseError
from zipfile import BadZipFile, ZipFile

from flask import Blueprint, Response, current_app, g, request

from identification.local import identify_staged as identify
from library_operations import OperationError
from library_writer import ImportReceipt, WriterConflict
from staged_uploads import UploadError, identifier

uploads = Blueprint('uploads', __name__)


def backend():
    return current_app.extensions["books_backend"]


def storage():
    return backend().staged


def probable_matches(publication):
    service = backend()
    return service.catalog.probable_matches(g.actor, service.writer.books, publication)


def commit_source(source, publication, scoped_key, *, keep_both=False):
    def reviewed_identity(_):
        matches = probable_matches(publication)
        if matches and not keep_both:
            raise UploadError(409, "probable_duplicate", matches=matches)
        return publication

    try:
        service = backend().writer
        # The lazy review check runs only after the writer rules out an exact repeat.
        try:
            receipt = service.import_with_intent(source, reviewed_identity, scoped_key,
                                                 request_intent=publication, keep_both=keep_both)
        except WriterConflict as error:
            if str(error) != "probable_duplicate" or keep_both:
                raise
            # Recheck the actor's visible candidates under the writer lock.
            # If there is nothing they can review, preserve both distinct files.
            receipt = service.import_with_intent(source, reviewed_identity, scoped_key,
                                                 request_intent=publication, keep_both=True)
        return asdict(receipt)
    except (UploadError, OperationError):
        raise
    except WriterConflict as exc:
        raise UploadError(409, str(exc)) from None
    except (ValueError, KeyError, BadZipFile, ParseError, subprocess.TimeoutExpired) as exc:
        raise UploadError(422, "review_required" if str(exc) == "needs_review" else "invalid_book") from None
    except OSError:
        raise UploadError(503, "unavailable") from None


def lookup_source(scoped_key):
    try:
        service = backend().writer
        receipt = service.lookup_import(scoped_key)
        return asdict(receipt) if receipt else None
    except WriterConflict as error:
        if str(error) == "placement_conflict":
            return None
        raise UploadError(503, "unavailable") from None


def enrich_receipt(result):
    if result["status"] == "needs_review":
        reviewed = storage().reviewed_publication(g.actor, result["uploadId"])
        matches = probable_matches(reviewed or result["publication"])
        return dict(result, probableMatches=matches) if matches else result
    if result["status"] not in {"imported", "already_in_library"} or not result.get("copy"):
        return result

    row = storage().row(g.actor, result["uploadId"])
    receipt = ImportReceipt(**json.loads(row["result"]))
    service = backend()
    submitted = {"uploadId": result["uploadId"], "status": "submitted", "indexing": "pending"}
    indexing = result.get("indexing")
    if indexing not in {"complete", "failed"} or not service.writer.matches_current_copy(receipt):
        return submitted

    # A placement token is useful only while the exact publishing generation
    # is still present. A proxy/catalog outage cannot undo a completed write.
    try:
        visible = next(service.catalog.visible_books(g.actor, service.writer.books, receipt.relative_path), None)
    except OperationError as error:
        if error.status != 503:
            raise
        visible = None
    if visible and service.writer.matches_current_copy(receipt):
        if indexing == "failed":
            return dict(submitted, indexing="failed")
        return dict(result, existingItemId=visible[1]["Id"])
    return submitted


@uploads.get("/uploads/capabilities")
def upload_capabilities():
    return {"capabilities": ["books.upload"]}


@uploads.post("/uploads")
def stage():
    files = request.files.getlist("book")
    fields = {"idempotencyKey", "title", "author", "kind"}
    if (len(files) != 1 or not files[0].filename or request.files.keys() != {"book"}
            or not request.form.keys() <= fields
            or any(len(values) != 1 for _, values in request.form.lists())):
        raise UploadError(400, "invalid_request")
    store = storage()
    key = request.form.get("idempotencyKey")
    manual = {field: request.form[field] for field in ("title", "author", "kind") if field in request.form}
    result = store.stage(g.actor, key, files[0].filename, files[0].stream, identify, manual,
                         lookup=lookup_source)
    if result["status"] == "needs_review":
        try:
            result = store.commit(g.actor, result["uploadId"], key, {}, identify, commit_source,
                                  permit_duplicate_check=True, lookup=lookup_source)
        except UploadError as error:
            if error.code == "probable_duplicate":
                return dict(result, probableMatches=error.matches)
            if error.code != "review_required":
                raise
    return enrich_receipt(result)


@uploads.get("/uploads/<upload>")
def get_upload(upload):
    return enrich_receipt(storage().get(g.actor, upload, lookup=lookup_source))


@uploads.post("/uploads/<upload>/commit")
def commit(upload):
    if not request.is_json or not request.content_length or request.content_length > 8192:
        raise UploadError(400, "invalid_request")
    data = request.get_json(silent=True)
    required = {"idempotencyKey", "manual"}
    if not isinstance(data, dict) or not required <= data.keys() <= required | {"keepBoth"}:
        raise UploadError(400, "invalid_request")
    keep_both = data.get("keepBoth", False)
    result = storage().commit(g.actor, upload, data["idempotencyKey"], data["manual"], identify,
                              partial(commit_source, keep_both=keep_both), permit_duplicate_check=True,
                              keep_both=keep_both, lookup=lookup_source)
    return enrich_receipt(result)


MAX_PREVIEW_BYTES = 2 * 1024 * 1024


def pdf_preview(source):
    with tempfile.TemporaryDirectory(prefix="books-upload-cover-") as work:
        target = Path(work) / "cover"
        subprocess.run(
            ["pdftoppm", "-f", "1", "-l", "1", "-singlefile", "-scale-to", "800", "-jpeg", str(source), str(target)],
            check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=15,
        )
        with target.with_suffix(".jpg").open("rb") as image:
            return image.read(MAX_PREVIEW_BYTES + 1)


def epub_preview(source):
    from PIL import Image, ImageOps
    from identification.front import cover_image
    from identification.local import epub_package

    with ZipFile(source) as archive:
        name, package = epub_package(archive)
        items = {item.get("id"): item for item in package.findall(".//{*}manifest/{*}item")}
        legacy = package.find("./{*}metadata/{*}meta[@name='cover']")
        selected = cover_image(archive, name, items, legacy.get("content") if legacy is not None else None)
    if selected is None:
        return b""

    _, contents = selected
    try:
        with Image.open(BytesIO(contents), formats=("JPEG", "PNG", "WEBP")) as image:
            if image.width * image.height > 16_000_000:
                return b""
            ImageOps.exif_transpose(image, in_place=True)
            image.thumbnail((800, 800))
            with image.convert("RGB") as rgb, BytesIO() as preview:
                rgb.save(preview, "JPEG")
                return preview.getvalue()
    except Image.DecompressionBombError:
        return b""


@uploads.get("/uploads/<upload>/cover")
def cover(upload):
    store = storage()
    identifier(upload)
    with store.lock(upload):
        row = store.row(g.actor, upload)
        source = store.root / upload / row["filename"]
        if not source.is_file() or source.is_symlink():
            raise UploadError(404, "unavailable")
        preview = {".pdf": pdf_preview, ".epub": epub_preview}.get(source.suffix.lower())
        if preview is None:
            raise UploadError(404, "unavailable")

        try:
            data = preview(source)
        except (OSError, subprocess.SubprocessError, BadZipFile, ParseError, ValueError, KeyError, RuntimeError):
            raise UploadError(404, "unavailable") from None
        if len(data) > MAX_PREVIEW_BYTES or not data.startswith(b"\xff\xd8"):
            raise UploadError(404, "unavailable")
        return Response(data, mimetype="image/jpeg")
