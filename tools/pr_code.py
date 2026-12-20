#!/usr/bin/env python3
"""Safely validate, push and create pull requests for Festival repositories."""

from __future__ import annotations

import argparse
import fnmatch
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.parse
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence, Tuple

# region Configuration

SCHEMA = "fst.pr-code/v1"
REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_CONFIG = Path(__file__).with_name("pr_repos.json")
RELEASE_NOTE_RE = re.compile(
    r"^Release-Note(-(Replaces|Tester))?(-(iOS|macOS|Android|Windows))?: \S",
)
SECRET_FILE_SUFFIXES = (".p8", ".p12", ".mobileprovision", ".env")
SUCCEEDED = {"created", "updated", "unchanged", "ready-to-create", "planned"}
NO_CHANGE_ACTIONS = {"no-changes", "already-merged"}

# endregion


# region Errors and subprocesses


class PrError(Exception):
    """An expected repository-level failure."""

    def __init__(
        self,
        code: int,
        reason: str,
        message: Optional[str] = None,
        warning: Optional[str] = None,
    ) -> None:
        """Initialize a repository failure.

        Args:
            code: CLI exit code.
            reason: Stable JSON reason.
            message: Human-readable detail.
            warning: Optional warning to retain.
        """
        super().__init__(message or reason)
        self.code = code
        self.reason = reason
        self.message = message or reason
        self.warning = warning


class ArgumentParser(argparse.ArgumentParser):
    """Argument parser that reports JSON-friendly usage failures."""

    def error(self, message: str) -> None:
        """Raise a usage error for the outer aggregator."""
        raise PrError(2, "usage", message)


def _run(
    argv: Sequence[str],
    *,
    cwd: Optional[Path] = None,
    timeout: float = 60.0,
    env: Optional[Dict[str, str]] = None,
    check: bool = False,
) -> subprocess.CompletedProcess:
    """Run one captured command without writing to stdout.

    Args:
        argv: Argument vector.
        cwd: Child working directory.
        timeout: Process timeout.
        env: Optional child environment.
        check: Whether non-zero should raise ``PrError``.

    Returns:
        Captured completed process.
    """
    print("+ %s" % " ".join(str(item) for item in argv), file=sys.stderr)
    try:
        result = subprocess.run(
            [str(item) for item in argv],
            cwd=str(cwd) if cwd else None,
            env=env,
            capture_output=True,
            text=True,
            check=False,
            timeout=timeout,
        )
    except FileNotFoundError as error:
        result = subprocess.CompletedProcess(list(argv), 127, "", str(error))
    except (OSError, subprocess.SubprocessError) as error:
        result = subprocess.CompletedProcess(list(argv), 1, "", str(error))
    if check and result.returncode != 0:
        raise PrError(4, "command-failed", (result.stderr or result.stdout or "").strip())
    return result


def _git(path: Path, args: Sequence[str], **kwargs: Any) -> subprocess.CompletedProcess:
    """Run an allowlisted read or controlled write through git."""
    return _run(["git", "-C", str(path)] + list(args), cwd=path, **kwargs)


def _text(result: subprocess.CompletedProcess) -> str:
    """Return stripped stdout from a captured command."""
    return (result.stdout or "").strip()


def _emit(document: Dict[str, Any], as_json: bool) -> None:
    """Emit one JSON object or a compact human summary."""
    if as_json:
        print(json.dumps(document, sort_keys=True))
    elif document.get("exitCode", 0):
        print("result: %s (exit %s)" % (
            document.get("result"), document.get("exitCode")
        ), file=sys.stderr)
        for repo in document.get("repos", []):
            if repo.get("exitCode"):
                print("%s: %s" % (repo.get("key"), repo.get("reason")), file=sys.stderr)
    else:
        print(json.dumps(document, indent=2))


# endregion


# region Registry and discovery


def load_registry(config: Optional[str] = None) -> List[Dict[str, Any]]:
    """Load and merge the checked-in and optional host repository registry.

    Args:
        config: Explicit registry file, bypassing the environment override.

    Returns:
        Repository registry entries in stable key order.

    Raises:
        PrError: A registry is unreadable or malformed.
    """
    base = Path(config).expanduser() if config else DEFAULT_CONFIG
    paths = [base]
    if not config:
        paths.append(Path(os.environ.get(
            "FST_PR_REPOS_FILE", str(Path.home() / ".fst-pr-repos.json")
        )).expanduser())
    merged: Dict[str, Dict[str, Any]] = {}
    for path in paths:
        if not path.is_file():
            if path == base:
                raise PrError(2, "invalid-config", "registry does not exist: %s" % path)
            continue
        try:
            payload = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError) as error:
            raise PrError(2, "invalid-config", "%s: %s" % (path, error))
        repos = payload.get("repos") if isinstance(payload, dict) else None
        if not isinstance(repos, list):
            raise PrError(2, "invalid-config", "%s: expected repos[]" % path)
        for repo in repos:
            if not isinstance(repo, dict) or not isinstance(repo.get("key"), str):
                raise PrError(2, "invalid-config", "%s: invalid repo entry" % path)
            merged[repo["key"]] = repo
    return list(merged.values())


def _expanded_paths(values: Sequence[str]) -> List[Path]:
    """Expand host-local registry paths."""
    return [Path(value).expanduser().resolve() for value in values]


def _inside(path: Path, roots: Sequence[Path]) -> bool:
    """Return whether a resolved path is equal to or below a root."""
    real = path.resolve()
    for root in roots:
        try:
            real.relative_to(root.resolve())
            return True
        except ValueError:
            continue
    return False


def _repo_root(path: Path) -> Optional[Path]:
    """Resolve a path's Git worktree root."""
    result = _git(path.resolve(), ["rev-parse", "--show-toplevel"], timeout=10)
    return Path(_text(result)).resolve() if result.returncode == 0 else None


def _branch_name(path: Path) -> str:
    """Read the current branch with an allowlisted rev-parse operation."""
    result = _git(path, ["rev-parse", "--abbrev-ref", "HEAD"], timeout=10)
    name = _text(result)
    return "" if result.returncode or name == "HEAD" else name


def _candidate_paths(registry: Sequence[Dict[str, Any]]) -> List[Path]:
    """Enumerate configured non-protected checkout candidates read-only."""
    found: List[Path] = []
    for repo in registry:
        for primary in repo.get("primaries", []):
            path = Path(primary).expanduser().resolve()
            if path.is_dir():
                found.append(path)
        for raw_root in repo.get("worktreeRoots", []):
            root = Path(raw_root).expanduser().resolve()
            if not root.is_dir():
                continue
            try:
                children = sorted(root.iterdir())
            except OSError:
                continue
            for child in children:
                if child.is_dir() and (child / ".git").exists():
                    found.append(child.resolve())
    unique: List[Path] = []
    for path in found:
        if path not in unique:
            unique.append(path)
    return unique


