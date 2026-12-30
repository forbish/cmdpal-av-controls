"""Plan a patch from merged dependencies or verify the resulting metadata merge."""
import base64
import json
import os
import re
import runpy
import subprocess
import sys
from pathlib import Path
from xml.etree import ElementTree as ET

import store_candidate as store
from store_candidate import REPO, github, require

MANIFEST = "CmdPalAvControls/CmdPalAvControls/Package.appxmanifest"
LOG = "CHANGELOG.md"
LOCK = "CmdPalAvControls/CmdPalAvControls/packages.lock.json"
PROPS = "CmdPalAvControls/Directory.Packages.props"
SDK = "global.json"
DEPENDENCIES = {LOCK, PROPS, SDK, "CmdPalAvControls/AvControlsChecks/packages.lock.json"}
CHANGELOG = runpy.run_path(str(Path(__file__).resolve().parents[1] / ".github/scripts/release-changelog.py"))


def git(*args):
    return subprocess.check_output(["git", *args]).decode()


def versions(read):
    deps = json.loads(read(LOCK))["dependencies"]
    packages = {}
    for framework in deps.values():
        for name, package in framework.items():
            if "resolved" in package:
                packages.setdefault(name, set()).add(package["resolved"])
    packages[".NET SDK"] = {json.loads(read(SDK))["sdk"]["version"]}
    return packages


def render(read, previous, tag):
    major, minor, patch = map(int, CHANGELOG["version_from_tag"](tag).split("."))
    require(patch < 65535, "Patch overflow")
    version = f"{major}.{minor}.{patch + 1}"
    manifest = read(MANIFEST)
    old = tag[1:] + ".0"
    root = ET.fromstring(manifest)
    identity, = root.findall("{*}Identity")
    require(root.tag.split("}")[-1] == "Package" and identity.get("Version") == old, "Release already pending")
    pattern = r'(<Identity\b[^>]*?\sVersion=")' + re.escape(old) + '"'
    updated_manifest = re.sub(pattern, lambda m: m[1] + version + '.0"', manifest, count=1)
    identity.set("Version", version + ".0")
    require(ET.tostring(ET.fromstring(updated_manifest)) == ET.tostring(root), "Unexpected manifest edit")
    before, after = versions(previous), versions(read)
    changes = []
    for name in sorted(after):
        if before.get(name) != after[name]:
            require(re.fullmatch(r"[.A-Za-z0-9_-]+( SDK)?", name), "Invalid package name")
            values = sorted(after[name])
            require(all(re.fullmatch(r"[0-9]+(?:\.[0-9]+){1,3}", v) for v in values), "Unstable package")
            changes.append(f"{name} {', '.join(values)}")
    if not changes and before == after:
        return None
    notes = "- Update dependencies for audio and video controls."
    if changes:
        notes = "- Update " + ", ".join(changes[:5]) + (" and related dependencies." if len(changes) > 5 else ".")
    log = read(LOG)
    require(not CHANGELOG["has_changes"](CHANGELOG["section_body"](log, CHANGELOG["sections"](log), 0)),
            "Pending release notes require reconciliation")
    updated = CHANGELOG["prepare"](log, "v" + version, tag, REPO, notes)
    require(notes in updated and len(notes) <= 1500, "Unexpected release notes")
    return "v" + version, {MANIFEST: updated_manifest, LOG: updated}


