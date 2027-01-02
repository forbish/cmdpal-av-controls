"""Plan a release from a protected merge or verify the resulting metadata merge."""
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
TEST_LOCK = "CmdPalAvControls/AvControlsChecks/packages.lock.json"
DEPENDENCIES = {LOCK, PROPS, SDK, TEST_LOCK}
CHANGELOG = runpy.run_path(str(Path(__file__).resolve().parents[1] / ".github/scripts/release-changelog.py"))


def git(*args):
    return subprocess.check_output(["git", *args]).decode()


EVIDENCE = runpy.run_path(str(Path(__file__).resolve().parents[1] / ".github/scripts/dependency-evidence.py"))
decide = runpy.run_path(str(Path(__file__).resolve().parents[1] / ".github/scripts/release-choice.py"))["decide"]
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


# Signed #57 includes the reviewed control-only interval after v1.1.1.
ROLLOUT_TAG = "bbd8f56e40f9ae91cc4bfe23de094a7031e70f9d"
ROLLOUT_PARENT = "a6287c4d116f3fdaf15490dfa974b88f8ab98aae"
ROLLOUT_FILES = {"DEVELOPERS.md", "scripts/dependency_release.py", "scripts/test_store_dependencies.py"}
CONTROL_FILES = {
    "scripts/dependency_release.py", "scripts/test_store_dependencies.py",
    ".github/contractor.json5", ".github/scripts/release-choice.py",
    ".github/workflows/build.yml", ".github/workflows/dependency-release.yml",
}
CONTRACTOR = ".github/workflows/contractor-check.yml"
PIN = re.compile(r"^        uses: forbish/contractor@([a-f0-9]{40}) # v(1\.\d+\.\d+)$", re.M)


def check_pin(before, after):
    old, = PIN.finditer(before)
    new, = PIN.finditer(after)
    require(before[:old.start()] + new[0] + before[old.end():] == after and old[1] != new[1]
            and tuple(map(int, old[2].split("."))) < tuple(map(int, new[2].split("."))),
            "Expected only a compatible Contractor pin update")
    tag = "v" + new[2]
    release = store.GATE["gh_json"](f"repos/forbish/contractor/releases/tags/{tag}")
    require(release["tag_name"] == tag and release["immutable"] is True and release["published_at"]
            and not release["draft"] and not release["prerelease"], "Expected published Contractor release")
    commit = store.GATE["gh_json"](f"repos/forbish/contractor/commits/{tag}")
    require(commit["sha"] == new[1] and commit["commit"]["verification"]["verified"] is True,
            "Contractor release revision mismatch")


def routine_file(path):
    if path in {LOG, "THIRD-PARTY-NOTICES.md"}:
        return False
    return (path.endswith(".md") and ("/" not in path or path.startswith(("docs/", ".github/", "CmdPalAvControls/.github/")))
            or path in {".gitignore", ".github/renovate.json5", TEST_LOCK}
            or bool(re.fullmatch(r"scripts/test_store\w*\.py|CmdPalAvControls/AvControlsChecks/[\w/]+\.cs", path)))


def rollout(previous, source):
    initial = previous == ROLLOUT_TAG
    parent = ROLLOUT_PARENT if initial else previous
    end = git("rev-parse", source + "^").strip()
    interval = git("rev-list", "--first-parent", "--reverse", f"{parent}..{end}").split()
    evidence = []
    for sha in interval:
        require(git("rev-list", "--parents", "-1", sha).split() == [sha, parent],
                "Reconcile changes outside the reviewed rollout")
        files = changed(parent, sha)
        pr, = [p for p in github(f"commits/{sha}/pulls") if p["merge_commit_sha"] == sha and p["merged_at"]]
        head = EVIDENCE["same_project"](pr, 1492858590, "main")
        commit = github(f"commits/{sha}")
        tested = github(f"commits/{head}")["commit"]
        tree = git("rev-parse", sha + "^{tree}").strip()
        require(pr["base"]["sha"] == parent and commit["sha"] == sha
                and commit["commit"]["verification"]["verified"] is True
                and commit["commit"]["tree"]["sha"] == tested["tree"]["sha"] == tree,
                "Expected the signed, tested rollout squash")
        if initial and files == ROLLOUT_FILES and pr["head"]["ref"] == "fix/ci-pin-interval":
            initial = False
        elif files == {CONTRACTOR}:
            require(pr["user"]["id"] == EVIDENCE["RENOVATE"], "Expected Renovate CI update")
            require(all(git("ls-tree", ref, "--", CONTRACTOR).startswith("100644 blob ")
                        for ref in (parent, sha)), "Unexpected Contractor workflow mode")
            check_pin(reader(parent)(CONTRACTOR), reader(sha)(CONTRACTOR))
        elif sha == "104391e7b5e71fc7b72500b43589f936fd543185":
            # Signed #63 moved provenance to handbook without changing any managed file.
            require(files == {".github/contractor.json5"}, "Unexpected Contractor mapping")
        elif previous == ROLLOUT_TAG and files == ROLLOUT_FILES and pr["head"]["ref"] == "fix/nonshipping-history":
            require(pr["user"]["id"] == 45840949 and tested["verification"]["verified"] is True
                    and git("rev-parse", parent + ":scripts/dependency_release.py").strip()
                    == "0f7d3f9841a2a64158d3c9b05938791e41d69409", "Unexpected release adapter baseline")
        else:
            require(files and all(map(routine_file, files)), "Unexpected adoption files at " + sha)
            rows = git("diff", "--raw", "--no-renames", parent, sha).splitlines()
            require(len(rows) == len(files) and all(re.match(r":(100644|000000) (100644|000000) ", row)
                                                    for row in rows), "Unexpected non-shipping file mode")
        store.GATE["require_checks"](REPO, sha, store.GATE["release_checks"](), 15368)
        evidence.append(dict(merge=sha, head=head, tree=tree))
        parent = sha
    require(not initial and parent == end, "Missing adoption or incomplete interval")
    return evidence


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



