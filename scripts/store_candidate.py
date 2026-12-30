"""Bind a Store candidate to a successful protected-branch build."""

import hashlib
import io
import json
import os
import re
import runpy
import subprocess
import time
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZipFile

REPO = "forbish/cmdpal-av-controls"
PRODUCT = "9NJTL6N31851"
NAME = "Forbish.AudioandVideoControls"
PUBLISHER = "CN=855966FA-6B5C-4FFD-BB1B-C05CD5D25B11"
BUNDLE = "CmdPalAvControls-store.msixbundle"
GATE = runpy.run_path(str(Path(__file__).resolve().parents[1] / ".github/scripts/release-gate.py"))


def require(condition, message):
    if not condition:
        raise ValueError(message)


def number(value):
    require(isinstance(value, str) and re.fullmatch(r"[1-9][0-9]{0,19}", value), "Invalid ID")
    return value


def github(path):
    return GATE["gh_json"](f"repos/{REPO}/{path}")


def verify_run(run, workflow, sha, inspect=False):
    require(run["path"] == f".github/workflows/{workflow}.yml"
            and (run["event"] == "workflow_dispatch" or (workflow == "store-build" and run["event"] == "push")
                 or (inspect and workflow == "store-delivery" and run["event"] == "workflow_run"))
            and run["head_branch"] == "main"
            and run["head_repository"]["full_name"] == REPO and run["head_sha"] == sha
            and run["status"] == "completed" and (inspect or run["conclusion"] == "success"),
            "Unexpected workflow, repository, commit or run result")


def verify_stage_run(run, source, inspect, reapproved_sha=""):
    # Delivery code can advance on main while a draft awaits owner approval.
    staged = run["head_sha"]
    require(re.fullmatch("[0-9a-f]{40}", staged), "Invalid staging revision")
    verify_run(run, "store-delivery", staged, inspect=inspect)
    for older, newer in ((source, staged), (staged, "HEAD")):
        subprocess.run(["git", "merge-base", "--is-ancestor", older, newer], check=True)
    if not inspect and staged != os.environ["GITHUB_SHA"]:
        require(reapproved_sha == os.environ["GITHUB_SHA"],
                "Main advanced. Preview the original stage and explicitly approve the new main SHA.")


def download(run_id, artifact_id, name):
    path = f"actions/artifacts/{number(artifact_id)}"
    artifact = github(path)
    require(str(artifact["workflow_run"]["id"]) == run_id and artifact["name"] == name
            and not artifact["expired"], "Artifact is expired or belongs to another run")
    data = subprocess.check_output(["gh", "api", f"repos/{REPO}/{path}/zip"])
    require(artifact["digest"] == "sha256:" + hashlib.sha256(data).hexdigest(),
            "Artifact archive digest mismatch")
    return ZipFile(io.BytesIO(data))


def manifest(archive, path):
    require(len(set(archive.namelist())) == len(archive.namelist()), "Duplicate archive entry")
    return ET.fromstring(archive.read(path))


def verify_bundle(data, version):
    expected = {"Name": NAME, "Publisher": PUBLISHER, "Version": version}
    with ZipFile(io.BytesIO(data)) as bundle:
        root = manifest(bundle, "AppxMetadata/AppxBundleManifest.xml")
        require(expected.items() <= root.find("{*}Identity").attrib.items(), "Wrong bundle identity")
        packages = root.findall("{*}Packages/{*}Package")
        require(sorted(p.get("Architecture") for p in packages) == ["arm64", "x64"],
                "Expected exactly ARM64 and x64")
        for package in packages:
            require(package.get("Type", "application") == "application"
                    and package.get("Version") == version, "Unexpected package")
            with ZipFile(io.BytesIO(bundle.read(package.attrib["FileName"]))) as msix:
                identity = manifest(msix, "AppxManifest.xml").find("{*}Identity")
                wanted = dict(expected, ProcessorArchitecture=package.attrib["Architecture"])
                require(wanted.items() <= identity.attrib.items(), "Wrong inner package identity")


