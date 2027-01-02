"""Exercise the same patch writer used for release PRs and merge verification."""
import json
import os
import unittest
from unittest.mock import Mock, patch
from pathlib import Path

import dependency_release as release


class DependencyTests(unittest.TestCase):
    def setUp(self):
        root = Path(__file__).resolve().parents[1]
        self.base = {p: (root / p).read_text(encoding="utf-8") for p in (release.SDK, release.LOCK)}
        self.base[release.LOG] = "# Changelog\n\n## [Unreleased]\n\n## [1.1.1]\n\n- First release.\n"
        self.base[release.MANIFEST] = '<Package><Identity Version="1.1.1.0" /></Package>'
        self.base[release.SDK] = '{"sdk":{"version":"10.0.405"}}'
        self.current = dict(self.base)

    def render(self):
        return release.render(self.current.__getitem__, self.base.__getitem__, "v1.1.1")

    def test_product_choice(self):
        for bump, version in (("patch", "1.1.2"), ("minor", "1.2.0"), ("major", "2.0.0")):
            self.current[release.LOG] = self.base[release.LOG].replace(
                "[Unreleased]", f"[Unreleased]\n\nRelease: {bump}\n\n- Refresh the icon.")
            tag, files = release.render(self.current.get, self.base.get, "v1.1.1", product=True)
            self.assertEqual(tag, "v" + version)
            self.assertIn(f'Version="{version}.0"', files[release.MANIFEST])
            self.assertNotIn("Release:", files[release.LOG])
            self.assertIn("- Refresh the icon.", files[release.LOG])
            release.CHANGELOG["check"](files[release.LOG], version)

    def test_choice_requires_product_and_unchanged_history(self):
        for marker in ("", "Release: micro", "Release: patch\nRelease: minor"):
            self.current[release.LOG] = self.base[release.LOG].replace("[Unreleased]", "[Unreleased]\n\n" + marker)
            with self.assertRaises(ValueError):
                release.render(self.current.get, self.base.get, "v1.1.1", product=True)
        self.current[release.LOG] = self.base[release.LOG].replace("[Unreleased]", "[Unreleased]\n\nRelease: patch")
        with self.assertRaises(ValueError):
            self.render()
        self.current[release.LOG] = self.current[release.LOG].replace("First", "Edited")
        with self.assertRaises(ValueError):
            release.render(self.current.get, self.base.get, "v1.1.1", product=True)

    def test_product_pr_and_metadata_replay(self):
        listing = Path(__file__).resolve().parents[1] / "store/listing.json"
        self.current["store/listing.json"] = listing.read_text(encoding="utf-8")
        files = {"assets/store-preview.png", release.LOG}
        self.current[release.LOG] = self.base[release.LOG].replace("[Unreleased]", "[Unreleased]\n\nRelease: minor")
        _, metadata = release.render(self.current.get, self.base.get, "v1.1.1", product=True)
        revisions = {"base": self.base, "source^": self.base, "source": self.current, "pr": metadata}
        with patch.object(release, "reader", lambda ref: revisions[ref].__getitem__), \
                patch.object(release, "changed", lambda a, b: set(metadata) if b == "pr" else files):
            release.check_pr("base", "source")
            release.check_pr("source", "pr")
            metadata[release.LOG] += "drift"
            with self.assertRaisesRegex(ValueError, "Unexpected release metadata"):
                release.check_pr("source", "pr")
            files.remove(release.LOG)
            self.current[release.LOG] = self.base[release.LOG]
            with self.assertRaisesRegex(ValueError, "start Unreleased"):
                release.check_pr("base", "source")
            files.clear()
            files.add("README.md")
            release.check_pr("base", "source")
            for packaged in ("THIRD-PARTY-NOTICES.md", "LICENSE"):
                files.add(packaged)
                with self.assertRaisesRegex(ValueError, "start Unreleased"):
                    release.check_pr("base", "source")
                files.remove(packaged)

    def test_patch(self):
        self.current[release.MANIFEST] = '<Package><!-- Version="1.1.1.0" --><Identity Version="1.1.1.0" /></Package>'
        self.assertIsNone(self.render())
        self.current[release.SDK] = '{"sdk":{"version":"10.0.406"}}'
        tag, files = self.render()
        self.assertEqual(tag, "v1.1.2")
        self.assertEqual(files[release.MANIFEST],
                         '<Package><!-- Version="1.1.1.0" --><Identity Version="1.1.2.0" /></Package>')
        self.assertIn("- Update .NET SDK 10.0.406.", files[release.LOG])
        self.current.update(files)
        with self.assertRaises(ValueError):
            self.render()

    def test_nuget(self):
        self.current[release.LOCK] = '{"dependencies":{"test":{"Example":{"resolved":"2.3.4"}}}}'
        self.assertIn("Example 2.3.4", self.render()[1][release.LOG])
        self.current[release.LOG] = self.current[release.LOG].replace("[Unreleased]", "[Unreleased]\n- Pending")
        with self.assertRaises(ValueError):
            self.render()

    def test_slow_store_build_and_expired_window(self):
        queued = dict(total_count=1, workflow_runs=[dict(status="in_progress")])
        ready = dict(total_count=1, workflow_runs=[dict(id=1, status="completed", conclusion="success")])
        artifacts = dict(total_count=1, artifacts=[
            dict(name="cmdpal-av-controls-store-candidate", id=2, expired=False)])
        with patch.object(release.store, "github", side_effect=[queued, ready, artifacts, queued]), \
                patch.object(release.time, "monotonic", return_value=1200), patch.object(release.time, "sleep"):
            self.assertEqual(release.store.build_ids(SOURCE, deadline=2400), ("1", "2"))
            with self.assertRaisesRegex(ValueError, "release window"):
                release.store.build_ids(SOURCE, deadline=1200)

    def test_tag_requires_checks_and_bundle(self):
        import tempfile

        self.current[release.SDK] = '{"sdk":{"version":"10.0.406"}}'
        tag, files = self.render()
        sha = "a" * 40
        pr = dict(merged_at="today", merge_commit_sha=sha, base=dict(ref="main"),
                  head=dict(repo=dict(full_name=release.REPO), ref="release/metadata-" + tag + "-digest"),
                  user=dict(login="release[bot]"))
        responses = {"commits/" + sha + "/pulls": [pr], "branches/main": {"commit": {"sha": sha}},
                     "releases/latest": dict(immutable=True, prerelease=False, draft=False, tag_name="v1.1.1")}

        def git(cmd, *args):
            if cmd == "rev-parse":
                return "c" * 40 if args[0] == sha + "^" else "d" * 40
            if cmd == "diff":
                return release.SDK if args[-1] != sha else "\n".join(files)
            rev, name = args[0].split(":")
            return {"v1.1.1": self.base, "c" * 40: self.current, sha: files}[rev][name]

        with tempfile.TemporaryDirectory() as tmp, patch.object(release, "git", git), \
                patch.object(release, "qualify", return_value="digest") as qualify, patch.object(release, "github", responses.__getitem__), patch.object(release.subprocess, "run"), \
                patch.object(release.store, "build_ids", return_value=("1", "2")), \
                patch.object(release.store, "prepare") as bundle, \
                patch.dict(os.environ, RELEASE_BOT="release[bot]", GITHUB_OUTPUT=tmp + "/output"), \
                patch.dict(release.store.GATE, require_checks=lambda *a, **kw: release.require(False, "failed")):
            with self.assertRaises(ValueError):
                release.plan(sha)
            bundle.assert_not_called()
            release.store.GATE["require_checks"] = lambda *a, **kw: None
            bundle.side_effect = ValueError("invalid bundle")
            with self.assertRaises(ValueError):
                release.plan(sha)
            self.assertFalse(Path(tmp, "output").exists())
            bundle.side_effect = None
            responses["branches/main"]["commit"]["sha"] = "b" * 40
            with self.assertRaisesRegex(ValueError, "Main advanced"):
                release.plan(sha)
            self.assertFalse(Path(tmp, "output").exists())
            responses["branches/main"]["commit"]["sha"] = sha
            release.plan(sha)
            self.assertEqual(Path(tmp, "output").read_text(), "tag=v1.1.2\nevidence=digest\naction=tag\n")
            qualify.assert_called_with("d" * 40, "c" * 40)
            qualify.return_value = "changed"
            with self.assertRaisesRegex(ValueError, "Unexpected release intent"):
                release.plan(sha)

    def test_target_swap_and_membership(self):
        def lock(a, b):
            return json.dumps({"dependencies": {t: {"Pkg": {"resolved": v}} if v else {}
                                                 for t, v in (("x64", a), ("arm64", b))}})
        self.base[release.LOCK] = lock("1.0", "2.0")
        self.current[release.LOCK] = lock("2.0", "1.0")
        self.assertIn("Pkg 2.0", self.render()[1][release.LOG])
        self.current[release.LOCK] = lock(None, "2.0")
        self.assertEqual(release.changes(self.base.get, self.current.get), [("x64", "Pkg", "1.0", "<absent>")])
        self.assertEqual(release.changes(self.current.get, self.base.get), [("x64", "Pkg", "<absent>", "1.0")])
        self.current[release.LOCK] = lock("<absent>", "2.0")
        with self.assertRaises(ValueError):
            self.render()


