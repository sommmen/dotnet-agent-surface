---
name: "tasktracker-cli"
description: "Manage the task tracker through its generated CLI operations."
executable: "das-samples cli"
---

# tasktracker-cli

Use this skill when you need to invoke generated operations via the `das-samples cli` CLI.
Run `das-samples cli --help` to list available commands, then read the detailed reference in [references/commands.md](references/commands.md) when you need parameter details or examples.

<!-- agent-surface:authored -->
<!-- Hand-written guidance goes here: `generate` keeps this region and `check` ignores it. -->
<!-- /agent-surface:authored -->

## Command index

- [`tasks add-task`](references/commands.md) — Creates an incomplete task with a required title and optional notes.
- [`tasks complete-task`](references/commands.md) — Marks the task identified by id as completed.
- [`tasks list-tasks`](references/commands.md) — Lists all tracked tasks in ascending identifier order.
- [`tasks remove-task`](references/commands.md) — Permanently deletes the task identified by id; invoke only after explicit user confirmation.

## Examples

- `das-samples cli tasks add-task --title "Write docs" --notes "Include CLI skill generation"`
- `das-samples cli tasks complete-task --id 1`
- `das-samples cli tasks list-tasks`

See [references/commands.md](references/commands.md) for the full generated reference.
