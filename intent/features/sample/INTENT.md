# Samples intent

- **Scope:** sample — sample applications (`samples/**`)
- **Inherits:** organization, dotnet-agent-surface
- **Status:** active

## DAS-SAMPLE-01 — Samples run with no credentials or external services

Every sample runs from a documented `dotnet run` command using in-memory state, with external backends such as SQL Server strictly optional.

- **Strength:** SHOULD
- **Refines:** ORG-EVAL-02, ORG-OOB-01
- **Rationale:** An evaluator should see each surface working without provisioning anything.
- **Details:** [samples/README.md](../../../samples/README.md)

## DAS-SAMPLE-02 — Samples share one service, never duplicate operations

Samples expose the single `TaskTracker` service, which knows nothing about any adapter, so they show surfaces derived from one definition.

- **Strength:** SHOULD
- **Refines:** DAS-ONECAT, ORG-EVAL-03
- **Rationale:** A sample that re-declares operations per surface would contradict the premise it demonstrates.
- **Details:** [samples/README.md](../../../samples/README.md)

## DAS-SAMPLE-03 — Legacy target is proven on a real host

The `net472` path is validated by a sample running on real .NET Framework, not only by a successful `netstandard2.0` build.

- **Strength:** SHOULD
- **Refines:** ORG-EVAL
- **Rationale:** A compatibility claim nobody exercises tends to be broken.
- **Details:** [README.md](../../../README.md#requirements)
- **Status:** proposed