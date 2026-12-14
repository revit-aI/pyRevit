#!/usr/bin/env bash
# Decides what claude-review.yml reviews. Writes `head_sha` and, for an
# incremental `@claude review`, `since_sha` plus claude-new-changes.diff (the
# PR's files changed since the last commit Claude reviewed).
# Env: PR, REPO, MODE (full|incremental), GH_TOKEN, GITHUB_OUTPUT.
set -euo pipefail

STATUS_CONTEXT="claude-review"

# Newest PR commit carrying our success status, i.e. the last one reviewed.
last_reviewed_sha() {
  local sha state
  for sha in $(gh api "repos/$REPO/pulls/$PR/commits?per_page=100" --paginate -q '.[].sha' | tac); do
    state=$(gh api "repos/$REPO/commits/$sha/statuses" \
      -q "[.[] | select(.context == \"$STATUS_CONTEXT\")][0].state // empty")
    if [ "$state" = success ]; then
      echo "$sha"
      return
    fi
  done
}

write_new_changes_diff() {
  local since="$1" head="$2" files=()
  git fetch --no-tags --depth=1 origin "$since" "$head"
  mapfile -t files < <(gh pr diff "$PR" --repo "$REPO" --name-only)
  # Only the PR's own files, so merging the base branch adds no noise.
  git diff "$since" "$head" -- "${files[@]}" > claude-new-changes.diff
}

head_sha=$(gh pr view "$PR" --repo "$REPO" --json headRefOid -q .headRefOid)
echo "head_sha=$head_sha" >> "$GITHUB_OUTPUT"
[ "$MODE" = incremental ] || exit 0

since_sha=$(last_reviewed_sha)
if [ -z "$since_sha" ] || [ "$since_sha" = "$head_sha" ]; then
  echo "No newer commits since the last review; running a full review."
  exit 0
fi
if ! write_new_changes_diff "$since_sha" "$head_sha"; then
  echo "Could not diff $since_sha..$head_sha (force-push?); running a full review."
  exit 0
fi
echo "since_sha=$since_sha" >> "$GITHUB_OUTPUT"
