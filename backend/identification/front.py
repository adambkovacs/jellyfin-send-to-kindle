# SPDX-License-Identifier: GPL-3.0-or-later
"""Bounded title-page, imprint-page, cover OCR and ISBN barcode evidence."""
from __future__ import annotations

import argparse
from dataclasses import asdict
import json
from pathlib import Path, PurePosixPath
import posixpath
import re
import tempfile
from urllib.parse import unquote, urlsplit
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile

from .local import Evidence, clean, command, emit, epub_package, extract, identifier, qualified_kind

PAGE_BYTES = 24 * 1024
COVER_BYTES = 8 * 1024 * 1024
FRONT_FIELDS = {
    "title": "title", "author": "author", "authors": "author",
    "publisher": "publisher", "year": "year", "publication year": "year",
    "edition": "edition", "series": "series", "volume": "volume", "language": "language",
}
ROLE_PREFIXES = {
    "by": "author", "written by": "author", "edited by": "editor",
    "translated by": "translator", "foreword by": "foreword", "introduction by": "introduction", "illustrated by": "illustrator",
}
FRONT_LINE = re.compile(r"(?i)^([a-z][a-z0-9 -]{1,25}):\s*(.{2,200})$")
ROLES = re.compile(r"(?i)^(" + "|".join(ROLE_PREFIXES) + r")\s+(.{2,120})$")
REFERENCE = re.compile(r"(?i)^(?:references|bibliograph(?:y|ie)|works cited|references cited|suggested citation|how to cite|cite this article|citation|irodalomjegyzék)\b")
LETTER = re.compile(r"(?i)^(?:dear\b|a letter (?:from|to)\b|(?:a\s+)?note\s+(?:from|to)\b)")
RELATED_ISBN = re.compile(r"(?i)^(?:parent(?: book)?|original(?: book)?|related(?: book)?|main book)\s+ISBN(?:-1[03])?\s*:\s*(.+)$")
BODY_HEADING = re.compile(r"(?i)^(?:chapter\s+\w+|part\s+\w+|abstract|introduction|methods|results|morning watch)\b")
NAME_CONNECTORS = {"and", "&", "de", "da", "di", "van", "von", "la", "del", "der", "y"}


EPUB_TYPE = "{http://www.idpf.org/2007/ops}type"
TITLE_PAGE = {"titlepage"}
IMPRINT = {"imprint", "copyright-page"}
NON_FRONT_CONTENT = {"bodymatter", "backmatter", "chapter", "part", "appendix", "bibliography",
                     "foreword", "introduction", "preface", "dedication", "acknowledgments"}
BLOCKS = {"br", "div", "p", "h1", "h2", "h3", "li", "section", "article"}
HIDDEN = {"head", "script", "style", "nav"}


def epub_semantics(element):
    return set(element.get(EPUB_TYPE, "").split())


def epub_front_sections(element):
    tag = element.tag.rsplit("}", 1)[-1]
    terms = epub_semantics(element)
    if tag in HIDDEN or terms & NON_FRONT_CONTENT:
        return
    if terms & (TITLE_PAGE | IMPRINT):
        yield element, bool(terms & TITLE_PAGE)
    for child in element:
        yield from epub_front_sections(child)


def epub_section_text(section, *, title_page):
    parts = []
    heading_added = False

    def visit(element):
        nonlocal heading_added
        tag = element.tag.rsplit("}", 1)[-1]
        terms = epub_semantics(element)
        if tag in HIDDEN or terms & NON_FRONT_CONTENT or (element is not section and terms & (TITLE_PAGE | IMPRINT)):
            return
        if tag in BLOCKS:
            parts.append("\n")
        if title_page and not heading_added and (tag == "h1" or "fulltitle" in terms):
            if not re.match(r"(?i)^title\s*:", clean("".join(element.itertext()))):
                parts.append("Title: ")
            heading_added = True
        parts.append(element.text or "")
        for child in element:
            visit(child)
            parts.append(child.tail or "")
        if tag in BLOCKS:
            parts.append("\n")

    visit(section)
    return "".join(parts)


def person_name(value: str) -> bool:
    words = value.split()
    return (2 <= len(words) <= 12
            and sum(word[:1].isupper() for word in words) >= 2
            and all(word[:1].isupper() or word in NAME_CONNECTORS for word in words)
            and not re.search(r"[:!?;/@]", value))


