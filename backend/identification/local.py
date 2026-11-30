# SPDX-License-Identifier: GPL-3.0-or-later
"""Local bibliographic evidence from EPUB packages and PDF Info/XMP."""
from __future__ import annotations

import argparse
from dataclasses import asdict, dataclass
import json
from pathlib import Path, PurePosixPath
import re
import subprocess
import tempfile
import unicodedata
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile

XML_LIMIT = 512 * 1024
DC = "http://purl.org/dc/elements/1.1/"
OPF = "http://www.idpf.org/2007/opf"
RDF = "http://www.w3.org/1999/02/22-rdf-syntax-ns#"
XMP = "http://ns.adobe.com/xap/1.0/"
PRISM = "http://prismstandard.org/namespaces/basic/2.0/"
DOI = r"10\.\d{4,9}/[^\s<>\x00-\x1f]+"
RECOGNIZED_FIELDS = {
    "title": "title", "author": "author", "creator": "author",
    "language": "language", "publisher": "publisher", "publicationdate": "year",
    "publicationyear": "year", "year": "year", "edition": "edition",
    "bookedition": "edition", "series": "series", "volumenumber": "volume",
    "volume": "volume",
}
ROLE_FIELDS = {
    "aut": "author", "author": "author", "edt": "editor", "editor": "editor",
    "trl": "translator", "translator": "translator", "aui": "introduction",
    "aft": "afterword", "foreword": "foreword", "ill": "illustrator",
}


@dataclass(frozen=True)
class Evidence:
    field: str
    value: str
    source: str
    location: str
    role: str = "unknown"


def clean(value: str, limit: int = 240) -> str:
    return " ".join(unicodedata.normalize("NFC", value).split())[:limit]


def isbn(value: str) -> str | None:
    number = re.sub(r"[\s‐‑–-]", "", value).upper()
    if re.fullmatch(r"[0-9]{9}[0-9X]", number):
        digits = [10 if character == "X" else int(character) for character in number]
        if sum((10 - index) * digit for index, digit in enumerate(digits)) % 11 == 0:
            return number
    if re.fullmatch(r"97[89][0-9]{10}", number):
        if sum((1 + 2 * (index % 2)) * int(character)
               for index, character in enumerate(number)) % 10 == 0:
            return number
    return None


def isbn13(value: str) -> str | None:
    number = isbn(value)
    if number is None or len(number) == 13:
        return number
    prefix = "978" + number[:-1]
    check = (-sum((1 + 2 * (index % 2)) * int(character)
                  for index, character in enumerate(prefix))) % 10
    return prefix + str(check)


def identifier(value: str, scheme: str = "") -> tuple[str, str] | None:
    value = clean(value)
    label = re.match(r"(?i)^(?:urn:)?(isbn(?:-1[03])?|doi|asin)\s*:\s*", value)
    if label:
        scheme, value = label[1], value[label.end():]
    doi_url = re.match(r"(?i)^https?://(?:dx\.)?doi\.org/", value)
    if doi_url:
        scheme, value = "doi", value[doi_url.end():]
    scheme = scheme.casefold()
    if scheme in {"isbn", "isbn-10", "isbn-13", "15", "02"} or not scheme:
        number = isbn(value)
        if number:
            return "isbn", number
    if scheme in {"doi", "06", ""}:
        candidate = value.rstrip(".,;")
        while candidate.endswith(")") and candidate.count(")") > candidate.count("("):
            candidate = candidate[:-1]
        if re.fullmatch(DOI, candidate, re.IGNORECASE):
            return "doi", candidate.casefold()
    if scheme == "asin" and re.fullmatch(r"[a-zA-Z0-9]{10}", value):
        return "asin", value.upper()
    return None


KINDS = {"book", "companion_journal", "workbook", "unknown"}
KIND_PATTERNS = {
    "companion_journal": r"\b(?:companion journal|guided journal|kísérő napló|kisero naplo|journal compagnon|begleittagebuch|diario complementario)\b",
    "workbook": r"\b(?:workbook|munkafüzet|munkafuzet|cahier d.exercices|arbeitsbuch|cuaderno de ejercicios)\b",
}
CREDIT_ROLES = set(ROLE_FIELDS.values()) | {"letter_signer"}


