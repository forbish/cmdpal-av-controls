"""Protected Store delivery. Never delete a draft or retry a write."""

import hashlib
import http.client
import io
import json
import os
import re
import subprocess
import sys
import time
import tempfile
from copy import deepcopy
from pathlib import Path
from urllib.parse import urlencode, urlsplit
from zipfile import ZipFile, ZipInfo

from store_candidate import BUNDLE, NAME, PRODUCT, PUBLISHER, event_inputs, number, require

HOST = "manage.devcenter.microsoft.com"
APP = f"/v1.0/my/applications/{PRODUCT}"
SUB = "/submissions/"


def request(host, method, path, headers, body=None):
    connection = http.client.HTTPSConnection(host, timeout=180)
    try:
        connection.request(method, path, body, headers)
        response = connection.getresponse()
        require(200 <= response.status < 300, f"HTTP {response.status}")
        return response.read()
    finally:
        connection.close()


def store_api():
    tenant = os.environ["STORE_TENANT_ID"]
    require(re.fullmatch("[0-9a-fA-F-]{36}", tenant), "Invalid tenant")
    form = urlencode(dict(grant_type="client_credentials", client_id=os.environ["STORE_CLIENT_ID"],
                          client_secret=os.environ["STORE_CLIENT_SECRET"], resource=f"https://{HOST}"))
    token = json.loads(request("login.microsoftonline.com", "POST", f"/{tenant}/oauth2/token",
                               {"Content-Type": "application/x-www-form-urlencoded"}, form))["access_token"]

    def api(method, path="", payload=None):
        body = json.dumps(payload).encode() if payload is not None else None
        raw = request(HOST, method, APP + path,
                      {"Authorization": "Bearer " + token, "Content-Type": "application/json"}, body)
        return json.loads(raw or b"{}")

    return api


def blob(method, url, data=None):
    u = urlsplit(url)
    require(u.scheme == "https" and re.fullmatch(r"[a-z0-9]+\.blob\.core\.windows\.net", u.netloc)
            and u.query and not u.fragment, "Invalid upload destination")
    headers = {"x-ms-version": "2021-12-02"}
    if method == "PUT":
        headers.update({"If-None-Match": "*", "x-ms-blob-type": "BlockBlob", "Content-Type": "application/zip"})
    return request(u.netloc, method, u.path + "?" + u.query, headers, data)


def state(api):
    app = api("GET")
    require(app["id"].upper() == PRODUCT and app["packageIdentityName"] == NAME
            and app["publisherName"] == PUBLISHER, "Wrong Store product")
    pending = app.get("pendingApplicationSubmission")
    return (number(app["lastPublishedApplicationSubmission"]["id"]),
            None if pending is None else number(pending["id"]))


def submission(api, sid):
    doc = api("GET", SUB + number(sid))
    require(doc["id"] == sid, "Wrong submission")
    return doc


def reconcile(api, sid, details):
    status = api("GET", SUB + number(sid) + "/status")
    doc = submission(api, sid)
    published, _ = state(api)
    current = status["status"]
    if current != doc["status"]:
        return doc, "Recheck"
    if current.endswith("Failed") or current == "Canceled" or status.get("statusDetails", {}).get("errors"):
        return doc, "Repair"
    if current != "Published":
        return doc, "Pending"
    packages = [p for p in doc["applicationPackages"]
                if p["fileName"] == f"CmdPalAvControls-{details['digest']}.msixbundle"]
    if published != sid or len(packages) != 1 or packages[0].get("version") != details["version"] or (
            packages[0]["fileStatus"] != "Uploaded"):
        return doc, "Mismatch"
    return doc, "Published"


def settings(doc):
    # Compare every inherited field except server-managed submission state.
    ignored = {"id", "status", "statusDetails", "fileUploadUrl", "targetPublishMode",
               "targetPublishDate", "applicationPackages"}
    require(doc["pricing"] and doc["listings"], "Missing pricing or listings")
    return {k: v for k, v in doc.items() if k not in ignored}


def replacement(published, details):
    packages = deepcopy(published["applicationPackages"])
    old, = [p for p in packages if p["fileName"] == details["replace"]]
    require(old["fileStatus"] == "Uploaded" and old["fileName"].lower().endswith(".msixbundle"),
            "Expected a published bundle")
    require(tuple(map(int, old["version"].split("."))) < tuple(map(int, details["version"].split("."))),
            "Version must increase")
    old["fileStatus"] = "PendingDelete"
    filename = f"CmdPalAvControls-{details['digest']}.msixbundle"
    packages.append(dict(fileName=filename, fileStatus="PendingUpload",
                         minimumDirectXVersion="None", minimumSystemRam="None"))
    return packages


