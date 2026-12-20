#!/usr/bin/env python3
"""Safety and idempotency tests for the pull-request orchestrator."""

import argparse
import json
import os
import subprocess
import sys
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pr_code


class RegistryTests(unittest.TestCase):
    """The checked-in registry exposes the three required policies."""

    def test_registry_contract(self):
        repos = {repo["key"]: repo for repo in pr_code.load_registry()}
        self.assertEqual(
            repos["service"]["slug"], "SFenton/FortniteFestivalLeaderboardScraper"
        )
        self.assertEqual(repos["service"]["base"], "master")
        self.assertEqual(repos["app"]["slug"], "SFenton/FestivalNativeApps")
        self.assertEqual(repos["apple-devtools"]["policy"], "delegate")
        self.assertIn(
            "check-docs",
            [item["name"] for item in repos["service"]["preflight"]],
        )
        self.assertIn(
            "pr-code-tests",
            [item["name"] for item in repos["service"]["preflight"]],
        )

    def test_host_registry_merges_by_key(self):
        with TemporaryDirectory() as root:
            first = Path(root) / "first.json"
            second = Path(root) / "second.json"
            first.write_text(json.dumps({
                "repos": [{"key": "service", "slug": "A/B", "base": "main"}]
            }), encoding="utf-8")
            second.write_text(json.dumps({
                "repos": [{"key": "service", "slug": "C/D", "base": "master"}]
            }), encoding="utf-8")
            with mock.patch.dict(os.environ, {
                "FST_PR_REPOS_FILE": str(second)
            }), mock.patch.object(pr_code, "DEFAULT_CONFIG", first):
                repos = pr_code.load_registry()
        self.assertEqual(repos[0]["slug"], "C/D")

    def test_github_remote_normalization(self):
        self.assertEqual(
            pr_code.normalize_github_url(
                "git@github.com:SFenton/FortniteFestivalLeaderboardScraper.git"
            ),
            "github.com/SFenton/FortniteFestivalLeaderboardScraper",
        )
        self.assertEqual(
            pr_code.normalize_github_url(
                "https://github.com/SFenton/FortniteFestivalLeaderboardScraper"
            ),
            "github.com/SFenton/FortniteFestivalLeaderboardScraper",
        )
        self.assertIsNone(pr_code.normalize_github_url("../local-remote"))


class GuardTests(unittest.TestCase):
    """Added secret material is refused without self-triggering fixtures."""

    def result(self, stdout):
        return subprocess.CompletedProcess(["git"], 0, stdout, "")

    def test_rejects_tokens_and_private_keys_built_dynamically(self):
        token = "ghp_" + "a" * 36
        private_key = "-----BEGIN " + "RSA PRIVATE KEY-----"
        api_key = "X-API-Key: " + "k" * 16
        for secret in (token, private_key, api_key):
            with self.subTest(secret=secret[:12]):
                def fake_git(_path, args, **_kwargs):
                    if args[:2] == ["diff", "--name-status"]:
                        return self.result("")
                    return self.result("+++ b/example.txt\n+" + secret + "\n")

                with mock.patch.object(pr_code, "_git", side_effect=fake_git):
                    with self.assertRaises(pr_code.PrError) as caught:
                        pr_code.guard_diff(Path("/repo"), "base")
                self.assertEqual(caught.exception.code, 3)

    def test_rejects_added_secret_file_and_project_team(self):
        def fake_git(_path, args, **_kwargs):
            if args[:2] == ["diff", "--name-status"]:
                return self.result("A\tcredentials.p12\n")
            return self.result("")

        with mock.patch.object(pr_code, "_git", side_effect=fake_git):
            with self.assertRaises(pr_code.PrError) as caught:
                pr_code.guard_diff(Path("/repo"), "base")
        self.assertEqual(caught.exception.reason, "secret-file")

        def team_git(_path, args, **_kwargs):
            if args[:2] == ["diff", "--name-status"]:
                return self.result("M\tapple/project.yml\n")
            return self.result("+++ b/apple/project.yml\n+DEVELOPMENT_TEAM: TEAM\n")

        with mock.patch.object(pr_code, "_git", side_effect=team_git):
            with self.assertRaises(pr_code.PrError) as caught:
                pr_code.guard_diff(Path("/repo"), "base")
        self.assertEqual(caught.exception.reason, "development-team-change")

    def test_allows_clean_diff(self):
        def clean_git(_path, args, **_kwargs):
            if args[:2] == ["diff", "--name-status"]:
                return self.result("M\ttools/example.py\n")
            return self.result("+++ b/tools/example.py\n+print('safe')\n")

        with mock.patch.object(pr_code, "_git", side_effect=clean_git):
            self.assertEqual(
                pr_code.guard_diff(Path("/repo"), "base"), ["diff-clean"]
            )


