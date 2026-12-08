# Hangfire intent

- **Scope:** hangfire — recurring and class-based job operations (`src/DotNetAgentSurface.Hangfire`, `tests/DotNetAgentSurface.Hangfire*`, `docs/hangfire.md`)
- **Inherits:** organization, dotnet-agent-surface
- **Status:** active

## DAS-HF-01 — Catalog construction never touches storage

Building the catalog or generating a skill opens no Hangfire storage, and recurring-job operations keep stable names with the job ID supplied at invocation time.

- **Strength:** SHOULD
- **Refines:** DAS-DETERM
- **Rationale:** Skill generation must work offline and produce the same output regardless of which jobs exist.
- **Details:** [docs/hangfire.md](../../../docs/hangfire.md)

## DAS-HF-02 — Triggering a job needs confirmation

Operations that trigger or enqueue jobs carry a `Confirm` or `Dangerous` safety level, so they are denied without explicit confirmation.

- **Strength:** SHOULD
- **Refines:** DAS-SAFE
- **Rationale:** Running a job has side effects an agent should not cause without an explicit go-ahead.
- **Details:** [docs/hangfire.md](../../../docs/hangfire.md)

## DAS-HF-03 — The application chooses the Hangfire version and storage

The satellite depends only on Hangfire.Core's minimum version and never imposes a storage provider or a dependency on the application's own job hierarchy.

- **Strength:** SHOULD
- **Refines:** ORG-OOB
- **Rationale:** Adopting the satellite should not force changes to an existing Hangfire setup.
- **Details:** [docs/hangfire.md](../../../docs/hangfire.md)