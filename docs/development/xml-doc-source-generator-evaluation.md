# Evaluation: source-generated `IOperationDocumentationSource`

Evaluation record for [issue #122](https://github.com/sommmen/dotnet-agent-surface/issues/122):
should the library ship a Roslyn source generator that bakes XML documentation
comments into a compiled documentation table for trimmed and Native AOT hosts?
It extends the short "Alternative considered" section of
[XML documentation comments as operation metadata](xml-doc-comments.md#alternative-considered-source-generator)
and belongs to the
[explicit-metadata registration and source generation work item](testing-and-open-decisions.md#explicit-metadata-registration-and-source-generation--work-item).
This is a design record only: no generator is shipped by this change, and the
throwaway spikes that informed it were deleted.

## Recommendation

**No-go as a standalone deliverable now. Go later, as one output of the
explicit-metadata source generator, once the prerequisites below are met.**

Reasons, in order of weight:

1. **A documentation-only generator does not make a host AOT-compatible.**
   Descriptions are not what blocks trimming or Native AOT today. Operation
   discovery and invocation are reflection-based (`GetMethods`,
   `GetCustomAttribute<AgentOperationAttribute>`, `MethodInfo.Invoke` in
   [`OperationInvoker`](../../src/DotNetAgentSurface.Core/OperationInvoker.cs), `MakeGenericMethod` in
   the Hangfire satellite, `System.Reflection.Emit` in the ASP.NET Core
   satellite), and no `src/` project is marked trimmable or AOT-compatible or
   carries `DynamicallyAccessedMembers` annotations. A host that cannot run the
   catalog under AOT gains nothing from AOT-safe descriptions. The value
   appears only together with generated descriptors and invokers, which is what
   the work item already proposes.
2. **The runtime reader has a correctness bug that a generator would hide.**
   A spike (below) shows `DocumentationCommentId.Get` disagrees with the
   compiler for constructed generic types, so those operations silently resolve
   no documentation today. That needs fixing regardless, and the fix is a
   prerequisite for any generated table keyed the same way.
3. **The remaining benefit is small.** The existing reader already works under
   trimming for the common case (spike below); what a generator removes is a
   loose `.xml` file at deploy time and a lazy XML parse at startup.
4. **Cost is real for a preview library:** a second package, a Roslyn version
   floor, generator tests, and about 8 to 12 person-days (estimate below).

Revisit when the explicit-metadata registration API exists and Core has trim
annotations; the documentation table is then a small increment (roughly 3 to 4
of the days below) on a pipeline that already walks `[AgentOperation]` methods.

### Cheaper interim options

- Fix the generic-type ID mismatch in the runtime reader (prerequisite P1).
- Close the single-file/container gap without a generator by embedding the
  compiler's `.xml` as an assembly resource through an opt-in MSBuild item and
  teaching `XmlOperationDocumentationSource` to read it. This needs no
  analyzer, no Roslyn dependency and no `netstandard2.0` analyzer packaging,
  but it still parses XML at runtime and does not help Native AOT trimming of
  reflection metadata.

## Prerequisites before any generator work

| # | Prerequisite | Why |
|---|---|---|
| P1 | Make `DocumentationCommentId.Get` match the compiler for constructed generic types and nested generics | The table key must equal Roslyn's `DocumentationCommentId.CreateDeclarationId`; today it does not (see spike S1) |
| P2 | Explicit-metadata registration API and generated descriptors/invokers (the work item) | Without it the host is not AOT-capable, so generated docs have no consumer |
| P3 | `IsTrimmable`/`IsAotCompatible` on Core plus `DynamicallyAccessedMembers`/`RequiresUnreferencedCode` annotations on the discovery and documentation seams | Lets the trim and AOT analyzers prove the claim in CI instead of asserting it |
| P4 | Move `DocumentationText` into its own source file | The generator must share the normalizer (see "Normalization") |

## Evidence from spikes

All run against this repository's `DotNetAgentSurface.Core` on .NET SDK 10.0.404
and `Microsoft.CodeAnalysis.CSharp` 4.12.

| # | Question | Observation |
|---|---|---|
| S1 | Does the runtime ID match the compiler's? | Compared 12 methods: 4 matched (plain types, arrays, `ref`/`out`/`in`, default values) and 8 did not. The mismatches are every constructed generic type, e.g. runtime ``IReadOnlyList`1{System.String}`` vs compiler `IReadOnlyList{System.String}`, and ``Nullable`1{System.Int32}`` vs `Nullable{System.Int32}`; also nested generics such as `Outer<int>.Inner`, tuples, `Func<,>`, and a generic method taking `List<TY>`. End to end, a documented `void Generic(IReadOnlyList<string> a)` resolves to *no documentation* through `XmlOperationDocumentationSource`, while `void Plain(string a)` resolves. |
| S2 | Does the existing reader survive a trimmed publish? | `PublishTrimmed` on net10.0: the plain method still resolved from the loose `.xml`. The build reported trim warnings IL2075 and IL2072 in `FindSingleInheritedMethod` (`GetInterfaces`, `GetInterfaceMap`) because Core carries no trim annotations (P3). |
| S3 | Does Native AOT publish work for the reader? | Not verified: the machine lacks the MSVC linker, so `PublishAot` stopped at the platform-linker step. Treat every AOT statement here as analysis, not measurement. |
| S4 | Can a generator read documentation of referenced assemblies? | No by default. In an incremental generator, `GetDocumentationCommentXml()` on a symbol from a referenced assembly (a project reference built with `GenerateDocumentationFile`, and a framework type) returned empty. A generator could read the sibling `.xml` through `AdditionalFiles`, but that needs consumer wiring and is just the runtime reader moved to build time. |
| S5 | Does the compiler expose comments at all without `GenerateDocumentationFile`? | No. With `DocumentationMode.None` (the SDK default when no doc file is produced) `GetDocumentationCommentXml()` is empty; `Parse` and `Diagnose` return the full `<member>` XML including `<param>`. The generator therefore needs the same `GenerateDocumentationFile` precondition the XML reader already documents. |
| S6 | Does Roslyn expand `<inheritdoc/>`? | Not through `GetDocumentationCommentXml()`, which leaves the element unexpanded. A generator must resolve it itself from symbols (overridden member, implemented interface member). That is easier than the runtime path for same-compilation targets and impossible for targets in referenced assemblies (same limit as S4). |

## Design sketch

### Pipeline

An `IIncrementalGenerator` targeting `netstandard2.0`:

1. `ForAttributeWithMetadataName("DotNetAgentSurface.Core.AgentOperationAttribute")`
   selects annotated methods in the current compilation only. Cheap and
   cache-friendly: unrelated edits do not re-run the transform.
2. For each method symbol, take `symbol.GetDocumentationCommentXml()` (S5),
   resolve a trivial `<inheritdoc/>` (S6), reduce to
   summary/remarks/params/returns, and key it by
   `DocumentationCommentId.CreateDeclarationId(symbol)`.
3. Emit one internal table per assembly plus an assembly attribute (below).
4. Optional diagnostics at build time: `AASG001` when
   `DocumentationMode.None` and `[AgentOperation]` methods exist (docs would be
   silently empty), `AASG002` for an annotated method that resolves to an empty
   description, mirroring the runtime `OperationCatalog.DocumentationDiagnostics`.

### Keying

The key is the documentation comment ID string, identical to the key of
`<member name="...">` in the compiler's `.xml`. That keeps the generated table
and `XmlOperationDocumentationSource` interchangeable and lets one equivalence
test compare them (see "Validation"). At runtime the key is computed from the
`MethodInfo` by the existing `DocumentationCommentId.Get`, so P1 is a hard
prerequisite. A source generator cannot key by `MethodInfo`, `MetadataToken`
or a method handle: tokens are assigned at emit time and C# source has no
trim-safe `ldtoken` for methods.

Keys are generated for exactly the methods the generator can see (S4): annotated
methods in the assembly being compiled. Delegate-registered operations
(`OperationCatalogBuilder.Add(name, description, delegate)`) carry an explicit
description already, and lambdas have no documentation ID; a later opt-in marker
(`[GenerateOperationDocumentation]` on a type) could cover ASP.NET Core
controllers and Hangfire job types that have no `[AgentOperation]`.

### Generated shape

```csharp
// <auto-generated/>
[assembly: global::DotNetAgentSurface.Core.GeneratedOperationDocumentation(
    typeof(global::Acme.Tasks.AgentSurfaceDocumentation))]

namespace Acme.Tasks;

internal sealed class AgentSurfaceDocumentation : global::DotNetAgentSurface.Core.IGeneratedOperationDocumentationTable
{
    private static readonly global::System.Collections.Generic.Dictionary<string, global::DotNetAgentSurface.Core.OperationDocumentation> Table
        = new(global::System.StringComparer.Ordinal)
    {
        ["M:Acme.Tasks.TaskService.CompleteTask(System.Int32)"] = new(
            "Marks the task with the supplied identifier as complete.",
            null,
            new global::System.Collections.Generic.Dictionary<string, string> { ["taskId"] = "Identifier of the task to complete." },
            null),
    };

    public global::DotNetAgentSurface.Core.OperationDocumentation? Find(string documentationCommentId)
        => Table.TryGetValue(documentationCommentId, out var documentation) ? documentation : null;
}
```

Every type in the emitted source is `global::`-qualified because generator
output must not depend on the consuming project's `using` directives or
implicit usings.

Strings are already normalized, so no runtime XML, `Regex` or file I/O.
Returning `null` for a method without a doc comment keeps the composite
fallthrough to the XML reader working.

### Core additions (additive, preview-compatible)

- `GeneratedOperationDocumentationAttribute(Type table)` with a
  `DynamicallyAccessedMembers(PublicParameterlessConstructor)` annotation on the
  `Type` parameter so the table survives trimming.
- `IGeneratedOperationDocumentationTable.Find(string id)`.
- `GeneratedOperationDocumentationSource : IOperationDocumentationSource`: for a
  `MethodInfo`, read the declaring assembly's attribute (assembly attributes are
  trim- and AOT-safe), cache the table per assembly, compute the ID, look up.
- `OperationCatalogBuilder.UseGeneratedDocumentation()`, parallel to
  `UseXmlDocumentation()`, which installs
  `new CompositeOperationDocumentationSource(generated, XmlOperationDocumentationSource.ProbeAppBaseDirectory())`.

No change to `OperationDescriptor`, the catalog, or any surface: resolution
precedence (explicit text, then `<summary>`, then satellite text, then empty plus
diagnostic) is untouched because the generated source is just another
`IOperationDocumentationSource`.

### Registration ahead of `XmlOperationDocumentationSource`

`UseDocumentation` replaces rather than stacks sources, so the host composes
explicitly, and `CompositeOperationDocumentationSource` already does first
non-null wins:

```csharp
builder.UseDocumentation(new CompositeOperationDocumentationSource(
    new GeneratedOperationDocumentationSource(),
    XmlOperationDocumentationSource.ProbeAppBaseDirectory()));
```

The generated table answers first because it is exact and free; the XML reader
only runs for methods the generator could not see (referenced assemblies,
third-party types). Because the composite takes the first non-null whole
`OperationDocumentation`, the generator must emit complete entries (summary,
remarks, params, returns together) and never partial ones. Consumers that never
reference the generator package get byte-for-byte unchanged behavior.

### Normalization

`SkillReferenceGenerator.IsCurrent` compares bytes, so generated text must equal
the runtime reader's. Share the code, do not reimplement it: move
`DocumentationText` into its own file (P4) and link it into the generator project
(`<Compile Include="..\DotNetAgentSurface.Core\DocumentationText.cs" Link="..." />`).
It only uses `System.Xml.Linq` and `Regex`, both available on `netstandard2.0`.

### Packaging

A new package, `DotNetAgentSurface.Core.Documentation.Generator` (name to be
decided), rather than bundling into `DotNetAgentSurface.Core`, because the
opt-in rule means merely referencing Core must not run an analyzer:

- `netstandard2.0`, `IsRoslynComponent`, `EnforceExtendedAnalyzerRules`,
  `DevelopmentDependency`, assets under `analyzers/dotnet/cs`, no runtime assembly
  in `lib`.
- `Microsoft.CodeAnalysis.CSharp` pinned centrally in `Directory.Packages.props`
  at the lowest version supporting `ForAttributeWithMetadataName` (4.3 or newer);
  this sets the minimum SDK and Visual Studio version for consumers.
- Versioned by the existing Nerdbank.GitVersioning setup. It is a new package,
  so the repository's API-compatibility baseline does not apply to it.
- Consumers add one `PackageReference` with `PrivateAssets="all"` and keep
  `GenerateDocumentationFile` (S5).

## AOT and trim implications

- **Removed by the generator, only for assemblies with a generated table:**
  loose-file dependency (single-file, container, trimmed publish layouts),
  startup XML parse and the per-assembly cache. Operations from referenced
  assemblies that did not run the generator, and third-party types, fall through
  to `XmlOperationDocumentationSource`, so their sibling `.xml` stays a
  deployment dependency.
- **Not removed:** runtime ID computation from `MethodInfo` (needs parameter
  type metadata of kept methods; under trimming these exist only if discovery
  preserves them), and everything in discovery and invocation listed under
  "Recommendation" item 1. The generated table is trim-safe on its own; the
  catalog around it is not yet.
- **Analyzer proof:** P3 turns this into a CI check (`IsAotCompatible` on Core,
  a published sample with `PublishAot`/`PublishTrimmed` and zero IL warnings).
  An AOT publish needs the platform linker on the runner (S3).

## Validation plan (when implemented)

- Driver tests with `CSharpGeneratorDriver` snapshot the generated source and
  cover generic, nested, `ref`/`out`/`in` and `<inheritdoc/>` shapes, plus the
  `DocumentationMode.None` diagnostic.
- An equivalence test builds a compilation with `GenerateDocumentationFile`,
  loads both `XmlOperationDocumentationSource` and the generated table, and
  asserts equal `OperationDocumentation` for every annotated method; this also
  guards P1 against regressions.
- A sample with a committed skill snapshot asserts `skill check` output is
  identical with and without the generator package.
- A trimmed (and, where the runner supports it, AOT) publish of that sample
  runs the catalog and renders the descriptions.

## Effort estimate

Rough person-days, after the prerequisites:

| Work | Days |
|---|---|
| Generator pipeline, ID creation, `<inheritdoc/>`, emit, diagnostics | 3 to 4 |
| Core additions and shared normalizer extraction | 1 to 2 |
| Packaging, CI, generator and equivalence tests | 2 to 3 |
| Sample, trim/AOT publish check, docs | 1 to 2 |
| **Total** | **about 8 to 12** |

P1 on its own is about half a day (fix plus table-driven tests against
compiler-produced IDs for constructed generics, nested generics and tuples).
P2 and P3 are separate, larger items already tracked by the work item.

## Open questions for the owner

1. Accept "no-go standalone, go folded into the explicit-metadata generator"?
2. Is the MSBuild embed-the-`.xml` interim option worth building before then?
3. Should the type-level opt-in marker for controller and job types be part of
   the first generator version?
