# AGENTS.md

This project keeps its agent conventions in **[CLAUDE.md](CLAUDE.md)** — documentation layout, shell
constraints, the pull-request rule and working style. Read that file; it is the single source and this
one only points at it.

Two things worth knowing before you start:

- **Tasks are GitHub issues on the [Project board](https://github.com/users/wolszewski/projects/1).**
  `scripts/board.sh next` lists what can start now; [docs/agents/workflow.md](docs/agents/workflow.md) is
  the lifecycle every task follows.
- **[docs/system-design.md](docs/system-design.md)** is the architecture entry point. Wire formats are in
  [docs/websocket-protocol.md](docs/websocket-protocol.md) and
  [docs/tcp-ingestion-protocol.md](docs/tcp-ingestion-protocol.md).

Coding style and PR review rules live in [.github/copilot-instructions.md](.github/copilot-instructions.md).
