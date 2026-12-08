using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DotNetAgentSurface.Core;

public sealed record SkillGenerationOptions
{
    public string SkillName { get; }
    public string SkillDescription { get; }
    public string ExecutableName { get; }
    public int CategoryShardThreshold { get; } = 20;

    /// <summary>
    /// Gets the host-level flags documented in a generated <c>SKILL.md</c>. When <see langword="null"/> (the default)
    /// no global-options section is written.
    /// </summary>
    public IReadOnlyList<SkillGlobalOption>? GlobalOptions { get; init; }

    /// <summary>
    /// Gets the text that precedes an operation name in generated commands, for hosts whose CLI sits behind a verb (for example
    /// <c>myserver cli</c>). Defaults to <see cref="ExecutableName"/>.
    /// </summary>
    public string? CommandPrefix { get; init; }

    internal string EffectivePrefix => string.IsNullOrWhiteSpace(CommandPrefix) ? ExecutableName : CommandPrefix!;

    public SkillGenerationOptions(string skillName, string skillDescription, string executableName, int categoryShardThreshold = 20)
    {
        if (string.IsNullOrWhiteSpace(skillName))
        {
            throw new ArgumentException("Skill name cannot be null or whitespace.", nameof(skillName));
        }

        if (string.IsNullOrWhiteSpace(skillDescription))
        {
            throw new ArgumentException("Skill description cannot be null or whitespace.", nameof(skillDescription));
        }

        if (string.IsNullOrWhiteSpace(executableName))
        {
            throw new ArgumentException("Executable name cannot be null or whitespace.", nameof(executableName));
        }

        if (categoryShardThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(categoryShardThreshold), "Category shard threshold must be at least 1.");
        }

        SkillName = skillName;
        SkillDescription = skillDescription;
        ExecutableName = executableName;
        CategoryShardThreshold = categoryShardThreshold;
    }
}

/// <summary>A host-level flag documented in a generated skill.</summary>
/// <param name="Flag">The flag including its value placeholder, for example <c>--output &lt;toon|json&gt;</c>.</param>
/// <param name="Description">What the flag does.</param>
public sealed record SkillGlobalOption(string Flag, string Description);

public sealed class SkillReferenceGenerator
{
    private readonly OperationSchemaGenerator _schemaGenerator = new();

    public void Generate(OperationCatalog catalog, string outputDirectory)
        => Generate(catalog, outputDirectory, DefaultOptions(outputDirectory));