def normalize_github_url(url: str) -> Optional[str]:
    """Normalize a GitHub HTTPS or SSH remote to ``github.com/owner/repo``."""
    text = url.strip()
    if not text:
        return None
    match = re.match(
        r"^(?:(?:https?|ssh)://)?(?:[^@/]+@)?github\.com(?::\d+)?[:/](.+)$",
        text,
        re.I,
    )
    if match:
        path = match.group(1)
        if path.endswith(".git"):
            path = path[:-4]
        parts = path.strip("/").split("/")
        if len(parts) == 2 and all(parts):
            return "github.com/%s/%s" % (parts[0], parts[1])
    return None


def _remote_rows(path: Path) -> List[Tuple[str, str]]:
    """Read push remotes from ``git remote -v``."""
    result = _git(path, ["remote", "-v"], timeout=10)
    if result.returncode:
        return []
    rows: List[Tuple[str, str]] = []
    for line in (result.stdout or "").splitlines():
        parts = line.split()
        if len(parts) >= 3 and parts[-1] == "(push)" and (parts[0], parts[1]) not in rows:
            rows.append((parts[0], parts[1]))
    return rows


def _registry_for_path(path: Path, registry: Sequence[Dict[str, Any]]) -> Optional[Dict[str, Any]]:
    """Match a checkout by GitHub slug, real path or primary location."""
    root = _repo_root(path)
    if root is None:
        return None
    remotes = _remote_rows(root)
    slugs = {
        normalized.split("/", 1)[1].casefold()
        for _, url in remotes
        for normalized in [normalize_github_url(url)]
        if normalized
    }
    for repo in registry:
        if str(repo.get("slug", "")).casefold() in slugs:
            return repo
    for name, url in remotes:
        local = Path(url).expanduser()
        if normalize_github_url(url) or not (
            local.is_absolute() or url.startswith(".") or url.startswith("~")
        ):
            continue
        one_hop = (path / local if not local.is_absolute() else local).resolve()
        for _, nested_url in _remote_rows(one_hop):
            nested = normalize_github_url(nested_url)
            if not nested:
                continue
            for repo in registry:
                if nested.split("/", 1)[1].casefold() == str(repo.get("slug", "")).casefold():
                    return repo
    for repo in registry:
        paths = list(repo.get("primaries", [])) + list(repo.get("protected", []))
        if _inside(root, _expanded_paths(paths)):
            return repo
        for raw in repo.get("worktreeRoots", []):
            candidate = Path(raw).expanduser().resolve()
            if _inside(root, [candidate]):
                return repo
    return None


def _discovery_record(path: Path, registry: Sequence[Dict[str, Any]]) -> Dict[str, Any]:
    """Summarize one discovered checkout."""
    repo = _registry_for_path(path, registry)
    root = _repo_root(path) or path.resolve()
    return {
        "key": repo.get("key") if repo else None,
        "slug": repo.get("slug") if repo else None,
        "path": str(root),
        "branch": _branch_name(root) or "detached",
        "action": "discovered",
        "protected": bool(repo and _inside(root, _expanded_paths(repo.get("protected", [])))),
        "exitCode": 0,
    }


def discover(registry: Sequence[Dict[str, Any]], cwd: Path) -> Tuple[Dict[str, Any], int]:
    """Build a strictly read-only inventory of configured checkouts."""
    roots = [cwd]
    roots.extend(_candidate_paths(registry))
    unique: List[Path] = []
    for path in roots:
        root = _repo_root(path)
        if root and root not in unique:
            unique.append(root)
    records = []
    delegate_skipped = []
    for path in unique:
        record = _discovery_record(path, registry)
        config = next(
            (repo for repo in registry if repo.get("key") == record.get("key")), None
        )
        if config and config.get("policy") == "delegate":
            delegate_skipped.append({
                "path": str(path),
                "slug": config.get("slug"),
                "reason": "delegate-only",
            })
            continue
        records.append(record)
    return {
        "schema": SCHEMA,
        "mode": "discover",
        "dryRun": True,
        "repos": records,
        "skipped": delegate_skipped,
        "candidates": [],
        "result": "ok",
        "exitCode": 0,
    }, 0


# endregion


# region Git safety


def _resolve_relative(path: Path, raw: str) -> Path:
    """Resolve a git-reported path relative to a worktree."""
    candidate = Path(raw)
    return (candidate if candidate.is_absolute() else path / candidate).resolve()


def _git_state(path: Path, config: Dict[str, Any], args: argparse.Namespace) -> Dict[str, Any]:
    """Collect one checkout's protected, branch and worktree safety state."""
    branch = _branch_name(path)
    if args.branch:
        valid_branch = _run(
            ["git", "check-ref-format", "--branch", args.branch], timeout=10
        )
        if valid_branch.returncode:
            raise PrError(2, "invalid-branch", "invalid target branch: %s" % args.branch)
        target_branch = args.branch
    else:
        target_branch = branch
        if not target_branch:
            raise PrError(3, "detached-head", "detached HEAD requires --branch")
    head = _text(_git(path, ["rev-parse", "HEAD"]))
    git_dir = _resolve_relative(path, _text(_git(path, ["rev-parse", "--git-dir"])))
    common = _resolve_relative(path, _text(_git(path, ["rev-parse", "--git-common-dir"])))
    status = _git(path, ["status", "--porcelain=v1", "--untracked-files=all"])
    dirty = [line[3:] for line in (status.stdout or "").splitlines() if line]
    protected_paths = _expanded_paths(config.get("protected", []))
    protected = _inside(path, protected_paths)
    protected_common = any(
        _inside(common, [root / ".git"]) or common == (root / ".git").resolve()
        for root in protected_paths
    )
    git_markers = ("rebase-merge", "rebase-apply", "MERGE_HEAD", "CHERRY_PICK_HEAD")
    if any((git_dir / marker).exists() for marker in git_markers):
        raise PrError(3, "git-op-in-progress", "a git operation is already in progress")
    if args.allow_dirty and args.allow_protected:
        raise PrError(3, "dirty-protected", "--allow-dirty cannot be combined with --allow-protected")
    if dirty and not args.allow_dirty:
        raise PrError(3, "dirty", "worktree has uncommitted changes")
    if protected and not args.allow_protected:
        raise PrError(3, "protected-checkout", "protected checkout requires --allow-protected")
    if protected or protected_common:
        args.allow_protected_common_dir = True
    return {
        "branch": target_branch,
        "originalBranch": branch,
        "head": head,
        "dirty": dirty,
        "protected": protected,
        "protectedCommonDir": protected_common,
        "gitDir": str(git_dir),
        "commonDir": str(common),
    }


