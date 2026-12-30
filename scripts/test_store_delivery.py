"""Offline Store contract fixtures. No GitHub, Partner Center or Azure calls."""

import hashlib
import io
import json
import os
import shutil
import subprocess
import tempfile
import unittest
from copy import deepcopy
from unittest.mock import patch
from zipfile import ZipFile

import store_candidate as build
import store_delivery as store


def zipped(entries):
    buffer = io.BytesIO()
    with ZipFile(buffer, "w") as archive:
        for name, value in entries.items():
            archive.writestr(name, value)
    return buffer.getvalue()


def bundle(arches=("x64", "arm64"), publisher=store.PUBLISHER, inner=store.NAME):
    identity = f'Publisher="{publisher}" Version="1.1.0.0"'
    entries = {}
    packages = ""
    for arch in arches:
        xml = f'<Package><Identity Name="{inner}" {identity} ProcessorArchitecture="{arch}"/></Package>'
        entries[arch] = zipped({"AppxManifest.xml": xml})
        packages += f'<Package Architecture="{arch}" FileName="{arch}" Version="1.1.0.0"/>'
    entries["AppxMetadata/AppxBundleManifest.xml"] = (
        f'<Bundle><Identity Name="{store.NAME}" {identity}/><Packages>{packages}</Packages></Bundle>')
    return zipped(entries)