def draft_differences(expected, actual, path=""):
    """Record field paths only. Never put Store values or upload links in diagnostics."""
    if expected == actual:
        return []
    if isinstance(expected, dict) and isinstance(actual, dict):
        result = []
        for key in sorted(expected.keys() | actual.keys()):
            field = f"{path}/{key}"
            if key not in expected or key not in actual:
                result.append(field)
            else:
                result.extend(draft_differences(expected[key], actual[key], field))
        return result
    if isinstance(expected, list) and isinstance(actual, list) and len(expected) == len(actual):
        return [field for i, pair in enumerate(zip(expected, actual))
                for field in draft_differences(*pair, f"{path}/{i}")]
    return [path]


def inherited_settings(doc):
    # Partner Center assigns each submission a new label. Keep it in the
    # published fingerprint so existing encrypted release plans stay valid.
    result = settings(doc)
    result.pop("friendlyName", None)
    return result


def compare_draft(doc, expected, packages):
    actual, wanted = map(deepcopy, (inherited_settings(doc), inherited_settings(expected)))
    # Account tier access has no bearing on a free listing. Compare all actual prices.
    for settings_copy in (actual, wanted):
        pricing = settings_copy["pricing"]
        if pricing.get("priceId") == "Free" and isinstance(pricing.get("isAdvancedPricingModel"), bool):
            pricing.pop("isAdvancedPricingModel")
        for listing in settings_copy["listings"].values():
            require(isinstance(listing, dict), "Invalid listing")
            # Partner Center interleaves roles. Stable sorting preserves screenshot order.
            images = listing.get("baseListing", {}).get("images", [])
            images.sort(key=lambda image: (image["imageType"], image["fileStatus"]))
    for locale, listing in wanted["listings"].items():
        images = listing.get("baseListing", {}).get("images", [])
        received = actual["listings"].get(locale, {}).get("baseListing", {}).get("images", [])
        for a, e in zip(received, images):
            if e["fileStatus"] == "PendingUpload" and "id" not in e:
                a.pop("id", None)
    differences = draft_differences(wanted, actual)
    received = sorted(deepcopy(doc["applicationPackages"]), key=lambda p: p["fileName"])
    requested = sorted(deepcopy(packages), key=lambda p: p["fileName"])
    for a, e in zip(received, requested):
        if e["fileStatus"] == "PendingDelete":
            # The retiring package stays bound by filename, ID, version and deletion status.
            a.pop("targetPlatform", None)
            e.pop("targetPlatform", None)
        if e["fileStatus"] == "PendingUpload":
            for key in ("capabilities", "languages", "targetDeviceFamilies"):
                if key not in e and a.get(key) in (None, []):
                    a.pop(key, None)
    return differences + draft_differences(requested, received, "/applicationPackages")


def verify_draft(doc, published, packages):
    require(doc["status"] == "PendingCommit" and not doc.get("statusDetails", {}).get("errors")
            and not compare_draft(doc, published, packages), "Draft is unavailable or metadata changed")


def add_listing(expected, plan, archive, version):
    locale, = [key for key in expected["listings"] if key.lower() == "en-us"]
    base = expected["listings"][locale]["baseListing"]
    require(base["title"] == plan["fields"]["title"], "Unexpected Store title")
    base.update(plan["fields"])
    roles = {image["role"] for image in plan["images"]}
    images = base["images"]
    for old in images:
        if old["imageType"] in roles:
            require(old["fileStatus"] == "Uploaded", "Unexpected image state")
            old["fileStatus"] = "PendingDelete"
    for image in plan["images"]:
        data = Path(image["path"]).read_bytes()
        require(hashlib.sha256(data).hexdigest() == image["digest"], "Changed listing image")
        name = version + "-" + image["digest"] + ".png"
        require(all(old["fileName"] != name for old in images), "Duplicate image name")
        archive.writestr(ZipInfo(name), data)
        images.append(dict(imageType=image["role"], fileName=name, fileStatus="PendingUpload", description=""))


def fingerprint(published, details):
    baseline = dict(id=published["id"], settings=settings(published), packages=published["applicationPackages"],
                    candidate={k: v for k, v in details.items() if k != "replace"})
    return hashlib.sha256(json.dumps(baseline, sort_keys=True).encode()).hexdigest()