def _select_remote(
    path: Path,
    config: Dict[str, Any],
    branch: str,
    explicit: Optional[str],
) -> Tuple[str, str]:
    """Select one matching GitHub push remote.

    Args:
        path: Worktree root.
        config: Repository registry entry.
        branch: Current branch.
        explicit: Optional remote name.

    Returns:
        ``(remote name, verbatim push URL)``.
    """
    wanted = str(config["slug"]).casefold()
    rows = _remote_rows(path)
    matching = [
        (name, url)
        for name, url in rows
        if normalize_github_url(url)
        and normalize_github_url(url).split("/", 1)[1].casefold() == wanted
    ]
    if explicit:
        selected = next((row for row in matching if row[0] == explicit), None)
        if selected is None:
            raise PrError(3, "no-github-remote", "--remote does not match the configured repo")
        return selected
    tracking_result = _git(
        path, ["config", "--get", "branch.%s.remote" % branch], timeout=10
    )
    tracking = _text(tracking_result)
    preferences = [tracking, "origin", "github"]
    for preferred in preferences:
        matches = [row for row in matching if row[0] == preferred]
        if len(matches) == 1:
            return matches[0]
    if len(matching) == 1:
        return matching[0]
    if not matching:
        raise PrError(3, "no-github-remote", "no matching GitHub push remote")
    raise PrError(3, "ambiguous-remote", "multiple matching GitHub remotes remain")


def _base_branch(config: Dict[str, Any], override: Optional[str]) -> str:
    """Resolve the validated base branch name."""
    base = override or str(config.get("base", "master"))
    valid = _run(["git", "check-ref-format", "--branch", base], timeout=10)
    if valid.returncode:
        raise PrError(2, "invalid-branch", "invalid base branch: %s" % base)
    return base


def _git_ahead(
    path: Path,
    base_sha: str,
    head: str,
) -> Tuple[int, int]:
    """Return behind and ahead counts for ``base..head``."""
    result = _git(
        path,
        ["rev-list", "--left-right", "--count", "%s...%s" % (base_sha, head)],
        timeout=30,
    )
    if result.returncode:
        raise PrError(4, "git-history", "could not compare base and head")
    parts = _text(result).split()
    return int(parts[0]), int(parts[1])


def _ls_remote(push_url: str, base: str, branch: str) -> Tuple[Dict[str, Optional[str]], bool]:
    """Read remote base and topic refs without fetching."""
    result = _run(
        [
            "git", "ls-remote", push_url,
            "refs/heads/%s" % base, "refs/heads/%s" % branch,
        ],
        timeout=60,
    )
    values: Dict[str, Optional[str]] = {base: None, branch: None}
    if result.returncode != 0:
        return values, False
    for line in (result.stdout or "").splitlines():
        parts = line.split()
        if len(parts) == 2:
            for name in values:
                if parts[1] == "refs/heads/%s" % name:
                    values[name] = parts[0]
    return values, True


def _rev_parse_verify(path: Path, ref: str) -> Optional[str]:
    """Return the commit SHA for ``ref`` only when the ref exists locally."""
    result = _git(path, ["rev-parse", "--verify", "--quiet", ref])
    if result.returncode != 0:
        return None
    sha = _text(result)
    return sha or None


def _remote_history(
    path: Path,
    state: Dict[str, Any],
    remote: str,
    push_url: str,
    base: str,
    branch: str,
    args: argparse.Namespace,
) -> Dict[str, Any]:
    """Resolve base/topic SHAs with fetch or linked-worktree-safe ls-remote."""
    use_safe_remote = args.allow_protected or state["protectedCommonDir"]
    ls_remote_failed = False
    if use_safe_remote or args.dry_run:
        refs, ls_ok = _ls_remote(push_url, base, branch)
        if not ls_ok:
            if not args.dry_run:
                raise PrError(4, "ls-remote-failed", "git ls-remote failed for %s" % push_url)
            ls_remote_failed = True
        remote_base = refs[base]
        remote_branch = refs[branch]
        local_ref = "refs/remotes/%s/%s" % (remote, base)
        if remote_base is None:
            base_sha = (
                _rev_parse_verify(path, local_ref)
                or _rev_parse_verify(path, "refs/heads/%s" % base)
            )
        else:
            local = _git(path, ["cat-file", "-e", "%s^{commit}" % remote_base])
            base_sha = (
                remote_base
                if local.returncode == 0
                else (
                    _rev_parse_verify(path, local_ref)
                    or _rev_parse_verify(path, "refs/heads/%s" % base)
                )
            )
        stale = bool(ls_remote_failed or (remote_base and base_sha != remote_base))
        if not base_sha:
            raise PrError(4, "missing-base", "base SHA is unavailable locally")
    else:
        fetched = _git(
            path, ["fetch", "--no-tags", remote, base], timeout=120
        )
        if fetched.returncode:
            raise PrError(4, "fetch-failed", (fetched.stderr or "").strip())
        base_sha = _rev_parse_verify(path, "FETCH_HEAD")
        if not base_sha:
            raise PrError(4, "missing-base", "FETCH_HEAD is unavailable after fetch")
        remote_ref = "refs/remotes/%s/%s" % (remote, branch)
        remote_branch = _rev_parse_verify(path, remote_ref)
        stale = False
    if remote_branch:
        local = _git(path, ["cat-file", "-e", "%s^{commit}" % remote_branch])
        if local.returncode != 0 and remote_branch != state["head"]:
            raise PrError(4, "diverged", "remote branch object is unavailable locally")
        ancestor = _git(
            path, ["merge-base", "--is-ancestor", remote_branch, state["head"]]
        )
        if ancestor.returncode != 0:
            raise PrError(4, "diverged", "remote branch is not an ancestor of local HEAD")
    behind, ahead = _git_ahead(path, base_sha, state["head"])
    merge_base = _text(_git(
        path, ["merge-base", base_sha, state["head"]], timeout=30
    ))
    if not merge_base:
        raise PrError(4, "git-history", "could not find merge base")
    return {
        "baseSha": base_sha,
        "mergeBase": merge_base,
        "remoteBranchSha": remote_branch,
        "behind": behind,
        "ahead": ahead,
        "stale": stale,
    }