class CandidateTests(unittest.TestCase):
    def test_release_checks_fail_closed(self):
        require_checks = build.GATE["require_checks"]
        with patch.dict(require_checks.__globals__, gh_json=lambda *args: [dict(check_runs=[])]):
            for checks in ([], build.GATE["release_checks"]()):
                with self.assertRaises(ValueError):
                    require_checks(build.REPO, "abc", checks, 15368)
        for app_id, result in ((15368, "skipped"), (1, "success")):
            check = dict(name="contractor", head_sha="abc", app=dict(id=app_id), status="completed", conclusion=result)
            with patch.dict(require_checks.__globals__, gh_json=lambda *args: [dict(check_runs=[check])]):
                with self.assertRaises(ValueError):
                    require_checks(build.REPO, "abc", ["contractor"], 15368)

    @patch.dict(os.environ, GITHUB_SHA="c" * 40)
    @patch("store_candidate.subprocess.run")
    def test_stage_on_older_main(self, git):
        source, staged = "a" * 40, "b" * 40
        run = dict(path=".github/workflows/store-delivery.yml", event="workflow_dispatch", head_branch="main",
                   head_repository=dict(full_name=build.REPO), head_sha=staged, status="completed", conclusion="success")
        build.verify_stage_run(run, source, inspect=False, reapproved_sha="c" * 40)
        self.assertEqual([call.args[0][-2:] for call in git.call_args_list], [[source, staged], [staged, "HEAD"]])
        build.verify_stage_run(run, source, inspect=True)
        automatic = dict(run, event="workflow_run")
        build.verify_stage_run(automatic, source, inspect=True)
        with self.assertRaises(ValueError):
            build.verify_stage_run(automatic, source, inspect=False, reapproved_sha="c" * 40)
        for missing_or_stale in ("", staged):
            with self.assertRaises(ValueError):
                build.verify_stage_run(run, source, inspect=False, reapproved_sha=missing_or_stale)
        run["conclusion"] = "failure"
        build.verify_stage_run(run, source, inspect=True)
        with self.assertRaises(ValueError):
            build.verify_stage_run(run, source, inspect=False)
        git.side_effect = subprocess.CalledProcessError(1, "git")
        with self.assertRaises(subprocess.CalledProcessError):
            build.verify_stage_run(run, source, inspect=True)

    @patch("store_candidate.github")
    def test_release_trigger(self, github):
        run = dict(head_branch="v1.1.1", head_sha="a" * 40, event="push", conclusion="success",
                   run_attempt=1, run_started_at="1", updated_at="3", path=".github/workflows/publish-source-release.yml",
                   head_repository=dict(full_name=build.REPO))
        release = dict(tag_name="v1.1.1", draft=False, prerelease=False, published_at="2", immutable=True, assets=[])
        runs = dict(total_count=1, workflow_runs=[dict(id=42, status="completed", conclusion="success")])
        item = dict(name="cmdpal-av-controls-store-candidate", expired=False, id=43)
        artifacts = dict(total_count=1, artifacts=[item])
        github.side_effect = [release, runs, artifacts]
        self.assertEqual(build.release_inputs(run)["artifact_id"], "43")
        for change in (dict(event="workflow_dispatch"), dict(run_attempt=2), dict(head_branch="main"),
                       dict(conclusion="failure"), dict(head_repository=dict(full_name="fork"))):
            with self.assertRaises(ValueError):
                build.release_inputs(dict(run, **change))
        for bad in (dict(draft=True), dict(prerelease=True), dict(published_at="0"), dict(immutable=False), dict(assets=["extra"])):
            github.side_effect = [dict(release, **bad)]
            with self.assertRaises(ValueError):
                build.release_inputs(run)
        for items in ([dict(item, expired=True)], [item, item]):
            github.side_effect = [release, runs, dict(total_count=len(items), artifacts=items)]
            with self.assertRaises(ValueError):
                build.release_inputs(run)

    def test_delivery_events(self):
        with patch.dict(os.environ, GITHUB_EVENT_NAME="workflow_run", GITHUB_REPOSITORY=build.REPO,
                        GITHUB_SHA="sha", GITHUB_EVENT_PATH="event", ALLOWED_OPERATION="tag-release"), \
                patch.object(build, "github", return_value={"commit": {"sha": "sha"}}), \
                patch.object(build, "release_inputs", return_value={"operation": "tag-release"}), \
                patch.object(build, "prepare", return_value=(b"bundle", dict(version="1", digest="abc"))), \
                patch.object(build.Path, "read_text", return_value='{"workflow_run":{}}'), \
                patch.object(build.Path, "write_bytes"), patch.object(build.Path, "write_text"), \
                patch.object(build.Path, "read_bytes", return_value=b"bundle"), \
                patch.object(store, "store_api"), patch.object(store, "save_receipt"), \
                patch.object(store, "crypt", return_value=b"{}"), patch.object(store, "follow_publication"), \
                patch.object(store, "deliver") as deliver:
            os.environ.pop("INPUTS", None)
            for raw in (None, "", "null", "{}"):
                if raw is not None:
                    os.environ["INPUTS"] = raw
                build.main()
                store.main()
                self.assertEqual(deliver.call_args.args[1], "tag-release")
            os.environ["INPUTS"] = '{"operation":"tag-release"}'
            for event in ("workflow_dispatch", "pull_request"):
                os.environ["GITHUB_EVENT_NAME"] = event
                with self.assertRaises(ValueError):
                    build.event_inputs()

    def test_identity(self):
        build.verify_bundle(bundle(), "1.1.0.0")
        for bad in (bundle(("x64",)), bundle(publisher="other"), bundle(inner="other")):
            with self.assertRaises(ValueError):
                build.verify_bundle(bad, "1.1.0.0")
        with self.assertRaises(ValueError):
            build.verify_bundle(bundle(), "1.2.0.0")

    def test_records(self):
        data = bundle()
        digest = hashlib.sha256(data).hexdigest()
        name = build.BUNDLE
        record = dict(commit="abc", version="1.1.0.0", file=name, trial=False, dirty=False, sha256=digest)

        def verify(approved=digest, **changes):
            entries = {name: data, name + ".json": json.dumps(dict(record, **changes)),
                       name + ".sha256": f"{digest} *{name}\r\n"}
            with ZipFile(io.BytesIO(zipped(entries))) as archive:
                return build.candidate(archive, "abc", "1.1.0.0", approved)

        self.assertEqual(verify(), (data, digest))
        for changes in (dict(dirty=True), dict(trial=True), dict(commit="wrong"),
                        dict(approved="wrong"), dict(sha256="wrong")):
            with self.assertRaises(ValueError):
                verify(**changes)

    def test_run(self):
        run = dict(path=".github/workflows/store-build.yml", event="workflow_dispatch", head_branch="main",
                   head_repository=dict(full_name=build.REPO), head_sha="abc", status="completed", conclusion="success")
        build.verify_run(run, "store-build", "abc")
        for key in ("path", "event", "head_branch", "head_sha", "status", "conclusion"):
            with self.assertRaises(ValueError):
                build.verify_run(dict(run, **{key: "other"}), "store-build", "abc")

    @patch("store_candidate.github")
    @patch("store_candidate.subprocess.check_output")
    def test_archive_digest(self, output, github):
        github.return_value = dict(workflow_run=dict(id=42), name="store", expired=False,
                                   digest="sha256:wrong")
        output.return_value = zipped({"file": "contents"})
        with self.assertRaises(ValueError):
            build.download("42", "1", "store")
        github.return_value["digest"] = "sha256:" + hashlib.sha256(output.return_value).hexdigest()
        with build.download("42", "1", "store") as archive:
            self.assertEqual(archive.read("file"), b"contents")

    @patch("store_candidate.github")
    def test_artifact_guard(self, github):
        github.return_value = dict(workflow_run=dict(id=42), name="store", expired=False)
        for run_id, name in (("41", "store"), ("42", "trial")):
            with self.assertRaises(ValueError):
                build.download(run_id, "1", name)