class PreflightTests(unittest.TestCase):
    """Release-note handling accepts JSON/plain output and exit status."""

    def args(self, **overrides):
        values = {
            "skip_preflight": False,
            "allow_dirty": False,
            "release_note": [],
            "body": None,
            "body_file": None,
        }
        values.update(overrides)
        return argparse.Namespace(**values)

    def test_release_note_validation_and_preservation(self):
        args = self.args(release_note=["Release-Note: Adds a command"])
        self.assertEqual(
            pr_code._release_notes(pr_code._effective_body(args, "Existing\n")),
            ["Release-Note: Adds a command"],
        )
        with self.assertRaises(pr_code.PrError):
            pr_code._effective_body(
                self.args(release_note=["Release-Note: "]), ""
            )

    def test_body_only_notes_set_in_commits_false_and_warn(self):
        config = {
            "policy": "pr",
            "preflight": [{
                "name": "release-notes",
                "when": ["apple/**"],
                "run": "release-notes",
            }],
        }
        with mock.patch.object(
            pr_code,
            "_run_check_notes",
            side_effect=[
                subprocess.CompletedProcess(["check"], 0, '{"ok": true}\n', ""),
                subprocess.CompletedProcess(["check"], 1, '{"ok": false}\n', "notes missing"),
            ],
        ):
            records, in_commits, warnings = pr_code._preflight(
                Path("/repo"), config, ["apple/Sources/X.swift"], "base",
                "Release-Note: Fixed\n", self.args(),
            )
        self.assertFalse(in_commits)
        self.assertEqual(warnings, ["release-notes-body-only"])
        self.assertEqual(records[0]["status"], "ok")

    def test_failed_body_check_is_code_six_even_with_plain_output(self):
        config = {
            "policy": "pr",
            "preflight": [{
                "name": "release-notes",
                "when": ["apple/**"],
                "run": "release-notes",
            }],
        }
        with mock.patch.object(
            pr_code,
            "_run_check_notes",
            side_effect=[
                subprocess.CompletedProcess(["check"], 1, "missing notes\n", ""),
                subprocess.CompletedProcess(["check"], 1, "missing notes\n", ""),
            ],
        ), self.assertRaises(pr_code.PrError) as caught:
            pr_code._preflight(
                Path("/repo"), config, ["apple/Sources/X.swift"], "base", "",
                self.args(),
            )
        self.assertEqual(caught.exception.code, 6)

    def test_python_commands_use_current_interpreter(self):
        config = {
            "policy": "pr",
            "preflight": [{
                "name": "tandem-signoff-tests",
                "when": ["tools/tandem_signoff.py"],
                "run": ["python3", "tools/tandem_signoff.test.py"],
            }],
        }
        with mock.patch.object(
            pr_code, "_run",
            return_value=subprocess.CompletedProcess(["check"], 0, "", ""),
        ) as runner:
            records, _, _ = pr_code._preflight(
                Path("/repo"), config, ["tools/tandem_signoff.py"], "base", "",
                self.args(),
            )
        self.assertEqual(records[0]["argv"][0], pr_code.sys.executable)
        self.assertEqual(runner.call_args.args[0][0], pr_code.sys.executable)