def qualified_kind(title: str) -> str:
    for kind, pattern in KIND_PATTERNS.items():
        if re.search(pattern, title, re.IGNORECASE):
            return kind
    return "unknown"


def emit(results: list[Evidence], field: str, value: str, source: str, location: str) -> None:
    value = clean(value)
    if field == "year":
        match = re.match(r"\d{4}\b", value)
        value = match[0] if match else ""
    if field in {"title", "author"} and value.casefold() in {"anonymous", "untitled", "unknown", "unknown author", "document"}:
        value = ""
    if value:
        role = field if field in CREDIT_ROLES or field == "title" else "unknown"
        if field in {"isbn", "doi", "asin", "related_isbn"}:
            role = "identifier"
        item = Evidence(field, value, source, location, role)
        if item not in results:
            results.append(item)


def xml_member(archive: ZipFile, member: str) -> ET.Element:
    with archive.open(member) as stream:
        contents = stream.read(XML_LIMIT + 1)
    if len(contents) > XML_LIMIT:
        raise ValueError("EPUB metadata exceeds local evidence limit")
    return ET.fromstring(contents)


def epub_package(archive: ZipFile) -> tuple[str, ET.Element]:
    container = xml_member(archive, "META-INF/container.xml")
    package = container.find(".//{*}rootfile")
    if package is None or not package.get("full-path"):
        raise ValueError("EPUB package is missing")
    name = package.attrib["full-path"]
    package_path = PurePosixPath(name)
    if package_path.is_absolute() or ".." in package_path.parts:
        raise ValueError("invalid EPUB package path")
    return name, xml_member(archive, name)


def epub_evidence(path: Path) -> list[Evidence]:
    results: list[Evidence] = []
    with ZipFile(path) as archive:
        name, package = epub_package(archive)
    metadata = package.find(f"{{{OPF}}}metadata")
    if metadata is None:
        return results
    refinements = {(meta.get("refines"), meta.get("property")): clean(meta.text or "")
                   for meta in metadata.findall(f"{{{OPF}}}meta") if meta.get("refines")}
    for node in metadata:
        element = node.tag.removeprefix(f"{{{DC}}}")
        value = node.text or ""
        key = node.get("id")
        target = "#" + key if key else None
        location = f"{name}#{key}" if key else f"{name}:{element}"
        if element in {"creator", "contributor"}:
            role = refinements.get((target, "role"), node.get(f"{{{OPF}}}role", "")).casefold()
            field = ROLE_FIELDS.get(role.rsplit("/", 1)[-1])
            if not role and element == "creator":
                field = "author"
            emit(results, field or "contributor", value, "epub-opf", location)
        elif element == "identifier":
            scheme = refinements.get((target, "identifier-type"), node.get(f"{{{OPF}}}scheme", ""))
            parsed = identifier(value, scheme)
            if parsed:
                emit(results, *parsed, "epub-opf", location)
        elif element in {"title", "language", "publisher", "date"}:
            field = "year" if element == "date" else element
            if element == "title" and refinements.get((target, "title-type"), "main") != "main":
                field = "alternate-title"
            emit(results, field, value, "epub-opf", location)
        elif node.tag == f"{{{OPF}}}meta":
            prop = node.get("property", "")
            legacy = node.get("name", "")
            if prop in {"schema:bookEdition", "bookEdition", "dcterms:hasVersion"}:
                emit(results, "edition", value, "epub-opf", name + ":" + prop)
            elif prop == "belongs-to-collection" and refinements.get((target, "collection-type")) == "series":
                emit(results, "series", value, "epub-opf", location)
                emit(results, "volume", refinements.get((target, "group-position"), ""), "epub-opf", location)
            elif legacy in {"calibre:series", "calibre:series_index"}:
                field = "series" if legacy == "calibre:series" else "volume"
                emit(results, field, node.get("content", ""), "epub-opf", name + ":" + legacy)
    titles = [item for item in results if item.field == "title"]
    subtitles = [item for item in results if item.field == "alternate-title" and qualified_kind(item.value) != "unknown"]
    if len(titles) == len(subtitles) == 1 and qualified_kind(titles[0].value) == "unknown":
        title, subtitle = titles[0], subtitles[0]
        results.remove(title)
        emit(results, "title", f"{title.value}: {subtitle.value}", title.source, subtitle.location)
    return results


