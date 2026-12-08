# hangfire workflow tests

Input schemas: [../schemas/hangfire-workflow-tests.json](../schemas/hangfire-workflow-tests.json), keyed by command path.

## `archive-old-records-job`

Runs ArchiveOldRecordsJob directly and captures its log transcript.

- Safety: `Confirm`
- Idempotent: `no`

## `damage-sync-job`

Runs DamageSyncJob directly and captures its log transcript.

- Safety: `Confirm`
- Idempotent: `no`

### Parameters
- `--workflow-options` (WorkflowJobOptions), required