def front_fields(text: str, source: str, location: str, *, first: bool) -> list[Evidence]:
    results: list[Evidence] = []
    previous = ""
    context = first
    lines = [line for raw in text.splitlines()[:100] if (line := clean(raw))][:24]
    for index, line in enumerate(lines, start=1):
        if related := RELATED_ISBN.fullmatch(line):
            if parsed := identifier(related[1], "isbn"):
                emit(results, "related_isbn", parsed[1], source, f"{location}:line {index}")
    for index, line in enumerate(lines, start=1):
        if LETTER.match(line):
            for offset, later in enumerate(lines[index:], start=index + 1):
                signed = ROLES.fullmatch(later)
                if signed and signed[1].casefold() in {"by", "written by"} and person_name(signed[2]):
                    emit(results, "letter_signer", signed[2], source, f"{location}:line {offset}")
            break
        if index > 24 or REFERENCE.match(line) or BODY_HEADING.match(line):
            break
        if re.match(r"(?i)^(?:copyright|imprint|publication data)\b", line):
            context = True
        field_location = f"{location}:line {index}"
        match = FRONT_LINE.fullmatch(line)
        if match and context:
            label, raw = match[1].casefold(), match[2]
            if label in FRONT_FIELDS:
                emit(results, FRONT_FIELDS[label], raw, source, field_location)
            elif label in {"isbn", "isbn-10", "isbn-13", "doi", "asin"}:
                parsed = identifier(raw, label)
                if parsed:
                    emit(results, *parsed, source, field_location)
        role = ROLES.fullmatch(line)
        if role and context and person_name(role[2]):
            field = ROLE_PREFIXES[role[1].casefold()]
            emit(results, field, role[2], source, field_location)
            if field == "author" and first and index <= 5 and previous and not FRONT_LINE.match(previous):
                if not any(item.field == "title" for item in results):
                    emit(results, "title", previous, source, f"{location}:line {index - 1}")
        previous = line
    return results


def run_ocr(image: Path, languages: str, *, psm: int = 6) -> str:
    args = ["tesseract", str(image), "stdout", "-l", languages, "--psm", str(psm)]
    text = command(args, limit=PAGE_BYTES, timeout=6)
    if not text.strip() and "+" in languages:
        args[4] = languages.rsplit("+", 1)[-1]
        return command(args, limit=PAGE_BYTES, timeout=6)
    return text


def qualified_cover_fields(text: str, source: str, location: str) -> list[Evidence]:
    """Combine a prominent title and a separate companion qualifier on the cover."""
    lines = [line for raw in text.splitlines()[:40] if (line := clean(raw))]
    if not 1 <= len(lines) <= 7 or any(LETTER.match(line) or BODY_HEADING.match(line) for line in lines):
        return []
    for index, line in enumerate(lines[:5]):
        kind = qualified_kind(line)
        if kind == "unknown":
            continue
        title = line
        if index and re.fullmatch(r"[\w’' &−-]+", lines[index - 1]) and not ROLES.fullmatch(lines[index - 1]):
            parts = [lines[index - 1]]
            for previous in reversed(lines[max(0, index - 3):index - 1]):
                if not (previous.isupper() and parts[0].isupper() and re.fullmatch(r"[\w’' &−-]+", previous)):
                    break
                parts.insert(0, previous)
            title = " ".join(parts) + ": " + line
        results = front_fields(text, source, location, first=True)
        results = [item for item in results if item.field != "title"]
        emit(results, "title", title, source, f"{location}:line {index + 1}")
        return results
    return []


def cover_fields(text: str, source: str, location: str, *, image=None, languages="eng") -> list[Evidence]:
    regular = front_fields(text, source, location, first=True)
    qualified = qualified_cover_fields(text, source, location)
    if image:
        sparse_source = f"{source}-sparse"
        sparse = run_ocr(image, languages, psm=11)
        extra = qualified_cover_fields(sparse, sparse_source, location)
        if not extra:
            plausible = front_fields(sparse, sparse_source, location, first=True)
            if {"title", "author"} <= {item.field for item in plausible}:
                extra = plausible
        if extra and not qualified:
            # A sparse reading may recover a qualifier missed by the dense pass.
            if any(item.field == "title" and qualified_kind(item.value) != "unknown" for item in extra):
                return extra + [item for item in regular if item.field != "title"]
            return extra if not {"title", "author"} <= {item.field for item in regular} else regular
        if extra and qualified:
            if qualified_kind(next((item.value for item in extra if item.field == "title"), "")) != "unknown":
                return extra + [item for item in qualified if item.field not in {fact.field for fact in extra}]
    return qualified or regular


def barcode_evidence(image: Path, source: str, location: str) -> list[Evidence]:
    results: list[Evidence] = []
    output = command(["zbarimg", "--quiet", "--raw", "-Sdisable", "-Sean13.enable", str(image)],
                     limit=256, timeout=4)
    for number in output.splitlines():
        parsed = identifier(number, "isbn-13")
        if parsed:
            emit(results, *parsed, source, location)
    return results


