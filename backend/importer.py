# SPDX-License-Identifier: GPL-3.0-or-later
"""Import EPUB, PDF, and DRM-free books or documents into Jellyfin Books."""
import hashlib
import os
from pathlib import Path, PurePosixPath
import posixpath
import re
import shutil
import subprocess
import tempfile
import unicodedata
from contextlib import contextmanager
from typing import NamedTuple
import xml.etree.ElementTree as ET
from urllib.parse import unquote, urlsplit
from zipfile import BadZipFile, ZipFile

OPF = 'http://www.idpf.org/2007/opf'
DC = 'http://purl.org/dc/elements/1.1/'
OCF = 'urn:oasis:names:tc:opendocument:xmlns:container'
XMLENC = 'http://www.w3.org/2001/04/xmlenc#'
MAX_EPUB_ENTRIES = 20_000
MAX_EPUB_EXPANDED_BYTES = 512 * 1024**2
DIRECT_FORMATS = {'.epub', '.pdf'}
CONVERT_FORMATS = {'.azw', '.azw3', '.mobi', '.docx', '.fb2', '.odt', '.rtf', '.txt'}
CONVERSION_RECEIPT = '.jellyfin-book-import.json'
FONT_OBFUSCATION_METHODS = {
    'http://www.idpf.org/2008/embedding',
    'http://ns.adobe.com/pdf/enc#RC',
}
FONT_MEDIA_TYPES = {
    'font/otf', 'font/ttf', 'font/woff', 'font/woff2', 'font/sfnt',
    'application/font-sfnt', 'application/font-woff',
    'application/vnd.ms-opentype', 'application/x-font-ttf',
    'application/x-font-opentype', 'application/x-font-otf',
}


def safe_name(value):
    value = unicodedata.normalize('NFC', value)
    value = re.sub(r'[<>:"/\\|?*\x00-\x1f\x7f]', ' ', value)
    value = ' '.join(value.split()).strip(' .')
    value = value.encode('utf-8')[:180].decode('utf-8', 'ignore').rstrip(' .')
    if not value:
        raise ValueError('title or author has no usable filename characters')
    if re.fullmatch(r'(?i:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?', value):
        value = '_' + value
    return value


def epub_resource_path(uri, base=''):
    reference = urlsplit(uri)
    if reference.scheme or reference.netloc or reference.query or reference.fragment:
        return None
    path = unquote(reference.path)
    if not path or path.startswith('/') or '\\' in path:
        return None
    resolved = posixpath.normpath(posixpath.join(base, path))
    return None if resolved in {'.', '..'} or resolved.startswith('../') else resolved


def validate_font_obfuscation(book, package, package_path):
    with book.open('META-INF/encryption.xml') as file:
        descriptor = ET.parse(file).getroot()
    encrypted_data = f'{{{XMLENC}}}EncryptedData'
    method_tag = f'{{{XMLENC}}}EncryptionMethod'
    cipher_data = f'{{{XMLENC}}}CipherData'
    reference_tag = f'{{{XMLENC}}}CipherReference'
    unsupported = 'EPUB declares DRM or unsupported encryption'
    if descriptor.tag != f'{{{OCF}}}encryption' or not len(descriptor):
        raise ValueError(unsupported)

    manifest = package.findall(f'{{{OPF}}}manifest/{{{OPF}}}item')
    package_folder = posixpath.dirname(package_path)
    fonts = {
        epub_resource_path(item.get('href', ''), package_folder)
        for item in manifest
        if item.get('media-type') in FONT_MEDIA_TYPES
    }
    for entry in descriptor:
        if entry.tag != encrypted_data or sorted(child.tag for child in entry) != sorted((method_tag, cipher_data)):
            raise ValueError(unsupported)
        method = entry.find(method_tag)
        cipher = entry.find(cipher_data)
        if len(method) or method.get('Algorithm') not in FONT_OBFUSCATION_METHODS:
            raise ValueError(unsupported)
        if len(cipher) != 1 or cipher[0].tag != reference_tag or len(cipher[0]):
            raise ValueError(unsupported)
        resource = epub_resource_path(cipher[0].get('URI', ''))
        if resource is None or resource not in fonts or resource not in book.namelist():
            raise ValueError(unsupported)