def deliver(api, operation, details, bundle, save, stage=None, approved_plan=None):
    require(operation in ("preview", "stage", "certify", "release", "tag-release"), "Invalid operation")
    published_id, pending = state(api)
    published = submission(api, published_id)
    if operation == "tag-release":
        require(details.get("listing") and not pending and stage is None, "Unexpected release state")
        old, = published["applicationPackages"]
        details = dict(details, replace=old["fileName"])
        require(published["status"] == "Published", "No stable published baseline")
    plan = fingerprint(published, details)
    mode = "Immediate" if operation in ("release", "tag-release") else "Manual"
    creating = operation in ("stage", "release", "tag-release")
    if operation not in ("preview", "tag-release") and (details.get("listing") or operation == "release"):
        require(approved_plan == plan, "Preview differs from approved plan")
    receipt = dict(plan=plan, candidate=details, operation=operation, published=published_id, submission=pending)
    if operation == "preview":
        if details.get("listing") and not pending and not stage:
            with ZipFile(io.BytesIO(), "w") as archive:
                add_listing(deepcopy(published), details["listing"], archive, details["version"])
        sid = (stage and stage["submission"]) or pending
        evidence = None
        if stage and stage.get("submission"):
            doc, evidence = reconcile(api, sid, details)
        else:
            doc = submission(api, sid) if sid else published
        packages = [{k: p.get(k) for k in ("fileName", "version", "fileStatus")}
                    for p in published["applicationPackages"]]
        if stage and stage.get("status") in ("Created", "UpdateRequested") and pending and sid == pending:
            expected = deepcopy(published)
            if stage["status"] == "UpdateRequested":
                expected["applicationPackages"] = replacement(published, details)
                if details.get("listing"):
                    with ZipFile(io.BytesIO(), "w") as archive:
                        add_listing(expected, details["listing"], archive, details["version"])
            receipt["differences"] = compare_draft(doc, expected, expected["applicationPackages"])
            receipt["free"] = doc["pricing"].get("priceId") == "Free"
            if details.get("listing"):
                order = {details["version"] + "-" + item["digest"] + ".png": i
                         for i, item in enumerate(details["listing"]["images"])}
                receipt["image_order"] = [order.get(image["fileName"]) for listing in doc["listings"].values()
                                          for image in listing.get("baseListing", {}).get("images", [])
                                          if image["fileStatus"] == "PendingUpload"]
            receipt["errors"] = bool(doc.get("statusDetails", {}).get("errors"))
        save(dict(receipt, inspected=sid or published_id, evidence=evidence, status=doc["status"],
                  mode=doc.get("targetPublishMode"), packages=packages))
        if evidence:
            print(f"Store submission evidence: {evidence}. Customer availability unverified.")
            require(evidence not in ("Repair", "Mismatch"), "Inspect submission receipt before continuing")
        print(f"Preview fingerprint {plan}")
        print("Pending submission present" if pending else "No pending submission")
        return

    require(hashlib.sha256(bundle).hexdigest() == details["digest"], "Bundle changed")
    packages = replacement(published, details)
    expected = deepcopy(published)
    buffer = io.BytesIO()
    with ZipFile(buffer, "w") as archive:
        archive.writestr(ZipInfo(packages[-1]["fileName"]), bundle)
        if details.get("listing"):
            add_listing(expected, details["listing"], archive, details["version"])
    data = buffer.getvalue()
    updated = operation == "release" and stage and stage["status"] == "UpdateRequested"
    if operation == "release" and stage:
        require(pending and stage == dict(receipt, status="UpdateRequested" if updated else "Created") and published["status"] == "Published",
                "Expected the original untouched release draft")
        draft, evidence = reconcile(api, pending, details)
        require(evidence == "Pending" and draft["targetPublishMode"] in (mode, published["targetPublishMode"])
                and state(api) == (published_id, pending), "Release draft changed")
    elif creating:
        require(pending is None and stage is None, "Existing draft or stage reference")
        if operation == "tag-release":
            save(dict(receipt, status="PlanVerified"))
            require(state(api) == (published_id, None)
                    and fingerprint(submission(api, published_id), details) == plan,
                    "Store baseline changed before creation")
        save(dict(receipt, status="CreateRequested"))
        pending = number(api("POST", "/submissions")["id"])
        receipt["submission"] = pending
        save(dict(receipt, status="Created"))
        require(state(api) == (published_id, pending), "Draft changed during creation")
        draft = submission(api, pending)
    if creating and not updated:
        verify_draft(draft, published, published["applicationPackages"])
        draft.update(applicationPackages=packages, listings=expected["listings"], targetPublishMode=mode)
        draft.pop("targetPublishDate", None)
        draft.pop("fileUploadUrl", None)
        save(dict(receipt, status="UpdateRequested"))
        api("PUT", SUB + pending, draft)
    elif not creating:
        require(pending and stage == dict(receipt, operation="stage", status="UploadVerified"),
                "Stage receipt differs from this candidate or pending draft")

    def read_back():
        require(state(api) == (published_id, pending), "Published or pending submission changed")
        doc = submission(api, pending)
        verify_draft(doc, expected, packages)
        require(doc["targetPublishMode"] == mode, "Publishing mode changed")
        return doc

    draft = read_back()
    if creating:
        save(dict(receipt, status="UploadRequested"))
        blob("PUT", draft["fileUploadUrl"], data)
    require(blob("GET", draft["fileUploadUrl"]) == data, "Staged archive mismatch")
    read_back()
    if creating:
        save(dict(receipt, status="UploadVerified"))
        if operation == "stage":
            return

    save(dict(receipt, status="CommitRequested"))
    api("POST", SUB + pending + "/commit")
    save(dict(receipt, status="CommitAccepted"))
    committed = submission(api, pending)
    save(dict(receipt, status=committed["status"], mode=committed["targetPublishMode"]))
    require(committed["targetPublishMode"] == mode and committed["status"] in
            ("CommitStarted", "PreProcessing", "Certification", "PendingPublication", "Publishing", "Published"),
            "Check certification status manually")


