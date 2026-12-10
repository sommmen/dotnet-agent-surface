# Skill and reference generation

Design notes for the skill/reference generator (`SkillReferenceGenerator` in
`DotNetAgentSurface.Core`, wrapped by `SkillGeneratorCommand` in
`DotNetAgentSurface.CommandLine`) that renders `SKILL.md` and its supporting
references from the catalog. See the [development hub](../../DEVELOPMENT.md)
for how this fits with the rest of the project.

## Current state (v1)

The initial generator (milestones "Skill generator" and
"Explicit skill generator command", both completed) writes three flat files into an output directory:

```text
<output>/
  SKILL.md
  commands.md
  schemas.json
```

This satisfies determinism and stale-file checking, but it does **not**
satisfy the "keep `SKILL.md` small, use references" goal: `RenderSkill`
currently writes every operation's full name and description directly into
`SKILL.md`, so the file grows linearly with the catalog. There is also no
`references/` subfolder (contrary to the structure this document originally
sketched), no YAML frontmatter, no skill name/description independent of the
catalog, and no sharding strategy for large catalogs. The plan below (v2)
closes these gaps.

## Problem statement

A `SKILL.md` is meant to be the *first* thing an agent loads to decide
whether and how to use a skill — analogous to how this session's own
`<available_skills>` block only shows a name and one-line description, with
full instructions loaded on demand. If `SKILL.md` inlines every operation's
full description, it stops being cheap to load and its size becomes
proportional to catalog size instead of constant. For a catalog with
dozens or hundreds of `[AgentOperation]` methods (the expected long-term
case for generated CLIs over real services), that defeats the purpose of
having a lightweight entry point at all.

The fix is not just "add a `references/` folder" — it is a size discipline
that has to hold as the catalog grows:

- `SKILL.md` must stay roughly constant-size regardless of operation count.
- The command reference must itself avoid becoming one unbounded file once
  the catalog is large; it needs a sharding strategy.
- Whatever sharding strategy is used must stay deterministic and must not
  break the existing stale-file `check` mode — in fact, sharding introduces
  a new failure mode (orphaned reference files left behind after a category
  is renamed or removed) that `check` must detect.

## Design goals

- `SKILL.md` stays small: short YAML frontmatter, a concise "when to use"
  paragraph, the CLI executable name, discovery instructions (`--help`),
  2-3 representative examples, and a compact index that links out — never a
  full per-operation listing.
- Detailed content (full parameter tables, defaults, safety classification,
  per-operation examples, schemas) lives under `references/` and is loaded
  by the agent only when needed.
- Large catalogs shard the command reference by category instead of
  producing one ever-growing `commands.md`.
- Generation remains fully deterministic (stable ordering, stable line
  endings, no timestamps) so the existing byte-for-byte `IsCurrent`/`check`
  contract keeps working, and is extended to catch orphaned files once the
  file set becomes dynamic.
- No behavior change to the underlying catalog, invocation pipeline, or CLI
  adapter — this is purely about what the skill generator renders.

### Non-goals

- Generating natural-language skill content with an LLM at build time
  (already an explicit non-goal for the whole project — see
  [core catalog and abstractions](core-catalog.md)). Skill/operation
  descriptions remain whatever the developer wrote — either in
  `[AgentOperation(...)]` or in the method's `/// <summary>` (see
  [XML documentation comments as operation metadata](xml-doc-comments.md));
  the generator only rearranges and formats them.
- Runtime/dynamic skill loading. This generator produces static files; how
  an agent host discovers and loads a `skills/<skill-name>/` directory is
  out of scope here.

## Where descriptions come from

The generator renders whatever the catalog already resolved; it never reads XML itself. An operation's description (and each parameter's) is, in order: explicit text on `[AgentOperation(...)]`, `Add(...)` or `[Description]`; then the method's XML `<summary>` / `<param>`; then empty, which `OperationCatalog.DocumentationDiagnostics` reports. XML text only reaches the skill when the host built its catalog with a documentation source (`UseXmlDocumentation()` or `OperationCatalog.Discover(XmlOperationDocumentationSource.ProbeAppBaseDirectory(), ...)`). The design is in [XML documentation comments as operation metadata](xml-doc-comments.md) and the catalog side in [core catalog](core-catalog.md#descriptions-and-the-documentation-seam).

Consequences for `generate` and `check`:

