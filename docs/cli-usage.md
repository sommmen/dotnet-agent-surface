# Command-line and MCP usage details

Back to the [README](../README.md).

The category is the command group and the operation name is the leaf command. Nested categories extend the chain from left to right (for example, `projects archived list`), while an operation without a category stays at the root (`myapp-cli find-customer ...`). Category and operation lookup is case-insensitive, but help output is sorted using ordinal rules so the result is deterministic. Two operations that normalize to the same full command path are rejected during catalog construction; the CLI reports the collision as a structured error rather than selecting one based on discovery order.

One executable can serve both surfaces. `DotNetAgentSurface.Hosting` provides
`AgentSurfaceApplication`: `myserver` runs the MCP stdio server and `myserver cli <operation> ...` runs the
CLI over the same `Microsoft.Extensions.Hosting` composition. See
[docs/development/cli-adapter.md](development/cli-adapter.md#dual-surface-hosting) and
`samples/DotNetAgentSurface.Samples.CliAndMcp`. A `string` result is printed verbatim; flags accept
`--name=value`, bare booleans, `--no-name`, kebab-case names, `@file` and `-` (stdin) values.

CLI operation output defaults to token-efficient TOON. Use `--output json` for compact JSON (or `--output toon` explicitly). For object lists, `--fields name,id` selects output fields. By default list items are trimmed to 4 identifying scalar columns at every depth, and long strings are truncated. `--full` keeps every column of every list item (including nested objects and lists) and does not truncate strings. Plain `--fields` names apply to the primary list: the top-level list, otherwise the first (shallowest) list of objects in the result. A dotted name such as `items.id,items.name` addresses a nested list by a suffix of its property path (`items` matches `Body.items`, as does `Body.items`), and several lists can be addressed in one flag. Selected lists keep only the requested fields, in order, while sibling values such as `totalCount` stay. When an object result has no list of objects, plain names select its top-level properties. An unknown field or collection path exits 2. `--fields` and `--full` apply to object results only; with an operation that returns a string they exit 2 instead of being ignored. The requested format is available to operations as `IOperationContext.OutputFormat`, and `AgentSurfaceApplication.BindOutputFormat(configKey)` maps it to a host configuration key so string-returning hosts can render JSON. Missing required parameters exit 2 (`missing required --name`), and `ConfigureSession(o => o.SensitiveKeys.Add("key"))` masks a session value in `cli session show`.

It is also exposed as an MCP tool named `find-customer` and an entry in generated skill documentation. The category-chain behavior is the current routing decision; the fluent registration, diagnostics, projection, and output-rendering work needed to complete it are tracked in [docs/development/testing-and-open-decisions.md](development/testing-and-open-decisions.md#planned-work-items).
