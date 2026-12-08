using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.CommandLine;

/// <summary>
/// Standalone <c>generate</c>/<c>check</c> command surface wrapping <see cref="SkillReferenceGenerator"/>.
/// Independent of <see cref="OperationCommandLineAdapter"/> so any host can wire it in alongside its
/// operation-invocation command surface without coupling the two together.
/// </summary>
public static class SkillGeneratorCommand
{
    /// <summary>Relative directory used when a host does not pass an explicit <c>--out-dir</c> (or <c>--output</c>) value.</summary>
    public const string DefaultOutputDirectory = "skill";

    private const string DocumentationWarningPrefix = "warning DAS001:";

    /// <summary>
    /// Executes a <c>generate</c> or <c>check</c> verb against <paramref name="catalog"/>.
    /// Follows the same exit code conventions as <see cref="OperationCommandLineAdapter"/>:
    /// 0 success, 1 failure, 2 usage error, 130 cancellation. Generated output is kept small
    /// with a root-level <c>SKILL.md</c> plus a <c>references/</c> directory for detailed command
    /// and schema data. <see cref="OperationCatalog.DocumentationDiagnostics"/> are reported as one
    /// <c>warning DAS001: ...</c> line each on <see cref="CommandLineExecutionResult.Error"/> by <c>generate</c> and
    /// <c>check</c>; they never change the exit code, and the <c>DAS001</c> code lets MSBuild <c>Exec</c> surface them as build warnings.
    /// </summary>
    /// <param name="args">The verb and its arguments, e.g. <c>["generate", "--output", "skill"]</c>.</param>
    /// <param name="catalog">The operation catalog to render a skill reference for.</param>
    /// <param name="outputDirectoryDefault">Output directory used when <c>--output</c> is not supplied.</param>
    /// <param name="cancellationToken">Token observed before dispatching to a verb handler.</param>
    /// <param name="generationOptions">
    /// Optional <see cref="SkillGenerationOptions"/> (skill name/description/executable name and category shard
    /// threshold) to pass through to <see cref="SkillReferenceGenerator"/>. When <see langword="null"/> (the
    /// default), the generator's own <c>outputDirectory</c>-derived defaults are used, preserving prior behavior.
    /// </param>
    public static ValueTask<CommandLineExecutionResult> ExecuteAsync(string[] args, OperationCatalog catalog, string outputDirectoryDefault = DefaultOutputDirectory, CancellationToken cancellationToken = default, SkillGenerationOptions? generationOptions = null)
    {
        if (catalog is null)
        {
            throw new ArgumentNullException(nameof(catalog));
        }

        if (outputDirectoryDefault is null)
        {
            throw new ArgumentNullException(nameof(outputDirectoryDefault));
        }

        if (outputDirectoryDefault.Trim().Length == 0)
        {
            throw new ArgumentException("Value cannot be null or whitespace.", nameof(outputDirectoryDefault));
        }

        args ??= [];
        if (args is ["skill", _, ..])
        {
            args = args.Skip(1).ToArray();
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (args.Length == 0)
            {
                return new ValueTask<CommandLineExecutionResult>(CommandLineExecutionResult.Failure(RenderHelp(), 2));
            }

            if (args[0] is "--help" or "-h")
            {
                return new ValueTask<CommandLineExecutionResult>(CommandLineExecutionResult.Success(RenderHelp()));
            }

            var rest = args.Skip(1).ToArray();
            var result = args[0] switch
            {
                "generate" => ExecuteGenerate(rest, catalog, outputDirectoryDefault, generationOptions),
                "check" => ExecuteCheck(rest, catalog, outputDirectoryDefault, generationOptions),
                _ => CommandLineExecutionResult.Failure($"Unknown skill command '{args[0]}'.\n\n{RenderHelp()}", 2),
            };
            return new ValueTask<CommandLineExecutionResult>(result);
        }
        catch (OperationCanceledException)
        {
            return new ValueTask<CommandLineExecutionResult>(CommandLineExecutionResult.Failure("Cancelled.", 130));
        }
        catch (CommandLineUsageException exception)
        {
            return new ValueTask<CommandLineExecutionResult>(CommandLineExecutionResult.Failure(exception.Message, 2));
        }
        catch (InvalidDataException exception)
        {
            return new ValueTask<CommandLineExecutionResult>(CommandLineExecutionResult.Failure(exception.Message));
        }
    }