- The declaring assembly's `<AssemblyName>.xml` must exist next to it when the command runs, so the project needs `GenerateDocumentationFile` (see the [XML descriptions guide](../xml-descriptions.md)). Without the file the descriptions resolve empty, so `generate` and `check` print a `warning DAS001` line on standard error for each affected operation, and `check` also reports the committed snapshot as stale (exit 1) because the rendered text differs.
- Determinism now also rests on normalization: summaries are flattened to one line (whitespace runs, CRLF/LF and inline `<see>`/`<c>`/`<paramref>` tags collapse), so identical source yields identical text on every OS.
- The reference sample is the `cli` command of `samples/DotNetAgentSurface.Samples`: its operations in `TaskTrackerService` carry no description strings, and the committed `skills/cli` snapshot is generated from their `<summary>` and `<param>` text.

## Target structure (v2)

```text
skills/
  <skill-name>/
    SKILL.md                    # small, constant-size entry point
    references/
      commands.md                # index only once sharded; full reference when small
      commands/
        <category-slug>.md       # one file per top-level category, once thresholds are exceeded
      schemas.json                # input schemas keyed by command path, while unsharded
      schemas/
        <category-slug>.json     # one schema file per command shard, replacing schemas.json once sharded
```

`<skill-name>` and the output root move from being implicit (current code
just writes into whatever `outputDirectory` the host passes) to an explicit
`SkillGenerationOptions` the host supplies — see
[Generator API changes](#generator-api-changes) below.

### `SKILL.md` contents and size budget

`SKILL.md` must include, in this order:

1. YAML frontmatter with (at minimum) `name` and `description` — matching
   the field names real skill hosts (including this one) already expect,
   so a generated skill directory can be dropped into a skills folder
   as-is.
2. A one-paragraph "when to use this skill" statement, derived from the
   frontmatter description (not duplicated verbatim from every operation).
3. The CLI executable name and the exact command to list all operations
   (e.g. `<exe> --help`), so the agent can always fall back to live
   discovery instead of trusting a possibly-stale doc.
4. A **compact index**: one line per category (category name, operation
   count, one-line purpose) linking to its reference file, or — for
   uncategorized/small catalogs — one line per operation (name + one-line
   description) with no parameters, defaults, or examples inlined.
5. 2-3 representative examples, hand-picked from `OperationDescriptor.Examples`
   for a small, fixed subset of operations (never all of them).
6. A relative link to `references/commands.md`.

Target budget: `SKILL.md` should stay under roughly 150 lines / ~4 KB for
any catalog size. This is a soft budget enforced by a test (see
[Testing strategy](#testing-strategy)), not a hard truncation rule — the
mechanism that keeps it true is that `SKILL.md` only ever holds an index,
never operation detail.

### Reference sharding strategy

`references/commands.md` documents every generated command's parameters,
defaults, safety classification (`SafetyLevel`, `IsIdempotent`), aliases,
and examples — the detail intentionally left out of `SKILL.md`.

- **Small/uncategorized catalogs** (no distinct `Category` values, or total
  operation count at or below a threshold — proposed default: 20
  operations): `references/commands.md` contains the full reference
  directly, as today.
- **Large or categorized catalogs** (more than one distinct `Category`, or
  operation count above the threshold): `references/commands.md` becomes an
  index (category name, operation count, link), and the full per-operation
  detail moves to `references/commands/<category-slug>.md`, one file per
  top-level category (using the same category-segment convention as
  `OperationCommandLineAdapter`/`OperationCatalog.GetCategorySegments`).
  Uncategorized operations in an otherwise-categorized catalog fall into a
  reserved `references/commands/_root.md`.
- The threshold is a constant with a documented rationale, not user
  configuration, to keep output shape predictable — but see
  [Generator API changes](#generator-api-changes) for an escape hatch.

Schemas follow the command shards. An unsharded skill has one
`references/schemas.json`; once sharded, each `references/commands/<slug>.md`
gets a `references/schemas/<slug>.json` and links to it, and `schemas.json` is
removed. A 600-operation catalog otherwise produced a 160 KB `schemas.json`
that an agent had to read to find one schema. Schemas are keyed by full command
path (`api country get`), because operation names are only unique within a
category.

## Generator API changes

`SkillReferenceGenerator.Generate`/`IsCurrent` currently take just
`(OperationCatalog catalog, string outputDirectory)`. Since `SKILL.md`
frontmatter needs a skill name and description that are not part of the
catalog (a catalog has no notion of its own name), both methods gain an
options parameter:

```csharp
public sealed record SkillGenerationOptions(
    string SkillName,
    string SkillDescription,
    string ExecutableName,
    int CategoryShardThreshold = 20);

void Generate(OperationCatalog catalog, string outputDirectory, SkillGenerationOptions options);
bool IsCurrent(OperationCatalog catalog, string outputDirectory, SkillGenerationOptions options);
```

`SkillGeneratorCommand` gains `--name`, `--description`, and
`--executable` options (or reads them from host-supplied defaults, similar
to how `outputDirectoryDefault` already works) so hosts do not need custom
wiring to set them.

## Generator command diagnostics and MSBuild integration

`SkillGeneratorCommand` reports `OperationCatalog.DocumentationDiagnostics` (operations that resolved to an empty description)
from both `generate` and `check` as one `warning DAS001: <message>` line each on standard error. Warnings never change the exit
code (`generate` 0, `check` 0 current / 1 stale) and stdout is unchanged; a catalog without diagnostics prints nothing extra, so
hosts that do not use XML documentation see no difference. The `DAS001: ` shape is the MSBuild canonical-warning format, so the
build integration below surfaces them as build warnings without parsing.

The `DotNetAgentSurface.CommandLine` package ships `buildTransitive/DotNetAgentSurface.CommandLine.targets`, an opt-in
integration for executable hosts (`OutputType` `Exe`) that expose the command. Nothing runs by default, so generation is never
forced on a build:

| Property | Default | Effect |
|---|---|---|
| `AgentSurfaceSkillCheck` | `false` | After `Build`, runs `<host> check --out-dir <dir>`; with the default `AgentSurfaceSkillCheckSeverity`, a stale or missing skill reference fails the build (exit 1). |
| `AgentSurfaceSkillCheckSeverity` | `error` | `error` fails the build when `check` fails (the default and what CI relies on). `warning` runs the same `check`, ignores its exit code and reports a stale skill as build warning `DAS003`, so the build and `dotnet run` still succeed. Any other value fails the build with error `DAS002`. Has no effect when `AgentSurfaceSkillCheck` is not `true`. |
| `AgentSurfaceSkillGenerate` | `false` | After `Build`, runs `<host> generate --out-dir <dir>`, which only rewrites a stale reference. Wins over `AgentSurfaceSkillCheck` when both are set. |
| `AgentSurfaceSkillOutputDirectory` | `$(MSBuildProjectDirectory)/skill` | Skill directory passed as `--out-dir`. |
| `AgentSurfaceSkillCommandPrefix` | empty | Verb path in front of `generate`/`check`, for example `skill` for a `DotNetAgentSurface.Hosting` host. |
| `AgentSurfaceSkillArguments` | empty | Extra arguments appended to the command. |

The targets run the just-built host (`dotnet <TargetPath>` for .NET, the executable itself for .NET Framework) with an `Exec`
task, skip design-time builds, and are not hooked into `dotnet publish` or packing. They check the same committed `skill/`
directory the explicit command does, so CI can enable `-p:AgentSurfaceSkillCheck=true` while local builds stay untouched.

### Troubleshooting: a stale skill blocks `generate`

With `AgentSurfaceSkillCheck=true` set in a project or `Directory.Build.props` file, `dotnet run -- generate --out-dir skill`
builds first, and the build fails on the stale skill before the host can start, so the command that would repair the skill never
runs. MSBuild cannot see the arguments after `--`, and `dotnet run` sets no property that tells it apart from `dotnet build`, so
the check cannot skip itself for a `generate` invocation. Pick one of these instead; none edits a project file:

- Skip the check for one invocation and run the verb: `dotnet run -p:AgentSurfaceSkillCheck=false -- generate --out-dir skill`
  (a `DotNetAgentSurface.Hosting` host: `-- skill generate`).
- Regenerate as part of the build: `dotnet build -p:AgentSurfaceSkillGenerate=true`. `AgentSurfaceSkillGenerate` wins over
  `AgentSurfaceSkillCheck`, so nothing fails; the skill is rewritten after the build.
- Keep the check on locally without blocking: `-p:AgentSurfaceSkillCheckSeverity=warning` reports the stale skill as warning
  `DAS003` and the build, and so `dotnet run -- generate --out-dir skill`, succeeds. Keep the default `error` in CI. `DAS003` comes from an MSBuild task, not the C# compiler, so `TreatWarningsAsErrors` does not promote it; use the MSBuild-wide `MSBuildTreatWarningsAsErrors=true` (or `MSBuildWarningsAsErrors=DAS003`) property, or the `-warnaserror` (or `-warnaserror:DAS003`) switch, to turn it back into an error.

When the check fails under the default `error` severity the build prints error `DAS003` naming both escape hatches, so the way out
is in the build output. The default behaviour is unchanged: with the check enabled and no override, a stale skill still fails the
build with a non-zero exit code. The integration tests in `tests/DotNetAgentSurface.Hosting.Tests.Integration/SkillCheckBuildTests.cs`
build a tiny host with a stale skill and cover each of the three paths above.

## Determinism and stale-file detection

The existing `IsCurrent` check only verifies that three fixed filenames
exist and match expected content byte-for-byte. Sharding introduces a
dynamic file set (one file per category, which can appear, disappear, or be
renamed as the catalog changes), so `check` mode needs a second class of
failure it does not currently detect: **orphaned reference files** — files
under `references/commands/` that no longer correspond to any current
category.

Plan:

- Compute the deterministic set of expected relative file paths for a given
  catalog + options (this is already implicit in the rendering logic; make
  it explicit so both `Generate` and `IsCurrent` share it).
- `IsCurrent`/`check` fails if any expected file is missing or has
  different content (existing behavior), **and** if any file exists under
  `references/commands/` that is not in the expected set (new behavior).
- `Generate` always deletes stale files under `references/commands/` before
  writing the current set, so regenerating never leaves orphans on disk.
- All ordering (categories, operations within a category, parameters within
  an operation) continues to follow the catalog's already-deterministic
  ordering; no new sort logic is introduced, only new grouping.
- Every generated file uses LF line endings on every OS. `check` treats CRLF
  and LF as equal, so a committed skill stays current whatever the checkout's
  `core.autocrlf` or `.gitattributes` `eol` setting.

## Hand-written content in `SKILL.md`

A committed skill usually needs guidance the catalog cannot know, such as
environments, which operations are safe to run, and how to read a failure.
`SKILL.md` has two places for that text. `generate` keeps both, and `check`
ignores both.

- **The authored region.** Everything between `<!-- agent-surface:authored -->`
  and `<!-- /agent-surface:authored -->` is kept verbatim. The first `generate`
  writes an empty region after the introduction and before `## Command index`,
  with a one-line hint comment. Keep all guidance in that one region. An
  unterminated region, a stray end marker, or a second region makes `generate`
  fail (exit 1) without writing anything, and makes `check` report the skill as
  stale.
- **The trigger description.** The frontmatter `description` is the text agents
  match against to decide whether to load the skill. End that line with
  `# agent-surface:authored` to own it, for example
  `description: "Run OPG background jobs locally. Use when asked to run, test or debug a job." # agent-surface:authored`.
  `generate` then keeps the line in place of `SkillGenerationOptions.SkillDescription`.

`check` passes when merging the file's own authored parts into freshly
generated output reproduces the file exactly. Every generated line outside
those parts must still match.

A host whose CLI routes the skill commands under a `skill` verb can pass
`skill generate` or `skill check` straight to `SkillGeneratorCommand`.
`CanHandle` accepts both forms. Generated examples use
`SkillGenerationOptions.CommandPrefix` followed by the category path and the
operation name, so `CommandPrefix = "opg-jobs"` gives
`opg-jobs jobs index-products-job ...`.

## Migration / rollout phases

1. **Fix the core defect first, no sharding yet.** Add `SkillGenerationOptions`
   (name/description/executable), stop inlining full operation descriptions
   into `SKILL.md`, add YAML frontmatter, and move output under
   `skill/references/` instead of a flat directory. Update
   `SkillReferenceGeneratorTests` and `SkillGeneratorCommand` accordingly.
   This alone fixes the "SKILL.md becomes huge" problem for typical catalog
   sizes.
2. **Add category-based sharding** once the threshold is exceeded, plus the
   orphaned-file detection described above. Add tests with a synthetic
   catalog large enough to cross the threshold.
3. **Optional/stretch:** a `--clean` flag on `SkillGeneratorCommand` to
   explicitly report/remove stale files outside the normal `generate` flow,
   and revisit whether `schemas.json` needs per-category splitting once a
   real catalog is large enough to make that worthwhile.

## Testing strategy

- Keep the existing determinism test (two generations of the same catalog
  produce byte-identical output) and the existing stale-file detection
  test, extended to cover nested `references/commands/*.md` paths.
- Add a size-budget test: generate a synthetic catalog with enough
  operations/categories to have blown up the old flat `SKILL.md`, and
  assert the generated `SKILL.md` stays under the documented line/byte
  budget while `references/` grows instead.
- Add a threshold-boundary test (catalog exactly at, and one above, the
  sharding threshold).
- Add an orphaned-file test: generate once, rename/remove a category, then
  assert `IsCurrent`/`check` reports the stale file and `Generate` removes
  it.
- Add a frontmatter test asserting `SKILL.md` starts with valid YAML
  frontmatter containing non-empty `name` and `description` fields.

Files should continue to have stable ordering and line endings, and
generation should continue to avoid rewriting unchanged output.
