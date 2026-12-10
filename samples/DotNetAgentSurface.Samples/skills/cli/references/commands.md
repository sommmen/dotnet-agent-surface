# Command reference

## `tasks add-task`

Creates an incomplete task with a required title and optional notes.

- Safety: `Safe`
- Idempotent: `no`
- Category: `tasks`

### Parameters
- `--title` (string), required — The task title.
- `--notes` (string), optional — Optional notes about the task.

### Examples
- `das-samples cli tasks add-task --title "Write docs" --notes "Include CLI skill generation"`

## `tasks complete-task`

Marks the task identified by id as completed.

- Safety: `Safe`
- Idempotent: `no`
- Category: `tasks`

### Parameters
- `--id` (int), required — The identifier of the task to complete.

### Examples
- `das-samples cli tasks complete-task --id 1`

## `tasks list-tasks`

Lists all tracked tasks in ascending identifier order.

- Safety: `Safe`
- Idempotent: `yes`
- Category: `tasks`

### Examples
- `das-samples cli tasks list-tasks`

## `tasks remove-task`

Permanently deletes the task identified by id; invoke only after explicit user confirmation.

- Safety: `Dangerous`
- Idempotent: `no`
- Category: `tasks`

### Parameters
- `--id` (int), required — The identifier of the task to remove.

### Examples
- `das-samples cli tasks remove-task --id 1`
