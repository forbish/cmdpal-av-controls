"""Package-only Store pilot. Never publish, delete a draft or retry a write."""

import hashlib
import http.client
import io
import json
import os
import re
import subprocess
import sys
from copy import deepcopy
from pathlib import Path
from urllib.parse import urlencode, urlsplit
from zipfile import ZipFile, ZipInfo

from store_candidate import BUNDLE, NAME, PRODUCT, PUBLISHER, number, require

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
        headers.update({"x-ms-blob-type": "BlockBlob", "Content-Type": "application/zip"})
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


def verify_draft(doc, published, packages):
    require(doc["status"] == "PendingCommit" and not doc.get("statusDetails", {}).get("errors")
            and settings(doc) == settings(published), "Draft is unavailable or metadata changed")
    actual = sorted(doc["applicationPackages"], key=lambda p: p["fileName"])
    expected = sorted(packages, key=lambda p: p["fileName"])
    require(len(actual) == len(expected), "Package count changed")
    for a, e in zip(actual, expected):
        # Partner Center may populate additional derived fields for a new upload.
        require(a == e or (e["fileStatus"] == "PendingUpload" and all(a.get(k) == v for k, v in e.items())),
                "Unexpected package changes")


def deliver(api, operation, details, bundle, save, stage=None):
    require(operation in ("preview", "stage", "certify"), "Invalid operation")
    published_id, pending = state(api)
    published = submission(api, published_id)
    receipt = dict(candidate=details, operation=operation, published=published_id, submission=pending)
    if operation == "preview":
        sid = (stage and stage["submission"]) or pending
        doc = submission(api, sid) if sid else published
        packages = [{k: p.get(k) for k in ("fileName", "version", "fileStatus")}
                    for p in published["applicationPackages"]]
        save(dict(receipt, inspected=sid or published_id, status=doc["status"],
                  mode=doc.get("targetPublishMode"), packages=packages))
        print("Pending submission present" if pending else "No pending submission")
        return

    require(hashlib.sha256(bundle).hexdigest() == details["digest"], "Bundle changed")
    packages = replacement(published, details)
    buffer = io.BytesIO()
    with ZipFile(buffer, "w") as archive:
        archive.writestr(ZipInfo(packages[-1]["fileName"]), bundle)
    data = buffer.getvalue()
    if operation == "stage":
        require(pending is None and stage is None, "Existing draft or stage reference")
        save(dict(receipt, status="CreateRequested"))
        pending = number(api("POST", "/submissions")["id"])
        receipt["submission"] = pending
        save(dict(receipt, status="Created"))
        require(state(api) == (published_id, pending), "Draft changed during creation")
        draft = submission(api, pending)
        verify_draft(draft, published, published["applicationPackages"])
        draft.update(applicationPackages=packages, targetPublishMode="Manual")
        draft.pop("targetPublishDate", None)
        draft.pop("fileUploadUrl", None)
        save(dict(receipt, status="UpdateRequested"))
        api("PUT", SUB + pending, draft)
    else:
        require(pending and stage == dict(receipt, operation="stage", status="UploadVerified"),
                "Stage receipt differs from this candidate or pending draft")

    def read_back():
        require(state(api) == (published_id, pending), "Published or pending submission changed")
        doc = submission(api, pending)
        verify_draft(doc, published, packages)
        require(doc["targetPublishMode"] == "Manual", "Manual hold missing")
        return doc

    draft = read_back()
    if operation == "stage":
        save(dict(receipt, status="UploadRequested"))
        blob("PUT", draft["fileUploadUrl"], data)
    require(blob("GET", draft["fileUploadUrl"]) == data, "Staged archive mismatch")
    read_back()
    if operation == "stage":
        save(dict(receipt, status="UploadVerified"))
        return

    save(dict(receipt, status="CommitRequested"))
    api("POST", SUB + pending + "/commit")
    save(dict(receipt, status="CommitAccepted"))
    committed = submission(api, pending)
    save(dict(receipt, status=committed["status"], mode=committed["targetPublishMode"]))
    require(committed["targetPublishMode"] == "Manual" and committed["status"] in
            ("CommitStarted", "PreProcessing", "Certification", "PendingPublication"),
            "Check certification status manually")


def crypt(data, decrypt=False):
    key = os.environ["STORE_RECEIPT_KEY"]
    require(re.fullmatch("[0-9a-fA-F]{64}", key), "Expected 32-byte hexadecimal receipt key")
    args = ["gpg", "--batch", "--no-options", "--pinentry-mode", "loopback", "--passphrase-fd", "0",
            "--no-symkey-cache", "--output", "-"]
    args += ["--decrypt"] if decrypt else ["--symmetric", "--s2k-count", "65011712", "--cipher-algo", "AES256"]
    return subprocess.check_output(args, input=key.encode() + b"\n" + data, stderr=subprocess.PIPE)


def save_receipt(receipt):
    path = Path("receipt.gpg")
    path.with_suffix(".tmp").write_bytes(crypt(json.dumps(receipt).encode()))
    path.with_suffix(".tmp").replace(path)


def main():
    inputs = json.loads(os.environ["INPUTS"])
    operation = inputs["operation"]
    details = json.loads(Path("candidate.json").read_text())
    stage = None
    if inputs.get("stage_run_id"):
        stage = json.loads(crypt(Path("stage.gpg").read_bytes(), decrypt=True))
        require(stage["operation"] == "stage" and stage["candidate"] == details, "Wrong stage run")
    require(operation != "certify" or stage, "Missing approved stage")
    require(operation == "preview" or os.environ.get("ALLOWED_OPERATION") == operation,
            "Environment has not enabled this operation")
    save_receipt(dict(candidate=details, operation=operation, status="Preflight",
                      submission=stage["submission"] if stage else None))
    deliver(store_api(), operation, details, Path(BUNDLE).read_bytes(), save_receipt, stage)


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        # Never emit HTTP exceptions, payloads, tokens, SAS URLs or draft details.
        sys.exit(f"Store step stopped ({type(exc).__name__}). Inspect the encrypted receipt and reconcile before retrying.")
