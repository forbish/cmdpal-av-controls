"""Plan metadata from a reviewed changelog and independently established shipping impact."""

import re


# Reserve the field even inside numbered lists, quotes and Markdown emphasis.
DIRECTIVE = re.compile(r"^[^a-z\n]*release[ \t]*:", re.I | re.M)


def pending(contract, text, old):
    contract["check"](text, old)
    headings = contract["sections"](text)
    if [h[1] for h in headings].count("Unreleased") != 1 or headings[0][1] != "Unreleased":
        raise ValueError("expected one leading Unreleased section")
    return text[:headings[0].end()], text[headings[0].end():headings[1].start()], text[headings[1].start():]


def decide(contract, *, repository, previous_tag, before, current, impact, summary="", security=False):
    """Read trusted base and candidate text. Only the caller can establish the affected product."""
    if impact not in ("product", "dependency", "tooling") or type(security) is not bool:
        raise ValueError("expected verified shipping impact and a security decision")
    if not previous_tag.startswith("v") or "/" in previous_tag:
        raise ValueError("expected a stable root tag")
    old = contract["version_from_tag"](previous_tag)
    header, original, history = pending(contract, before.replace("\r\n", "\n"), old)
    title, notes, tail = pending(contract, current.replace("\r\n", "\n"), old)
    if (header, history) != (title, tail) or DIRECTIVE.search(original):
        raise ValueError("reconcile pending release or changed changelog history")

    bump = "patch"
    if impact == "product":
        marker = re.match(r"(?:[ \t]*\n)+Release: (patch|minor|major)\n", notes)
        if not marker:
            raise ValueError("start Unreleased with Release: patch, Release: minor or Release: major")
        bump, notes = marker[1], notes[marker.end():]
    visible = contract["COMMENT"].sub("", notes)
    if DIRECTIVE.search(notes) or DIRECTIVE.search(visible):
        raise ValueError("duplicate or unexpected release choice")
    if "<!--" in visible or "-->" in visible:
        raise ValueError("incomplete comment in Unreleased")
    notes = visible
    if impact == "tooling":
        return {"action": "skip"}

    major, minor, patch = map(int, old.split("."))
    tag = {"patch": f"v{major}.{minor}.{patch + 1}", "minor": f"v{major}.{minor + 1}.0",
           "major": f"v{major + 1}.0.0"}[bump]
    has_notes = contract["has_changes"](notes)
    if impact == "dependency" or security or not has_notes:
        if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9 .,()_/-]{1,499}", summary) or summary != summary.strip():
            raise ValueError("expected one public-safe generated summary")
        prefix = "**Security fix.** " if security else ""
        generated = f"- {prefix}{summary}"
        if has_notes:
            notes = generated + "\n\n" + notes.lstrip("\n")
    else:
        generated = ""
    log = contract["prepare"](title + "\n\n" + notes + tail, tag, previous_tag, repository, generated)
    return {"action": "prepare", "tag": tag, "changelog": log}
