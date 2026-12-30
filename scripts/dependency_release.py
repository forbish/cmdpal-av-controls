"""Plan a patch from merged dependencies or verify the resulting metadata merge."""
import base64
import hashlib
import json
import os
import re
import runpy
import subprocess
import sys
import time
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


EVIDENCE = runpy.run_path(str(Path(__file__).resolve().parents[1] / ".github/scripts/dependency-evidence.py"))
ABSENT = "<absent>"


def versions(read):
    deps = json.loads(read(LOCK))["dependencies"]
    require(deps and all(deps), "Missing lock targets")
    result = {(target, name): entry["resolved"] for target, packages in deps.items()
              for name, entry in packages.items()}
    result["sdk", ".NET SDK"] = json.loads(read(SDK))["sdk"]["version"]
    for (_, name), version in result.items():
        require(re.fullmatch(r"[.A-Za-z0-9_-]+( SDK)?", name), "Invalid package name")
        require(re.fullmatch(r"[0-9]+(?:\.[0-9]+){1,3}", version), "Invalid dependency version")
    return result


def changes(previous, current):
    old, new = versions(previous), versions(current)
    return [(target, name, old.get((target, name), ABSENT), new.get((target, name), ABSENT))
            for target, name in sorted(old.keys() | new.keys())
            if old.get((target, name)) != new.get((target, name))]


# The #55 squash pins the reviewed delivery-only history back to v1.1.1.
ROLLOUT_TAG = "bbd8f56e40f9ae91cc4bfe23de094a7031e70f9d"
ROLLOUT_PARENT = "920d0a55bc7c47fa5b413e69960bf80280961732"
ROLLOUT_FILES = {
    ".github/contractor.json5", ".github/workflows/release-source.yml",
    "DEVELOPERS.md", "scripts/dependency_release.py", "scripts/test_store_dependencies.py",
}


def rollout(previous, source):
    if previous != ROLLOUT_TAG:
        return None
    anchor = git("rev-parse", source + "^").strip()
    if anchor == previous:
        return None
    require(git("rev-list", "--parents", "-1", anchor).split() == [anchor, ROLLOUT_PARENT],
            "Reconcile changes outside the reviewed rollout")
    require(set(git("diff", "--name-only", ROLLOUT_PARENT, anchor).splitlines()) == ROLLOUT_FILES,
            "Unexpected adoption files")
    pr, = [p for p in github(f"commits/{anchor}/pulls") if p["merge_commit_sha"] == anchor and p["merged_at"]]
    commit = github(f"commits/{anchor}")
    tree = git("rev-parse", anchor + "^{tree}").strip()
    require(pr["head"]["ref"] == "chore/contractor-dependency-evidence" and pr["base"]["ref"] == "main" and pr["base"]["sha"] == ROLLOUT_PARENT
            and pr["base"]["repo"]["full_name"] == pr["head"]["repo"]["full_name"] == REPO
            and pr["merge_commit_sha"] == commit["sha"] == anchor
            and commit["commit"]["verification"]["verified"] is True
            and commit["commit"]["tree"]["sha"] == tree
            and github(f"commits/{pr['head']['sha']}")["commit"]["tree"]["sha"] == tree,
            "Expected the signed, tested rollout squash")
    store.GATE["require_checks"](REPO, anchor, store.GATE["release_checks"](), 15368)
    return dict(merge=anchor, head=pr["head"]["sha"], tree=tree)


