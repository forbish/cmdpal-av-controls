"""Preview the English Store listing for the current MSIX without contacting Partner Center."""

import argparse
import hashlib
import json
import re
import runpy
import struct
from pathlib import Path
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[1]


def check_artwork(art):
    screenshots = art["screenshots"]
    if not isinstance(screenshots, list) or not 1 <= len(screenshots) <= 10:
        raise ValueError("Provide 1 to 10 desktop screenshots")

    seen = set()
    for image in [art["windowsAndXbox"], art["boxArt"], art["posterArt"], *screenshots]:
        path = (ROOT / image).resolve()
        if not path.is_relative_to(ROOT / "assets") or path.suffix.lower() != ".png":
            raise ValueError(f"Expected a repository PNG: {image}")
        data = path.read_bytes()
        if not data.startswith(b"\x89PNG\r\n\x1a\n\0\0\0\rIHDR") or not data.endswith(b"\0\0\0\0IEND\xaeB\x60\x82"):
            raise ValueError(f"Invalid PNG: {image}")
        size = struct.unpack_from(">II", data, 16)
        if image == art["windowsAndXbox"]:
            valid = size in ((1920, 1080), (3840, 2160))
        elif image == art["boxArt"]:
            valid = size in ((1080, 1080), (2160, 2160))
        elif image == art["posterArt"]:
            valid = size in ((720, 1080), (1440, 2160))
        else:
            valid = size[0] >= 1366 and size[1] >= 768
        if not valid:
            raise ValueError(f"Invalid Store dimensions {size}: {image}")
        digest = hashlib.sha256(data).digest()
        if digest in seen:
            raise ValueError(f"Duplicate Store artwork: {image}")
        seen.add(digest)


def store_notes(body):
    """Only customer-facing bullets belong in the plain-text Store field."""
    notes = []
    for line in re.sub(r"<!--.*?-->", "", body, flags=re.S).splitlines():
        if re.match(r"^#{2,}\s+(?:New Contributors|Contributors|Acknowledgements|Credits)\b", line, re.I):
            break
        if not line.startswith(("- ", "* ")):
            continue
        text = re.sub(r"\s+by @[\w-]+(?:\s+in\s+.*)?$", "", line[2:])
        text = re.sub(r"\[([^]]+)\]\([^)]+\)", r"\1", text)
        text = re.sub(r"\s*\(#\d+\)$", "", text).replace("**", "").replace("`", "").strip()
        if not text or re.search(r"https?://|@[\w-]+|\[[^]]+\]|^Full Changelog", text, re.I):
            raise ValueError(f"Use a plain customer-facing changelog bullet: {line}")
        notes.append("- " + text)
    return "\n".join(notes)


def valid_text(value, limit):
    return isinstance(value, str) and bool(value.strip()) and len(value) <= limit


def read_source():
    return json.loads((ROOT / "store/listing.json").read_text(encoding="utf-8"))


def gallery_fields():
    source = read_source()
    gallery = source["gallery"]
    listing = source["listings"]["en-us"]["baseListing"]
    fields = {}
    for key, limit in (("title", 100), ("shortDescription", 200), ("description", 3000)):
        if not valid_text(listing.get(key), limit):
            raise ValueError(f"Gallery {key} must contain 1 to {limit} characters")
        fields[key] = listing[key]
    return {
        "$schema": "../../../.github/schemas/extension.schema.json",
        "id": gallery["id"],
        **fields,
        "author": {"name": source["publisherDisplayName"], "url": gallery["authorUrl"]},
        "icon": "icon.png",
        "homepage": source["website"],
        "tags": gallery["tags"],
        "categories": gallery["categories"],
        "installSources": [{"type": "msstore", "id": source["productId"]}],
    }


def listing_fields():
    source = read_source()
    check_artwork(source["artwork"])

    manifest = ElementTree.parse(ROOT / "CmdPalAvControls/CmdPalAvControls/Package.appxmanifest")
    version = manifest.find("{*}Identity").attrib["Version"].removesuffix(".0")
    contract = runpy.run_path(str(ROOT / ".github/scripts/release-changelog.py"))
    changelog = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
    contract["check"](changelog, version)
    headings = contract["sections"](changelog)
    index = next(i for i, heading in enumerate(headings) if heading[1] == version)
    listing = source["listings"]["en-us"]["baseListing"]
    listing["releaseNotes"] = store_notes(contract["section_body"](changelog, headings, index))
    for key, limit in (("description", 10000), ("shortDescription", 1000), ("releaseNotes", 1500)):
        if not valid_text(listing.get(key), limit):
            raise ValueError(f"Store {key} must contain 1 to {limit} characters")
    features = listing["features"]
    if not isinstance(features, list) or len(features) > 20 or any(
        not valid_text(feature, 200) for feature in features
    ):
        raise ValueError("Use at most 20 features of 1 to 200 characters each")
    return {"listings": source["listings"]}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--gallery", type=Path, help="Write the Gallery extension.json instead of printing Store JSON")
    target = parser.parse_args().gallery
    if target is None:
        print(json.dumps(listing_fields(), indent=2))
    else:
        if target.name != "extension.json":
            parser.error("Expected an extension.json destination")
        target.write_text(json.dumps(gallery_fields(), indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
