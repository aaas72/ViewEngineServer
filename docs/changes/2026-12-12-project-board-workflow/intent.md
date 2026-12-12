# Track tasks on a GitHub Project board, with an intent → spec → tickets flow

- **Status:** In progress
- **Date:** 2026-12-12
- **Findings:** none (process change). Supersedes
  [2026-11-19-agent-backlog-index](../2026-11-19-agent-backlog-index/intent.md).
- **PRs:** #62

## Problem

`docs/backlog.md` answered "what is open and what is blocked", but it was hard to navigate for someone
returning to the project after weeks away. It had no place for working notes, no view from a phone, and
no status between `Open` and `Done`. It also changed only when someone regenerated it. Ideas and
observations that weren't findings lived in a README section that nothing surfaced.

## Goal

Opening one board shows every task, where each one stands, what can start now and the latest note on it.
Agents keep that board true as a side effect of their normal workflow.

## Non-goals

- **Giving up immutable reviews.** The earlier intent rejected backlog tools because they replace dated
  reviews with one file per item. This design keeps the reviews: a review is still the dated record of
  what was found, and an issue tracks the work on one finding. The Status cell points at the issue.
- **Custom board fields.** Severity and area are labels, so they filter on both the issue list and the
  board without a second copy to keep in sync. Status is the only board field.
- **Automating the flow in CI.** `scripts/board.sh sync` run by the agent is enough for a solo project.

## Design

- **Issues are the tasks; the Project board is the view.** All 21 open findings became issues #40–#60;
  the one unfiled observation became #61. The private board
  [View Engine Server](https://github.com/users/wolszewski/projects/1) holds all of them.
- **One write path.** `scripts/board.sh` wraps every board and dependency change (add, status, start,
  block, sub, sync, next). Agents need no GraphQL ids, and the installed `gh` 2.46, which lacks the
  sub-issue flags, still works.
- **Native dependencies replace the `## Dependencies` `needs` edges** as the live gate (5 edges). The
  review tables stay as the record. `resolves`/`related`/`duplicates` stay as text in each issue body.
- **Matt Pocock's engineering skills** drive the work. `docs/agents/` holds the files they read: issue
  tracker, triage labels and domain docs. Triage roles map to labels: `needs-triage` means the work needs
  an intent first, `ready-for-agent` means the issue is enough.
- **Intents keep their job.** An intent is the durable *why* and design, kept in the repo. `/to-spec`
  turns it into a spec issue (*what to build*), and `/to-tickets` breaks that into tracer-bullet sub-issues.
  `docs/agents/workflow.md` is the single description of the path.
- `docs/backlog.md` and `scripts/backlog.py` are deleted; nothing generates or checks them any more.

## Contract changes

None to code. Doc conventions change: review Status cells read `Open (#issue)`, and unfiled observations
become issues.

## Acceptance criteria

- [x] Every open finding is an issue on the board with severity, area, review, category and triage
  labels; blocked findings carry native blocked-by edges
- [x] `scripts/board.sh next` lists exactly the unblocked, unassigned Todo items (16 at migration)
- [x] CLAUDE.md and AGENTS.md point agents at `docs/agents/workflow.md`; no doc references the backlog
- [ ] The first task worked under the new flow ends with its issue closed and its board item in Done

## Risks and rollout

- **Two records per finding** (the review cell and the issue) can disagree. Only two transitions touch the
  review: filing (`Open (#n)`) and the fixing PR (`Done (#PR)`). Everything in between happens on the
  issue only.
- **The repo is public, so issues are too.** Private notes go on the board as draft items, not as issue
  comments.