class SelectionTests(unittest.TestCase):
    """Protected and delegate-only policies are explicit in JSON."""

    def test_delegate_policy_refusal_includes_hint(self):
        config = {
            "key": "apple-devtools",
            "slug": "SFenton/apple-devtools",
            "base": "master",
            "policy": "delegate",
            "hint": "delegate it",
        }
        args = argparse.Namespace()
        result = pr_code._process_repo(config, Path("/apple-devtools"), args)
        self.assertEqual(result["action"], "refused")
        self.assertEqual(result["reason"], "delegate-only")
        self.assertEqual(result["exitCode"], 3)
        self.assertIn("delegate it", result["warnings"])

    def test_pr_precedence_prefers_open_then_latest_merge(self):
        prs = [
            {"state": "MERGED", "number": 3, "mergedAt": "2026-01-01"},
            {"state": "CLOSED", "number": 5},
            {"state": "OPEN", "number": 2},
        ]
        self.assertEqual(pr_code._select_pr(prs)["number"], 2)
        self.assertEqual(pr_code._select_pr(prs[0:2])["number"], 3)

    def test_aggregation_is_partial_only_when_both_succeed_and_fail(self):
        self.assertEqual(pr_code._aggregate([
            {"action": "planned", "exitCode": 0},
            {"action": "refused", "exitCode": 3},
        ]), ("partial", 1))
        self.assertEqual(pr_code._aggregate([
            {"action": "no-changes", "exitCode": 0},
        ]), ("nothing", 7))
        self.assertEqual(pr_code._aggregate([
            {"action": "already-merged", "exitCode": 0},
        ]), ("nothing", 7))
        self.assertEqual(pr_code._aggregate([
            {"action": "already-merged", "exitCode": 0},
            {"action": "refused", "exitCode": 3},
        ]), ("failed", 3))

    def test_discover_is_read_only_single_json(self):
        with mock.patch.object(
            pr_code,
            "_repo_root",
            return_value=Path.cwd(),
        ), mock.patch.object(
            pr_code,
            "_discovery_record",
            return_value={"action": "discovered", "exitCode": 0},
        ), mock.patch.object(
            pr_code,
            "_candidate_paths",
            return_value=[],
        ):
            document, code = pr_code.discover(
                pr_code.load_registry(), Path.cwd()
            )
        self.assertEqual(code, 0)
        self.assertEqual(document["schema"], "fst.pr-code/v1")

    def test_delegate_checkout_is_refused_when_targeted_and_skipped_discover(self):
        config = {
            "key": "apple-devtools",
            "slug": "SFenton/apple-devtools",
            "base": "master",
            "policy": "delegate",
            "hint": "delegate it",
        }
        checkout = Path("/apple-devtools")
        args = argparse.Namespace(
            path=[str(checkout)], branch=None,
        )
        with mock.patch.object(pr_code, "_repo_root", return_value=checkout), \
                mock.patch.object(pr_code, "_registry_for_path", return_value=config), \
                mock.patch.object(pr_code, "_candidate_paths", return_value=[]):
            tasks, _, _ = pr_code._select_tasks(
                "service", [config], args, Path("/other")
            )
            document, _ = pr_code.discover([config], checkout)
        self.assertEqual(tasks, [(config, checkout)])
        self.assertEqual(document["repos"], [])
        self.assertEqual(document["skipped"][0]["reason"], "delegate-only")