def candidate(archive, sha, version, digest):
    data = archive.read(BUNDLE)
    actual = hashlib.sha256(data).hexdigest()
    require(not digest or actual == digest, "Candidate differs from approved SHA-256")
    record = json.loads(archive.read(BUNDLE + ".json"))
    require(record["commit"] == sha and record["version"] == version and record["file"] == BUNDLE
            and record["trial"] is False and record["dirty"] is False and record["sha256"] == actual
            and archive.read(BUNDLE + ".sha256").decode().strip() == f"{actual} *{BUNDLE}",
            "Invalid build provenance or checksum")
    verify_bundle(data, version)
    return data, actual


def listing_plan(archive, sha):
    renderer = runpy.run_path(str(Path(__file__).with_name("store-listing.py")))
    source = renderer["read_source"]()
    require(source == json.loads(subprocess.check_output(["git", "show", f"{sha}:store/listing.json"])),
            "Listing source changed since candidate build")
    fields = json.loads(archive.read(BUNDLE + ".listing.json"))
    require(source["productId"] == PRODUCT and fields == renderer["listing_fields"](),
            "Candidate listing differs from reviewed listing")
    art = source["artwork"]
    images = []
    for role, paths in (("Screenshot", art["screenshots"]), ("StoreLogoSquare", [art["boxArt"]]),
                        ("StoreLogo9x16", [art["posterArt"]]), ("PromotionalArt16x9", [art["windowsAndXbox"]]),
                        ("Icon", ["assets/store-tile-300.png"])):
        for path in paths:
            data = (renderer["ROOT"] / path).read_bytes()
            require(data == subprocess.check_output(["git", "show", f"{sha}:{path}"]), "Artwork changed")
            if role == "Icon":
                require(data[16:24] == (300).to_bytes(4, "big") * 2, "Invalid tile dimensions")
            images.append(dict(role=role, path=path, digest=hashlib.sha256(data).hexdigest()))
    listing = fields["listings"]["en-us"]["baseListing"]
    require(set(listing) == {"title", "copyrightAndTrademarkInfo", "description", "shortDescription",
                             "features", "releaseNotes"}, "Unexpected listing fields")
    return dict(fields=listing, images=images)


def release_inputs(run):
    tag = run["head_branch"]
    sha = run["head_sha"]
    require(run["path"] == ".github/workflows/publish-source-release.yml"
            and run["head_repository"]["full_name"] == REPO and run["event"] == "push"
            and run["conclusion"] == "success" and run["run_attempt"] == 1
            and re.fullmatch(r"v[0-9]+\.[0-9]+\.[0-9]+", tag)
            and re.fullmatch("[0-9a-f]{40}", sha), "Unexpected release trigger")
    release = github(f"releases/tags/{tag}")
    require(release["tag_name"] == tag and not release["draft"] and not release["prerelease"]
            and release["immutable"] is True and not release["assets"]
            and run["run_started_at"] <= release["published_at"] <= run["updated_at"],
            "Expected a new immutable stable source release")
    build_id, artifact_id = build_ids(sha)
    return dict(operation="tag-release", source_sha=sha, tag=tag, build_run_id=build_id,
                artifact_id=artifact_id, include_listing=True)


def build_ids(sha, *, deadline=None):
    if deadline is None:
        deadline = time.monotonic() + 600
    while True:
        runs = github(f"actions/workflows/store-build.yml/runs?head_sha={sha}&branch=main&per_page=100")
        require(runs["total_count"] == len(runs["workflow_runs"]), "Incomplete candidate history")
        if runs["workflow_runs"] and all(r["status"] == "completed" for r in runs["workflow_runs"]):
            break
        require(time.monotonic() < deadline, "No completed Store build within the release window")
        time.sleep(20)
    candidates = []
    for build in runs["workflow_runs"]:
        if build["conclusion"] != "success":
            continue
        artifacts = github(f"actions/runs/{number(str(build['id']))}/artifacts")
        require(artifacts["total_count"] == len(artifacts["artifacts"]), "Incomplete artifact history")
        for item in artifacts["artifacts"]:
            if item["name"] == "cmdpal-av-controls-store-candidate" and not item["expired"]:
                candidates.append((str(build["id"]), str(item["id"])))
    require(len(candidates) == 1, "Need one completed, unexpired candidate on the release commit")
    return candidates[0]