def epub_metadata(path):
    with ZipFile(path) as book:
        entries = book.infolist()
        if len(entries) > MAX_EPUB_ENTRIES or sum(entry.file_size for entry in entries) > MAX_EPUB_EXPANDED_BYTES:
            raise ValueError("EPUB expands beyond the supported size")
        if any(entry.flag_bits & 1 for entry in entries) or 'META-INF/license.lcpl' in book.namelist():
            raise ValueError('EPUB declares DRM or unsupported encryption')
        if book.read('mimetype') != b'application/epub+zip':
            raise ValueError('invalid EPUB mimetype')
        with book.open('META-INF/container.xml') as file:
            container = ET.parse(file)
        rootfile = container.find('.//{*}rootfile')
        if rootfile is None or not rootfile.get('full-path'):
            raise ValueError('EPUB package is missing')
        package_path = rootfile.get('full-path')
        if PurePosixPath(package_path).is_absolute() or '..' in PurePosixPath(package_path).parts:
            raise ValueError('invalid EPUB package path')
        with book.open(package_path) as file:
            package = ET.parse(file).getroot()
        metadata = package.find(f'{{{OPF}}}metadata')
        if metadata is None or package.find(f'{{{OPF}}}spine/{{{OPF}}}itemref') is None:
            raise ValueError('EPUB metadata or reading order is missing')
        if 'META-INF/encryption.xml' in book.namelist():
            validate_font_obfuscation(book, package, package_path)
        bad_entry = book.testzip()
        if bad_entry:
            raise ValueError(f'broken EPUB archive entry: {bad_entry}')
    title = metadata.findtext(f'{{{DC}}}title', '').strip()
    authors = [node.text.strip() for node in metadata.findall(f'{{{DC}}}creator') if node.text and node.text.strip()]
    return title, list(dict.fromkeys(authors)), package


def pdf_metadata(path):
    if not shutil.which('pdfinfo'):
        raise ValueError('PDF validation requires pdfinfo from Poppler')
    result = subprocess.run(['pdfinfo', str(path)], capture_output=True, text=True, timeout=20)
    if result.returncode:
        raise ValueError('pdfinfo could not open this PDF')
    fields = {}
    for line in result.stdout.splitlines():
        key, _, value = line.partition(':')
        fields[key.strip()] = value.strip()
    if fields.get('Encrypted', '').startswith('yes'):
        raise ValueError('encrypted PDF')
    if not fields.get('Pages', '').isdigit() or int(fields['Pages']) < 1:
        raise ValueError('PDF has no readable pages')
    author = fields.get('Author')
    return fields.get('Title', ''), [author] if author else [], None


def remove_metadata_nodes(metadata, nodes):
    """Remove properties and the refinements that refer to them."""
    pending = list(nodes)
    while pending:
        node = pending.pop()
        metadata.remove(node)
        if node_id := node.get("id"):
            pending.extend(child for child in metadata
                           if child.get("refines") == "#" + node_id and child not in pending)


def metadata_refinements(metadata, property_name):
    return {meta.get("refines"): (meta.text or "").strip()
            for meta in metadata.findall(f'{{{OPF}}}meta')
            if meta.get("refines") and meta.get("property") == property_name}


def metadata_id(metadata, base):
    ids = {node.get("id") for node in metadata}
    candidate = base
    index = 1
    while candidate in ids:
        index += 1
        candidate = f"{base}-{index}"
    return candidate