def command(args: list[str], *, limit: int = XML_LIMIT, timeout: int = 12) -> str:
    with tempfile.TemporaryFile() as output:
        try:
            result = subprocess.run(args, stdout=output, stderr=subprocess.DEVNULL, timeout=timeout)
        except (OSError, subprocess.TimeoutExpired):
            return ""
        if result.returncode:
            return ""
        output.seek(0)
        data = output.read(limit + 1)
    return data.decode("utf-8", "replace") if len(data) <= limit else ""


def pdf_info_evidence(path: Path) -> list[Evidence]:
    results: list[Evidence] = []
    for line in command(["pdfinfo", "-custom", str(path)]).splitlines():
        raw_field, separator, value = line.partition(":")
        if not separator:
            continue
        key = raw_field.strip().casefold().replace(" ", "")
        location = f"Info/{raw_field.strip()}"
        # PDF Info Creator identifies the application that generated the file.
        if key in {"isbn", "isbn-10", "isbn-13", "doi", "asin"}:
            parsed = identifier(value, key)
            if parsed:
                emit(results, *parsed, "pdf-info", location)
        elif key in RECOGNIZED_FIELDS and key != "creator":
            emit(results, RECOGNIZED_FIELDS[key], value, "pdf-info", location)
    return results


def xmp_evidence(path: Path) -> list[Evidence]:
    results: list[Evidence] = []
    xml = command(["pdfinfo", "-meta", str(path)])
    if not xml:
        return results
    try:
        root = ET.fromstring(xml)
    except (ET.ParseError, ValueError):
        return results
    namespaces = {DC, XMP, PRISM, "http://prismstandard.org/namespaces/basic/3.0/", "https://schema.org/"}
    for description in root.findall(f".//{{{RDF}}}Description"):
        values = list(description.attrib.items())
        for element in description:
            alternatives = element.findall(f"{{{RDF}}}Alt/{{{RDF}}}li")
            members = element.findall(f"{{{RDF}}}Seq/{{{RDF}}}li") + element.findall(f"{{{RDF}}}Bag/{{{RDF}}}li")
            if alternatives:
                localized = next((node for node in alternatives if node.get("{http://www.w3.org/XML/1998/namespace}lang") == "x-default"), alternatives[0])
                members = [localized]
            values.extend((element.tag, member.text or "") for member in members or [element])
        for tag, value in values:
            namespace, _, name = tag.lstrip("{").partition("}")
            if namespace not in namespaces:
                continue
            key = name.casefold()
            location = "XMP/" + name
            if key in {"isbn", "isbn10", "isbn13", "doi", "asin", "identifier"}:
                scheme = {"identifier": "", "isbn10": "isbn-10", "isbn13": "isbn-13"}.get(key, key)
                parsed = identifier(value, scheme)
                if parsed:
                    emit(results, *parsed, "pdf-xmp", location)
            elif key in RECOGNIZED_FIELDS:
                emit(results, RECOGNIZED_FIELDS[key], value, "pdf-xmp", location)
            elif tag == f"{{{DC}}}date":
                emit(results, "year", value, "pdf-xmp", location)
    return results


def extract(path: Path) -> list[Evidence]:
    path = path.resolve()
    if not path.is_file():
        return []
    try:
        if path.suffix.casefold() == ".epub":
            return epub_evidence(path)
        if path.suffix.casefold() == ".pdf":
            return pdf_info_evidence(path) + xmp_evidence(path)
    except (BadZipFile, ET.ParseError, KeyError, OSError, RuntimeError, ValueError):
        return []
    return []


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("book", type=Path)
    args = parser.parse_args()
    print(json.dumps([asdict(item) for item in extract(args.book)], ensure_ascii=False, indent=2))