class DeliveryTests(unittest.TestCase):
    def setUp(self):
        self.bundle = b"fixture"
        self.details = dict(product=store.PRODUCT, version="1.1.0.0", replace="old.msixbundle",
                            digest=hashlib.sha256(self.bundle).hexdigest(), sha="abc", build="2", artifact="3")
        self.app = dict(id=store.PRODUCT, packageIdentityName=store.NAME, publisherName=store.PUBLISHER,
                        lastPublishedApplicationSubmission=dict(id="10"), pendingApplicationSubmission=None)
        self.live = dict(id="10", status="Published", targetPublishMode="Immediate",
                         pricing=dict(priceId="Free"), listings={"en-us": {"description": "old"}},
                         applicationPackages=[dict(fileName=name, fileStatus="Uploaded", version="1.0.0.0")
                                              for name in ("old.msixbundle", "other.appx")])
        self.writes = []
        self.receipts = []
        self.draft = None
        self.data = None
        self.interrupt = None
        mock = patch.object(store, "blob", self.blob)
        mock.start()
        self.addCleanup(mock.stop)

    def api(self, method, path="", payload=None):
        if method == "GET":
            if path == "/submissions/11/status":
                return dict(status=self.draft["status"])
            return deepcopy({"": self.app, "/submissions/10": self.live, "/submissions/11": self.draft}[path])
        self.writes.append((method, path))
        if (method, path) == ("POST", "/submissions"):
            self.draft = dict(deepcopy(self.live), id="11", status="PendingCommit", fileUploadUrl="private")
            self.app["pendingApplicationSubmission"] = dict(id="11")
            return deepcopy(self.draft)
        if (method, path) == ("PUT", "/submissions/11"):
            self.draft = dict(deepcopy(payload), fileUploadUrl="private")
        elif (method, path) == ("POST", "/submissions/11/commit"):
            self.assertEqual(self.draft["targetPublishMode"], getattr(self, "expected_mode", "Manual"))
            self.draft["status"] = "CommitStarted"
            if self.interrupt == "commit":
                raise TimeoutError
        else:
            self.fail("Unexpected Store mutation")

    def blob(self, method, url, data=None):
        self.assertEqual(url, "private")
        if method == "PUT":
            if self.data is not None:
                raise ValueError("Blob already exists")
            self.data = data
            if self.interrupt == "upload":
                raise TimeoutError
        return self.data

    def test_resume_only_untouched_created_release(self):
        self.expected_mode = "Immediate"
        self.live["targetPublishMode"] = "Manual"
        self.live["friendlyName"] = "Submission 1"
        self.api("POST", "/submissions")
        self.draft["friendlyName"] = "Submission 2"
        plan = store.fingerprint(self.live, self.details)
        self.assertNotEqual(plan, store.fingerprint(dict(self.live, friendlyName="changed"), self.details))
        original = dict(plan=plan, candidate=self.details, operation="release",
                        published="10", submission="11", status="Created")

        def resume(receipt):
            store.deliver(self.api, "release", self.details, self.bundle, self.receipts.append, receipt, plan)

        for change in (dict(submission="12"), dict(plan="other"), dict(status="UpdateRequested")):
            with self.assertRaises(ValueError):
                resume(dict(original, **change))
        self.draft["pricing"]["priceId"] = "changed"
        self.assertEqual(self.execute("preview", original)["differences"], ["/pricing/priceId"])
        with self.assertRaises(ValueError):
            resume(original)
        self.assertEqual(self.writes, [("POST", "/submissions")])
        self.draft["pricing"] = self.live["pricing"]
        resume(original)
        self.assertEqual(self.draft["friendlyName"], "Submission 2")
        self.draft["status"] = "PendingCommit"
        changed = dict(original, status="UpdateRequested")
        self.assertEqual(self.execute("preview", changed)["differences"], [])
        with self.assertRaises(ValueError):
            resume(changed)
        with self.assertRaises(ValueError):
            resume(original)
        self.assertEqual(self.writes, [("POST", "/submissions"), ("PUT", "/submissions/11"),
                                       ("POST", "/submissions/11/commit")])

    def execute(self, operation, stage=None):
        store.deliver(self.api, operation, self.details, self.bundle, self.receipts.append, stage)
        self.assertNotIn("private", json.dumps(self.receipts))
        return self.receipts[-1]

    def artwork(self):
        path = store.Path(__file__).resolve().parents[1] / "assets/store-tile-300.png"
        self.live["listings"] = {"en-US": {"baseListing": dict(title="AV", keywords=["audio"], images=[
            dict(imageType="Icon", fileName="old.png", fileStatus="Uploaded"),
            dict(imageType="MobileScreenshot", fileName="keep.png", fileStatus="Uploaded")])},
            "fr": {"title": "preserved"}}
        self.details["listing"] = dict(fields=dict(title="AV", releaseNotes="New icon"),
                                       images=[dict(role="Icon", path=str(path),
                                                    digest=hashlib.sha256(path.read_bytes()).hexdigest())])
        return self.execute("preview")["plan"]

    def release(self, plan):
        self.expected_mode = "Immediate"
        store.deliver(self.api, "release", self.details, self.bundle, self.receipts.append, approved_plan=plan)

    def test_release_with_artwork(self):
        plan = self.artwork()
        self.assertFalse(self.writes)
        self.release(plan)
        base = self.draft["listings"]["en-US"]["baseListing"]
        self.assertEqual(base["releaseNotes"], "New icon")
        self.assertEqual(base["keywords"], ["audio"])
        self.assertEqual(self.draft["listings"]["fr"], self.live["listings"]["fr"])
        self.assertEqual([i["fileStatus"] for i in base["images"]], ["PendingDelete", "Uploaded", "PendingUpload"])
        with ZipFile(io.BytesIO(self.data)) as archive:
            png = archive.read(base["images"][-1]["fileName"])
            self.assertEqual(hashlib.sha256(png).hexdigest(), self.details["listing"]["images"][0]["digest"])
        self.assertEqual(self.receipts[-1]["status"], "CommitStarted")
        with self.assertRaises(ValueError):
            self.release(plan)
        self.assertEqual(len(self.writes), 3)

    def test_automatic_release(self):
        self.artwork()
        self.expected_mode = "Immediate"
        with self.assertRaises(ValueError):
            self.execute("tag-release")
        self.assertFalse(self.writes)
        self.live["applicationPackages"].pop()
        self.details["replace"] = ""
        self.assertEqual(self.execute("tag-release")["status"], "CommitStarted")
        with self.assertRaises(ValueError):
            self.execute("tag-release")
        self.assertEqual(len(self.writes), 3)

    def test_resume_saved_update_without_put(self):
        self.expected_mode = "Immediate"
        self.api("POST", "/submissions")
        plan = store.fingerprint(self.live, self.details)
        stage = dict(plan=plan, candidate=self.details, operation="release", published="10",
                     submission="11", status="UpdateRequested")
        self.draft["applicationPackages"] = store.replacement(self.live, self.details)
        self.draft["applicationPackages"][-1].update(languages=[], capabilities=[], targetDeviceFamilies=[])
        self.draft["applicationPackages"][0]["targetPlatform"] = "Windows"
        self.draft["pricing"]["isAdvancedPricingModel"] = True
        self.assertEqual(self.execute("preview", stage)["differences"], [])
        store.deliver(self.api, "release", self.details, self.bundle, self.receipts.append, stage, plan)
        self.assertEqual(self.writes, [("POST", "/submissions"), ("POST", "/submissions/11/commit")])

    def test_role_grouping_preserves_screenshot_order(self):
        self.artwork()
        images = self.live["listings"]["en-US"]["baseListing"]["images"]
        images.extend(dict(imageType="Screenshot", fileStatus="PendingUpload", fileName=name)
                      for name in ("one.png", "two.png"))
        draft = dict(deepcopy(self.live), status="PendingCommit")
        received = draft["listings"]["en-US"]["baseListing"]["images"]
        received.append(received.pop(0))
        store.verify_draft(draft, self.live, self.live["applicationPackages"])
        received[1], received[2] = received[2], received[1]
        with self.assertRaises(ValueError):
            store.verify_draft(draft, self.live, self.live["applicationPackages"])

    def test_only_new_image_ids_can_change(self):
        self.artwork()
        draft = dict(deepcopy(self.live), status="PendingCommit")
        images = draft["listings"]["en-US"]["baseListing"]["images"]
        images[0]["fileStatus"] = "PendingUpload"
        expected = deepcopy(draft)
        images[0]["id"] = "new"
        store.verify_draft(draft, expected, expected["applicationPackages"])
        for image, field in ((images[0], "fileName"), (images[1], "id")):
            image[field] = "changed"
            with self.assertRaises(ValueError):
                store.verify_draft(draft, expected, expected["applicationPackages"])
            image.pop(field)
            if field == "fileName":
                image[field] = "old.png"

    def test_automatic_receipt_preview_only(self):
        receipt = dict(operation="tag-release", candidate=dict(self.details, listing={"notes": "original"}), submission="11")
        details = dict(self.details, replace="")
        self.draft = dict(self.live, id="11", status="Certification")
        with patch.object(store, "event_inputs", return_value=dict(operation="preview", stage_run_id="5")) as inputs, \
                patch.object(store.Path, "read_text", return_value=json.dumps(details)), \
                patch.object(store.Path, "read_bytes", return_value=self.bundle), \
                patch.object(store, "crypt", return_value=json.dumps(receipt)), \
                patch.object(store, "store_api", return_value=self.api), \
                patch.object(store, "save_receipt", self.receipts.append):
            store.main()
            self.assertEqual(self.receipts[-1]["inspected"], "11")
            self.assertEqual(self.receipts[-1]["candidate"]["listing"], {"notes": "original"})
            receipt["candidate"]["digest"] = "changed"
            store.crypt.return_value = json.dumps(receipt)
            with self.assertRaisesRegex(ValueError, "Wrong stage run"):
                store.main()
            receipt["candidate"]["digest"] = self.details["digest"]
            store.crypt.return_value = json.dumps(receipt)
            inputs.return_value = dict(operation="certify", stage_run_id="5")
            with self.assertRaisesRegex(ValueError, "Wrong stage run"):
                store.main()
            self.assertFalse(self.writes)

    @patch("store_delivery.time.sleep")
    def test_bounded_followup(self, sleep):
        stage = self.execute("stage")
        self.draft["status"] = "Certification"
        store.follow_publication(self.api, stage, self.receipts.append)
        self.assertEqual(sleep.call_count, 5)
        self.assertEqual(self.receipts[-1]["evidence"], "Pending")
        self.assertEqual(len(self.writes), 2)

    def test_publication_evidence(self):
        stage = self.execute("stage")
        self.draft["status"] = "Publishing"
        self.assertEqual(self.execute("preview", stage)["evidence"], "Pending")
        self.draft["status"] = "Published"
        new = self.draft["applicationPackages"][-1]
        new.update(version=self.details["version"], fileStatus="Uploaded")
        with self.assertRaises(ValueError):
            self.execute("preview", stage)
        self.app.update(lastPublishedApplicationSubmission=dict(id="11"), pendingApplicationSubmission=None)
        self.assertEqual(self.execute("preview", stage)["evidence"], "Published")
        new["version"] = "0.0.1.0"
        with self.assertRaises(ValueError):
            self.execute("preview", stage)
        for status in ("CertificationFailed", "Canceled"):
            self.draft["status"] = status
            with self.assertRaises(ValueError):
                self.execute("preview", stage)
            self.assertEqual(self.receipts[-1]["evidence"], "Repair")
        self.assertEqual(len(self.writes), 2)

    def test_release_drift(self):
        plan = self.artwork()
        self.live["pricing"]["priceId"] = "changed"
        with self.assertRaises(ValueError):
            self.release(plan)
        self.details["listing"]["images"][0]["digest"] = "wrong"
        with self.assertRaises(ValueError):
            self.release(store.fingerprint(self.live, self.details))
        self.assertFalse(self.writes)

    def test_release_interrupted(self):
        plan = self.artwork()
        self.interrupt = "upload"
        with self.assertRaises(TimeoutError):
            self.release(plan)
        with self.assertRaises(ValueError):
            self.release(plan)
        self.assertEqual(len(self.writes), 2)

    def test_lifecycle(self):
        self.execute("preview")
        self.assertFalse(self.writes)
        stage = self.execute("stage")
        self.assertEqual(stage["status"], "UploadVerified")
        self.assertEqual(self.draft["applicationPackages"][1], self.live["applicationPackages"][1])
        self.assertEqual(self.draft["listings"], self.live["listings"])
        self.assertEqual(self.draft["pricing"], self.live["pricing"])
        with ZipFile(io.BytesIO(self.data)) as archive:
            self.assertEqual(archive.namelist(), [self.draft["applicationPackages"][-1]["fileName"]])
            self.assertEqual(archive.read(archive.namelist()[0]), self.bundle)
        self.assertEqual(self.execute("certify", stage)["status"], "CommitStarted")
        self.assertEqual(len(self.writes), 3)

    def test_cannot_stage_with_unapproved_operation(self):
        with patch.dict(os.environ, GITHUB_EVENT_NAME='workflow_dispatch', INPUTS='{"operation":"stage"}', ALLOWED_OPERATION=""), \
                patch.object(store.Path, "read_text", return_value=json.dumps(self.details)), \
                patch.object(store, "store_api") as api:
            with self.assertRaises(ValueError):
                store.main()
            api.assert_not_called()

    def test_pending_and_interrupted_upload(self):
        self.interrupt = "upload"
        with self.assertRaises(TimeoutError):
            self.execute("stage")
        interrupted = self.receipts[-1]
        self.assertEqual(interrupted["status"], "UploadRequested")
        self.assertEqual(self.execute("preview")["submission"], "11")
        self.assertEqual(self.execute("preview", dict(interrupted, submission=None))["inspected"], "11")
        with self.assertRaises(ValueError):
            self.execute("stage")
        with self.assertRaises(ValueError):
            self.execute("certify", interrupted)
        self.assertEqual(len(self.writes), 2)

    def test_changed_pending_submission(self):
        stage = self.execute("stage")
        self.app["pendingApplicationSubmission"] = dict(id="12")
        with self.assertRaises(ValueError):
            self.execute("certify", stage)
        preview = self.execute("preview", stage)
        self.assertEqual((preview["submission"], preview["inspected"]), ("12", "11"))
        self.assertEqual(len(self.writes), 2)

    def test_ambiguous_commit(self):
        stage = self.execute("stage")
        self.interrupt = "commit"
        with self.assertRaises(TimeoutError):
            self.execute("certify", stage)
        self.assertEqual(self.receipts[-1]["status"], "CommitRequested")
        self.assertEqual(self.execute("preview", stage)["status"], "CommitStarted")
        with self.assertRaises(ValueError):
            self.execute("certify", stage)
        self.assertEqual(len(self.writes), 3)

    def test_reject_drift(self):
        stage = self.execute("stage")
        original = self.draft
        for changes in (dict(targetPublishMode="Immediate"), dict(pricing={"changed": True}),
                        dict(listings={"changed": True}), dict(applicationPackages=[]), dict(id="12")):
            self.draft = dict(original, **changes)
            with self.assertRaises(ValueError):
                self.execute("certify", stage)
        self.draft = original
        with self.assertRaises(ValueError):
            self.execute("certify", dict(stage, submission="12"))
        self.data = b"changed"
        with self.assertRaises(ValueError):
            self.execute("certify", stage)
        self.assertEqual(len(self.writes), 2)

    def test_no_create_on_mismatch(self):
        for changes in (dict(version="1.0.0.0"), dict(replace="missing"), dict(digest="wrong")):
            with self.assertRaises(ValueError):
                store.deliver(self.api, "stage", dict(self.details, **changes), self.bundle, self.receipts.append)
        self.app["id"] = "other"
        with self.assertRaises(ValueError):
            self.execute("stage")
        self.assertFalse(self.writes)

    def test_stage_receipt_bound_to_candidate(self):
        stage = self.execute("stage")
        for field in ("sha", "artifact", "build", "digest"):
            changed = dict(stage, candidate=dict(stage["candidate"], **{field: "changed"}))
            with self.assertRaises(ValueError):
                self.execute("certify", changed)
        self.assertEqual(len(self.writes), 2)


class TransportTests(unittest.TestCase):
    @patch("store_delivery.request")
    def test_blob_boundary(self, request):
        for url in ("http://x.blob.core.windows.net/?sig=s", "https://x.blob.core.windows.net.other/?sig=s"):
            with self.assertRaises(ValueError):
                store.blob("PUT", url, b"data")
        request.assert_not_called()
        store.blob("PUT", "https://x.blob.core.windows.net/a?sig=s", b"data")
        self.assertNotIn("Authorization", request.call_args.args[3])
        self.assertEqual(request.call_args.args[3]["If-None-Match"], "*")

    @unittest.skipUnless(shutil.which("gpg"), "GnuPG is required on the delivery runner")
    def test_private_receipt(self):
        with tempfile.TemporaryDirectory(dir=".") as home:
            with patch.dict(os.environ, GNUPGHOME=os.path.join(home, "missing"), STORE_RECEIPT_KEY="a" * 64):
                encrypted = store.crypt(b"internal")
                self.assertEqual(store.crypt(encrypted, decrypt=True), b"internal")
                with self.assertRaises(subprocess.CalledProcessError):
                    store.crypt(encrypted[:-10], decrypt=True)