def write_publication_identifiers(package, metadata, accepted):
    from identification.local import identifier, isbn13

    scheme_by_id = metadata_refinements(metadata, "identifier-type")
    retained = {}
    for node in metadata.findall(f'{{{DC}}}identifier'):
        scheme = scheme_by_id.get("#" + node.get("id", ""), node.get(f'{{{OPF}}}scheme', ""))
        parsed = identifier(node.text or "", "asin" if scheme.casefold() == "amazon" else scheme)
        if parsed:
            key, value = parsed
            value = isbn13(value) if key == "isbn" else value
            if accepted.get(key) == value and key not in retained:
                if not node.get("id"):
                    node.set("id", metadata_id(metadata, f"book-import-{key}"))
                retained[key] = node
                continue
        remove_metadata_nodes(metadata, [node])

    for key, value in accepted.items():
        if key not in {"isbn", "doi", "asin"} or key in retained or not isinstance(value, str) or not value:
            continue
        node_id = metadata_id(metadata, f"book-import-{key}")
        node = ET.SubElement(metadata, f'{{{DC}}}identifier', id=node_id)
        node.text = f"{key}:{value}"
        retained[key] = node

    # Jellyfin's external OPF reader uses these namespaced schemes and the raw value.
    for key, scheme in (("isbn", "ISBN"), ("asin", "AMAZON")):
        node = retained.get(key)
        if node is not None:
            value = isbn13(accepted[key]) if key == "isbn" else accepted[key].upper()
            if not value:
                raise ValueError("invalid accepted ISBN")
            node.set(f"{{{OPF}}}scheme", scheme)
            node.text = value
    retained_ids = [node.get("id") for node in retained.values()]
    if package.get("unique-identifier") not in retained_ids:
        package.attrib.pop("unique-identifier", None)
        if retained_ids:
            package.set("unique-identifier", retained_ids[0])


def write_credits(package, metadata, authors, evidence):
    role_map = {"editor": "edt", "translator": "trl", "foreword": "wfw", "introduction": "aui",
                "afterword": "aft", "illustrator": "ill"}
    role_by_id = metadata_refinements(metadata, "role")
    names_by_role = set()
    employed = {}
    for node in list(metadata):
        if node.tag not in {f'{{{DC}}}creator', f'{{{DC}}}contributor'}:
            continue
        role = role_by_id.get("#" + node.get("id", ""), node.get(f'{{{OPF}}}role', "")).casefold().rsplit("/", 1)[-1]
        name = " ".join((node.text or "").split())
        author = role in {"aut", "author"} or (not role and node.tag == f'{{{DC}}}creator')
        if author and name in authors and name not in employed:
            employed[name] = node
            metadata.remove(node)
        elif author:
            remove_metadata_nodes(metadata, [node])
        else:
            # Jellyfin can read all dc:creator entries as authors.
            node.tag = f'{{{DC}}}contributor'
            names_by_role.add((name.casefold(), role_map.get(role, role)))

    for index, name in enumerate(authors):
        node = employed.get(name)
        if node is None:
            node = ET.Element(f'{{{DC}}}creator')
        node.tag = f'{{{DC}}}creator'
        node.text = name
        metadata.insert(index, node)

    for item in evidence:
        role = role_map.get(item.get("role"))
        name = item.get("value")
        if (not role or item.get("field") != item.get("role") or not isinstance(name, str)
                or not name.strip() or (name.casefold(), role) in names_by_role):
            continue
        node_id = metadata_id(metadata, f"book-import-{role}")
        node = ET.SubElement(metadata, f'{{{DC}}}contributor', id=node_id)
        node.text = name
        if package.get("version", "").startswith("2"):
            node.set(f'{{{OPF}}}role', role)
        else:
            ET.SubElement(metadata, f'{{{OPF}}}meta', refines="#" + node_id,
                          property="role", scheme="marc:relators").text = role
        names_by_role.add((name.casefold(), role))