def render(read, previous, tag, *, product=False):
    log = read(LOG)
    if product:
        summary = "Improve Audio and Video Controls."
    else:
        require(log == previous(LOG), "Pending release notes require reconciliation")
        rows = changes(previous, read)
        if not rows:
            return None
        values = sorted({f"{name} {new}" for _, name, _, new in rows if new != ABSENT})
        summary = "Update dependencies for audio and video controls."
        if values:
            summary = "Update " + ", ".join(values[:5]) + (" and related dependencies." if len(values) > 5 else ".")
    choice = decide(CHANGELOG, repository=REPO, previous_tag=tag, before=previous(LOG), current=log,
                    impact="product" if product else "dependency", summary=summary)
    version = choice["tag"][1:]
    require(all(int(n) <= 65535 for n in version.split(".")), "MSIX version overflow")
    manifest = read(MANIFEST)
    old = tag[1:] + ".0"
    root = ET.fromstring(manifest)
    identity, = root.findall("{*}Identity")
    require(root.tag.split("}")[-1] == "Package" and identity.get("Version") == old, "Release already pending")
    pattern = r'(<Identity\b[^>]*?\sVersion=")' + re.escape(old) + '"'
    updated_manifest = re.sub(pattern, lambda m: m[1] + version + '.0"', manifest, count=1)
    identity.set("Version", version + ".0")
    require(ET.tostring(ET.fromstring(updated_manifest)) == ET.tostring(root), "Unexpected manifest edit")
    listing = runpy.run_path(str(Path(__file__).with_name("store-listing.py")))
    log = choice["changelog"]
    notes = listing["store_notes"](CHANGELOG["section_body"](log, CHANGELOG["sections"](log), 1))
    require(listing["valid_text"](notes, 1500), "Expected customer-facing Store bullets")
    return choice["tag"], {MANIFEST: updated_manifest, LOG: choice["changelog"]}


def changed(base, source):
    return set(git("diff", "--no-renames", "--name-only", base, source).splitlines())


def product_files(files, read):
    art = json.loads(read("store/listing.json"))["artwork"]
    images = {art["windowsAndXbox"], art["posterArt"], art["boxArt"], *art["screenshots"], "assets/store-tile-300.png"}
    images.update({"store/listing.json", "CmdPalAvControls/Directory.Build.props", "LICENSE", "THIRD-PARTY-NOTICES.md"})
    return {p for p in files - DEPENDENCIES if p in images or p.startswith("CmdPalAvControls/CmdPalAvControls/")}


def reader(ref):
    return lambda path: git("show", f"{ref}:{path}")


def check_pr(base, source):
    files = changed(base, source)
    before, current = reader(base), reader(source)
    tag = "v" + ET.fromstring(before(MANIFEST)).find("{*}Identity").get("Version").removesuffix(".0")
    if files == {MANIFEST, LOG}:
        # The metadata push replays the exact source decision before tagging.
        product = LOG in changed(base + "^", base)
        expected = render(before, reader(base + "^"), tag, product=product)
        require(expected and all(current(p) == data for p, data in expected[1].items()), "Unexpected release metadata")
        return
    product = product_files(files, current)
    if files & DEPENDENCIES and LOG not in files:
        return  # Direct or repaired updates must pass the independent evidence check on merge.
    if product or LOG in files:
        require(product and not files & DEPENDENCIES, "Separate product and dependency changes")
        require(not files & CONTROL_FILES, "Separate product and release control changes")
        render(current, before, tag, product=True)


