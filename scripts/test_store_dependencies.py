"""Exercise the same patch writer used for release PRs and merge verification."""
import unittest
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

    def test_tag_requires_checks_and_bundle(self):
        import os
        import tempfile
        from unittest.mock import patch

        self.current[release.SDK] = '{"sdk":{"version":"10.0.406"}}'
        tag, files = self.render()
        sha = "a" * 40
        pr = dict(merged_at="today", merge_commit_sha=sha, base=dict(ref="main"),
                  head=dict(repo=dict(full_name=release.REPO), ref="release/dependencies-" + tag),
                  user=dict(login="release[bot]"))
        responses = {"commits/" + sha + "/pulls": [pr], "branches/main": {"commit": {"sha": sha}},
                     "releases/latest": dict(immutable=True, prerelease=False, draft=False, tag_name="v1.1.1")}

        def git(cmd, *args):
            if cmd == "diff":
                return release.SDK if "--" in args else "\n".join(files)
            rev, name = args[0].split(":")
            return {"v1.1.1": self.base, sha + "^": self.current, sha: files}[rev][name]

        with tempfile.TemporaryDirectory() as tmp, patch.object(release, "git", git), \
                patch.object(release, "github", responses.__getitem__), patch.object(release.subprocess, "run"), \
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
            self.assertEqual(Path(tmp, "output").read_text(), "tag=v1.1.2\naction=tag\n")