class RemoteTests(unittest.TestCase):
    """Protected pushes, SSH URL parsing, first-push history, and cross-link updates."""

    def test_safe_push_uses_url_and_not_remote(self):
        args = argparse.Namespace(dry_run=False, allow_protected=True)
        with mock.patch.object(
            pr_code, "_git",
            return_value=subprocess.CompletedProcess(["git"], 0, "", ""),
        ) as runner:
            pr_code._push(
                Path("/repo"), "origin", "ssh://host/repo",
                "topic", True, args,
            )
        self.assertEqual(
            runner.call_args.args[1][1], "ssh://host/repo"
        )

    def test_normalize_github_url_accepts_ssh_scheme(self):
        self.assertEqual(
            pr_code.normalize_github_url(
                "ssh://git@github.com/SFenton/FortniteFestivalLeaderboardScraper.git"
            ),
            "github.com/SFenton/FortniteFestivalLeaderboardScraper",
        )
        self.assertEqual(
            pr_code.normalize_github_url(
                "ssh://git@github.com:22/SFenton/FortniteFestivalLeaderboardScraper"
            ),
            "github.com/SFenton/FortniteFestivalLeaderboardScraper",
        )

    def test_first_push_missing_tracking_ref_is_not_diverged(self):
        args = argparse.Namespace(dry_run=False, allow_protected=False)
        state = {"head": "b" * 40, "protectedCommonDir": False}

        def fake_git(_path, git_args, **_kwargs):
            if git_args[:2] == ["fetch", "--no-tags"]:
                return subprocess.CompletedProcess(git_args, 0, "", "")
            if git_args[:3] == ["rev-parse", "--verify", "--quiet"]:
                if git_args[3] == "FETCH_HEAD":
                    return subprocess.CompletedProcess(git_args, 0, "a" * 40 + "\n", "")
                return subprocess.CompletedProcess(git_args, 128, git_args[3] + "\n", "")
            if git_args[0] == "rev-list":
                return subprocess.CompletedProcess(git_args, 0, "0\t2\n", "")
            if git_args[0] == "merge-base":
                return subprocess.CompletedProcess(git_args, 0, "a" * 40 + "\n", "")
            raise AssertionError("unexpected git call: %r" % (git_args,))

        with mock.patch.object(pr_code, "_git", side_effect=fake_git):
            history = pr_code._remote_history(
                Path("/repo"), state, "origin",
                "https://github.com/SFenton/FortniteFestivalLeaderboardScraper.git",
                "master", "t3/new-branch", args,
            )
        self.assertIsNone(history["remoteBranchSha"])
        self.assertEqual(history["ahead"], 2)

    def test_related_links_preserve_updated_pr_body(self):
        edited: list = []

        def fake_edit(config, number, body):
            edited.append((config["slug"], number, body))

        args = argparse.Namespace(dry_run=False, create="gh")
        records = [
            {
                "slug": "SFenton/FestivalNativeApps",
                "action": "updated",
                "pr": {
                    "number": 10,
                    "url": "https://github.com/SFenton/FestivalNativeApps/pull/10",
                    "body": "Updated body\n\nRelease-Note: Fixed bug",
                },
            },
            {
                "slug": "SFenton/FortniteFestivalLeaderboardScraper",
                "action": "created",
                "pr": {
                    "number": 20,
                    "url": "https://github.com/SFenton/FortniteFestivalLeaderboardScraper/pull/20",
                    "body": "Service body",
                },
            },
        ]
        with mock.patch.object(pr_code, "_edit_pr", side_effect=fake_edit):
            pr_code._apply_related_links(records, args)
        self.assertEqual(len(edited), 2)
        self.assertIn("Updated body", edited[0][2])
        self.assertIn("Release-Note: Fixed bug", edited[0][2])
        self.assertIn("/pull/20", edited[0][2])

    def test_failed_git_diff_never_reports_diff_clean(self):
        failed = subprocess.CompletedProcess(["git"], 128, "", "fatal: bad revision")
        with mock.patch.object(pr_code, "_git", return_value=failed):
            for fn in (pr_code.guard_diff, pr_code._changed_paths, pr_code._added_paths):
                with self.assertRaises(pr_code.PrError) as caught:
                    fn(Path("/repo"), "deadbeef")
                self.assertEqual(caught.exception.code, 4)
                self.assertEqual(caught.exception.reason, "diff-failed")

        def project_yml_diff_fails(_path, git_args, **_kwargs):
            if git_args == ["diff", "--unified=0", "deadbeef", "HEAD"]:
                return subprocess.CompletedProcess(git_args, 0, "+safe line\n", "")
            if git_args == ["diff", "--name-status", "deadbeef", "HEAD"]:
                return subprocess.CompletedProcess(git_args, 0, "M\tapple/project.yml\n", "")
            if git_args == ["diff", "--unified=0", "deadbeef", "HEAD", "--", "apple/project.yml"]:
                return subprocess.CompletedProcess(git_args, 128, "", "fatal: project.yml diff failed")
            raise AssertionError("unexpected git call: %r" % (git_args,))

        with mock.patch.object(pr_code, "_git", side_effect=project_yml_diff_fails):
            with self.assertRaises(pr_code.PrError) as caught:
                pr_code.guard_diff(Path("/repo"), "deadbeef")
        self.assertEqual(caught.exception.code, 4)
        self.assertEqual(caught.exception.reason, "diff-failed")

    def test_failed_ls_remote_marks_stale_on_dry_run_and_fails_on_real_run(self):
        state = {"head": "b" * 40, "protectedCommonDir": False}

        def fake_git(_path, git_args, **_kwargs):
            if git_args[:3] == ["rev-parse", "--verify", "--quiet"]:
                return subprocess.CompletedProcess(git_args, 0, "a" * 40 + "\n", "")
            if git_args[0] == "rev-list":
                return subprocess.CompletedProcess(git_args, 0, "0\t1\n", "")
            if git_args[0] == "merge-base":
                return subprocess.CompletedProcess(git_args, 0, "a" * 40 + "\n", "")
            raise AssertionError("unexpected git call: %r" % (git_args,))

        with mock.patch.object(
            pr_code, "_ls_remote", return_value=({"master": None, "t3/x": None}, False)
        ), mock.patch.object(pr_code, "_git", side_effect=fake_git):
            dry_args = argparse.Namespace(dry_run=True, allow_protected=False)
            history = pr_code._remote_history(
                Path("/repo"), state, "origin", "https://github.com/o/r.git",
                "master", "t3/x", dry_args,
            )
            self.assertTrue(history["stale"])

            real_args = argparse.Namespace(dry_run=False, allow_protected=True)
            with self.assertRaises(pr_code.PrError) as caught:
                pr_code._remote_history(
                    Path("/repo"), state, "origin", "https://github.com/o/r.git",
                    "master", "t3/x", real_args,
                )
            self.assertEqual(caught.exception.code, 4)
            self.assertEqual(caught.exception.reason, "ls-remote-failed")

    def test_allow_dirty_with_allow_protected_always_refused_even_when_clean(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            git_dir = root / ".git"
            git_dir.mkdir()
            config = {"protected": []}
            args = argparse.Namespace(
                branch=None, allow_dirty=True, allow_protected=True
            )

            def fake_git(_path, git_args, **_kwargs):
                if git_args == ["rev-parse", "--abbrev-ref", "HEAD"]:
                    return subprocess.CompletedProcess(git_args, 0, "t3/topic\n", "")
                if git_args == ["rev-parse", "HEAD"]:
                    return subprocess.CompletedProcess(git_args, 0, "a" * 40 + "\n", "")
                if git_args[0] == "status":
                    return subprocess.CompletedProcess(git_args, 0, "", "")
                if git_args == ["rev-parse", "--git-dir"]:
                    return subprocess.CompletedProcess(git_args, 0, str(git_dir) + "\n", "")
                if git_args == ["rev-parse", "--git-common-dir"]:
                    return subprocess.CompletedProcess(git_args, 0, str(git_dir) + "\n", "")
                raise AssertionError("unexpected git call: %r" % (git_args,))

            with mock.patch.object(pr_code, "_git", side_effect=fake_git):
                with self.assertRaises(pr_code.PrError) as caught:
                    pr_code._git_state(root, config, args)
            self.assertEqual(caught.exception.code, 3)
            self.assertEqual(caught.exception.reason, "dirty-protected")


if __name__ == "__main__":
    unittest.main()