# endregion


# region Diff guards and preflight


def _changed_paths(path: Path, merge_base: str) -> List[str]:
    """Read changed paths in the validated commit range."""
    result = _git(path, ["diff", "--name-status", merge_base, "HEAD"])
    if result.returncode != 0:
        raise PrError(
            4, "diff-failed", (result.stderr or "").strip() or "git diff --name-status failed"
        )
    changed: List[str] = []
    for line in (result.stdout or "").splitlines():
        parts = line.split("\t")
        if len(parts) >= 2:
            changed.append(parts[-1])
    return changed


def _added_paths(path: Path, merge_base: str) -> List[str]:
    """Read paths introduced in the commit range."""
    result = _git(path, ["diff", "--name-status", merge_base, "HEAD"])
    if result.returncode != 0:
        raise PrError(
            4, "diff-failed", (result.stderr or "").strip() or "git diff --name-status failed"
        )
    added: List[str] = []
    for line in (result.stdout or "").splitlines():
        parts = line.split("\t")
        if parts and parts[0].startswith(("A", "C", "R")):
            added.append(parts[-1])
    return added


def guard_diff(path: Path, merge_base: str) -> List[str]:
    """Reject secrets and forbidden build-team additions in the PR range.

    Args:
        path: Worktree root.
        merge_base: First excluded base commit.

    Returns:
        List of stable guard identifiers.

    Raises:
        PrError: A guarded addition is present.
    """
    diff = _git(path, ["diff", "--unified=0", merge_base, "HEAD"])
    if diff.returncode != 0:
        raise PrError(
            4, "diff-failed", (diff.stderr or "").strip() or "git diff failed"
        )
    added = [
        line[1:]
        for line in (diff.stdout or "").splitlines()
        if line.startswith("+") and not line.startswith("+++")
    ]
    private_begin = "-----BEGIN " + "[A-Z ]+" + " PRIVATE KEY-----"
    token_prefix = "(?:" + "ghp_" + "|" + "github_pat_" + ")"
    token = re.compile(token_prefix + r"[A-Za-z0-9_]{20,}")
    api_key = re.compile(r"X-API-Key[\"']?\s*[:=]\s*[\"']?[A-Za-z0-9_-]{16,}", re.I)
    private_key = re.compile(private_begin)
    for line in added:
        if private_key.search(line):
            raise PrError(3, "secret-private-key", "added private key material")
        if token.search(line):
            raise PrError(3, "secret-token", "added GitHub token material")
        if api_key.search(line):
            raise PrError(3, "secret-api-key", "added privileged service API key")
    added_paths = _added_paths(path, merge_base)
    forbidden_files = [
        item for item in added_paths
        if Path(item).name.endswith(SECRET_FILE_SUFFIXES) and Path(item).name != ".env.example"
    ]
    if forbidden_files:
        raise PrError(3, "secret-file", "added secret-bearing file: %s" % forbidden_files[0])
    if "apple/project.yml" in _changed_paths(path, merge_base):
        project = _git(
            path, ["diff", "--unified=0", merge_base, "HEAD", "--", "apple/project.yml"]
        )
        if project.returncode != 0:
            raise PrError(
                4, "diff-failed", (project.stderr or "").strip() or "git diff apple/project.yml failed"
            )
        project_added = [
            line[1:]
            for line in (project.stdout or "").splitlines()
            if line.startswith("+") and not line.startswith("+++")
        ]
        for line in project_added:
            if "DEVELOPMENT_TEAM" in line:
                raise PrError(
                    3, "development-team-change",
                    "DEVELOPMENT_TEAM may not be added to apple/project.yml",
                )
    return ["diff-clean"]


def _matches(paths: Sequence[str], patterns: Sequence[str]) -> bool:
    """Return whether any changed path matches a preflight glob."""
    return any(fnmatch.fnmatch(path, pattern) for path in paths for pattern in patterns)


def _release_notes(body: str) -> List[str]:
    """Extract canonical release-note lines from a PR body."""
    return [line for line in body.splitlines() if RELEASE_NOTE_RE.match(line)]


def _effective_body(args: argparse.Namespace, existing_body: str) -> str:
    """Combine supplied or existing PR body with new release-note lines."""
    if args.body_file:
        try:
            body = Path(args.body_file).read_text(encoding="utf-8")
        except OSError as error:
            raise PrError(2, "body-file", str(error))
    elif args.body is not None:
        body = args.body
    else:
        body = existing_body
    lines = body.splitlines()
    changed = False
    for note in args.release_note:
        if not RELEASE_NOTE_RE.match(note):
            raise PrError(2, "invalid-release-note", "invalid release note: %s" % note)
        if note not in lines:
            lines.append(note)
            changed = True
    if changed:
        body = "\n".join(lines).rstrip() + "\n"
    return body


def _run_check_notes(
    path: Path,
    merge_base: str,
    body: Optional[str],
) -> subprocess.CompletedProcess:
    """Run versioning.py check-notes with clean output capture."""
    argv = [
        sys.executable, str(path / "tools" / "release" / "versioning.py"),
        "--repo", str(path), "check-notes", "--base", merge_base, "--head", "HEAD",
    ]
    if body is not None:
        with tempfile.NamedTemporaryFile("w", encoding="utf-8", delete=False) as handle:
            handle.write(body)
            body_path = Path(handle.name)
        argv += ["--body-file", str(body_path)]
        try:
            return _run(argv, cwd=path, timeout=120)
        finally:
            body_path.unlink(missing_ok=True)
    return _run(argv, cwd=path, timeout=120)