def plan(sha):
    files = set(git("diff", "--name-only", sha + "^", sha).splitlines())
    if not files & (DEPENDENCIES | {MANIFEST}):
        return
    pr, = [p for p in github(f"commits/{sha}/pulls") if p["merged_at"] and p["merge_commit_sha"] == sha
           and p["base"]["ref"] == "main" and p["head"]["repo"]["full_name"] == REPO]
    tagging = MANIFEST in files
    if tagging:
        if pr["user"]["login"] != os.environ["RELEASE_BOT"]:
            return
        require(files == {MANIFEST, LOG}, "Unexpected release PR changes")
    else:
        if pr["user"]["id"] != 29139614:
            return
        require(files <= DEPENDENCIES, "Unexpected dependency PR changes")
    latest = github("releases/latest")
    require(latest["immutable"] and not latest["prerelease"] and not latest["draft"], "Expected immutable release")
    tag = latest["tag_name"]
    CHANGELOG["version_from_tag"](tag)
    base = sha + "^" if tagging else sha
    subprocess.run(["git", "merge-base", "--is-ancestor", tag, base], check=True)
    shipped = set(git("diff", "--name-only", tag, base, "--", "CmdPalAvControls", SDK).splitlines())
    require(shipped <= DEPENDENCIES, "Unreleased application changes")
    result = render(lambda p: git("show", f"{base}:{p}"), lambda p: git("show", f"{tag}:{p}"), tag)
    if not result:
        return
    new, updates = result
    if tagging:
        require(pr["head"]["ref"] == "release/dependencies-" + new
                and all(git("show", f"{sha}:{p}") == content for p, content in updates.items()),
                "Unexpected release intent")
    store.GATE["require_checks"](REPO, sha, store.GATE["release_checks"](), 15368, wait_seconds=240)
    if tagging:
        run, artifact = store.build_ids(sha)
        store.prepare(dict(operation="preview", source_sha=sha, build_run_id=run,
                           artifact_id=artifact, include_listing=True))
    require(github("branches/main")["commit"]["sha"] == sha, "Main advanced")
    with open(os.environ["GITHUB_OUTPUT"], "a") as out:
        print(f"tag={new}", file=out)
        print("action=" + ("tag" if tagging else "prepare"), file=out)


def open_pr(sha, tag):
    previous = github("releases/latest")["tag_name"]
    version, updates = render(lambda p: git("show", f"{sha}:{p}"), lambda p: git("show", f"{previous}:{p}"), previous)
    require(tag == version, "Release advanced")
    branch = "release/dependencies-" + tag
    title = "Prepare dependency patch " + tag
    require(github("branches/main")["commit"]["sha"] == sha, "Main advanced")
    store.GATE["gh_json"]("-X", "POST", f"repos/{REPO}/git/refs", "-f", "ref=refs/heads/" + branch, "-f", "sha=" + sha)
    payload = dict(branch=dict(repositoryNameWithOwner=REPO, branchName=branch), expectedHeadOid=sha,
                   message=dict(headline=title), fileChanges=dict(additions=[
                       dict(path=p, contents=base64.b64encode(updates[p].encode()).decode()) for p in (MANIFEST, LOG)]))
    query = "mutation($input:CreateCommitOnBranchInput!){createCommitOnBranch(input:$input){commit{oid}}}"
    body = json.dumps(dict(query=query, variables=dict(input=payload))).encode()
    head = json.loads(subprocess.check_output(["gh", "api", "graphql", "--input", "-"], input=body))
    oid = head["data"]["createCommitOnBranch"]["commit"]["oid"]
    pr = store.GATE["gh_json"]("-X", "POST", f"repos/{REPO}/pulls", "-f", "head=" + branch,
                              "-f", "base=main", "-f", "title=" + title, "-f",
                              "body=Generated from merged dependencies at " + sha + ". Verify MSIX and changelog in CI.")
    subprocess.run(["gh", "pr", "merge", str(pr["number"]), "--auto", "--squash", "--match-head-commit", oid], check=True)


if __name__ == "__main__":
    if sys.argv[1] == "plan":
        plan(os.environ["GITHUB_SHA"])
    elif sys.argv[1] == "verify":
        store.GATE["require_checks"](REPO, os.environ["GITHUB_SHA"], store.GATE["release_checks"](), 15368)
    else:
        require(sys.argv[1] == "prepare", "Unexpected operation")
        open_pr(os.environ["GITHUB_SHA"], os.environ["TAG"])
