# SPDX-License-Identifier: GPL-3.0-or-later

from dataclasses import replace
from hashlib import sha256
from io import BytesIO
import json
from pathlib import Path
import secrets
import shutil
import tempfile
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.parse import urlsplit
from uuid import uuid4
from xml.etree import ElementTree
from zipfile import ZIP_DEFLATED, ZipFile

from PIL import Image

from app import create_app
from config import Config
from indexing import reconcile
from jellyfin import Catalog
from staged_uploads import LIFETIME

LIBRARY = "a" * 32
ALICE = "b" * 32
BOB = "c" * 32
ADMIN = "d" * 32
ROOT = "/media/books"
TITLE = "Synthetic Shelf Test"
AUTHOR = "Sample Writer"
ISBN = "9780306406157"
UPLOAD, MANAGE, NATIVE = (secrets.token_hex(32) for _ in range(3))


def ebook(*, author=AUTHOR, body="Synthetic chapter", isbn=ISBN):
    picture = BytesIO()
    with Image.new("RGB", (50, 70), "white") as image:
        image.save(picture, "PNG")
    package = f"""
    <package xmlns="http://www.idpf.org/2007/opf" version="3.0"
             xmlns:dc="http://purl.org/dc/elements/1.1/" unique-identifier="isbn">
      <metadata>
        <dc:title>{TITLE}</dc:title>
        <dc:creator>{author}</dc:creator>
        <dc:identifier id="isbn">urn:isbn:{isbn}</dc:identifier>
        <dc:language>en</dc:language>
      </metadata>
      <manifest>
        <item id="cover" href="cover.png" media-type="image/png" properties="cover-image"/>
        <item id="chapter" href="chapter.xhtml" media-type="application/xhtml+xml"/>
      </manifest>
      <spine><itemref idref="chapter"/></spine>
    </package>"""
    output = BytesIO()
    with ZipFile(output, "w") as book:
        book.writestr("mimetype", "application/epub+zip")
        book.writestr("META-INF/container.xml", """
        <container xmlns="urn:oasis:names:tc:opendocument:xmlns:container" version="1.0">
          <rootfiles><rootfile full-path="book.opf" media-type="application/oebps-package+xml"/></rootfiles>
        </container>""")
        book.writestr("book.opf", package, ZIP_DEFLATED)
        book.writestr("chapter.xhtml", "<html xmlns='http://www.w3.org/1999/xhtml'><body><p>" + body + "</p></body></html>")
        book.writestr("cover.png", picture.getvalue())
    return output.getvalue()