def _preflight(
    path: Path,
    config: Dict[str, Any],
    changed: Sequence[str],
    merge_base: str,
    body: str,
    args: argparse.Namespace,
) -> Tuple[List[Dict[str, Any]], bool, List[str]]:
    """Run applicable read-only preflight checks.

    Args:
        path: Worktree root.
        config: Repository registry entry.
        changed: Changed path list.
        merge_base: Commit range base.
        body: Effective PR body.
        args: Parsed CLI args.

    Returns:
        ``(preflight records, releaseNotesInCommits, warnings)``.
    """
    records: List[Dict[str, Any]] = []
    warnings: List[str] = []
    release_notes_in_commits = True
    if args.skip_preflight:
        return records, release_notes_in_commits, warnings
    for item in config.get("preflight", []):
        if not _matches(changed, item.get("when", [])):
            continue
        record = {
            "name": item["name"],
            "argv": [],
            "status": "ok",
            "advisory": bool(args.allow_dirty and config.get("policy") == "pr"),
        }
        command = item.get("run")
        if command == "release-notes":
            with_body = _run_check_notes(path, merge_base, body)
            without_body = _run_check_notes(path, merge_base, None)
            record["argv"] = [
                sys.executable, str(path / "tools" / "release" / "versioning.py"),
                "--repo", str(path), "check-notes", "--base", merge_base,
                "--head", "HEAD",
            ]
            record["status"] = "ok" if with_body.returncode == 0 else "failed"
            release_notes_in_commits = without_body.returncode == 0
            if not release_notes_in_commits and with_body.returncode == 0:
                warnings.append("release-notes-body-only")
            records.append(record)
            if with_body.returncode:
                detail = (with_body.stdout or with_body.stderr or "").strip()
                error = PrError(6, "preflight-failed", detail)
                error.preflight = records
                raise error
            continue
        argv = list(command)
        if argv and argv[0] == "python3":
            argv[0] = sys.executable
        record["argv"] = argv
        result = _run(argv, cwd=path, timeout=1800)
        record["status"] = "ok" if result.returncode == 0 else "failed"
        records.append(record)
        if result.returncode:
            error = PrError(6, "preflight-failed", "%s failed" % item["name"])
            error.preflight = records
            raise error
    return records, release_notes_in_commits, warnings


# endregion


# region GitHub idempotency


def _gh_json(args: Sequence[str]) -> Any:
    """Run a read-only or mutating GitHub CLI command and decode JSON."""
    result = _run(["gh"] + list(args), timeout=120)
    if result.returncode:
        raise PrError(5, "gh-api-failed", (result.stderr or "").strip())
    try:
        return json.loads(result.stdout or "null")
    except json.JSONDecodeError as error:
        raise PrError(5, "gh-api-invalid-json", str(error))


def _list_prs(config: Dict[str, Any], branch: str) -> List[Dict[str, Any]]:
    """List every PR state for a branch in GitHub."""
    fields = (
        "number,url,state,headRefOid,baseRefName,isDraft,author,"
        "mergedAt,body,createdAt"
    )
    result = _run([
        "gh", "pr", "list", "--repo", config["slug"], "--head", branch,
        "--state", "all", "--json", fields,
    ], timeout=120)
    if result.returncode:
        raise PrError(5, "gh-api-failed", (result.stderr or "").strip())
    try:
        data = json.loads(result.stdout or "[]")
    except json.JSONDecodeError as error:
        raise PrError(5, "gh-api-invalid-json", str(error))
    if not isinstance(data, list):
        raise PrError(5, "gh-api-invalid-json", "expected a PR list")
    return data


def _select_pr(prs: Sequence[Dict[str, Any]]) -> Optional[Dict[str, Any]]:
    """Apply OPEN, newest MERGED, newest CLOSED precedence."""
    opens = [pr for pr in prs if str(pr.get("state", "")).upper() == "OPEN"]
    if opens:
        return max(opens, key=lambda pr: int(pr.get("number", 0)))
    merged = [pr for pr in prs if str(pr.get("state", "")).upper() == "MERGED"]
    if merged:
        return max(
            merged,
            key=lambda pr: (
                str(pr.get("mergedAt") or ""),
                int(pr.get("number", 0)),
            ),
        )
    closed = [pr for pr in prs if str(pr.get("state", "")).upper() == "CLOSED"]
    return max(closed, key=lambda pr: int(pr.get("number", 0))) if closed else None


def _author_login(author: Any) -> str:
    """Extract an author login from gh JSON."""
    if isinstance(author, dict):
        return str(author.get("login", ""))
    return str(author or "")


def _push(
    path: Path,
    remote: str,
    push_url: str,
    branch: str,
    safe_shared: bool,
    args: argparse.Namespace,
) -> None:
    """Push committed HEAD with a protected-worktree-safe target."""
    if args.dry_run:
        return
    target = push_url if safe_shared or args.allow_protected else remote
    result = _git(
        path, ["push", target, "HEAD:refs/heads/%s" % branch], timeout=300
    )
    if result.returncode:
        raise PrError(4, "push-failed", (result.stderr or "").strip())


def _write_body_file(body: str) -> Path:
    """Persist an effective body in a caller-cleaned temporary file."""
    with tempfile.NamedTemporaryFile("w", encoding="utf-8", delete=False) as handle:
        handle.write(body)
        return Path(handle.name)


def _create_pr(
    config: Dict[str, Any],
    title: str,
    body: str,
    base: str,
    branch: str,
    draft: bool,
) -> Dict[str, Any]:
    """Create a PR through gh."""
    body_path = _write_body_file(body)
    argv = [
        "gh", "pr", "create", "--repo", config["slug"], "--base", base,
        "--head", branch, "--title", title, "--body-file", str(body_path),
    ]
    if draft:
        argv.append("--draft")
    try:
        result = _run(argv, timeout=180)
    finally:
        body_path.unlink(missing_ok=True)
    if result.returncode:
        raise PrError(5, "gh-create-failed", (result.stderr or "").strip())
    url = (result.stdout or "").strip().splitlines()[-1]
    number_match = re.search(r"/pull/(\d+)", url)
    if not number_match:
        raise PrError(5, "gh-create-failed", "gh did not return a pull request URL")
    return {
        "number": int(number_match.group(1)),
        "url": url,
        "state": "OPEN",
        "isDraft": draft,
        "headRefOid": None,
    }


def _edit_pr(config: Dict[str, Any], number: int, body: str) -> None:
    """Edit one PR body."""
    body_path = _write_body_file(body)
    try:
        result = _run([
            "gh", "pr", "edit", str(number), "--repo", config["slug"],
            "--body-file", str(body_path),
        ], timeout=120)
    finally:
        body_path.unlink(missing_ok=True)
    if result.returncode:
        raise PrError(5, "gh-edit-failed", (result.stderr or "").strip())


