---
name: pr-service
description: Validate and open or update the service repository pull request through tools/pr_code.py without modifying a protected source checkout.
---

# Skill: service pull request

> **What:** the repository-safe path for service work. **Read when:** a separately owned service worktree is ready to push or create a PR.

## Steps

1. Inventory without mutation if the worktree path is uncertain:

```bash
python3 tools/pr_code.py discover --json
```

2. Select the exact service worktree with `--path`. Automatic selection accepts `$FST_SERVICE_WORKTREE`, the current checkout, or one same-branch non-protected candidate.
3. Preview the task set, guards and preflight before pushing:

```bash
python3 tools/pr_code.py service --path <DIR> --dry-run --json
```

4. Review `dirty`, `guards`, `preflight`, base, ahead/behind, remote and task set in the JSON output. The repository registry is `tools/pr_repos.json`; host-local overrides merge by `key` via `$FST_PR_REPOS_FILE` or `~/.fst-pr-repos.json`.
5. Choose creation mode:
   - With `--create none`, hand the emitted `create` payload to `pull_request_create` or the emitted `update` payload to `pull_request_edit`.
   - With `--create gh`, create or update directly and immediately link the resulting PR with `link_pull_request`.
6. Watch only while checks or reviews are actionable, and unwatch before handback.
7. Never reset, amend or clean a protected source checkout. Use a dedicated worktree for the change.

## Safety and idempotency

- Multiple pending worktrees with no single same-branch match return `candidates[]` and an ambiguity refusal; rerun with one explicit `--path`.
- Dirty work is refused unless `--allow-dirty` is passed; `--allow-protected` always requires a clean tree, performs no fetch and pushes via the selected GitHub push URL verbatim.
- Shared linked Git directories use the same no-fetch, URL-push rule even when the linked checkout is not itself protected.
- Only GitHub remotes are pushable. Local filesystems, force pushes and secret-bearing additions are refused.
- Auto-merge requires enabled repository policy and both the current user and PR author to be exactly `SFenton` (per [AGENTS.md](../../../AGENTS.md)).
- OPEN PRs are updated only when local commits are ahead or the effective body changed. Matching MERGED work reports `already-merged`; zero-ahead work without a PR reports `no-changes` (exit code `7`).
- The child-agent final line is `PR <full URL>, head <SHA>, checks and reviews <state>`; delegated children never watch PRs.
- `apple-devtools` is a delegate-only repository and must use its `delegate.sh` workflow.

## Result codes

- `0`: all selected repos succeeded, or at least one succeeded while the rest were already handled.
- `1`: partial success plus a refusal/failure.
- `2`: usage error or missing `git`/`gh`.
- `3`–`6`: first task-set failure when none succeeded.
- `7`: every target has no changes or is already merged.