    /// <summary>
    /// True when the first argument is a <c>generate</c> or <c>check</c> verb, optionally preceded by <c>skill</c>
    /// (<c>skill generate</c>), useful for dispatch from a host's entry point before falling through to its own operation
    /// adapter. Deliberately excludes <c>--help</c>/<c>-h</c> so a host's own top-level help output is unaffected.
    /// </summary>
    public static bool CanHandle(string[] args) => args is ["generate" or "check", ..] or ["skill", "generate" or "check", ..];

    private static CommandLineExecutionResult ExecuteGenerate(string[] rest, OperationCatalog catalog, string outputDirectoryDefault, SkillGenerationOptions? generationOptions)
    {
        var (outputDirectory, force) = ParseGenerateOptions(rest, outputDirectoryDefault);
        var generator = new SkillReferenceGenerator();
        var options = generationOptions;

        var isCurrent = options is null ? generator.IsCurrent(catalog, outputDirectory) : generator.IsCurrent(catalog, outputDirectory, options);
        if (!force && isCurrent)
        {
            return WithDiagnostics(CommandLineExecutionResult.Success("Skill reference is already current."), catalog);
        }

        if (options is null)
        {
            generator.Generate(catalog, outputDirectory);
        }
        else
        {
            generator.Generate(catalog, outputDirectory, options);
        }

        return WithDiagnostics(CommandLineExecutionResult.Success($"Skill reference generated in '{outputDirectory}'."), catalog);
    }

    private static CommandLineExecutionResult ExecuteCheck(string[] rest, OperationCatalog catalog, string outputDirectoryDefault, SkillGenerationOptions? generationOptions)
    {
        var outputDirectory = ParseCheckOptions(rest, outputDirectoryDefault);
        var generator = new SkillReferenceGenerator();

        var isCurrent = generationOptions is null ? generator.IsCurrent(catalog, outputDirectory) : generator.IsCurrent(catalog, outputDirectory, generationOptions);
        return WithDiagnostics(
            isCurrent
                ? CommandLineExecutionResult.Success("Skill reference is current.")
                : CommandLineExecutionResult.Failure($"Skill reference in '{outputDirectory}' is missing or stale. Run 'generate' to update it."),
            catalog);
    }

    private static CommandLineExecutionResult WithDiagnostics(CommandLineExecutionResult result, OperationCatalog catalog)
    {
        if (catalog.DocumentationDiagnostics.Count == 0)
        {
            return result;
        }

        var warnings = string.Join("\n", catalog.DocumentationDiagnostics.Select(static diagnostic => $"{DocumentationWarningPrefix} {diagnostic.Message}"));
        return result with { Error = string.IsNullOrEmpty(result.Error) ? warnings : result.Error + "\n" + warnings };
    }

    private static (string OutputDirectory, bool Force) ParseGenerateOptions(string[] arguments, string outputDirectoryDefault)
    {
        string outputDirectory = outputDirectoryDefault;
        var force = false;

        for (var index = 0; index < arguments.Length; index++)
        {
            switch (arguments[index])
            {
                case "--output":
                case "--out-dir":
                    if (index + 1 >= arguments.Length)
                    {
                        throw new CommandLineUsageException("'--out-dir' requires a directory value.");
                    }

                    outputDirectory = arguments[++index];
                    break;
                case "--force":
                    force = true;
                    break;
                default:
                    throw new CommandLineUsageException($"Unknown argument '{arguments[index]}' for 'generate'.\n\n{RenderHelp()}");
            }
        }

        return (outputDirectory, force);
    }

    private static string ParseCheckOptions(string[] arguments, string outputDirectoryDefault)
    {
        var outputDirectory = outputDirectoryDefault;

        for (var index = 0; index < arguments.Length; index++)
        {
            switch (arguments[index])
            {
                case "--output":
                case "--out-dir":
                    if (index + 1 >= arguments.Length)
                    {
                        throw new CommandLineUsageException("'--out-dir' requires a directory value.");
                    }

                    outputDirectory = arguments[++index];
                    break;
                default:
                    throw new CommandLineUsageException($"Unknown argument '{arguments[index]}' for 'check'.\n\n{RenderHelp()}");
            }
        }

        return outputDirectory;
    }

    private static string RenderHelp() =>
        "Skill reference commands:\n" +
        "  generate [--out-dir <dir>] [--force]  Generate SKILL.md plus references/commands.md and input schemas (references/schemas.json, or references/schemas/<category>.json once sharded; default output: 'skill').\n" +
        "  check [--out-dir <dir>]               Verify the generated skill reference is current (exit 0 if current, 1 if stale or missing).";
}