def _auto_merge(
    config: Dict[str, Any],
    pr: Optional[Dict[str, Any]],
    body: str,
    args: argparse.Namespace,
) -> Dict[str, Any]:
    """Apply the owner-only auto-merge policy."""
    summary: Dict[str, Any] = {
        "requested": bool(args.auto_merge),
        "enabled": False,
        "reason": None,
    }
    if not args.auto_merge:
        return summary
    if args.create == "none" or pr is None:
        summary["reason"] = "pr-not-created-yet"
        return summary
    allowed = _run([
        "gh", "api", "repos/%s" % config["slug"], "--jq", ".allow_auto_merge"
    ])
    if allowed.returncode:
        raise PrError(5, "gh-api-failed", (allowed.stderr or "").strip())
    if _text(allowed) != "true":
        summary["reason"] = "repo-auto-merge-disabled"
        return summary
    user = _run(["gh", "api", "user", "--jq", ".login"])
    if user.returncode:
        raise PrError(5, "gh-api-failed", (user.stderr or "").strip())
    if _text(user) != str(config.get("autoMergeAuthor")):
        summary["reason"] = "not-author"
        return summary
    if _author_login(pr.get("author")) != str(config.get("autoMergeAuthor")):
        summary["reason"] = "not-author"
        return summary
    if args.dry_run:
        summary["enabled"] = False
        summary["reason"] = "dry-run"
        return summary
    argv = [
        "gh", "pr", "merge", str(pr["number"]), "--repo", config["slug"],
        "--auto", "--%s" % config.get("mergeMethod", "merge"),
    ]
    notes = "\n".join(_release_notes(body))
    if notes:
        argv += ["--body", notes]
    result = _run(argv, timeout=120)
    if result.returncode:
        raise PrError(5, "auto-merge-failed", (result.stderr or "").strip())
    summary["enabled"] = True
    return summary


# endregion


# region Task selection and processing


def _base_record(
    config: Dict[str, Any],
    path: Path,
) -> Dict[str, Any]:
    """Create the JSON repository record before inspection."""
    return {
        "key": config.get("key"),
        "slug": config.get("slug"),
        "path": str(path),
        "protected": False,
        "protectedCommonDir": False,
        "remote": None,
        "pushTarget": None,
        "branch": None,
        "head": None,
        "base": config.get("base"),
        "baseSha": None,
        "ahead": 0,
        "behind": 0,
        "stale": False,
        "dirty": [],
        "warnings": [],
        "guards": [],
        "preflight": [],
        "releaseNotes": [],
        "releaseNotesInCommits": True,
        "action": "failed",
        "reason": None,
        "create": None,
        "update": None,
        "pr": None,
        "autoMerge": {"requested": False, "enabled": False, "reason": None},
        "exitCode": 0,
    }


def _refused(config: Dict[str, Any], path: Path, reason: str, code: int = 3) -> Dict[str, Any]:
    """Build an explicit delegate or policy refusal record."""
    record = _base_record(config, path)
    record.update({
        "action": "refused",
        "reason": reason,
        "exitCode": code,
    })
    if config.get("hint"):
        record["warnings"].append(config["hint"])
    return record


def _process_repo(
    config: Dict[str, Any],
    path: Path,
    args: argparse.Namespace,
) -> Dict[str, Any]:
    """Validate and optionally push/create one repository."""
    record = _base_record(config, path)
    if config.get("policy") == "delegate":
        refused = _refused(config, path, "delegate-only")
        refused["hint"] = config.get("hint")
        return refused
    if config.get("policy") == "unconfigured":
        refused = _refused(config, path, "unconfigured")
        return refused
    try:
        state = _git_state(path, config, args)
        record.update({key: state[key] for key in (
            "branch", "head", "dirty", "protected", "protectedCommonDir"
        )})
        base = _base_branch(config, args.base)
        record["base"] = base
        if state["originalBranch"] == base and not args.branch:
            raise PrError(
                3, "base-branch",
                "the target branch matches the base; pass --branch",
            )
        remote, push_url = _select_remote(path, config, state["branch"], args.remote)
        record["remote"] = remote
        record["pushTarget"] = (
            push_url
            if args.allow_protected or state["protectedCommonDir"]
            else remote
        )
        history = _remote_history(
            path, state, remote, push_url, base, state["branch"], args
        )
        for key in ("baseSha", "ahead", "behind", "stale", "remoteBranchSha"):
            if key in history:
                record[key] = history[key]
        if history["stale"]:
            record["warnings"].append("stale-base")
        if state["dirty"]:
            record["warnings"].append("dirty-paths:%s" % ",".join(state["dirty"]))
        changed = _changed_paths(path, history["mergeBase"])
        record["guards"] = guard_diff(path, history["mergeBase"])
        prs = _list_prs(config, state["branch"])
        existing = _select_pr(prs)
        record["pr"] = {
            key: existing.get(key)
            for key in ("number", "url", "state", "isDraft", "headRefOid", "author", "body", "baseRefName")
            if existing and key in existing
        } if existing else None
        existing_body = str(existing.get("body") or "") if existing else ""
        has_release_preflight = any(
            item.get("run") == "release-notes"
            for item in config.get("preflight", [])
        )
        repo_args = args
        if not has_release_preflight and args.release_note:
            repo_args = argparse.Namespace(**vars(args))
            repo_args.release_note = []
        body = _effective_body(repo_args, existing_body)
        record["releaseNotes"] = _release_notes(body)
        preflight, in_commits, warnings = _preflight(
            path, config, changed, history["mergeBase"], body, args
        )
        record["preflight"] = preflight
        record["releaseNotesInCommits"] = in_commits
        record["warnings"].extend(warnings)

        state_name = str(existing.get("state", "")).upper() if existing else ""
        if existing and state_name == "OPEN" and str(existing.get("baseRefName")) != base:
            raise PrError(3, "wrong-base", "existing PR targets a different base")
        body_changed = False
        if existing and state_name == "OPEN":
            supplied_body = args.body is not None or args.body_file is not None
            body_changed = (
                (supplied_body and body != str(existing.get("body") or ""))
                or any(note not in str(existing.get("body") or "").splitlines()
                       for note in repo_args.release_note)
            )
        merged = existing and state_name == "MERGED"
        merged_current = bool(
            merged and (
                state["head"] == str(existing.get("headRefOid"))
                or _git(
                    path, ["merge-base", "--is-ancestor", state["head"], history["baseSha"]]
                ).returncode == 0
            )
        )
        if merged_current:
            record["action"] = "already-merged"
            return record
        if history["ahead"] == 0 and not existing:
            record["action"] = "no-changes"
            record["exitCode"] = 0
            return record

        needs_push = bool(
            history["remoteBranchSha"] is None
            and history["ahead"]
            or history["remoteBranchSha"] is not None
            and history["remoteBranchSha"] != state["head"]
        )
        if (
            existing
            and state_name in {"CLOSED", "MERGED"}
            and not needs_push
        ):
            record["action"] = "no-changes"
            return record
        title = args.title or _text(_git(path, ["log", "-1", "--format=%s"]))
        record["create"] = {
            "title": title,
            "body": body,
            "base": base,
            "head": state["branch"],
            "draft": bool(args.draft),
        }
        if existing and state_name == "OPEN" and (needs_push or body_changed):
            if needs_push:
                _push(
                    path, remote, push_url, state["branch"],
                    bool(args.allow_protected or state["protectedCommonDir"]), args,
                )
            if body_changed and args.create == "gh" and not args.dry_run:
                _edit_pr(config, int(existing["number"]), body)
                record["pr"]["body"] = body
            if body_changed and args.create == "none":
                record["update"] = {"number": existing["number"], "body": body}
            record["action"] = "planned" if args.dry_run else "updated"
        elif existing and state_name == "OPEN":
            record["action"] = "unchanged"
        else:
            if needs_push or history["remoteBranchSha"] is None:
                _push(
                    path, remote, push_url, state["branch"],
                    bool(args.allow_protected or state["protectedCommonDir"]), args,
                )
            if args.dry_run:
                record["action"] = "planned"
            elif args.create == "none":
                record["action"] = "ready-to-create"
            else:
                record["pr"] = _create_pr(
                    config, title, body, base, state["branch"], bool(args.draft)
                )
                refreshed = _list_prs(config, state["branch"])
                created = next(
                    (pr for pr in refreshed
                     if pr.get("url") == record["pr"].get("url")), None
                )
                if created:
                    record["pr"].update(created)
                else:
                    record["pr"]["body"] = body
                record["action"] = "created"
        record["autoMerge"] = _auto_merge(config, record["pr"], body, args)
        return record
    except PrError as error:
        if hasattr(error, "preflight"):
            record["preflight"] = error.preflight
        record["action"] = "failed" if error.reason != "delegate-only" else "refused"
        record["reason"] = error.reason
        record["exitCode"] = error.code
        if error.warning:
            record["warnings"].append(error.warning)
        return record


