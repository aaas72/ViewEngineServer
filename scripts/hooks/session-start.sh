#!/usr/bin/env bash
# SessionStart hook: puts "where was I" into the agent's context. Work in flight with its latest
# hand-off note, then the top of the frontier. Silent when gh or the network is unavailable.
cd "$(dirname "$0")/../.." || exit 0
board=scripts/board.sh

list=$("$board" list 2>/dev/null) || exit 0
next=$("$board" next 2>/dev/null) || exit 0

echo "Project board (https://github.com/users/wolszewski/projects/1), as of session start. Follow docs/agents/workflow.md."

active=$(grep -E '^#[0-9]+ +In (Progress|Review) ' <<<"$list")
if [[ -n $active ]]; then
  echo
  echo "In flight:"
  while read -r num rest; do
    echo "  $num $rest" | cut -c1-140
    note=$(gh issue view "${num#\#}" --json comments --jq '.comments[-1].body // empty' 2>/dev/null \
      | tr -s '\n' ' ' | cut -c1-240)
    [[ -n $note ]] && echo "    last note: $note"
  done <<<"$active"
fi

echo
echo "Next up ($(grep -c . <<<"$next") ready to start, best first):"
head -5 <<<"$next" | cut -c1-140 | sed 's/^/  /'
exit 0
