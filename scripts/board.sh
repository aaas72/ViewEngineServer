#!/usr/bin/env bash
# Project board helper: the one place agents and humans change the GitHub Project for this repo.
# See docs/agents/issue-tracker.md for when each command is used.
#
#   scripts/board.sh list [all]           open items (or every item) with status, blockers and labels
#   scripts/board.sh next                 the frontier, best first: unblocked, unassigned Todo items by severity
#   scripts/board.sh add <issue>...       put issues on the board; new items start in Todo
#   scripts/board.sh status <issue> <s>   set Status to Todo | "In Progress" | "In Review" | Done (adds the item if missing)
#   scripts/board.sh start <issue>        assign @me and set In Progress
#   scripts/board.sh review <issue>...    set In Review: every issue the just-opened PR closes
#   scripts/board.sh block <issue> <by>   native "blocked by" edge: <issue> waits for <by>
#   scripts/board.sh unblock <issue> <by> remove that edge
#   scripts/board.sh sub <parent> <child> make <child> a native sub-issue of <parent>
#   scripts/board.sh sync                 closed issues -> Done; open repo issues missing from the board -> Todo
#
# Needs gh with the `project` scope: gh auth refresh -h github.com -s project
set -euo pipefail

OWNER=wolszewski
NUMBER=1
REPO=wolszewski/ViewEngineServer

die() { echo "board: $*" >&2; exit 1; }
need_num() { [[ "${1:-}" =~ ^[0-9]+$ ]] || die "expected an issue number, got '${1:-}'"; }

meta() { # cache project/field ids for this run
  [[ -n "${PROJECT_ID:-}" ]] && return
  PROJECT_ID=$(gh project view "$NUMBER" --owner "$OWNER" --format json -q .id)
  local fields; fields=$(gh project field-list "$NUMBER" --owner "$OWNER" --format json)
  STATUS_FIELD=$(jq -r '.fields[] | select(.name=="Status") | .id' <<<"$fields")
  STATUS_OPTIONS=$(jq -c '[.fields[] | select(.name=="Status") | .options[]]' <<<"$fields")
}

item_id() { # idempotent: returns the existing item when the issue is already on the board
  gh project item-add "$NUMBER" --owner "$OWNER" --url "https://github.com/$REPO/issues/$1" --format json -q .id
}

set_status() {
  meta
  local opt; opt=$(jq -r --arg s "$2" '.[] | select(.name|ascii_downcase == ($s|ascii_downcase)) | .id' <<<"$STATUS_OPTIONS")
  [[ -n "$opt" ]] || die "unknown status '$2'; one of: $(jq -r 'map(.name)|join(", ")' <<<"$STATUS_OPTIONS")"
  gh project item-edit --project-id "$PROJECT_ID" --id "$(item_id "$1")" \
    --field-id "$STATUS_FIELD" --single-select-option-id "$opt" >/dev/null
  echo "#$1 -> $(jq -r --arg o "$opt" '.[] | select(.id==$o) | .name' <<<"$STATUS_OPTIONS")"
}

db_id() { gh api "repos/$REPO/issues/$1" --jq .id; }

items() { gh project item-list "$NUMBER" --owner "$OWNER" --limit 500 --format json; }

blockers() { # number -> open blocked-by count, for open issues
  gh api --paginate "repos/$REPO/issues?state=open&per_page=100" \
    --jq '.[] | select(.pull_request == null) | {key: (.number|tostring), value: .issue_dependencies_summary.blocked_by}' \
    | jq -s 'from_entries'
}

cmd=${1:-list}; shift || true
case "$cmd" in
  list)
    b=$(blockers)
    items | jq -r --argjson b "$b" --arg all "${1:-}" '
      .items[] | select(.content.type == "Issue")
      | select($all == "all" or (.status // "") != "Done")
      | [ "#\(.content.number)", (.status // "-"),
          (if ($b[.content.number|tostring] // 0) > 0 then "blocked:\($b[.content.number|tostring])" else "-" end),
          .title, ((.labels // []) | join(",")) ] | @tsv' \
      | sort -t$'\t' -k2,2 -k1.2n | column -t -s$'\t'
    ;;
  next)
    b=$(blockers)
    assigned=$(gh issue list --repo "$REPO" --state open --limit 500 --json number,assignees \
      --jq '[.[] | select(.assignees|length > 0) | .number]')
    # best first: severity, then ready-for-agent before anything that needs a human, then oldest
    items | jq -r --argjson b "$b" --argjson a "$assigned" '
      def sev: (.labels // []) as $l
        | if $l | index("severity:high") then 0 elif $l | index("severity:medium") then 1
          elif $l | index("severity:low") then 2 else 3 end;
      def ready: if (.labels // []) | index("ready-for-agent") then 0 else 1 end;
      [ .items[] | select(.content.type == "Issue" and .status == "Todo")
        | select(($b[.content.number|tostring] // 0) == 0 and (.content.number as $n | $a | index($n) | not)) ]
      | sort_by(sev, ready, .content.number)[]
      | [ "#\(.content.number)", .title, ((.labels // []) | join(",")) ] | @tsv' \
      | column -t -s$'\t'
    ;;
  add)
    [[ $# -gt 0 ]] || die "add <issue>..."
    for n in "$@"; do need_num "$n"; set_status "$n" Todo; done
    ;;
  status)
    need_num "${1:-}"; [[ -n "${2:-}" ]] || die "status <issue> <Todo|In Progress|Done>"
    set_status "$1" "$2"
    ;;
  start)
    need_num "${1:-}"
    gh issue edit "$1" --repo "$REPO" --add-assignee @me >/dev/null
    set_status "$1" "In Progress"
    ;;
  review)
    [[ $# -gt 0 ]] || die "review <issue>..."
    for n in "$@"; do need_num "$n"; set_status "$n" "In Review"; done
    ;;
  block|unblock)
    need_num "${1:-}"; need_num "${2:-}"
    if [[ $cmd == block ]]; then
      gh api --method POST "repos/$REPO/issues/$1/dependencies/blocked_by" -F issue_id="$(db_id "$2")" >/dev/null
      echo "#$1 blocked by #$2"
    else
      gh api --method DELETE "repos/$REPO/issues/$1/dependencies/blocked_by/$(db_id "$2")" >/dev/null
      echo "#$1 no longer blocked by #$2"
    fi
    ;;
  sub)
    need_num "${1:-}"; need_num "${2:-}"
    gh api --method POST "repos/$REPO/issues/$1/sub_issues" -F sub_issue_id="$(db_id "$2")" >/dev/null
    echo "#$2 is a sub-issue of #$1"
    ;;
  sync)
    on_board=$(items)
    gh issue list --repo "$REPO" --state all --limit 1000 --json number,state | jq -r '.[] | "\(.number) \(.state)"' |
    while read -r n state; do
      status=$(jq -r --argjson n "$n" '.items[] | select(.content.number == $n) | .status // "none"' <<<"$on_board")
      if [[ $state == CLOSED && -n $status && $status != Done ]]; then set_status "$n" Done
      elif [[ $state == OPEN && -z $status ]]; then set_status "$n" Todo
      fi
    done
    echo "board in sync"
    ;;
  *) sed -n '2,16p' "$0"; exit 1 ;;
esac