def _repo_summary(path: Path) -> Dict[str, Any]:
    """Read candidate branch, ahead count and dirty state."""
    branch = _branch_name(path) or "detached"
    base = _text(_git(path, ["rev-parse", "refs/remotes/origin/master"]))
    ahead = 0
    if base:
        ahead_text = _text(_git(path, ["rev-list", "--count", "%s..HEAD" % base]))
        ahead = int(ahead_text or 0)
    dirty = bool(_git(path, ["status", "--porcelain"]).stdout)
    return {"path": str(path), "branch": branch, "ahead": ahead, "dirty": dirty}


def _candidate_for_repo(
    repo: Dict[str, Any],
    paths: Sequence[Path],
) -> List[Path]:
    """Return non-protected checkouts for one registry entry."""
    protected = _expanded_paths(repo.get("protected", []))
    return [
        path for path in paths
        if _inside(path, [Path(raw).expanduser().resolve()
                          for raw in repo.get("worktreeRoots", [])]
                    + _expanded_paths(repo.get("primaries", [])))
        and not _inside(path, protected)
        and _registry_for_path(path, [repo]) is repo
    ]


def _select_tasks(
    mode: str,
    registry: Sequence[Dict[str, Any]],
    args: argparse.Namespace,
    cwd: Path,
) -> Tuple[List[Tuple[Dict[str, Any], Path]], List[Dict[str, Any]], List[Dict[str, Any]]]:
    """Resolve the task's explicit or discovered repository set."""
    by_key = {repo["key"]: repo for repo in registry}
    explicit = [Path(raw).expanduser().resolve() for raw in args.path]
    tasks: List[Tuple[Dict[str, Any], Path]] = []
    skipped: List[Dict[str, Any]] = []
    candidates: List[Dict[str, Any]] = []
    cwd_repo = _repo_root(cwd)
    cwd_config = _registry_for_path(cwd, registry) if cwd_repo else None

    def add(repo: Dict[str, Any], path: Path) -> None:
        root = _repo_root(path)
        if root is None:
            if repo.get("policy") == "delegate":
                tasks.append((repo, path))
            else:
                tasks.append((repo, path))
            return
        entry = (repo, root)
        if entry not in tasks:
            tasks.append(entry)

    for raw in explicit:
        config = _registry_for_path(raw, registry)
        if config is None:
            synthetic = {
                "key": "unconfigured",
                "slug": None,
                "base": None,
                "policy": "unconfigured",
            }
            add(synthetic, raw)
            continue
        add(config, raw)

    configured_candidates = _candidate_paths(registry)
    if cwd_config and cwd_config.get("policy") == "delegate":
        add(cwd_config, cwd_repo)
    if mode == "app":
        if explicit:
            pass
        elif cwd_config and cwd_config.get("key") == "app":
            add(cwd_config, cwd_repo)
        elif not tasks:
            skipped.append({"path": str(cwd), "slug": None, "reason": "not-in-task-set"})
    elif mode == "service":
        if explicit:
            pass
        elif os.environ.get("FST_SERVICE_WORKTREE"):
            path = Path(os.environ["FST_SERVICE_WORKTREE"]).expanduser().resolve()
            add(by_key["service"], path)
        elif cwd_config and cwd_config.get("key") == "service":
            add(cwd_config, cwd_repo)
        else:
            expected_branch = args.branch or (
                cwd_config and _branch_name(cwd_repo)
            )
            matches = []
            for candidate in configured_candidates:
                if _registry_for_path(candidate, registry) == by_key.get("service"):
                    summary = _repo_summary(candidate)
                    if summary["branch"] == expected_branch:
                        matches.append(candidate)
            if len(matches) == 1:
                add(by_key["service"], matches[0])
            elif len(matches) > 1:
                for candidate in matches:
                    candidates.append(_repo_summary(candidate))
                skipped.append({
                    "path": str(cwd), "slug": by_key["service"].get("slug"),
                    "reason": "ambiguous",
                })
            elif not matches:
                pending = [
                    candidate for candidate in configured_candidates
                    if _registry_for_path(candidate, registry) == by_key.get("service")
                    and _repo_summary(candidate)["ahead"] > 0
                ]
                if pending:
                    candidates.extend(_repo_summary(candidate) for candidate in pending)
                    skipped.append({
                        "path": str(cwd), "slug": by_key["service"].get("slug"),
                        "reason": "ambiguous",
                    })
    elif mode == "all":
        if cwd_config:
            add(cwd_config, cwd_repo)
        branch = args.branch or (
            _branch_name(cwd_repo) if cwd_repo else ""
        )
        for candidate in configured_candidates:
            config = _registry_for_path(candidate, registry)
            if config is None or config.get("policy") == "delegate":
                if any(
                    selected_config.get("key") == (
                        config.get("key") if config else "unconfigured"
                    )
                    and selected_path == candidate
                    for selected_config, selected_path in tasks
                ):
                    continue
                skipped.append({
                    "path": str(candidate),
                    "slug": config.get("slug") if config else None,
                    "reason": "delegate-only" if config else "unconfigured",
                })
                continue
            summary = _repo_summary(candidate)
            if summary["branch"] == branch:
                add(config, candidate)
            elif summary["ahead"] > 0:
                skipped.append({
                    "path": str(candidate), "slug": config.get("slug"),
                    "reason": "not-in-task-set",
                })
    selected = set((repo["key"], str(path)) for repo, path in tasks)
    for repo, path in list(tasks):
        if (
            mode == "app"
            and repo["key"] != "app"
            and repo.get("policy") not in {"delegate", "unconfigured"}
        ):
            skipped.append({"path": str(path), "slug": repo.get("slug"), "reason": "not-in-task-set"})
            tasks.remove((repo, path))
        if (
            mode == "service"
            and repo["key"] != "service"
            and repo.get("policy") not in {"delegate", "unconfigured"}
        ):
            skipped.append({"path": str(path), "slug": repo.get("slug"), "reason": "not-in-task-set"})
            tasks.remove((repo, path))
    return tasks, skipped, candidates