def publication_kind(evidence: list[Evidence]) -> str:
    stated = {item.value for item in evidence if item.field == "kind" and item.value in KINDS}
    if stated:
        return next(iter(stated)) if len(stated) == 1 else "unknown"
    titles = [item.value for item in evidence if item.field == "title"]
    qualified = {kind for title in titles if (kind := qualified_kind(title)) != "unknown"}
    if len(qualified) == 1:
        return qualified.pop()
    return "book" if titles and not qualified else "unknown"


def publication_identity(evidence: list[Evidence], overrides: dict | None = None) -> dict:
    """Resolve local evidence and manual corrections without assigning a provider ID."""
    from dataclasses import asdict
    from .catalog import title_key

    facts = list(evidence)
    manual = []
    for field in ("title", "author", "kind"):
        raw = (overrides or {}).get(field)
        if isinstance(raw, str) and len(raw) <= 240 and (value := clean(raw)):
            if field != "kind" or value in KINDS:
                emit(manual, field, value, "manual", "review")
    manual_values = {item.field: item.value for item in manual}
    raw_kind = publication_kind(facts)
    title_values = {title_key(item.value): item.value for item in reversed(facts) if item.field == "title"}
    qualified = {key: value for key, value in title_values.items() if qualified_kind(value) != "unknown"}
    titles = qualified or title_values
    title = manual_values.get("title") or (next(iter(titles.values())) if len(titles) == 1 else "")
    kind = manual_values.get("kind", raw_kind)
    corrected_kind = qualified_kind(title)
    conflicts = []
    if corrected_kind != "unknown" and "kind" not in manual_values:
        kind = corrected_kind
    kind_corrected = "title" in manual_values and "kind" in manual_values
    if ((not kind_corrected and raw_kind in {"companion_journal", "workbook"} and kind != raw_kind)
            or (corrected_kind != "unknown" and corrected_kind != kind)):
        conflicts.append("publication_kind_conflict")
    if "title" not in manual_values and len(title_values) > 1:
        conflicts.append("title_conflict")
    # Multiple credits from the same source can be legitimate coauthors.
    credits = {}
    for item in facts:
        if item.field == "author" and item.role in {"author", "unknown"}:
            credits.setdefault(item.source, {})[item.value.casefold()] = item.value
    distinct = {frozenset(group) for group in credits.values()}
    # OCR may recover an identical byline from both segmentation passes.
    authors = list(next(iter(credits.values())).values()) if len(distinct) == 1 else []
    if "author" in manual_values:
        authors = [manual_values["author"]]
    elif len(distinct) > 1:
        conflicts.append("author_conflict")
    identifiers = {}
    related = {isbn13(item.value) for item in facts if item.field == "related_isbn"}
    for field in ("isbn", "doi", "asin"):
        values = {isbn13(item.value) if field == "isbn" else item.value
                  for item in facts if item.field == field}
        if field == "isbn":
            values -= related | {None}
            # A companion needs an explicit self identifier, not an unqualified cover
            # barcode or a possibly copied parent record.
            if raw_kind in {"companion_journal", "workbook"} or kind in {"companion_journal", "workbook"}:
                values &= {isbn13(item.value) for item in facts
                           if item.field == "isbn" and item.source == "epub-opf"}
        if len(values) == 1:
            identifiers[field] = values.pop()
        elif len(values) > 1:
            conflicts.append(f"{field}_conflict")
    related_work = None
    if kind in {"companion_journal", "workbook"}:
        for pattern in KIND_PATTERNS.values():
            if (match := re.search(pattern, title, re.IGNORECASE)) and match.start():
                parent = title[:match.start()].rstrip(" :—–-")
                if parent:
                    related_work = {"title": parent, "relationship": "companion_to"}
                break
    if not title:
        conflicts.append("missing_title")
    if not authors:
        conflicts.append("missing_author")
    if kind == "unknown":
        conflicts.append("unknown_kind")
    return {"title": title, "authors": authors, "kind": kind, "related_work": related_work,
            "identifiers": identifiers, "evidence": [asdict(item) for item in facts + manual],
            "conflicts": conflicts, "status": "needs_review" if conflicts else "identified"}


def identify_staged(source: Path, overrides: dict | None = None) -> dict:
    from .front import inspect

    return publication_identity(inspect(Path(source)), overrides)


if __name__ == "__main__":
    main()