# GitHub response fixture adapted from repo-template dependency-evidence tests.
PREVIOUS, BASE, SOURCE, TREE, HEAD, ORIGINAL = [n * 40 for n in "abcdef"]
FLOW = ".github/workflows/build.yml"
JOB = "Test and package (x64)"



class Qualification(unittest.TestCase):
    def setUp(self):
        repo = dict(id=1492858590)
        base = dict(sha=BASE, ref="main", repo=repo)
        self.pr = dict(number=17, user=dict(id=99), base=base, merged_at="now", merge_commit_sha=SOURCE,
                       head=dict(sha=HEAD, ref="pr-repair/12", repo=repo))
        self.upstream = dict(number=12, user=dict(id=29139614), base=base, merged_at=None,
                             head=dict(sha=ORIGINAL, ref="renovate/audio", repo=repo))
        signed = dict(verification=dict(verified=True), tree=dict(sha=TREE))
        self.merge = dict(sha=SOURCE, parents=[dict(sha=BASE)], commit=signed)
        ok = dict(head_sha=HEAD, status="completed", conclusion="success")
        self.check = dict(ok, name=JOB, app=dict(id=15368), id=5, check_suite=dict(id=1))
        self.job = dict(ok, steps=[dict(name="Run AV controls checks", status="completed", conclusion="success")], name=JOB, id=5, run_id=7, run_attempt=2)
        self.run = dict(ok, check_suite_id=1, run_attempt=2, id=7, head_branch="pr-repair/12",
                        repository=repo, head_repository=repo, event="pull_request", path=FLOW, pull_requests=[])
        self.responses = {
            f"compare/{PREVIOUS}...{SOURCE}?per_page=1": dict(merge_base_commit=dict(sha=PREVIOUS)),
            f"commits/{SOURCE}": self.merge,
            f"commits/{SOURCE}/pulls?per_page=100": [self.pr],
            f"commits/{HEAD}": dict(sha=HEAD, commit=dict(tree=dict(sha=TREE))),
            f"commits/{HEAD}/check-runs?app_id=15368&filter=latest&per_page=100":
                dict(total_count=1, check_runs=[self.check]),
            "actions/jobs/5": self.job, "actions/runs/7": self.run,
            f"contents/{FLOW}?ref={BASE}": dict(type="file", path=FLOW, sha=BASE),
            f"contents/{FLOW}?ref={HEAD}": dict(type="file", path=FLOW, sha=BASE),
            "pulls/12": self.upstream,
            f"commits/{ORIGINAL}": dict(sha=ORIGINAL, author=dict(id=29139614),
                                       commit=dict(verification=dict(verified=True))),
            f"compare/{BASE}...{ORIGINAL}?per_page=1": dict(merge_base_commit=dict(sha=BASE)),
        }
        self.files = [release.SDK]

    def evaluate(self, authors="99", adoption=False):
        def git(command, *args):
            if command == "rev-parse":
                return TREE if args[0].endswith("^{tree}") else (BASE if adoption else PREVIOUS)
            if command == "rev-list":
                if "--reverse" in args:
                    return BASE if adoption else ""
                return BASE + " " + release.ROLLOUT_PARENT
            if command == "diff" and args[-1] == BASE:
                return "\n".join(self.adoption_files)
            if command == "diff" and args[-2] == PREVIOUS and adoption:
                return "\n".join(self.files + list(self.adoption_files))
            if command == "diff":
                return "\n".join(self.files if args[-1] == SOURCE else [release.SDK])
            ref, path = args[0].split(":")
            if path == release.LOCK:
                return '{"dependencies":{"x64":{}}}'
            version = "10.0.406" if ref in (SOURCE, ORIGINAL) else "10.0.405"
            return json.dumps({"sdk": {"version": version}})

        with patch.object(release, "github", self.responses.__getitem__), patch.object(release, "git", git), \
                patch.object(release.subprocess, "run", return_value=type("Result", (), {"returncode": 0})), \
                patch.object(release, "ROLLOUT_TAG", PREVIOUS if adoption else release.ROLLOUT_TAG), \
                patch.dict(release.store.GATE, require_checks=lambda *args: None), \
                patch.dict(os.environ, REPAIR_AUTHORS=authors):
            return release.qualify(PREVIOUS, SOURCE)

    def test_direct(self):
        self.pr["user"]["id"] = 29139614
        self.run["head_branch"] = self.pr["head"]["ref"] = "renovate/sdk"
        self.assertTrue(self.evaluate(""))
        self.run["conclusion"] = "failure"
        with self.assertRaises(ValueError):
            self.evaluate()

    def test_replacement(self):
        with self.assertRaisesRegex(ValueError, "Unverified repair"):
            self.evaluate("")
        self.assertTrue(self.evaluate())
        self.files.append("CmdPalAvControls/CmdPalAvControls/Pages/Flyout.cs")
        self.assertTrue(self.evaluate())
        self.job["steps"][0]["conclusion"] = "skipped"
        with self.assertRaisesRegex(ValueError, "compatibility"):
            self.evaluate()
        self.responses[f"commits/{ORIGINAL}"]["commit"]["verification"]["verified"] = False
        with self.assertRaisesRegex(ValueError, "Unverified original"):
            self.evaluate()

    def test_product_requires_exact_source_tree_and_no_pending_changes(self):
        self.responses[f"commits/{SOURCE}/pulls"] = [self.pr]
        self.pr["head"]["ref"] = self.run["head_branch"] = "feature/audio"
        listing = Path(__file__).resolve().parents[1] / "store/listing.json"
        pending = set()
        def git(command, *args):
            if command == "merge-base":
                return PREVIOUS
            if command == "rev-parse":
                return BASE if args[0] == SOURCE + "^" else TREE
            if command == "show":
                return listing.read_text(encoding="utf-8")
            if command == "diff":
                return "\n".join(pending) if args[-1] == BASE else "CHANGELOG.md\nassets/store-preview.png"
            self.fail(command)

        with patch.object(release, "github", self.responses.__getitem__), patch.object(release, "git", git), \
                patch.object(release, "rollout", return_value=[]):
            self.assertEqual(len(release.product_evidence(PREVIOUS, SOURCE)), 64)
            pending.add(release.SDK)
            with self.assertRaisesRegex(ValueError, "earlier product"):
                release.product_evidence(PREVIOUS, SOURCE)
            pending.clear()
            self.merge["commit"]["verification"]["verified"] = False
            with self.assertRaisesRegex(ValueError, "signed product"):
                release.product_evidence(PREVIOUS, SOURCE)

    def test_first_patch_only_reconciles_signed_adoption(self):
        self.adoption_files = set(release.ROLLOUT_FILES)
        repo = dict(full_name=release.REPO, id=1492858590)
        self.responses[f"commits/{BASE}/pulls"] = [dict(merged_at="now", merge_commit_sha=BASE,
            base=dict(ref="main", sha=release.ROLLOUT_PARENT, repo=repo), head=dict(sha=HEAD, ref="fix/ci-pin-interval", repo=repo))]
        self.responses[f"commits/{BASE}"] = dict(sha=BASE, commit=dict(
            verification=dict(verified=True), tree=dict(sha=TREE)))
        self.assertNotEqual(self.evaluate(adoption=True), self.evaluate())
        self.adoption_files.remove("DEVELOPERS.md")
        with self.assertRaisesRegex(ValueError, "Unexpected adoption"):
            self.evaluate(adoption=True)
        self.adoption_files.add("DEVELOPERS.md")
        self.adoption_files.add("global.json")
        with self.assertRaisesRegex(ValueError, "Unexpected adoption"):
            self.evaluate(adoption=True)
        self.adoption_files.remove("global.json")
        self.responses[f"commits/{BASE}"]["commit"]["tree"]["sha"] = ORIGINAL
        with self.assertRaisesRegex(ValueError, "tested rollout"):
            self.evaluate(adoption=True)
        self.assertTrue(self.evaluate())

    def test_intervening_docs_and_checks_on_later_release(self):
        self.responses[f"commits/{SOURCE}/pulls"] = [self.pr]
        files = {"docs/agents/domain.md", "README.md", "scripts/test_store_listing.py",
                 "CmdPalAvControls/AvControlsChecks/Program.cs", release.TEST_LOCK, ".gitignore"}
        mode = "100644"

        def git(cmd, *args):
            if cmd == "rev-list":
                return SOURCE if "--reverse" in args else SOURCE + " " + BASE
            if cmd == "rev-parse":
                return TREE if args[0].endswith("^{tree}") else SOURCE
            if cmd == "diff":
                return "\n".join(f":100644 {mode} a b M\t{p}" if "--raw" in args else p for p in files)
            self.fail(cmd)

        checks = Mock()
        with patch.object(release, "github", self.responses.__getitem__), patch.object(release, "git", git), \
                patch.dict(release.store.GATE, require_checks=checks):
            self.assertIsNone(release.plan(SOURCE))
            self.assertEqual(release.rollout(BASE, HEAD), [dict(merge=SOURCE, head=HEAD, tree=TREE)])
            checks.assert_called_once_with(release.REPO, SOURCE, release.store.GATE["release_checks"](), 15368)
            for path in (release.LOG, release.SDK, release.LOCK, release.MANIFEST, "THIRD-PARTY-NOTICES.md",
                         "assets/store-preview.png", ".github/contractor.json5", release.CONTRACTOR,
                         "scripts/dependency_release.py", "unknown.txt"):
                files.add(path)
                with self.assertRaisesRegex(ValueError, "Unexpected adoption"):
                    release.rollout(BASE, HEAD)
                files.remove(path)
            mode = "120000"
            with self.assertRaisesRegex(ValueError, "file mode"):
                release.rollout(BASE, HEAD)

    def test_intervening_contractor_pin_on_later_release(self):
        old = f"        uses: forbish/contractor@{PREVIOUS} # v1.0.26"
        new = f"        uses: forbish/contractor@{ORIGINAL} # v1.0.27"
        self.responses[f"commits/{SOURCE}/pulls"] = [self.pr]
        self.pr["user"]["id"] = release.EVIDENCE["RENOVATE"]
        upstream = dict(sha=ORIGINAL, commit=dict(verification=dict(verified=True)), tag_name="v1.0.27",
                        immutable=True, published_at="today", draft=False, prerelease=False)
        def git(cmd, *args):
            if cmd == "ls-tree":
                return "100644 blob " + TREE
            if cmd == "rev-list":
                return SOURCE if "--reverse" in args else SOURCE + " " + BASE
            if cmd == "rev-parse":
                return TREE if args[0].endswith("^{tree}") else SOURCE
            if cmd == "diff":
                return release.CONTRACTOR
            return old if args[0].startswith(BASE) else new

        with patch.object(release, "github", self.responses.__getitem__), patch.object(release, "git", git), \
                patch.dict(release.store.GATE, require_checks=lambda *args: None, gh_json=lambda path: upstream):
            self.assertEqual(release.rollout(BASE, HEAD), [dict(merge=SOURCE, head=HEAD, tree=TREE)])
            with self.assertRaises(ValueError):
                release.check_pin(old, new + "\npermissions: write-all")
            upstream["draft"] = True
            with self.assertRaisesRegex(ValueError, "published Contractor"):
                release.rollout(BASE, HEAD)
            upstream["draft"] = False
            upstream["sha"] = PREVIOUS
            with self.assertRaisesRegex(ValueError, "revision mismatch"):
                release.rollout(BASE, HEAD)
            self.pr["user"]["id"] = 42
            with self.assertRaisesRegex(ValueError, "Expected Renovate"):
                release.rollout(BASE, HEAD)