def pdf_front(path: Path, languages: str) -> list[Evidence]:
    results: list[Evidence] = []
    with tempfile.TemporaryDirectory(prefix="books-front-") as work:
        for page in (1, 2):
            location = f"PDF page {page}"
            text = command(["pdftotext", "-f", str(page), "-l", str(page), str(path), "-"],
                           limit=PAGE_BYTES)
            if len(re.sub(r"\W", "", text)) >= 9:
                results.extend(cover_fields(text, "pdf-front", location) if page == 1
                               else front_fields(text, "pdf-front", location, first=False))
                continue
            raster = Path(work) / f"page-{page}"
            command(["pdftoppm", "-f", str(page), "-l", str(page), "-scale-to", "1800",
                     "-gray", "-singlefile", str(path), str(raster)])
            image = raster.with_suffix(".pgm")
            if not image.is_file():
                continue
            text = run_ocr(image, languages)
            results.extend(cover_fields(text, "pdf-ocr", location, image=image, languages=languages) if page == 1
                           else front_fields(text, "pdf-ocr", location, first=False))
            if page == 1 or re.search(r"(?im)^(copyright|imprint|publication data)\b", text):
                results.extend(barcode_evidence(image, "pdf-barcode", location))
    return results


def epub_path(package: str, href: str) -> str | None:
    url = urlsplit(href)
    if url.scheme or url.netloc or url.query or url.fragment:
        return None
    path = unquote(url.path)
    if not path or path.startswith("/") or "\\" in path:
        return None
    member = posixpath.normpath(posixpath.join(posixpath.dirname(package), path))
    if member.startswith("../") or member in {".", ".."}:
        return None
    return member


def cover_image(archive: ZipFile, name: str, items: dict, legacy_id: str | None = None) -> tuple[str, bytes] | None:
    allowed_types = {"image/jpeg", "image/png", "image/webp"}
    covers = [item for item in items.values() if "cover-image" in item.get("properties", "").split()]
    if legacy_id and legacy_id in items:
        covers.append(items[legacy_id])
    for item in covers:
        if item.get("media-type") not in allowed_types:
            continue
        member = epub_path(name, item.get("href", ""))
        if not member:
            continue
        with archive.open(member) as stream:
            image = stream.read(COVER_BYTES + 1)
        if len(image) <= COVER_BYTES:
            return member, image
    return None


def epub_front(path: Path, languages: str) -> list[Evidence]:
    results: list[Evidence] = []
    with ZipFile(path) as archive:
        name, package = epub_package(archive)
        items = {item.get("id"): item for item in package.findall(".//{*}manifest/{*}item")}
        for ref in package.findall(".//{*}spine/{*}itemref")[:2]:
            item = items.get(ref.get("idref"))
            if item is None or item.get("media-type") != "application/xhtml+xml":
                continue
            member = epub_path(name, item.get("href", ""))
            if not member:
                continue
            with archive.open(member) as stream:
                document = stream.read(PAGE_BYTES)
            try:
                root = ET.fromstring(document)
            except ET.ParseError:
                continue
            for section, title_page in epub_front_sections(root):
                fields = front_fields(epub_section_text(section, title_page=title_page),
                                      "epub-front", member, first=True)
                if not title_page:
                    fields = [fact for fact in fields if fact.field not in {"title", *ROLE_PREFIXES.values(), "letter_signer"}]
                results.extend(fields)
        cover = cover_image(archive, name, items)
    if cover:
        member, content = cover
        with tempfile.TemporaryDirectory(prefix="books-cover-") as work:
            image = Path(work) / ("cover" + PurePosixPath(member).suffix)
            image.write_bytes(content)
            results.extend(cover_fields(run_ocr(image, languages), "cover-ocr", member, image=image, languages=languages))
    return results


def extract_front(path: Path, *, languages: str = "eng") -> list[Evidence]:
    path = path.resolve()
    if not path.is_file():
        return []
    try:
        if path.suffix.casefold() == ".epub":
            return epub_front(path, languages)
        if path.suffix.casefold() == ".pdf":
            return pdf_front(path, languages)
    except (BadZipFile, ET.ParseError, KeyError, OSError, RuntimeError, ValueError):
        return []
    return []


def inspect(path: Path, *, languages: str = "eng") -> list[Evidence]:
    return extract(path) + extract_front(path, languages=languages)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("book", type=Path)
    parser.add_argument("--languages", default="eng")
    args = parser.parse_args()
    print(json.dumps([asdict(item) for item in inspect(args.book, languages=args.languages)],
                     ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