def crypt(data, decrypt=False):
    key = os.environ["STORE_RECEIPT_KEY"]
    require(re.fullmatch("[0-9a-fA-F]{64}", key), "Expected 32-byte hexadecimal receipt key")
    args = ["gpg", "--batch", "--no-options", "--pinentry-mode", "loopback", "--passphrase-fd", "0",
            "--no-symkey-cache", "--output", "-"]
    args += ["--decrypt"] if decrypt else ["--symmetric", "--s2k-count", "65011712", "--cipher-algo", "AES256"]
    with tempfile.TemporaryDirectory(prefix="receipt-", dir=".") as home:
        return subprocess.check_output(args, input=key.encode() + b"\n" + data, stderr=subprocess.PIPE,
                                       env={**os.environ, "GNUPGHOME": Path(home).name})


def save_receipt(receipt):
    path = Path("receipt.gpg")
    path.with_suffix(".tmp").write_bytes(crypt(json.dumps(receipt).encode()))
    path.with_suffix(".tmp").replace(path)


def follow_publication(api, receipt, save):
    for attempt in range(6):
        if attempt:
            time.sleep(30)
        doc, evidence = reconcile(api, receipt["submission"], receipt["candidate"])
        save(dict(receipt, status=doc["status"], evidence=evidence))
        require(evidence not in ("Repair", "Mismatch"), "Store publication needs reconciliation")
        if evidence == "Published":
            print("Store publication confirmed. Customer availability unverified.")
            return
    print("::warning::Publication pending. Use preview with this delivery run ID. Do not resubmit.")


def main():
    inputs = event_inputs()
    operation = inputs["operation"]
    details = json.loads(Path("candidate.json").read_text())
    stage = None
    if inputs.get("stage_run_id"):
        stage = json.loads(crypt(Path("stage.gpg").read_bytes(), decrypt=True))
        if operation == "preview":
            details["listing"] = stage["candidate"].get("listing")
            if not details["replace"]:
                details["replace"] = stage["candidate"]["replace"]
        require((stage["operation"] == "stage" or
                 (operation == "preview" and stage["operation"] in ("release", "tag-release", "certify"))
                 or (operation == "release" and stage["operation"] == "release" and stage["status"] in ("Created", "UpdateRequested")))
                and stage["candidate"] == details, "Wrong stage run")
    require(operation != "certify" or stage, "Missing approved stage")
    if operation == "tag-release" and not os.environ.get("ALLOWED_OPERATION"):
        operation = "preview"
    require(operation == "preview" or os.environ.get("ALLOWED_OPERATION") == operation,
            "Environment has not enabled this operation")
    save_receipt(dict(candidate=details, operation=operation, status="Preflight",
                      submission=stage["submission"] if stage else None))
    api = store_api()
    deliver(api, operation, details, Path(BUNDLE).read_bytes(), save_receipt, stage, inputs.get("plan_sha256"))
    if operation in ("tag-release", "release"):
        receipt = json.loads(crypt(Path("receipt.gpg").read_bytes(), decrypt=True))
        follow_publication(api, receipt, save_receipt)


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        # Never emit HTTP exceptions, payloads, tokens, SAS URLs or draft details.
        sys.exit(f"Store step stopped ({type(exc).__name__}). Inspect the encrypted receipt and reconcile before retrying.")