class CatalogFixture(Catalog):
    def __init__(self, books):
        super().__init__("https://jellyfin.example.test", LIBRARY, ROOT, NATIVE)
        self.books = books
        self.policies = {
            ALICE: {"IsDisabled": False, "EnableAllFolders": False, "EnabledFolders": [LIBRARY]},
            BOB: {"IsDisabled": False, "EnableAllFolders": True},
            ADMIN: {"IsDisabled": False, "EnableAllFolders": True, "IsAdministrator": True},
        }
        self.locations = [ROOT]
        self.items = {}
        self.hidden = set()
        self.ticks = {}
        self.calls = []
        self.unavailable = set()
        self.advance = True

    def discover(self):
        previous = self.items
        self.items = {}
        for path in self.books.rglob("*.epub"):
            if not path.is_file():
                continue
            relative = path.relative_to(self.books)
            item_id = sha256(relative.as_posix().encode()).hexdigest()[:32]
            if item_id in previous:
                self.items[item_id] = previous[item_id]
                continue
            self.ticks.setdefault(item_id, 10)
            self.items[item_id] = self.read_item(item_id, path)

    def read_item(self, item_id, path):
        package = ElementTree.parse(path.parent / "metadata.opf")
        isbn = package.findtext(".//{*}identifier")
        return {
            "Id": item_id, "Type": "Book", "Path": f"{ROOT}/{path.relative_to(self.books).as_posix()}",
            "Name": package.findtext(".//{*}title"),
            "People": [{"Name": name.text, "Type": "Author"} for name in package.findall(".//{*}creator")],
            "ProviderIds": {"ISBN": isbn} if isbn else {},
        }

    def _open(self, method, endpoint):
        path = urlsplit(endpoint).path
        self.calls.append((method, path))
        if path in self.unavailable:
            raise OSError("isolated dependency outage")
        parts = path.strip("/").split("/")
        if method == "POST" and parts[0] == "Items" and parts[2] == "Refresh":
            item_id = parts[1]
            if item_id == LIBRARY:
                self.discover()
            elif self.advance:
                old = self.items[item_id]
                relative = self.relative_path(old)
                self.items[item_id] = self.read_item(item_id, self.books / relative)
                self.ticks[item_id] += 1
            payload, status = None, 204
        elif path == "/Library/VirtualFolders":
            payload, status = [{"ItemId": LIBRARY, "CollectionType": "books", "Locations": self.locations}], 200
        elif path == "/Items":
            payload, status = {"Items": list(self.items.values()), "TotalRecordCount": len(self.items)}, 200
        elif len(parts) == 2 and parts[0] == "Users" and parts[1] in self.policies:
            payload, status = {"Id": parts[1], "Policy": self.policies[parts[1]]}, 200
        elif len(parts) == 4 and parts[0] == "Users" and parts[2] == "Items" and parts[3] in self.items and (
                parts[1], parts[3]) not in self.hidden:
            payload, status = self.items[parts[3]], 200
        elif len(parts) == 3 and parts[0] == "BooksManagement" and parts[1] in self.ticks:
            payload, status = {"bookId": parts[1], "refreshTicks": self.ticks[parts[1]]}, 200
        else:
            raise HTTPError(endpoint, 404, "Unavailable", {}, None)
        response = BytesIO(json.dumps(payload).encode())
        response.status = status
        return response


class BackendTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.storage = Path(temporary.name) / "storage"
        self.books = self.storage / "Books"
        for directory in (self.books, self.storage / "stage", self.storage / "trash"):
            directory.mkdir(parents=True)
        state = Path(temporary.name) / "state"
        state.mkdir()
        self.config = Config("https://jellyfin.example.test", LIBRARY, ROOT, NATIVE, UPLOAD, MANAGE,
                             frozenset((ALICE, BOB)), frozenset((ALICE, BOB)),
                             self.storage, state)
        self.catalog = CatalogFixture(self.books)
        self.app = create_app(self.config, catalog=self.catalog)
        self.app.testing = True
        self.client = self.app.test_client()
        self.backend = self.app.extensions["books_backend"]

    @staticmethod
    def headers(token=UPLOAD, actor=ALICE):
        return {"Authorization": f"Bearer {token}", "X-Jellyfin-User": actor}

    def stage(self, data=None, *, actor=ALICE, key=None, filename="synthetic.epub", **manual):
        if data is None:
            data = ebook()
        return self.client.post("/v1/uploads", data={
            "idempotencyKey": key or str(uuid4()), "book": (BytesIO(data), filename), **manual,
        }, headers=self.headers(actor=actor))

    def verify_index(self):
        self.assertEqual(reconcile(self.backend.queue, self.catalog, wait_seconds=0), 0)

    def test_scoped_credentials_and_fresh_grants(self):
        upload = "/v1/uploads/capabilities"
        management = "/v1/library/capabilities"
        for path, token in ((upload, MANAGE), (management, UPLOAD), (upload, NATIVE)):
            denied = self.client.get(path, headers=self.headers(token))
            self.assertEqual(denied.status_code, 401)
            self.assertEqual(denied.headers["Cache-Control"], "private, no-store")
        self.assertEqual(self.catalog.calls, [])
        stale = self.client.get(upload, headers={"Authorization": f"Bearer {UPLOAD}", "X-Other-User": ALICE})
        self.assertEqual(stale.status_code, 400)
        self.assertEqual(self.client.get(upload, headers=self.headers()).json, {"capabilities": ["books.upload"]})
        self.assertEqual(self.client.get(management, headers=self.headers(MANAGE)).json,
                         {"capabilities": ["books.upload", "books.manage"]})
        self.assertEqual(self.client.get(upload, headers=self.headers(actor=ADMIN)).status_code, 403)
        self.catalog.policies[ALICE]["EnabledFolders"] = []
        self.assertEqual(self.client.get(upload, headers=self.headers()).status_code, 403)
        self.catalog.policies[ALICE].update(EnabledFolders=[LIBRARY], IsDisabled=True)
        self.assertEqual(self.client.get(management, headers=self.headers(MANAGE)).status_code, 403)
        self.catalog.policies[ALICE]["IsDisabled"] = False
        self.catalog.unavailable.add("/Users/" + ALICE)
        self.assertEqual(self.client.get(upload, headers=self.headers()).status_code, 503)

    def test_upload_storage_admin_check_and_drift(self):
        route = "/v1/library/upload-storage?libraryId=" + LIBRARY
        self.assertEqual(self.client.get(route, headers=self.headers()).status_code, 401)
        self.assertEqual(self.client.get(route, headers=self.headers(MANAGE)).status_code, 403)
        result = self.client.get(route, headers=self.headers(MANAGE, ADMIN))
        self.assertEqual(result.json, {"libraryId": LIBRARY, "catalogMappingMatches": True,
                                       "gatewayReadable": True, "writerReady": True})
        self.catalog.locations.append("/elsewhere")
        denied = self.client.get(route, headers=self.headers(MANAGE, ADMIN))
        self.assertEqual((denied.status_code, denied.json), (409, {"error": "storage_mapping_mismatch"}))
        self.assertEqual(self.stage().status_code, 409)
        self.assertEqual(list(self.books.iterdir()), [])

    def test_upload_review_cover_ownership_and_reconciliation(self):
        data = ebook(author="")
        key = str(uuid4())
        response = self.stage(data, key=key)
        self.assertEqual(response.status_code, 200)
        result = response.json
        self.assertEqual(result["status"], "needs_review")
        upload = "/v1/uploads/" + result["uploadId"]
        self.assertEqual(self.stage(data, key=key).json["uploadId"], result["uploadId"])
        self.assertEqual(self.stage(ebook(), key=key).status_code, 409)
        self.assertEqual(self.client.get(upload, headers=self.headers(actor=BOB)).status_code, 404)
        self.assertEqual(self.client.get(upload + "/cover", headers=self.headers(actor=BOB)).status_code, 404)
        cover = self.client.get(upload + "/cover", headers=self.headers())
        self.assertEqual(cover.content_type, "image/jpeg")
        self.assertTrue(cover.data.startswith(b"\xff\xd8"))
        commit = {"idempotencyKey": str(uuid4()), "manual": {"author": AUTHOR}}
        written = self.client.post(upload + "/commit", json=commit, headers=self.headers())
        self.assertEqual(written.status_code, 200)
        self.assertEqual((written.json["status"], written.json["indexing"]), ("submitted", "pending"))
        self.assertNotIn("existingItemId", written.json)
        saved, = self.books.rglob("*.epub")
        self.assertEqual(saved.read_bytes(), data)
        self.verify_index()
        replay = self.client.post(upload + "/commit", json=commit, headers=self.headers()).json
        self.assertEqual(replay["indexing"], "complete")
        book_id = replay["existingItemId"]
        self.catalog.hidden.add((ALICE, book_id))
        self.assertNotIn("existingItemId", self.client.get(upload, headers=self.headers()).json)
        duplicate = self.stage(data).json
        self.assertEqual({k:v for k,v in duplicate.items() if k != "uploadId"},
                         {"status": "submitted", "indexing": "pending"})
        self.catalog.hidden.clear()
        self.assertEqual(self.client.get("/v1/uploads/" + duplicate["uploadId"], headers=self.headers()).json["status"],
                         "already_in_library")
        self.catalog.policies[ALICE]["IsDisabled"] = True
        self.assertEqual(self.client.post(upload + "/commit", json=commit, headers=self.headers()).status_code, 403)

    def test_probable_duplicate_requires_current_visible_candidate(self):
        original = self.stage().json
        self.assertEqual(original["status"], "submitted")
        self.verify_index()
        book_id, = self.catalog.items
        self.catalog.hidden.add((ALICE, book_id))
        hidden = self.stage(ebook(body="Changed chapter"))
        self.assertEqual(hidden.status_code, 200)
        self.assertEqual({k:v for k,v in hidden.json.items() if k != "uploadId"},
                         {"status": "submitted", "indexing": "pending"})
        self.assertEqual(len(list(self.books.rglob("*.epub"))), 2)
        self.catalog.hidden.clear()
        staged = self.stage(ebook(body="Different chapter"))
        self.assertEqual(staged.json["status"], "needs_review")
        self.assertEqual(staged.json["probableMatches"][0]["itemId"], book_id)
        commit = "/v1/uploads/" + staged.json["uploadId"] + "/commit"
        rejected = self.client.post(commit, headers=self.headers(),
                                    json={"idempotencyKey": str(uuid4()), "manual": {}})
        self.assertEqual((rejected.status_code, rejected.json["error"]), (409, "probable_duplicate"))
        self.catalog.hidden.add((ALICE, book_id))
        confirmed = self.client.post(commit, headers=self.headers(),
                                     json={"idempotencyKey": str(uuid4()), "manual": {}, "keepBoth": True})
        self.assertEqual(confirmed.json["status"], "submitted")
        self.assertEqual(len(list(self.books.rglob("*.epub"))), 3)

    def test_catalog_outage_does_not_publish_probable_duplicate(self):
        self.catalog.unavailable.add("/Items")
        result = self.stage()
        self.assertEqual((result.status_code, result.json), (503, {"error": "unavailable"}))
        self.assertEqual(list(self.books.iterdir()), [])

    def test_existing_path_requires_targeted_refresh_and_fresh_metadata(self):
        result = self.stage().json
        self.catalog.discover()
        book_id, = self.catalog.items
        self.catalog.items[book_id]["Name"] = "Stale title"
        self.catalog.advance = False
        remaining = reconcile(self.backend.queue, self.catalog, wait_seconds=0)
        self.assertEqual(remaining, 1)
        self.assertIn(("POST", f"/Items/{book_id}/Refresh"), self.catalog.calls)
        upload = "/v1/uploads/" + result["uploadId"]
        self.assertEqual(self.client.get(upload, headers=self.headers()).json["indexing"], "failed")
        self.catalog.advance = True
        self.verify_index()
        self.assertEqual(self.client.get(upload, headers=self.headers()).json["indexing"], "complete")
        self.assertEqual(self.catalog.items[book_id]["Name"], TITLE)

    def test_trash_restore_shared_replay_and_collision(self):
        self.assertEqual(self.stage().json["status"], "submitted")
        self.verify_index()
        book_id, = self.catalog.items
        saved, = self.books.rglob("*.epub")
        original = saved.read_bytes()
        base = f"/v1/books/{book_id}/trash"
        self.catalog.hidden.add((ALICE, book_id))
        self.assertEqual(self.client.post(base + "-preview", headers=self.headers(MANAGE), json={}).status_code, 404)
        self.catalog.hidden.clear()
        preview = self.client.post(base + "-preview", headers=self.headers(MANAGE), json={}).json
        self.assertEqual(preview["title"], TITLE)
        self.assertEqual(preview["author"], AUTHOR)
        body = {"idempotencyKey": str(uuid4()), "confirmationToken": preview["confirmationToken"]}
        retired = {"idempotencyKey": str(uuid4()), "bookId": book_id}
        settlement = "/v1/library/operations/settle-trash"
        self.assertEqual(self.client.post(settlement, headers=self.headers(), json=retired).status_code, 401)
        self.assertEqual(self.client.post(settlement, headers=self.headers(MANAGE), json=retired).json,
                         {"cancelled": True, "receipt": None})
        late = self.client.post(base, headers=self.headers(MANAGE),
                                json={**body, "idempotencyKey": retired["idempotencyKey"]})
        self.assertEqual((late.status_code, late.json["error"]), (409, "stale_confirmation"))
        self.assertTrue(saved.is_file())
        self.assertEqual(self.client.post(base, headers=self.headers(MANAGE, BOB), json=body).status_code, 409)
        trashed = self.client.post(base, headers=self.headers(MANAGE), json=body)
        self.assertEqual((trashed.status_code, trashed.json["status"]), (202, "trashed"))
        resolved = self.client.post(settlement, headers=self.headers(MANAGE),
                                    json={"idempotencyKey": body["idempotencyKey"], "bookId": book_id}).json
        self.assertFalse(resolved["cancelled"])
        self.assertEqual(resolved["receipt"]["receiptId"], trashed.json["receiptId"])
        different = self.client.post(settlement, headers=self.headers(MANAGE),
                                     json={"idempotencyKey": body["idempotencyKey"], "bookId": "e" * 32}).json
        self.assertEqual(different, {"cancelled": True, "receipt": None})
        self.assertFalse(saved.exists())
        self.verify_index()
        self.assertNotIn(book_id, self.catalog.items)
        self.assertEqual(self.client.post(base, headers=self.headers(MANAGE), json=body).status_code, 200)
        lookup = "/v1/library/operations?key=" + body["idempotencyKey"]
        self.assertEqual(self.client.get(lookup, headers=self.headers(MANAGE, BOB)).status_code, 404)
        trash = "/v1/trash/" + trashed.json["receiptId"]
        self.assertEqual(self.client.get(trash, headers=self.headers(MANAGE, BOB)).json["indexing"], "complete")
        restore = {"idempotencyKey": str(uuid4())}
        saved.parent.mkdir()
        saved.write_bytes(b"replacement")
        conflict = self.client.post(trash + "/restore", headers=self.headers(MANAGE, BOB), json=restore)
        self.assertEqual((conflict.status_code, conflict.json["error"]), (409, "restore_conflict"))
        self.assertEqual(saved.read_bytes(), b"replacement")
        saved.unlink()
        saved.parent.rmdir()
        restored = self.client.post(trash + "/restore", headers=self.headers(MANAGE, BOB), json=restore)
        self.assertEqual((restored.status_code, restored.json["status"]), (202, "restored"))
        self.assertEqual(saved.read_bytes(), original)
        self.verify_index()
        listing = self.client.get("/v1/trash", headers=self.headers(MANAGE)).json
        self.assertTrue(all(receipt["status"] == "restored" for receipt in listing["items"]))
        self.assertTrue(all("relativePath" not in receipt for receipt in listing["items"]))

    def test_trash_denies_outside_paths_and_symlinks(self):
        candidate = "e" * 32
        outside = self.storage / "elsewhere.epub"
        outside.write_bytes(ebook())
        link = self.books / "link.epub"
        link.symlink_to(outside)
        endpoint = f"/v1/books/{candidate}/trash-preview"
        for path in ("/outside/book.epub", ROOT + "/link.epub", ROOT + "/../elsewhere.epub"):
            self.catalog.items[candidate] = {"Id": candidate, "Type": "Book", "Path": path, "Name": TITLE}
            self.assertEqual(self.client.post(endpoint, headers=self.headers(MANAGE), json={}).status_code, 404)
        self.assertEqual(outside.read_bytes(), ebook())

    def test_no_scope_without_credential(self):
        client = create_app(replace(self.config, upload_key=""), catalog=self.catalog).test_client()
        self.assertEqual(client.get("/v1/uploads/capabilities", headers=self.headers()).status_code, 401)

    def test_config_requires_distinct_credentials(self):
        env = {"JELLYFIN_API_KEY": NATIVE, "BOOKS_UPLOAD_TOKEN": UPLOAD, "BOOKS_MANAGEMENT_TOKEN": UPLOAD}
        with self.assertRaisesRegex(ValueError, "distinct"):
            Config.from_env(env)

    def test_lost_receipt_after_publication_reconciles_on_read(self):
        data = ebook(author="")
        staged = self.stage(data).json
        upload = "/v1/uploads/" + staged["uploadId"]
        commit = {"idempotencyKey": str(uuid4()), "manual": {"author": AUTHOR}}
        with patch.object(self.backend.staged, "_finish_commit", side_effect=OSError("synthetic write failure")):
            failed = self.client.post(upload + "/commit", headers=self.headers(), json=commit)
        self.assertEqual(failed.status_code, 503)
        self.assertEqual(len(list(self.books.rglob("*.epub"))), 1)
        recovered = self.client.get(upload, headers=self.headers()).json
        self.assertEqual(recovered["status"], "submitted")
        replayed = self.client.post(upload + "/commit", headers=self.headers(), json=commit).json
        self.assertEqual(replayed, recovered)
        self.assertEqual(len(list(self.books.rglob("*.epub"))), 1)

    def test_expiry_removes_only_private_stage_and_retains_owner_receipt(self):
        data = ebook(author="")
        staged = self.stage(data).json
        upload = staged["uploadId"]
        with self.backend.staged.database() as db:
            created = db.execute("SELECT created FROM uploads WHERE id=?", (upload,)).fetchone()["created"]
            db.execute("UPDATE uploads SET created=? WHERE id=?", (0, upload))
        with self.backend.staged.lock("staging"):
            self.backend.staged.expire(created + LIFETIME)
        self.assertFalse((self.backend.staged.root / upload).exists())
        endpoint = "/v1/uploads/" + upload
        self.assertEqual(self.client.get(endpoint, headers=self.headers()).status_code, 410)
        self.assertEqual(self.client.get(endpoint, headers=self.headers(actor=BOB)).status_code, 404)

    @unittest.skipUnless(shutil.which("ebook-convert"), "Calibre is required for conversion")
    def test_converts_reviewed_text_to_epub_with_original_identity(self):
        source = b"A synthetic plaintext chapter for testing the converter."
        receipt = self.stage(source, filename="chapter.txt", title="Conversion Test", author=AUTHOR, kind="book")
        self.assertEqual((receipt.status_code, receipt.json["status"]), (200, "submitted"))
        stored, = self.books.rglob("*.epub")
        with ZipFile(stored) as book:
            self.assertEqual(book.read("mimetype"), b"application/epub+zip")
        repeated = self.stage(source, filename="chapter.txt", title="Conversion Test", author=AUTHOR, kind="book")
        self.assertEqual(repeated.json["status"], "submitted")
        self.assertEqual(list(self.books.rglob("*.epub")), [stored])

    @unittest.skipUnless(shutil.which("pdftoppm"), "Poppler is required for PDF previews")
    def test_previews_pdf_requiring_review(self):
        source = bytearray(b"%PDF-1.4\n")
        objects = [
            b"<< /Type /Catalog /Pages 2 0 R >>",
            b"<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 150] /Contents 4 0 R >>",
            b"<< /Length 0 >>\nstream\nendstream",
        ]
        offsets = []
        for index, entry in enumerate(objects, 1):
            offsets.append(len(source))
            source += f"{index} 0 obj\n".encode() + entry + b"\nendobj\n"
        crossref = len(source)
        source += b"xref\n0 5\n0000000000 65535 f \n"
        for offset in offsets:
            source += f"{offset:010} 00000 n \n".encode()
        source += f"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{crossref}\n%%EOF\n".encode()
        staged = self.stage(bytes(source), filename="synthetic.pdf").json
        self.assertEqual(staged["status"], "needs_review")
        preview = self.client.get(f"/v1/uploads/{staged['uploadId']}/cover", headers=self.headers())
        self.assertEqual((preview.status_code, preview.content_type), (200, "image/jpeg"))
        self.assertTrue(preview.data.startswith(b"\xff\xd8"))