def prepare(inputs):
    sha = inputs["source_sha"]
    require(re.fullmatch("[0-9a-f]{40}", sha), "Expected full source SHA")
    run_id = number(inputs["build_run_id"])
    artifact_id = number(inputs["artifact_id"])
    run = github(f"actions/runs/{run_id}")
    verify_run(run, "store-build", sha)
    require(run["run_attempt"] == 1, "Expected original build attempt")
    subprocess.run(["git", "merge-base", "--is-ancestor", sha, "HEAD"], check=True)
    path = "CmdPalAvControls/CmdPalAvControls/Package.appxmanifest"
    xml = subprocess.check_output(["git", "show", f"{sha}:{path}"])
    version = ET.fromstring(xml).find("{*}Identity").attrib["Version"]
    GATE["require_checks"](REPO, sha, GATE["release_checks"](), 15368)
    digest = inputs.get("sha256", "")
    if inputs["operation"] != "preview":
        if inputs["operation"] in ("stage", "release") and sha != os.environ["GITHUB_SHA"]:
            require(inputs.get("reapproved_sha") == os.environ["GITHUB_SHA"], "Review current main")
        if inputs["operation"] != "tag-release":
            require(digest and inputs.get("replace_file"), "Approve a digest and existing package")
        require(re.fullmatch(r"\d+\.\d+\.\d+\.0", version), "Invalid release version")
        tag = "v" + version[:-2]
        require(inputs.get("tag", tag) == tag, "Release version differs from manifest")
        ref = subprocess.check_output(["git", "rev-parse", f"refs/tags/{tag}^{{commit}}"], text=True)
        require(ref.strip() == sha, "Release tag mismatch")
    with download(run_id, artifact_id, "cmdpal-av-controls-store-candidate") as archive:
        data, actual = candidate(archive, sha, version, digest)
        # Read-only recovery uses the authenticated listing in the original receipt.
        inspect = inputs["operation"] == "preview" and inputs.get("stage_run_id")
        listing = listing_plan(archive, sha) if inputs.get("include_listing") is True and not inspect else None
    return data, dict(listing=listing, product=PRODUCT, sha=sha, version=version, digest=actual,
                      build=run_id, artifact=artifact_id, replace=inputs.get("replace_file", ""))


def event_inputs():
    event = os.environ["GITHUB_EVENT_NAME"]
    if event == "workflow_run":
        return {"operation": "tag-release"}
    require(event == "workflow_dispatch", "Unexpected delivery event")
    inputs = json.loads(os.environ["INPUTS"])
    require(inputs["operation"] in ("preview", "stage", "certify", "release"), "Unknown operation")
    return inputs


def main():
    inputs = event_inputs()
    require(os.environ["GITHUB_REPOSITORY"] == REPO
            and github("branches/main")["commit"]["sha"] == os.environ["GITHUB_SHA"],
            "Dispatch the current main revision")
    require(inputs["operation"] != "certify" or inputs.get("stage_run_id"), "Missing stage ID")
    require(inputs["operation"] != "stage" or not inputs.get("stage_run_id"), "Unexpected stage ID")
    if os.environ["GITHUB_EVENT_NAME"] == "workflow_run":
        inputs = release_inputs(json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text())["workflow_run"])
    data, details = prepare(inputs)
    print(f"Verified {details['version']} SHA-256 {details['digest']}")
    if inputs.get("stage_run_id"):
        stage = number(inputs["stage_run_id"])
        run = github(f"actions/runs/{stage}")
        if inputs["operation"] == "release":
            require(run["event"] == "workflow_dispatch" and run["conclusion"] == "failure"
                    and run["run_attempt"] == 1 and inputs.get("reapproved_sha") == os.environ["GITHUB_SHA"],
                    "Recovery requires an interrupted manual release and current main approval")
        verify_stage_run(run, details["sha"], inspect=inputs["operation"] in ("preview", "release"),
                         reapproved_sha=inputs.get("reapproved_sha", ""))
        artifacts = github(f"actions/runs/{stage}/artifacts")["artifacts"]
        receipt, = [a for a in artifacts if a["name"] == "store-receipt"]
        with download(stage, str(receipt["id"]), "store-receipt") as archive:
            Path("stage.gpg").write_bytes(archive.read("receipt.gpg"))
    Path(BUNDLE).write_bytes(data)
    Path("candidate.json").write_text(json.dumps(details))


if __name__ == "__main__":
    main()
