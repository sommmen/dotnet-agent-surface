# Testing prerelease packages

How to consume the preview packages published from `main`. Back to the [README](../README.md); to try an unreleased change without any feed, see [local packages](local-packages.md).


The `publish` workflow automatically pushes `.nupkg` files to both NuGet.org (through trusted publishing) and GitHub Packages on every push to `main`, producing git-versioned prerelease packages such as `0.1.8-preview.g<commit>`. It can also be run manually (`workflow_dispatch`) from any branch; a manual run publishes to NuGet.org only when its `publish_nuget` input is selected, and a stable GitHub Release also publishes there.

To consume a preview from NuGet.org, no extra feed is needed: `dotnet add package DotNetAgentSurface.Mcp --prerelease`. Packages are `0.x` previews and may break between versions, so pin an exact version (see [CHANGELOG.md](../CHANGELOG.md#versioning-and-breaking-changes-before-10)). To consume the same packages from GitHub Packages instead, add that feed. Use a GitHub personal access token with `read:packages` if the package is private:

```powershell
dotnet nuget add source https://nuget.pkg.github.com/sommmen/index.json `
  --name github-dotnet-agent-surface `
  --username YOUR_GITHUB_USERNAME `
  --password YOUR_GITHUB_TOKEN `
  --store-password-in-clear-text
```

Then reference the exact prerelease version in the consuming project. The publish workflow writes every package ID and computed version to its **Published preview packages** job summary; use that version rather than assuming an example version is current:

```xml
<PackageReference Include="DotNetAgentSurface.Core" Version="0.1.8-preview.g<commit>" />
<PackageReference Include="DotNetAgentSurface.Hangfire" Version="0.1.8-preview.g<commit>" />
```

Keep GitHub Packages scoped to this project's packages so other dependencies continue to resolve from nuget.org. Put credentials in a user-level NuGet configuration or a CI secret; never commit the token:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="github-dotnet-agent-surface" value="https://nuget.pkg.github.com/sommmen/index.json" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="github-dotnet-agent-surface">
      <package pattern="DotNetAgentSurface.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```