def _apply_related_links(records: Sequence[Dict[str, Any]], args: argparse.Namespace) -> None:
    """Idempotently cross-link PRs created or updated in all mode."""
    if args.dry_run or args.create != "gh":
        return
    related = [
        record for record in records
        if record.get("action") in {"created", "updated"} and record.get("pr", {}).get("url")
    ]
    if len(related) < 2:
        return
    marker = "<!-- pr_code:related -->"
    end = "<!-- /pr_code:related -->"
    for record in related:
        siblings = [item["pr"]["url"] for item in related if item is not record]
        block = marker + "\nRelated: " + " ".join(siblings) + "\n" + end
        current = str((record.get("pr") or {}).get("body") or "")
        if marker in current and end in current:
            before, remainder = current.split(marker, 1)
            _, after = remainder.split(end, 1)
            body = before + block + after
        else:
            body = current.rstrip() + "\n\n" + block + "\n"
        if body != current:
            _edit_pr(record, int(record["pr"]["number"]), body)
            record["pr"]["body"] = body


def _aggregate(records: Sequence[Dict[str, Any]]) -> Tuple[str, int]:
    """Compute partial/nothing/failure semantics."""
    successes = [record for record in records if record["action"] in SUCCEEDED]
    failures = [record for record in records if record["action"] in {"failed", "refused"}]
    no_changes = [
        record for record in records
        if record["action"] in NO_CHANGE_ACTIONS
    ]
    if records and len(no_changes) == len(records):
        return "nothing", 7
    if successes and failures:
        return "partial", 1
    if successes:
        return "ok", 0
    if failures:
        return "failed", failures[0]["exitCode"]
    return "failed", 3


# endregion


# region CLI


def build_parser() -> argparse.ArgumentParser:
    """Create the pull-request CLI parser."""
    parser = ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="mode", required=True)
    discovery = sub.add_parser("discover")
    discovery.add_argument("--json", action="store_true")
    discovery.add_argument("--config")
    for mode in ("app", "service", "all"):
        command = sub.add_parser(mode)
        command.add_argument("--path", action="append", default=[])
        command.add_argument("--branch")
        command.add_argument("--base")
        command.add_argument("--remote")
        command.add_argument("--title")
        body = command.add_mutually_exclusive_group()
        body.add_argument("--body")
        body.add_argument("--body-file")
        command.add_argument("--release-note", action="append", default=[])
        command.add_argument("--draft", action="store_true")
        command.add_argument("--create", choices=("gh", "none"), default="gh")
        command.add_argument("--auto-merge", action="store_true")
        command.add_argument("--allow-dirty", action="store_true")
        command.add_argument("--allow-protected", action="store_true")
        command.add_argument("--skip-preflight", action="store_true")
        command.add_argument("--dry-run", action="store_true")
        command.add_argument("--json", action="store_true")
        command.add_argument("--config")
    return parser


def _fatal_document(mode: str, error: PrError, dry_run: bool = False) -> Dict[str, Any]:
    """Build an aggregate failure response for a top-level error."""
    return {
        "schema": SCHEMA,
        "mode": mode,
        "dryRun": dry_run,
        "repos": [],
        "skipped": [],
        "candidates": [],
        "result": "failed",
        "exitCode": error.code,
        "error": {"code": error.reason, "message": error.message},
    }


def main(argv: Optional[List[str]] = None) -> int:
    """Run repository discovery or the selected PR task set."""
    if shutil.which("git") is None:
        error = PrError(2, "missing-git", "git is required")
        document = _fatal_document("discover", error)
        _emit(document, bool(argv and "--json" in argv))
        return 2
    try:
        args = build_parser().parse_args(argv)
        registry = load_registry(args.config)
        if args.mode == "discover":
            document, code = discover(registry, Path.cwd())
            _emit(document, args.json)
            return code
        if shutil.which("gh") is None:
            error = PrError(2, "missing-gh", "gh is required")
            document = _fatal_document(args.mode, error, args.dry_run)
            _emit(document, args.json)
            return 2
        tasks, skipped, candidates = _select_tasks(
            args.mode, registry, args, Path.cwd()
        )
        if args.body_file and len(tasks) > 1:
            raise PrError(
                2, "body-file-multiple-repos",
                "--body-file is valid for a single repository only",
            )
        records = [
            _process_repo(config, path, args)
            for config, path in tasks
        ]
        if not records and any(item.get("reason") == "ambiguous" for item in skipped):
            records.append({
                "key": None, "slug": skipped[-1].get("slug"), "path": str(Path.cwd()),
                "action": "refused", "reason": "ambiguous", "exitCode": 3,
            })
        if args.mode == "all":
            try:
                _apply_related_links(records, args)
            except PrError as error:
                records.append({
                    "key": None, "slug": None, "path": str(Path.cwd()),
                    "action": "failed", "reason": error.reason,
                    "exitCode": error.code,
                })
        result, code = _aggregate(records)
        document = {
            "schema": SCHEMA,
            "mode": args.mode,
            "dryRun": args.dry_run,
            "repos": records,
            "skipped": skipped,
            "candidates": candidates,
            "result": result,
            "exitCode": code,
        }
        _emit(document, args.json)
        return code
    except PrError as error:
        raw = argv or sys.argv[1:]
        mode = raw[0] if raw else "discover"
        dry_run = "--dry-run" in raw
        document = _fatal_document(mode, error, dry_run)
        _emit(document, "--json" in raw)
        return error.code


# endregion


if __name__ == "__main__":
    sys.exit(main())