def write_metadata(path, package, title, authors, identity):
    # An explicit prefix keeps namespaced attributes such as opf:scheme qualified.
    ET.register_namespace('opf', OPF)
    ET.register_namespace('dc', DC)
    if package is None:
        package = ET.Element(f'{{{OPF}}}package', {'version': '3.0'})
        metadata = ET.SubElement(package, f'{{{OPF}}}metadata')
    else:
        metadata = package.find(f'{{{OPF}}}metadata')
        for node in list(package):
            if node is not metadata:
                package.remove(node)
    remove_metadata_nodes(metadata, metadata.findall(f'{{{DC}}}title'))
    ET.SubElement(metadata, f'{{{DC}}}title').text = title
    write_credits(package, metadata, authors, identity.get("evidence", ()))
    if "identifiers" in identity:
        write_publication_identifiers(package, metadata, identity["identifiers"])
    ET.ElementTree(package).write(path, encoding='utf-8', xml_declaration=True)


def sha256(path):
    digest = hashlib.sha256()
    with path.open('rb') as book:
        for chunk in iter(lambda: book.read(1024 * 1024), b''):
            digest.update(chunk)
    return digest.digest()


class PreparedBook(NamedTuple):
    path: Path
    title: str
    authors: list
    package: ET.Element | None
    original: bool


def validate_source(source):
    source = Path(source).expanduser().resolve(strict=True)
    if not source.is_file():
        raise ValueError("choose a regular book or document file")
    if source.suffix.lower() in {".kfx", ".kfx-zip", ".azw8"}:
        raise ValueError("KFX is unsupported. Use a DRM-free EPUB, AZW3, or MOBI copy.")
    if source.suffix.lower() not in DIRECT_FORMATS | CONVERT_FORMATS:
        supported = ", ".join(sorted(DIRECT_FORMATS | CONVERT_FORMATS))
        raise ValueError(f"unsupported format. Supported formats: {supported}")
    return source


@contextmanager
def prepare_book(source, identity, source_digest):
    """Validate and convert in private local storage, outside the writer lock."""
    if identity.get("status") == "needs_review":
        raise ValueError("needs_review")
    if identity.get("status") != "identified":
        raise ValueError("invalid publication identity")
    title = identity.get("title")
    authors = identity.get("authors")
    if (not isinstance(title, str) or not title.strip() or not isinstance(authors, list)
            or any(not isinstance(author, str) or not author.strip() for author in authors)):
        raise ValueError("invalid publication identity")

    extension = source.suffix.lower()
    if extension in DIRECT_FORMATS:
        reader = epub_metadata if extension == ".epub" else pdf_metadata
        _, _, package = reader(source)
        yield PreparedBook(source, title, authors or ["Unknown Author"], package, True)
        return

    converter = shutil.which("ebook-convert")
    if not converter:
        raise ValueError("book conversion requires Calibre ebook-convert")
    with tempfile.TemporaryDirectory(prefix="jellyfin-book-convert-") as working:
        workdir = Path(working)
        input_directory = workdir / "input"
        input_directory.mkdir()
        local_input = input_directory / source.name
        converted = workdir / "converted.epub"
        shutil.copyfile(source, local_input)
        if sha256(local_input).hex() != source_digest:
            raise OSError("staged source changed")
        # Isolate Calibre from any plugins in the user's profile.
        environment = {"PATH": os.defpath, "HOME": str(workdir), "QT_QPA_PLATFORM": "offscreen",
                       "CALIBRE_CONFIG_DIRECTORY": str(workdir / "calibre-config")}
        result = subprocess.run(
            [str(converter), str(local_input), str(converted)],
            capture_output=True, text=True, errors="replace", timeout=300, env=environment,
        )
        if result.returncode or not converted.is_file():
            diagnostics = result.stderr + result.stdout
            if re.search(r"DRM|encrypted|password.protect", diagnostics, re.IGNORECASE):
                raise ValueError("conversion rejected protected content. Use a DRM-free copy.")
            raise ValueError("Calibre could not convert this file. Check that it opens in its original format.")
        _, _, package = epub_metadata(converted)
        yield PreparedBook(converted, title, authors or ["Unknown Author"], package, False)
