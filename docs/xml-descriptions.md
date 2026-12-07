# Descriptions from XML comments

Back to the [README](../README.md).

An operation does not have to repeat its description in the attribute. Name-only `[AgentOperation("find-customer")]` takes its description from the method's `<summary>` and its parameter descriptions from `<param>` (a `[Description]` attribute on a parameter wins over `<param>`; `OperationDocumentationOptions.IncludeRemarks` appends `<remarks>` to the description); text written explicitly (`[AgentOperation("name", "description")]`, or the description passed to `Add(...)`) always wins, and a host that never opts in produces byte-for-byte the same output as before. Resolution order: explicit text, then `<summary>`, then the text synthesized by a satellite, then empty with a diagnostic in `OperationCatalog.DocumentationDiagnostics`.

```csharp
public class CustomerOperations
{
    /// <summary>Find a customer by email address.</summary>
    /// <param name="email">The customer's email address.</param>
    [AgentOperation("find-customer", Category = "customers")]
    public Customer FindCustomer(string email) => customerService.FindByEmail(email);
}

var catalog = new OperationCatalogBuilder()
    .UseXmlDocumentation()                  // or OperationCatalog.Discover(XmlOperationDocumentationSource.ProbeAppBaseDirectory(), typeof(CustomerOperations))
    .AddFromType<CustomerOperations>()
    .Build();
```

Consumer requirements:

- The project that declares the operations must emit its documentation file. `DotNetAgentSurface.*` packages and the samples already do; your own assemblies need:

  ```xml
  <PropertyGroup>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <!-- Optional: doc comments are opt-in per member; silence "missing XML comment" (CS1591). -->
    <NoWarn>$(NoWarn);CS1591</NoWarn>
  </PropertyGroup>
  ```

  Without `GenerateDocumentationFile` no `<AssemblyName>.xml` exists and descriptions silently stay empty. Once the file is enabled, every undocumented public member raises `CS1591`, which becomes an error under `TreatWarningsAsErrors`; suppress it as shown or document those members.
- `UseXmlDocumentation()` probes `AppContext.BaseDirectory` for `<AssemblyName>.xml` next to each declaring assembly. `ProjectReference` and `PackageReference` consumers receive the file beside the DLL by default.
- Opt in per host: calling `Discover(...)` or `AddFromType(...)` without a documentation source ignores `<summary>`. Use `OperationDocumentationOptions.RequireDescription` to fail catalog construction when an operation still has no description.

Deployment caveats:

- **Single-file publish** does not embed the `.xml`; it stays a loose file beside the executable unless you configure `IncludeAllContentForSelfExtract` or copy it explicitly.
- **Trimming and Native AOT** do not delete the file, but a trimmed app may not keep the reflection metadata needed to resolve each method, so descriptions can be missing. Generate the skill snapshot at build time (`generate`/`check`) and ship that instead of relying on runtime lookup.
- **Containers** that copy only the published DLLs must also copy the `.xml` files.
- A missing or unreadable `.xml` is never an error: the host falls back to explicit descriptions only.
