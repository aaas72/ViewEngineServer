# Issue tracker: GitHub

Issues and specs for this repo live as GitHub issues in `wolszewski/ViewEngineServer`, and every issue
sits on the Project board [View Engine Server](https://github.com/users/wolszewski/projects/1). Use
the `gh` CLI for issues and `scripts/board.sh` for the board. The lifecycle is in
[workflow.md](workflow.md).

The installed `gh` is 2.46, which predates `--parent` and `--add-sub-issue`; `scripts/board.sh` wraps the
REST calls instead.

## Conventions

- **Create an issue**: `gh issue create --title "..." --body "..." --label ...`, using a heredoc for
  multi-line bodies, then `scripts/board.sh add <n>`. An issue not on the board is invisible to the user.
- **Read an issue**: `gh issue view <number> --json number,title,body,labels,comments`.
- **List issues**: `gh issue list --state open --json number,title,body,labels,comments --jq '[.[] | {number, title, body, labels: [.labels[].name], comments: [.comments[].body]}]'` with appropriate `--label` and `--state` filters. For status and blockers, `scripts/board.sh list`.
- **Make an issue a sub-issue of a parent**: `scripts/board.sh sub <parent> <child>`.
- **Comment on an issue**: `gh issue comment <number> --body "..."`
- **Apply / remove labels**: `gh issue edit <number> --add-label "..."` / `--remove-label "..."`
- **Close**: `gh issue close <number> --comment "..."`, then `scripts/board.sh status <number> Done`.

Issues migrated from a review are titled with the finding ID (`AR-05: ...`) and carry `review:<date>`; the
review document stays the immutable record of the finding.

## Pull requests as a triage surface

**PRs as a request surface: no.** _(Set to `yes` if this repo treats external PRs as feature requests; `/triage` reads this flag.)_

When set to `yes`, PRs run through the same labels and states as issues, using the `gh pr` equivalents:

- **Read a PR**: `gh pr view <number> --comments` and `gh pr diff <number>` for the diff.
- **List external PRs for triage**: `gh api --paginate 'repos/{owner}/{repo}/pulls?state=open' --jq '.[] | select(.author_association | IN("OWNER","MEMBER","COLLABORATOR") | not) | {number, title, author: .user.login, author_association, labels: [.labels[].name]}'`.
- **Comment / label / close**: `gh pr comment`, `gh pr edit --add-label`/`--remove-label`, `gh pr close`.

GitHub shares one number space across issues and PRs, so a bare `#42` may be either: resolve with `gh pr view 42` and fall back to `gh issue view 42`.

## When a skill says "publish to the issue tracker"

Create a GitHub issue and add it to the board.

## When a skill says "fetch the relevant ticket"

Read it as in **Read an issue** above.

## Wayfinding operations

Used by `/wayfinder`. The **map** is a single issue with **child** issues as tickets.

- **Map**: a single issue labelled `wayfinder:map`, holding the Notes / Decisions-so-far / Fog body. `gh issue create --label wayfinder:map`, then `scripts/board.sh add`.
- **Child ticket**: an issue linked to the map with `scripts/board.sh sub <map> <child>`. Labels: `wayfinder:<type>` (`research`/`prototype`/`grilling`/`task`). Once claimed, the ticket is assigned to the driving dev.
- **Blocking**: GitHub's **native issue dependencies**, set with `scripts/board.sh block <child> <blocker>`. GitHub reports `issue_dependencies_summary.blocked_by` (open blockers only, the live gate). A ticket is unblocked when every blocker is closed.
- **Frontier query**: list the map's open children (`gh issue list --state open`, scoped to the map's sub-issues), drop any with an open blocker (`issue_dependencies_summary.blocked_by > 0`) or an assignee; first in map order wins.
- **Claim**: `scripts/board.sh start <n>`, the session's first write.
- **Resolve**: `gh issue comment <n> --body "<answer>"`, then `gh issue close <n>`, then append a context pointer (gist + link) to the map's Decisions-so-far.