def qualify(previous, source):
    files = set(git("diff", "--name-only", source + "^", source).splitlines())
    baseline = rollout(previous, source)
    repairs = files - DEPENDENCIES
    require(all(re.fullmatch(r"CmdPalAvControls/CmdPalAvControls/((Devices|Pages)/[^/]+|CmdPalAvControlsCommandsProvider)\.cs", p) for p in repairs),
            "Unexpected dependency repair files")

    def delta(start, end):
        # The original Renovate head can be absent from a main-only checkout.
        if subprocess.run(["git", "cat-file", "-e", end + "^{commit}"], stderr=subprocess.DEVNULL).returncode:
            subprocess.run(["git", "fetch", "--no-tags", "origin", end], check=True)
        # Only the full release interval may inherit the verified rollout.
        # Read package versions from the actual previous release even here.
        paths = files if baseline and (start, end) == (previous, source) else set(
            git("diff", "--name-only", start, end).splitlines())
        require(paths <= DEPENDENCIES | repairs, "Reconcile unpublished files")
        def read(ref, path):
            return git("show", f"{ref}:{path}")
        if SDK in paths:
            configs = [json.loads(read(ref, SDK)) for ref in (start, end)]
            for config in configs:
                del config["sdk"]["version"]
            require(configs[0] == configs[1], "SDK settings changed")
        if PROPS in paths:
            roots = [ET.fromstring(read(ref, PROPS)) for ref in (start, end)]
            for root in roots:
                for item in root.findall("./ItemGroup/PackageVersion"):
                    del item.attrib["Version"]
            require(ET.tostring(roots[0]) == ET.tostring(roots[1]), "Package settings changed")
        rows = changes(lambda p: read(start, p), lambda p: read(end, p))
        require(rows or not paths & {SDK, LOCK, PROPS} and not repairs, "Unknown shipping change")
        return rows

    authors = [int(store.number(v)) for v in os.getenv("REPAIR_AUTHORS", "").split()]
    result = EVIDENCE["assess"](api=github, repo_id=1492858590, branch="main", source=source,
                               previous=previous, workflow=".github/workflows/build.yml",
                               job="Test and package (x64)", delta=delta, repair_authors=authors)
    require(result["verdict"] != "blocked", result["reason"])
    if repairs:
        # The protected Windows job runs the linked production sources in AvControlsChecks.
        job = github(f"actions/jobs/{result['workflow']['job']}")
        steps = [s for s in job["steps"] if s["name"] == "Run AV controls checks"]
        require(job["head_sha"] == result["head"] and job["run_attempt"] == result["workflow"]["attempt"]
                and len(steps) == 1 and steps[0]["status"] == "completed" and steps[0]["conclusion"] == "success",
                "Missing AV repair compatibility evidence")
    if result["verdict"] == "qualified":
        result["rollout"] = baseline
        return hashlib.sha256(json.dumps(result, sort_keys=True).encode()).hexdigest()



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
    rows = changes(previous, read)
    if not rows:
        return None
    values = sorted({f"{name} {new}" for _, name, _, new in rows if new != ABSENT})
    notes = "- Update dependencies for audio and video controls."
    if values:
        notes = "- Update " + ", ".join(values[:5]) + (" and related dependencies." if len(values) > 5 else ".")
    log = read(LOG)
    require(not CHANGELOG["has_changes"](CHANGELOG["section_body"](log, CHANGELOG["sections"](log), 0)),
            "Pending release notes require reconciliation")
    updated = CHANGELOG["prepare"](log, "v" + version, tag, REPO, notes)
    require(notes in updated and len(notes) <= 1500, "Unexpected release notes")
    return "v" + version, {MANIFEST: updated_manifest, LOG: updated}


def plan(sha, verify=False):
    files = set(git("diff", "--name-only", sha + "^", sha).splitlines())
    require(files & (DEPENDENCIES | {MANIFEST}), "No dependency or version change")
    pr, = [p for p in github(f"commits/{sha}/pulls") if p["merged_at"] and p["merge_commit_sha"] == sha
           and p["base"]["ref"] == "main" and p["head"]["repo"]["full_name"] == REPO]
    tagging = MANIFEST in files
    if tagging:
        require(pr["user"]["login"] == os.environ["RELEASE_BOT"], "Reconcile existing release intent")
        require(files == {MANIFEST, LOG}, "Unexpected release PR changes")
    latest = github("releases/latest")
    require(latest["immutable"] and not latest["prerelease"] and not latest["draft"], "Expected immutable release")
    tag = latest["tag_name"]
    CHANGELOG["version_from_tag"](tag)
    base = git("rev-parse", sha + "^").strip() if tagging else sha
    previous = git("rev-parse", tag + "^{commit}").strip()
    evidence = qualify(previous, base)
    if not evidence:
        require(not tagging and not verify, "Release metadata without shipping changes")
        return
    result = render(lambda p: git("show", f"{base}:{p}"), lambda p: git("show", f"{tag}:{p}"), tag)
    require(result, "No release metadata for qualified update")
    new, updates = result
    if tagging:
        require(pr["head"]["ref"] == f"release/dependencies-{new}-{evidence}"
                and all(git("show", f"{sha}:{p}") == content for p, content in updates.items()),
                "Unexpected release intent")
    # The builds run concurrently. Share one window and only recheck before writing.
    wait = 0 if verify else 40 * 60
    deadline = time.monotonic() + wait
    store.GATE["require_checks"](REPO, sha, store.GATE["release_checks"](), 15368, wait_seconds=wait)
    if tagging:
        run, artifact = store.build_ids(sha, deadline=deadline)
        store.prepare(dict(operation="preview", source_sha=sha, build_run_id=run,
                           artifact_id=artifact, include_listing=True))
    require(github("branches/main")["commit"]["sha"] == sha, "Main advanced")
    if verify:
        require(new == os.environ["TAG"] and evidence == os.environ["EVIDENCE"]
                and os.environ["ACTION"] == ("tag" if tagging else "prepare"),
                "Release plan changed")
        return
    with open(os.environ["GITHUB_OUTPUT"], "a") as out:
        print(f"tag={new}", file=out)
        print(f"evidence={evidence}", file=out)
        print("action=" + ("tag" if tagging else "prepare"), file=out)


def open_pr(sha, tag):
    previous = github("releases/latest")["tag_name"]
    version, updates = render(lambda p: git("show", f"{sha}:{p}"), lambda p: git("show", f"{previous}:{p}"), previous)
    require(tag == version, "Release advanced")
    branch = f"release/dependencies-{tag}-{os.environ['EVIDENCE']}"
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
        plan(os.environ["GITHUB_SHA"], verify=True)
    else:
        require(sys.argv[1] == "prepare", "Unexpected operation")
        open_pr(os.environ["GITHUB_SHA"], os.environ["TAG"])
