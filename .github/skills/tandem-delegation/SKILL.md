---
name: tandem-delegation
description: Run an operator-requested four-phase tandem research, design, cross-review, implementation and validation pass with explicit model roles and deterministic sign-off gates.
---

# Skill: tandem delegation

> **What:** the operator-invoked multi-model tandem research and delivery protocol. **Read when:** the operator explicitly asks for a tandem, cross-review, or independently validated pass.

## Guardrails

- Call `orchestrator_capabilities` once per T3 thread before the first `delegate_task`. Use the returned provider IDs and models; never silently fall back.
- Use `delegate_task` with an exact target. The implementation template is:

```json
{
  "providerInstanceId": "acpRegistry_github_copilot",
  "model": "<model>",
  "options": [
    {"id": "reasoning_effort", "value": "high|medium"}
  ]
}
```

- Follow a running delegate's `next`; do not poll. Replace or cancel superseded work with `task_cancel`.
- Delegated subagents start no subagents and never watch pull requests. They leave work for the parent thread.
- Tandem delegation never bypasses FST live-safety, database, publication-parity, or release gates; see [AGENTS.md](../../../AGENTS.md) and [live safety](../../../docs/operations/live-safety.md).

## Phase 1: parallel design

1. Start Opus (`claude-opus-5.6` at `medium` reasoning effort) and Neon in parallel with the same signed brief, repository path and file boundaries.
2. Require concrete file-by-file design, invariants, rejection of unsafe options and acceptance tests.
3. Merge the proposals into one written Unified Spec. Resolve disagreements explicitly; do not average incompatible contracts.

## Phase 2: cross-review

1. Start fresh Opus (`claude-opus-5.6` at `medium` reasoning effort) and Neon reviewers against the merged spec, implementation boundaries and prior findings.
2. Require each reviewer to finish with one terminal line: `SIGN-OFF: APPROVED` or `SIGN-OFF: CHANGES_REQUESTED`.
3. Gate the round with:

```bash
python3 tools/tandem_signoff.py check --kind signoff opus.txt neon.txt --json
```

4. Apply every valid finding, issue a fresh cross-review and repeat. Cap the loop at five rounds; if unanimity still fails, escalate the unresolved fixed options to the operator with a concise trade-off summary.

## Phase 3: implementation

1. Start one fresh `avocet` (MAI-Code-2.1) implementation delegate at `high` reasoning effort from the unanimous signed spec.
2. Tell it to implement completely, start no subagents, leave changes in the worktree, and not commit.
3. The delegate reports every file, exact checks and unresolved blockers. The parent owns all remaining Git operations.

## Phase 4: validation

1. Start one fresh `gpt-6.1-terra` delegate at `medium` reasoning effort with read-only validation scope.
2. Require review of the signed spec against the full worktree diff, plus all named verification commands.
3. Require the terminal line `VALIDATION: PASS` or `VALIDATION: FAIL`, then gate with:

```bash
python3 tools/tandem_signoff.py check --kind validation terra.txt --json
```

4. Only a `PASS` may advance to commit, PR and release work. A `FAIL` returns to the smallest necessary implementation fix and a fresh Phase 4 validation.