def product_evidence(previous, source):
    parent = git("rev-parse", source + "^").strip()
    baseline = rollout(previous, source)
    require(git("merge-base", previous, source).strip() == previous, "Release outside source history")
    pending = changed(previous, parent) - {TEST_LOCK}
    require(not (pending & (DEPENDENCIES | {LOG}) or product_files(pending, reader(parent))),
            "Reconcile earlier product changes")
    files = changed(parent, source)
    require(product_files(files, reader(source)) and not files & (DEPENDENCIES | CONTROL_FILES), "Expected a separate product change")
    pr, = [p for p in github(f"commits/{source}/pulls") if p["merged_at"] and p["merge_commit_sha"] == source]
    head = EVIDENCE["same_project"](pr, 1492858590, "main")
    commit = github(f"commits/{source}")
    tree = git("rev-parse", source + "^{tree}").strip()
    require(pr["base"]["sha"] == parent and len(commit["parents"]) == 1
            and commit["parents"][0]["sha"] == parent and commit["commit"]["verification"]["verified"] is True
            and commit["commit"]["tree"]["sha"] == github(f"commits/{head}")["commit"]["tree"]["sha"] == tree,
            "Expected signed product squash matching the tested tree")
    job = EVIDENCE["verified_job"](github, 1492858590, pr, ".github/workflows/build.yml", "Test and package (x64)")
    return hashlib.sha256(json.dumps([previous, source, head, tree, job, baseline], sort_keys=True).encode()).hexdigest()


def plan(sha, verify=False):
    files = changed(sha + "^", sha)
    if not verify and files and all(map(routine_file, files)):
        return
    if not files & (DEPENDENCIES | {MANIFEST, LOG}):
        require(not verify and not product_files(files, reader(sha)), "Missing release choice")
        return
    pr, = [p for p in github(f"commits/{sha}/pulls") if p["merged_at"] and p["merge_commit_sha"] == sha
           and p["base"]["ref"] == "main" and p["head"]["repo"]["full_name"] == REPO]
    tagging = MANIFEST in files and pr["user"]["login"] == os.environ["RELEASE_BOT"]
    if tagging:
        require(files == {MANIFEST, LOG}, "Unexpected release PR changes")
    else:
        require(files != {MANIFEST, LOG}, "Reconcile existing release intent")
    latest = github("releases/latest")
    require(latest["immutable"] and not latest["prerelease"] and not latest["draft"], "Expected immutable release")
    tag = latest["tag_name"]
    CHANGELOG["version_from_tag"](tag)
    base = git("rev-parse", sha + "^").strip() if tagging else sha
    previous = git("rev-parse", tag + "^{commit}").strip()
    product = LOG in changed(base + "^", base)
    evidence = product_evidence(previous, base) if product else qualify(previous, base)
    if not evidence:
        require(not tagging and not verify, "Release metadata without shipping changes")
        return
    result = render(reader(base), reader(base + "^" if product else tag), tag, product=product)
    require(result, "No release metadata for qualified update")
    new, updates = result
    if tagging:
        require(pr["head"]["ref"] == f"release/metadata-{new}-{evidence}"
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
    product = LOG in changed(sha + "^", sha)
    version, updates = render(reader(sha), reader(sha + "^" if product else previous), previous, product=product)
    require(tag == version, "Release advanced")
    branch = f"release/metadata-{tag}-{os.environ['EVIDENCE']}"
    title = "Prepare release " + tag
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
                              "body=Generated from protected main at " + sha + ". Verify MSIX and changelog in CI.")
    subprocess.run(["gh", "pr", "merge", str(pr["number"]), "--auto", "--squash", "--match-head-commit", oid], check=True)


if __name__ == "__main__":
    if sys.argv[1] == "check":
        check_pr(os.environ["BASE_SHA"], "HEAD")
    elif sys.argv[1] == "plan":
        plan(os.environ["GITHUB_SHA"])
    elif sys.argv[1] == "verify":
        plan(os.environ["GITHUB_SHA"], verify=True)
    else:
        require(sys.argv[1] == "prepare", "Unexpected operation")
        open_pr(os.environ["GITHUB_SHA"], os.environ["TAG"])
