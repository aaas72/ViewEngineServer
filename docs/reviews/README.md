# Reviews

Point-in-time reviews of the codebase: architecture, performance, security. Each open finding is tracked
as a GitHub issue on the [Project board](https://github.com/users/wolszewski/projects/1); the review stays
the immutable record of what was found.

## Conventions

- **File name:** `YYYY-MM-DD-<topic>.md` (for example `2026-09-12-architecture-review.md`), dated on the day
  of the review.
- **Record the baseline** (branch and commit) and how each finding was verified (reproduced or code-read).
- **Stable IDs:** each finding gets an ID scoped to its review (`AR-01`, …). Refer to one as
  `<date> <ID>`, for example `2026-09-12 AR-05`, in intents, commit messages and PRs.
- **Finding bodies are immutable.** After publishing, two parts of a review stay maintained and nothing
  else changes:
  - the **Status** column of the index: `Open (#issue)`, `Done (#PR)`, or `Won't fix (<reason>)`. Progress
    in between lives on the issue and the board, not here. If a finding turns out to be wrong, mark it `Won't fix (invalid)` instead of
    deleting it;
  - the optional **`## Dependencies`** table (see below).

  New observations go into a new review, never into an existing finding's body.
- **Dependencies.** A review may carry a `## Dependencies` table recording edges between findings, so
  "what can I start right now" is data rather than prose. Only record edges the review text supports.

  | Edge | Meaning |
  |---|---|
  | `needs` | From is blocked until To is resolved |
  | `resolves` | Doing From closes To as a side effect |
  | `duplicates` | Same defect as To, recorded in a different review |
  | `related` | Read or do them together; neither blocks the other |

  `To` is a bare ID for this review (`AR-16`) or a dated one for another (`2026-09-20 AR-01`). Both
  reviews define an `AR-01`, so cross-review references must always be dated.
- **Shipped fixes** must also update the living docs (`docs/system-design.md` *Known issues*,
  `docs/websocket-protocol.md`, the README) so those always describe the current state.

## Index

| Date | Review | Scope |
|---|---|---|
| 2026-09-12 | [Architecture review](2026-09-12-architecture-review.md) | Whole solution, focused on snapshot delivery and slow clients |
| 2026-09-20 | [Delta emission review](2026-09-20-delta-emission-review.md) | `MutationPropagator` delta emission and how the PoC UI consumes it |

Counts are deliberately not kept here — a hand-written total drifted once already. The
[Project board](https://github.com/users/wolszewski/projects/1) holds every open finding with its blockers;
publishing a review means filing one issue per finding (see [../agents/workflow.md](../agents/workflow.md)).

Turning a finding into work is described in [../changes/README.md](../changes/README.md).

## Unfiled observations

Observations noticed outside a review are filed as `needs-triage` issues, so they show up on the board
until they are verified and either become work or are closed. The last entry kept here, the per-mutation
allocation profile on the delta path, is now #61.
