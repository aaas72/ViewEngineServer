#!/usr/bin/env bash
# PostToolUse hook on Bash: after `gh pr create` succeeds, move every issue the PR closes to In Review,
# so the board never depends on the agent remembering `scripts/board.sh review`.
input=$(cat)
grep -q 'gh pr create' <<<"$(jq -r '.tool_input.command // empty' <<<"$input")" || exit 0

url=$(jq -r '.tool_response.stdout // .tool_response // empty' <<<"$input" 2>/dev/null \
  | grep -oE 'https://github\.com/[^/ ]+/[^/ ]+/pull/[0-9]+' | tail -1)
[[ -n $url ]] || exit 0   # the create failed, or printed no URL

cd "$(dirname "$0")/../.." || exit 0
issues=$(gh pr view "$url" --json body --jq .body 2>/dev/null \
  | grep -oiE '\b(close[sd]?|fix(e[sd])?|resolve[sd]?) +#[0-9]+' | grep -oE '[0-9]+$' | sort -un)

if [[ -z $issues ]]; then
  # Chores (docs/agents/workflow.md) have no issue by design.
  gh pr view "$url" --json title --jq .title 2>/dev/null \
    | grep -qE '^(chore|build|ci)(\([^)]*\))?!?:' && exit 0

  msg="PR $url closes no issue. Add 'Closes #<n>' to its body for each task it finishes, then run scripts/board.sh review <n>."
else
  # shellcheck disable=SC2086
  done=$(scripts/board.sh review $issues 2>&1 | tr '\n' ' ')
  msg="Board updated for $url: $done"
fi
jq -n --arg m "$msg" '{hookSpecificOutput: {hookEventName: "PostToolUse", additionalContext: $m}}'
