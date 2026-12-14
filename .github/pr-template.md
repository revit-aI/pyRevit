# PR Template

Read this before creating pull requests. Open PRs ready for review, not as
drafts, unless the active developer explicitly asks for a draft.

## Source of Truth

This file is the authoritative PR body format. `.github/PULL_REQUEST_TEMPLATE.md`
is only a minimal prefill that mirrors these headings.

Use this body shape:

```md
## Summary
**Before:** <one plain sentence: what the product did before this change>

**After:** <one plain sentence: what it does now>

- What changed and why, from the product perspective.
- Closes #<issue> / Refs #<issue> — link every related issue that already exists, or write "No related issue".

## Changes by component/module
- **<component, runtime, CLI, extension, or documentation/process area>** — High-level behavior or responsibility changed.

## Product
- User-visible behavior after this change.

## Screenshots
**<Screen or state>**

| Before | After |
|---|---|
| <img src="<before>.png" width="280" alt="<screen> before"> | <img src="<after>.png" width="280" alt="<screen> after"> |

- Embed screenshots that demonstrate the change, or `N/A` with reason.

**Video:** <inline GIF + MP4 link> or `N/A — <reason>`

## Technical Notes
- Only noteworthy decisions, trade-offs, or non-obvious approaches.

## Breaking Changes / API / Schema
- Any breaking changes, new/modified IPC/MCP/CLI contracts, or config schema changes.

## Security
- Trust boundary changed, and the `security-audit` result: reviewed SHA plus fixed, rebutted, or open findings.

## Testing
- Automated: Exact tests/builds/checks run.
- E2E / smoke: Live Revit or MCP smoke check for runtime/CLI/UI changes, or `N/A` for docs/process-only changes with the static/script validation run and reason E2E does not apply.
```

Write every section as concise bullets or short labeled screenshot entries. Do
not use long paragraphs in PR bodies.

## Required Sections

Every PR body must include:

1. **Summary** — Open with a **Before:** / **After:** pair: one plain sentence
   each, in product terms a non-engineer understands (no code identifiers,
   file names, or internals). Then what changed and why (1-3 bullet points,
   product perspective), plus a link to every related GitHub issue that
   already exists: `Closes #NNN` when the PR resolves it, `Refs #NNN` when
   related but not resolved. If no issue exists, write "No related issue". Do
   not create an issue just to link it — the PR description is the record.
2. **Changes by component/module** — One bullet per touched component, runtime,
   CLI, extension, or library. Explain the high-level behavior, responsibility,
   or contract that changed; do not repeat filenames or implementation steps.
   For docs/process-only PRs, use a **Documentation/process** bullet and name
   the affected workflow.
3. **Product** — User-visible behavior after this change (1-3 bullets). For
   internal-only process/docs changes, describe what developers/reviewers/agents
   will see.
4. **Screenshots** — Screenshots that demonstrate visual changes, embedded
   inline under a short label. Use a `Before` / `After` table with matching
   widths when changing an existing screen. End the section with a `**Video:**`
   line when screenshots are included (clip for multi-step flows, or `N/A — <reason>`
   when each screenshot stands alone). For non-visual changes, use `N/A` with
   reason and omit `**Video:**`. Never include customer data, credentials, or
   tokens in any screenshot or recording.
5. **Testing** — Automated checks run plus E2E/smoke evidence.

Include these sections only when relevant:

1. **Technical Notes** — Noteworthy decisions, trade-offs, or non-obvious
   approaches. Skip if straightforward. Do not list files; focus on concepts.
2. **Breaking Changes / API / Schema** — Breaking changes, new/modified
   IPC/MCP/CLI contracts, or config schema changes. Omit if none.
3. **Security** — Only for security-sensitive PRs, as defined in
   [`.claude/skills/pr-review-loop/SKILL.md`](../.claude/skills/pr-review-loop/SKILL.md#reviewers).
   Name the trust boundary the PR changes, add the `security-audit` label, and
   record the reviewed SHA and what happened to each finding. Omit otherwise;
   do not label other PRs.

## Testing Rules

- Runtime, CLI, and extension changes MUST include automated tests (`dotnet test`,
  `python dev/tests/run_tests.py`, or `build/` CI build) and a live Revit/MCP
  smoke check where Revit APIs are involved.
- Docs/process-only changes may mark E2E/smoke as `N/A`, but must say why and
  include the static/script validation that was run.

## Ready-for-Review Rule

Use `gh pr create` without `--draft`. If a PR is accidentally opened as a draft,
run `gh pr ready <number>` before handing it off.