    public void Generate(OperationCatalog catalog, string outputDirectory, SkillGenerationOptions options)
    {
        Guard.ThrowIfNull(catalog);
        Guard.ThrowIfNullOrWhiteSpace(outputDirectory);
        catalog = catalog.ForSurface(AgentSurface.Cli);
        var effectiveOptions = options ?? DefaultOptions(outputDirectory);

        var skillPath = Path.Combine(outputDirectory, "SKILL.md");
        var skill = NormalizeLineEndings(RenderSkill(catalog, effectiveOptions));
        if (File.Exists(skillPath))
        {
            skill = SkillAuthoredContent.Merge(skill, ReadNormalized(skillPath));
        }

        var referenceDirectory = Path.Combine(outputDirectory, "references");
        var commandDirectory = Path.Combine(referenceDirectory, "commands");
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(referenceDirectory);
        Directory.CreateDirectory(commandDirectory);

        var expectedFiles = GetExpectedFiles(catalog, effectiveOptions);
        var schemaDirectory = Path.Combine(referenceDirectory, "schemas");
        var singleSchemaFile = Path.Combine(referenceDirectory, "schemas.json");
        if (File.Exists(singleSchemaFile) && !expectedFiles.Contains("references/schemas.json"))
        {
            File.Delete(singleSchemaFile);
        }

        foreach (var generatedDirectory in new[] { commandDirectory, schemaDirectory }.Where(Directory.Exists))
        {
            foreach (var currentFile in Directory.EnumerateFiles(generatedDirectory, "*", SearchOption.AllDirectories))
            {
                var relativePath = ToRelativePath(outputDirectory, currentFile).Replace('\\', '/');
                if (!expectedFiles.Contains(relativePath, StringComparer.OrdinalIgnoreCase))
                {
                    File.Delete(currentFile);
                }
            }

            foreach (var staleDirectory in Directory.EnumerateDirectories(generatedDirectory, "*", SearchOption.AllDirectories))
            {
                if (!Directory.EnumerateFileSystemEntries(staleDirectory).Any())
                {
                    Directory.Delete(staleDirectory, recursive: false);
                }
            }
        }

        if (Directory.Exists(schemaDirectory) && !Directory.EnumerateFileSystemEntries(schemaDirectory).Any())
        {
            Directory.Delete(schemaDirectory, recursive: false);
        }

        WriteNormalized(skillPath, skill);
        WriteNormalized(Path.Combine(referenceDirectory, "commands.md"), RenderCommandsReference(catalog, effectiveOptions));
        foreach (var relativePath in expectedFiles.Where(IsSchemaFile))
        {
            var fullPath = Path.Combine(outputDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            WriteNormalized(fullPath, RenderSchemaFile(catalog, effectiveOptions, relativePath));
        }

        foreach (var relativePath in expectedFiles.Where(static path => path.StartsWith("references/commands/", StringComparison.OrdinalIgnoreCase)))
        {
            var fullPath = Path.Combine(outputDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
            var directory = Path.GetDirectoryName(fullPath)!;
            Directory.CreateDirectory(directory);
            WriteNormalized(fullPath, RenderCategoryFile(catalog, effectiveOptions, relativePath));
        }
    }

    public bool IsCurrent(OperationCatalog catalog, string outputDirectory)
        => IsCurrent(catalog, outputDirectory, DefaultOptions(outputDirectory));

    public bool IsCurrent(OperationCatalog catalog, string outputDirectory, SkillGenerationOptions options)
    {
        Guard.ThrowIfNull(catalog);
        Guard.ThrowIfNullOrWhiteSpace(outputDirectory);
        catalog = catalog.ForSurface(AgentSurface.Cli);
        var effectiveOptions = options ?? DefaultOptions(outputDirectory);
        var expectedFiles = GetExpectedFiles(catalog, effectiveOptions);

        if (!File.Exists(Path.Combine(outputDirectory, "SKILL.md")))
        {
            return false;
        }

        if (!SkillAuthoredContent.GeneratedPartsEqual(ReadNormalized(Path.Combine(outputDirectory, "SKILL.md")), NormalizeLineEndings(RenderSkill(catalog, effectiveOptions))))
        {
            return false;
        }

        foreach (var relativePath in expectedFiles)
        {
            var fullPath = Path.Combine(outputDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath))
            {
                return false;
            }

            if (relativePath == "references/commands.md" || IsSchemaFile(relativePath))
            {
                var expectedContent = relativePath == "references/commands.md"
                    ? RenderCommandsReference(catalog, effectiveOptions)
                    : RenderSchemaFile(catalog, effectiveOptions, relativePath);

                if (ReadNormalized(fullPath) != NormalizeLineEndings(expectedContent))
                {
                    return false;
                }
            }
            else if (relativePath.StartsWith("references/commands/", StringComparison.OrdinalIgnoreCase))
            {
                var expectedContent = RenderCategoryFile(catalog, effectiveOptions, relativePath);
                if (ReadNormalized(fullPath) != NormalizeLineEndings(expectedContent))
                {
                    return false;
                }
            }
        }

        if (!expectedFiles.Contains("references/schemas.json") && File.Exists(Path.Combine(outputDirectory, "references", "schemas.json")))
        {
            return false;
        }

        foreach (var generatedDirectory in new[] { "commands", "schemas" }.Select(name => Path.Combine(outputDirectory, "references", name)).Where(Directory.Exists))
        {
            foreach (var actualFile in Directory.EnumerateFiles(generatedDirectory, "*", SearchOption.AllDirectories))
            {
                var relativePath = ToRelativePath(outputDirectory, actualFile).Replace('\\', '/');
                if (!expectedFiles.Contains(relativePath, StringComparer.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static SkillGenerationOptions DefaultOptions(string outputDirectory)
    {
        var executable = SanitizeExecutableName(outputDirectory);
        var skillName = SanitizeSkillName(executable);
        return new SkillGenerationOptions(skillName, $"Operations exposed by the {executable} CLI.", executable);
    }

    private static string SanitizeExecutableName(string outputDirectory)
    {
        var lastSegment = Path.GetFileName(outputDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(lastSegment))
        {
            return "skill";
        }

        return Regex.Replace(lastSegment, "[^A-Za-z0-9._-]+", "-").Trim('-');
    }

    private static string SanitizeSkillName(string executableName) => string.IsNullOrWhiteSpace(executableName) ? "skill" : executableName;

    private static string RenderSkill(OperationCatalog catalog, SkillGenerationOptions options)
    {
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.AppendLine($"name: \"{EscapeYaml(options.SkillName)}\"");
        builder.AppendLine($"description: \"{EscapeYaml(options.SkillDescription)}\"");
        builder.AppendLine($"executable: \"{EscapeYaml(options.ExecutableName)}\"");
        builder.AppendLine("---");
        builder.AppendLine();
        builder.AppendLine($"# {options.SkillName}");
        builder.AppendLine();
        builder.AppendLine($"Use this skill when you need to invoke generated operations via the `{options.ExecutableName}` CLI.");
        builder.AppendLine($"Run `{options.EffectivePrefix} --help` to list available commands, then read the detailed reference in [references/commands.md](references/commands.md) when you need parameter details or examples.");
        builder.AppendLine();
        builder.AppendLine(SkillAuthoredContent.RegionStart);
        builder.AppendLine(SkillAuthoredContent.Hint);
        builder.AppendLine(SkillAuthoredContent.RegionEnd);
        builder.AppendLine();
        builder.AppendLine("## Command index");
        builder.AppendLine();

        var indexLines = BuildCommandIndex(catalog, options);
        if (indexLines.Count == 0)
        {
            builder.AppendLine("No operations are currently exposed by this skill.");
        }
        else
        {
            foreach (var line in indexLines)
            {
                builder.AppendLine(line);
            }
        }

        if (options.GlobalOptions is { Count: > 0 })
        {
            builder.AppendLine();
            builder.AppendLine("## Global options");
            builder.AppendLine();
            builder.AppendLine("Place global options before the operation name; after it they are global only when the operation has no parameter of the same name.");
            builder.AppendLine();
            foreach (var option in options.GlobalOptions)
            {
                builder.AppendLine($"- `{option.Flag}` — {option.Description}");
            }
        }

        builder.AppendLine();
        builder.AppendLine("## Examples");
        builder.AppendLine();

        var examples = catalog.Operations
            .SelectMany(operation => operation.Examples.Select(example => (Operation: operation, Example: example)))
            .Take(3)
            .ToList();

        if (examples.Count == 0)
        {
            builder.AppendLine("- `" + options.EffectivePrefix + " --help`");
        }
        else
        {
            foreach (var (operation, example) in examples)
            {
                builder.AppendLine($"- `{FormatExampleCommand(options, operation, example)}`");
            }
        }

        builder.AppendLine();
        builder.AppendLine("See [references/commands.md](references/commands.md) for the full generated reference.");
        return builder.ToString().TrimEnd() + "\n";
    }

    private static string RenderCommandsReference(OperationCatalog catalog, SkillGenerationOptions options)
    {
        if (!ShouldShard(catalog, options.CategoryShardThreshold))
        {
            return RenderFullCommands(catalog, options);
        }

        var builder = new StringBuilder();
        builder.AppendLine("# Command reference");
        builder.AppendLine();

        foreach (var group in BuildCommandGroups(catalog, options))
        {
            builder.AppendLine($"- [{group.Title}]({GetCommandReferenceLink(group.Category)}) — {group.Operations.Count} operation{(group.Operations.Count == 1 ? string.Empty : "s")}");
        }

        return builder.ToString().TrimEnd() + "\n";
    }

    private static string RenderFullCommands(OperationCatalog catalog, SkillGenerationOptions options)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Command reference");
        builder.AppendLine();

        foreach (var operation in catalog.Operations)
        {
            builder.AppendLine($"## `{OperationCatalog.GetCommandPath(operation)}`");
            builder.AppendLine();
            builder.AppendLine(operation.Description);
            builder.AppendLine();
            builder.AppendLine($"- Safety: `{operation.SafetyLevel}`");
            builder.AppendLine($"- Idempotent: `{(operation.IsIdempotent ? "yes" : "no")}`");
            if (!string.IsNullOrWhiteSpace(operation.Category))
            {
                builder.AppendLine($"- Category: `{operation.Category}`");
            }

            var parameters = operation.Parameters.Where(static parameter => !parameter.IsAmbient).ToArray();
            if (parameters.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine("### Parameters");
                foreach (var parameter in parameters)
                {
                    builder.AppendLine(RenderParameter(parameter));
                }
            }

            if (operation.Aliases.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine($"- Aliases: {string.Join(", ", operation.Aliases.Select(static alias => $"`{alias}`"))}");
            }

            if (operation.Examples.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("### Examples");
                foreach (var example in operation.Examples)
                {
                    builder.AppendLine($"- `{FormatExampleCommand(options, operation, example)}`");
                }
            }

            builder.AppendLine();
        }

        return builder.ToString().TrimEnd() + "\n";
    }

    private static string RenderCategoryFile(OperationCatalog catalog, SkillGenerationOptions options, string relativePath)
    {
        var categoryKey = GetRelativeCategoryKey(relativePath);
        var categoryOperations = catalog.Operations
            .Where(static operation => !string.IsNullOrWhiteSpace(operation.Category))
            .Where(operation => GetCategorySlug(operation.Category) == categoryKey)
            .ToArray();

        if (categoryKey == "_root")
        {
            categoryOperations = catalog.Operations
                .Where(static operation => string.IsNullOrWhiteSpace(operation.Category))
                .ToArray();
        }

        var builder = new StringBuilder();
        var title = categoryKey == "_root" ? "Uncategorized operations" : categoryKey.Replace('-', ' ');
        builder.AppendLine($"# {title}");
        builder.AppendLine();
        builder.AppendLine($"Input schemas: [../schemas/{categoryKey}.json](../schemas/{categoryKey}.json), keyed by command path.");
        builder.AppendLine();

        foreach (var operation in categoryOperations)
        {
            builder.AppendLine($"## `{operation.Name}`");
            builder.AppendLine();
            builder.AppendLine(operation.Description);
            builder.AppendLine();
            builder.AppendLine($"- Safety: `{operation.SafetyLevel}`");
            builder.AppendLine($"- Idempotent: `{(operation.IsIdempotent ? "yes" : "no")}`");

            var parameters = operation.Parameters.Where(static parameter => !parameter.IsAmbient).ToArray();
            if (parameters.Length > 0)
            {
                builder.AppendLine();
                builder.AppendLine("### Parameters");
                foreach (var parameter in parameters)
                {
                    builder.AppendLine(RenderParameter(parameter));
                }
            }

            if (operation.Examples.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine("### Examples");
                foreach (var example in operation.Examples)
                {
                    builder.AppendLine($"- `{FormatExampleCommand(options, operation, example)}`");
                }
            }

            builder.AppendLine();
        }

        return builder.ToString().TrimEnd() + "\n";
    }

    /// <summary>
    /// Renders a complete, invocable CLI command line for an <see cref="OperationDescriptor.Examples"/> entry.
    /// Each example string is an argument suffix (the convention documented on <see cref="OperationDescriptor.Examples"/>):
    /// this method prepends the executable name and the operation's category segments (see
    /// <see cref="OperationCatalog.GetCategorySegments"/>) and the operation name, matching how
    /// <c>DotNetAgentSurface.CommandLine.OperationCommandLineAdapter</c> actually routes categorized operations, so
    /// generated examples are copy-pasteable even when the operation lives under one or more nested command groups.
    /// </summary>
    private static string FormatExampleCommand(SkillGenerationOptions options, OperationDescriptor operation, string example)
    {
        var segments = new List<string> { options.EffectivePrefix };
        segments.AddRange(OperationCatalog.GetCategorySegments(operation.Category));
        segments.Add(operation.Name);

        var trimmedExample = example.Trim();
        if (trimmedExample.Length > 0)
        {
            segments.Add(trimmedExample);
        }

        return string.Join(" ", segments);
    }

    private static bool IsSchemaFile(string relativePath) =>
        relativePath == "references/schemas.json" || relativePath.StartsWith("references/schemas/", StringComparison.OrdinalIgnoreCase);

    private string RenderSchemaFile(OperationCatalog catalog, SkillGenerationOptions options, string relativePath)
    {
        if (relativePath == "references/schemas.json")
        {
            return RenderSchemas(catalog.Operations);
        }

        var categoryKey = Path.GetFileNameWithoutExtension(relativePath);
        var group = BuildCommandGroups(catalog, options).First(item => string.Equals(item.Category, categoryKey, StringComparison.OrdinalIgnoreCase));
        return RenderSchemas(group.Operations);
    }

    private static string RenderParameter(OperationParameterDescriptor parameter)
    {
        var flag = $"--{OperationNaming.ToKebabCase(parameter.Name)}";
        var name = parameter.Position is null ? $"`{flag}`" : $"`<{OperationNaming.ToKebabCase(parameter.Name)}>` / `{flag}`";
        var position = parameter.Position is { } index ? $", positional {index + 1}" : string.Empty;
        var description = string.IsNullOrWhiteSpace(parameter.Description) ? string.Empty : $" — {parameter.Description}";
        return $"- {name} ({OperationTypeNames.Format(parameter)}){(parameter.IsOptional ? ", optional" : ", required")}{position}{description}";
    }
    private string RenderSchemas(IEnumerable<OperationDescriptor> operations)
    {
        var schemas = operations.ToDictionary(
            static operation => OperationCatalog.GetCommandPath(operation),
            GenerateSchemaOrFallback,
            StringComparer.Ordinal);
        return JsonSerializer.Serialize(schemas, new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    private JsonElement GenerateSchemaOrFallback(OperationDescriptor operation)
    {
        try
        {
            return _schemaGenerator.GenerateInputSchema(operation).RootElement.Clone();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            using var fallback = JsonDocument.Parse("{\"type\":\"object\",\"description\":\"Schema generation failed for this operation.\"}");
            return fallback.RootElement.Clone();
        }
    }

    private static bool ShouldShard(OperationCatalog catalog, int threshold)
    {
        var distinctCategories = catalog.Operations
            .Select(static operation => operation.Category)
            .Where(static category => !string.IsNullOrWhiteSpace(category))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        return catalog.Operations.Count > threshold || distinctCategories > 1;
    }

    private static List<string> BuildCommandIndex(OperationCatalog catalog, SkillGenerationOptions options)
    {
        if (ShouldShard(catalog, options.CategoryShardThreshold))
        {
            return BuildCommandGroups(catalog, options)
                .Select(static group => $"- [{group.Title}]({GetCommandReferenceLink(group.Category)}) — {group.Operations.Count} operation{(group.Operations.Count == 1 ? string.Empty : "s")}")
                .ToList();
        }

        return catalog.Operations
            .Select(static operation => $"- [`{OperationCatalog.GetCommandPath(operation)}`](references/commands.md) — {operation.Description}")
            .ToList();
    }

    private static IReadOnlyList<(string Title, string Category, IReadOnlyList<OperationDescriptor> Operations)> BuildCommandGroups(OperationCatalog catalog, SkillGenerationOptions options)
    {
        var groups = new List<(string Title, string Category, List<OperationDescriptor> Operations)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var operation in catalog.Operations)
        {
            var category = operation.Category ?? string.Empty;
            var categoryKey = string.IsNullOrWhiteSpace(category) ? "_root" : GetCategorySlug(category);
            if (!seen.Add(categoryKey))
            {
                continue;
            }

            var title = categoryKey == "_root" ? "Uncategorized" : category.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(static segment => char.ToUpperInvariant(segment[0]) + segment[1..]).Aggregate(string.Empty, (current, next) => string.IsNullOrEmpty(current) ? next : current + " / " + next);
            groups.Add((title, categoryKey, new List<OperationDescriptor>()));
        }

        foreach (var operation in catalog.Operations)
        {
            var categoryKey = string.IsNullOrWhiteSpace(operation.Category) ? "_root" : GetCategorySlug(operation.Category);
            var group = groups.FirstOrDefault(item => string.Equals(item.Category, categoryKey, StringComparison.OrdinalIgnoreCase));
            if (group.Category != null)
            {
                groups.First(item => string.Equals(item.Category, categoryKey, StringComparison.OrdinalIgnoreCase)).Operations.Add(operation);
            }
        }

        var ordered = groups
            .OrderBy(static item => item.Title, StringComparer.OrdinalIgnoreCase)
            .Select(static item => (item.Title, item.Category, (IReadOnlyList<OperationDescriptor>)item.Operations.OrderBy(static operation => operation.Name, StringComparer.Ordinal).ToArray()))
            .ToArray();

        return ordered;
    }

    private static string GetCategorySlug(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return "_root";
        }

        var segments = OperationCatalog.GetCategorySegments(category).Select(static segment => Regex.Replace(segment, "[^A-Za-z0-9]+", "-").Trim('-').ToLowerInvariant())
            .Where(static segment => !string.IsNullOrEmpty(segment));
        return string.Join("-", segments);
    }

    private static string GetCommandReferenceLink(string categoryKey)
    {
        return categoryKey == "_root"
            ? "commands/_root.md"
            : $"commands/{categoryKey}.md";
    }

    private static string GetRelativeCategoryKey(string relativePath)
    {
        var fileName = Path.GetFileName(relativePath);
        return string.Equals(fileName, "_root.md", StringComparison.OrdinalIgnoreCase) ? "_root" : Path.GetFileNameWithoutExtension(fileName);
    }

    private static HashSet<string> GetExpectedFiles(OperationCatalog catalog, SkillGenerationOptions options)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SKILL.md",
            "references/commands.md",
        };

        if (ShouldShard(catalog, options.CategoryShardThreshold))
        {
            foreach (var group in BuildCommandGroups(catalog, options))
            {
                files.Add($"references/commands/{group.Category}.md");
                files.Add($"references/schemas/{group.Category}.json");
            }
        }
        else
        {
            files.Add("references/schemas.json");
        }

        return files;
    }

    private static string ToRelativePath(string rootPath, string fullPath)
    {
        var root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(fullPath);

        var rootUri = new Uri(root);
        var candidateUri = new Uri(candidate);
        var relativeUri = rootUri.MakeRelativeUri(candidateUri);
        return Uri.UnescapeDataString(relativeUri.ToString()).Replace('/', Path.DirectorySeparatorChar);
    }

    // Output is always LF so a checkout under any core.autocrlf or .gitattributes eol setting stays current; reads accept CRLF.
    internal static string NormalizeLineEndings(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string ReadNormalized(string path) => NormalizeLineEndings(File.ReadAllText(path));

    private static void WriteNormalized(string path, string content) => File.WriteAllText(path, NormalizeLineEndings(content), new UTF8Encoding(false));

    private static string EscapeYaml(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
