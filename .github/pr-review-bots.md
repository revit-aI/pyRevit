# PR review bots

Automated reviewers configured on `revit-aI/pyRevit`, aligned with
`revit-aI/tektura`.

## Current setup

| Reviewer | When it runs | What it looks for | Runs on | Uses our GitHub Actions minutes | Model usage billed to | How it comments |
| --- | --- | --- | --- | --- | --- | --- |
| **Codex** (`chatgpt-codex-connector`) | Every PR, automatically (once enabled for this repo) | P0/P1 bugs only | OpenAI cloud | No | ChatGPT plan (included) | Inline comments |
| **Claude bug review** ([`claude-review.yml`](workflows/claude-review.yml)) | Once per same-repo PR: opened, ready for review, reopened. Skips drafts, bot PRs, and external fork PRs. Comment `@claude review` to review new commits, `@claude full review` for the whole PR | Bugs and `AGENTS.md`/`CLAUDE.md` violations, each verified before posting | GitHub Actions runner | Yes, about 8 min per PR | Owner's Claude Max plan (`CLAUDE_CODE_OAUTH_TOKEN`) | Inline comments, or one summary comment when nothing is found |
| **Thermo-nuclear review** ([`thermo-review.yml`](workflows/thermo-review.yml)) | Only when the `thermo` label is added on a same-repo PR. The label is removed afterwards, so adding it again re-runs | Structure and maintainability: file size, ad-hoc branching, wrong layer, missed simplifications | GitHub Actions runner | Yes, only on labeled runs | Owner's Claude Max plan | One top-level PR comment |
| **Security audit** ([`security-audit.yml`](workflows/security-audit.yml)) | Only when the `security-audit` label is added on a same-repo PR, for security-sensitive PRs. The label is removed afterwards, so adding it again re-runs | Trust-boundary vulnerabilities in the PR's diff: named pipes/ACLs, elevation, DLL loading, injection, secrets, CI | GitHub Actions runner | Yes, only on labeled runs (up to about an hour) | Owner's Claude Max plan | One top-level PR comment; full audit files as a run artifact for 14 days |
| **CodeRabbit** (`coderabbitai`) | Once per PR when it opens ([`.coderabbit.yaml`](../.coderabbit.yaml) turns off per-push reviews). Comment `@coderabbitai review` to review new pushes, or `@coderabbitai full review` for the whole PR | Broad review, including nits | CodeRabbit cloud | No | CodeRabbit Essentials seat | Inline comments and a summary |

## How the Claude workflows are configured

Claude bug review, thermo, and security retry once on authentication or quota
errors when `CLAUDE_CODE_OAUTH_TOKEN_FALLBACK` is configured with the second
subscription's `claude setup-token`. Thermo and security post only after
success. The bug-review plugin retries only before any comment-posting tool
call, avoiding duplicate feedback.

- Because `revit-aI/pyRevit` is a public fork, all three Claude workflows
  restrict `pull_request` triggers to same-repo PRs
  (`github.event.pull_request.head.repo.full_name == github.repository`). That
  avoids failed runs on external fork PRs (which receive no secrets) and keeps
  PR-head checkouts (`thermo-review.yml`, `security-audit.yml`) scoped strictly
  to trusted branches.
- All three use `anthropics/claude-code-action@v1` with
  `--model claude-opus-5-5 --effort high`.
- To ask Claude for a re-review, comment on the PR (`OWNER`/`MEMBER`/`COLLABORATOR`):
  - `@claude review` runs `.github/scripts/claude-review-scope.sh` to diff only the PR's
    own files since the newest commit with a `claude-review` success status (avoiding
    noise from base-branch merges).
  - `@claude full review` reviews the whole PR again.
- Thermo runs the repo's skill from
  `.claude/skills/thermo-nuclear-code-quality-review` (symlinked to
  `.agents/skills/thermo-nuclear-code-quality-review`) on a precomputed merge-base diff
  with file writes restricted outside the checkout.
- Security audit runs Cloudflare's `security-audit` skill pinned to
  `SKILL_SHA` in [`security-audit.yml`](workflows/security-audit.yml), using
  the `quick` profile on a precomputed merge-base diff, source inspection only,
  with the checkout denied for writes so target code cannot run or alter validators.
- The Claude GitHub App reads workflows from the default branch (`master`), so
  a PR that adds or edits these workflows skips the review until merged.

## CodeRabbit rate limit

`.coderabbit.yaml` sets `auto_incremental_review: false` and `inheritance: true`
so only the opening push is reviewed automatically, keeping Essentials seat
usage within rate limits while inheriting organization UI settings.
