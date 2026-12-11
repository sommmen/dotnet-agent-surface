using System.Reflection;
using DotNetAgentSurface.Core;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;

namespace DotNetAgentSurface.Hangfire;

/// <summary>
/// Adds on-demand operations that enqueue concrete <see cref="IHangfireJob"/> implementations, including
/// <see cref="HangfireJob"/> subclasses.
/// </summary>
public static class HangfireJobRegistrationCatalogBuilderExtensions
{
    /// <summary>
    /// Discovers concrete <typeparamref name="TJobBase"/> implementations and adds a parameterless enqueue
    /// operation for each. <typeparamref name="TJobBase"/> may be <see cref="HangfireJob"/> (or a subclass of it)
    /// for greenfield job classes, or the <see cref="IHangfireJob"/> interface itself — or any pre-existing
    /// base class/interface that implements it — to adopt a brownfield job hierarchy that cannot derive from
    /// <see cref="HangfireJob"/> (for example, one with constructor parameters or a CRTP-style generic
    /// self-reference). Discovery only inspects types via reflection; it never constructs a job instance, so
    /// brownfield job types may declare any constructor — Hangfire's own <see cref="JobActivator"/> creates the
    /// instance when the enqueued job actually executes.
    /// </summary>
    public static OperationCatalogBuilder RegisterJobs<TJobBase>(
        this OperationCatalogBuilder builder,
        IBackgroundJobClient backgroundJobClient,
        IEnumerable<Assembly> assemblies,
        Action<HangfireJobRegistrationOptions>? configure = null)
        where TJobBase : class, IHangfireJob
    {
        return Register(
            builder,
            backgroundJobClient,
            assemblies,
            configure,
            typeof(TJobBase),
            static (client, jobType, method) =>
            {
                string Enqueue(CancellationToken cancellationToken)
                {
                    return client.Create(new Job(jobType, method, new object?[] { CancellationToken.None }), new EnqueuedState());
                }

                return (Func<CancellationToken, string>)Enqueue;
            });
    }

    /// <summary>
    /// Discovers concrete <typeparamref name="TJobBase"/> implementations and adds an enqueue operation for each.
    /// <typeparamref name="TJobBase"/> may be <see cref="HangfireJobWithOptions{TOptions}"/> (or a subclass of it)
    /// for greenfield job classes, or the <see cref="IHangfireJob{TOptions}"/> interface itself — or any
    /// pre-existing base class/interface that implements it — to adopt a brownfield job hierarchy (see
    /// <see cref="RegisterJobs{TJobBase}"/> for details and constructor-parameter support).
    /// </summary>
    public static OperationCatalogBuilder RegisterJobs<TJobBase, TOptions>(
        this OperationCatalogBuilder builder,
        IBackgroundJobClient backgroundJobClient,
        IEnumerable<Assembly> assemblies,
        Action<HangfireJobRegistrationOptions>? configure = null)
        where TJobBase : class, IHangfireJob<TOptions>
    {
        return Register(
            builder,
            backgroundJobClient,
            assemblies,
            configure,
            typeof(TJobBase),
            static (client, jobType, method) =>
            {
                string Enqueue(TOptions options, CancellationToken cancellationToken)
                {
                    return client.Create(new Job(jobType, method, HangfireAttributeJobDiscovery.BuildArguments(method, options, CancellationToken.None)), new EnqueuedState());
                }

                return (Func<TOptions, CancellationToken, string>)Enqueue;
            });
    }

    /// <summary>
    /// Discovers every concrete class across <paramref name="assemblies"/> that closes the open generic
    /// <see cref="IHangfireJob{TOptions}"/> interface for any <c>TOptions</c> — including via
    /// <see cref="HangfireJobWithOptions{TOptions}"/> — and adds an enqueue operation for each discovered
    /// (job type, <c>TOptions</c>) pair. This is the assembly-scanning counterpart to
    /// <see cref="RegisterJobs{TJobBase, TOptions}"/>: that overload registers one closed, compile-time-known
    /// <c>TOptions</c> per call, so a consumer with several distinct options-based job families needs one call
    /// per family; this overload registers all of them in a single call and automatically picks up a newly
    /// added options-based job the next time discovery runs, without a corresponding call-site change.
    /// </summary>
    /// <remarks>
    /// Each discovered job must implement exactly one closed <see cref="IHangfireJob{TOptions}"/> interface;
    /// a job that implements more than one is skipped and reported as ambiguous because
    /// <see cref="HangfireJobRegistrationOptions.NameFactory"/> accepts only the job type and cannot produce a
    /// distinct name for each options type. Prefer <see cref="RegisterJobs{TJobBase, TOptions}"/> when a
    /// single, narrow <c>TOptions</c>-shaped family should be exposed under a caller-controlled
    /// <c>TOptions</c>-typed base constraint; prefer this overload when the goal is "expose every
    /// options-based job in these assemblies, whatever their options type turns out to be". Discovery only
    /// inspects types via reflection; it never
    /// constructs a job instance (see <see cref="RegisterJobs{TJobBase}"/> for the brownfield/constructor
    /// rationale).
    /// </remarks>
    public static OperationCatalogBuilder RegisterAllOptionsJobs(
        this OperationCatalogBuilder builder,
        IBackgroundJobClient backgroundJobClient,
        IEnumerable<Assembly> assemblies,
        Action<HangfireJobRegistrationOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        if (backgroundJobClient is null)
        {
            throw new ArgumentNullException(nameof(backgroundJobClient));
        }

        if (assemblies is null)
        {
            throw new ArgumentNullException(nameof(assemblies));
        }

        var options = new HangfireJobRegistrationOptions();
        configure?.Invoke(options);

        var assemblyList = assemblies.ToArray();
        if (assemblyList.Any(static assembly => assembly is null))
        {
            throw new ArgumentException("Assemblies must not contain null values.", nameof(assemblies));
        }

        var candidates = new List<(Type Type, Type OptionsInterface)>();
        foreach (var jobType in GetLoadableTypes(assemblyList, options).Where(IsConcreteClosedClass).Distinct())
        {
            // Check Exclude predicate first, before inspecting interfaces, so an excluded type
            // is skipped silently (or reported as excluded) and never triggers ambiguity checks.
            if (options.Exclude?.Invoke(jobType) == true)
            {
                Report(options, jobType, "The job type was excluded by the configured predicate.", HangfireJobDiscoveryDisposition.Skipped);
                continue;
            }

            var optionsInterfaces = jobType.GetInterfaces()
                .Where(static candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IHangfireJob<>))
                .Distinct()
                .ToArray();

            if (optionsInterfaces.Length > 1)
            {
                Report(options, jobType, "Multiple closed IHangfireJob<TOptions> interfaces were found; use RegisterJobs<TJobBase, TOptions> to register this job explicitly.", HangfireJobDiscoveryDisposition.Skipped, failInStrictMode: true);
                continue;
            }

            if (optionsInterfaces.Length == 1)
            {
                candidates.Add((jobType, optionsInterfaces[0]));
            }
        }

        foreach (var (jobType, optionsInterface) in candidates
            .OrderBy(pair => NormalizeName(options.NameFactory?.Invoke(pair.Type) ?? ToKebabCase(pair.Type.Name), options.Category), StringComparer.Ordinal)
            .ThenBy(pair => pair.Type.FullName, StringComparer.Ordinal))
        {
            var method = SelectMethod(jobType, optionsInterface, options);
            if (method is null)
            {
                continue;
            }

            var optionsType = optionsInterface.GetGenericArguments()[0];
            var name = options.NameFactory?.Invoke(jobType) ?? ToKebabCase(jobType.Name);
            var description = $"Enqueues a single execution of {jobType.FullName ?? jobType.Name}.";
            var metadata = new HangfireJobRegistrationMetadata(name, description, options.Category, options.SafetyLevel);
            options.Enrich?.Invoke(jobType, metadata);
            if (string.IsNullOrWhiteSpace(metadata.Name))
            {
                throw new InvalidOperationException($"Metadata enrichment produced an empty operation name for '{jobType.FullName}'.");
            }

            if (options.SafetyLevel == AgentSafetyLevel.Dangerous && metadata.SafetyLevel != AgentSafetyLevel.Dangerous)
            {
                metadata.SafetyLevel = AgentSafetyLevel.Dangerous;
            }

            var implementation = (Delegate)CreateEnqueueDelegateMethod
                .MakeGenericMethod(optionsType)
                .Invoke(null, new object[] { backgroundJobClient, jobType, method })!;

            AddJobOperation(builder, metadata, method, implementation, operation =>
            {
                operation.Category = metadata.Category;
                operation.SafetyLevel = metadata.SafetyLevel;
                operation.Aliases.AddRange(metadata.Aliases);
                operation.Examples.AddRange(metadata.Examples);
            });

            Report(options, jobType, "The job type was registered.", HangfireJobDiscoveryDisposition.Registered, method.Name, metadata.Name);
        }

        return builder;
    }

    /// <summary>
    /// Discovers every concrete class across <paramref name="assemblies"/> marked with <see cref="HangfireJobAttribute"/>
    /// and adds an enqueue operation for each one whose public <c>Execute</c>/<c>ExecuteAsync</c> method matches the
    /// structurally-typed parameterless or <c>(TOptions, CancellationToken)</c> shape — without requiring the type
    /// to implement <see cref="IHangfireJob"/> or <see cref="IHangfireJob{TOptions}"/> at all. This is the
    /// attribute-based, duck-typed counterpart to <see cref="RegisterJobs{TJobBase}"/>/<see cref="RegisterAllOptionsJobs"/>:
    /// it lets a pre-existing job base class that already implements its own, unrelated marker interface adopt
    /// discovery by adding <c>[HangfireJob]</c> instead of changing its interface list. <see cref="HangfireJobAttribute"/>
    /// is <see cref="AttributeUsageAttribute.Inherited"/>, so annotating a shared base class is enough to make every
    /// concrete subclass discoverable. A job exposing more than one differently-shaped execution method (for
    /// example, both a parameterless and an options-based method) is skipped and reported as ambiguous; annotate it
    /// with <c>[HangfireJob(typeof(TOptions))]</c> or configure a <see cref="HangfireJobRegistrationOptions.MethodSelector"/>
    /// to disambiguate.
    /// </summary>
    public static OperationCatalogBuilder RegisterAttributeJobs(
        this OperationCatalogBuilder builder,
        IBackgroundJobClient backgroundJobClient,
        IEnumerable<Assembly> assemblies,
        Action<HangfireJobRegistrationOptions>? configure = null)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        if (backgroundJobClient is null)
        {
            throw new ArgumentNullException(nameof(backgroundJobClient));
        }

        if (assemblies is null)
        {
            throw new ArgumentNullException(nameof(assemblies));
        }

        var options = new HangfireJobRegistrationOptions();
        configure?.Invoke(options);

        var assemblyList = assemblies.ToArray();
        if (assemblyList.Any(static assembly => assembly is null))
        {
            throw new ArgumentException("Assemblies must not contain null values.", nameof(assemblies));
        }

        var candidates = new List<(Type Type, MethodInfo Method, Type? OptionsType)>();
        foreach (var jobType in GetLoadableTypes(assemblyList, options).Where(IsConcreteClosedClass).Distinct())
        {
            var attribute = HangfireAttributeJobDiscovery.GetAttribute(jobType);
            if (attribute is null)
            {
                continue;
            }

            // Check Exclude predicate first, before selecting a method, so an excluded type is skipped
            // silently and never triggers an ambiguity report.
            if (options.Exclude?.Invoke(jobType) == true)
            {
                Report(options, jobType, "The job type was excluded by the configured predicate.", HangfireJobDiscoveryDisposition.Skipped);
                continue;
            }

            var selection = HangfireAttributeJobDiscovery.SelectExecutionMethod(jobType, attribute.OptionsType, options.MethodSelector);
            if (selection.Method is null)
            {
                Report(options, jobType, selection.Reason!, HangfireJobDiscoveryDisposition.Skipped, failInStrictMode: true);
                continue;
            }

            if (selection.MultipleCandidates)
            {
                Report(options, jobType, selection.Reason!, HangfireJobDiscoveryDisposition.Warning, failInStrictMode: true);
            }

            candidates.Add((jobType, selection.Method, selection.OptionsType));
        }

        foreach (var (jobType, method, optionsType) in candidates
            .OrderBy(candidate => NormalizeName(options.NameFactory?.Invoke(candidate.Type) ?? ToKebabCase(candidate.Type.Name), options.Category), StringComparer.Ordinal)
            .ThenBy(candidate => candidate.Type.FullName, StringComparer.Ordinal))
        {
            var name = options.NameFactory?.Invoke(jobType) ?? ToKebabCase(jobType.Name);
            var description = $"Enqueues a single execution of {jobType.FullName ?? jobType.Name}.";
            var metadata = new HangfireJobRegistrationMetadata(name, description, options.Category, options.SafetyLevel);
            options.Enrich?.Invoke(jobType, metadata);
            if (string.IsNullOrWhiteSpace(metadata.Name))
            {
                throw new InvalidOperationException($"Metadata enrichment produced an empty operation name for '{jobType.FullName}'.");
            }

            if (options.SafetyLevel == AgentSafetyLevel.Dangerous && metadata.SafetyLevel != AgentSafetyLevel.Dangerous)
            {
                metadata.SafetyLevel = AgentSafetyLevel.Dangerous;
            }

            var implementation = optionsType is null
                ? (Delegate)CreateParameterlessEnqueueDelegate(backgroundJobClient, jobType, method)
                : (Delegate)CreateEnqueueDelegateMethod.MakeGenericMethod(optionsType).Invoke(null, new object[] { backgroundJobClient, jobType, method })!;

            AddJobOperation(builder, metadata, method, implementation, operation =>
            {
                operation.Category = metadata.Category;
                operation.SafetyLevel = metadata.SafetyLevel;
                operation.Aliases.AddRange(metadata.Aliases);
                operation.Examples.AddRange(metadata.Examples);
            });

            Report(options, jobType, "The job type was registered.", HangfireJobDiscoveryDisposition.Registered, method.Name, metadata.Name);
        }

        return builder;
    }

    private static Func<CancellationToken, string> CreateParameterlessEnqueueDelegate(IBackgroundJobClient client, Type jobType, MethodInfo method)
    {
        string Enqueue(CancellationToken cancellationToken)
        {
            return client.Create(new Job(jobType, method, new object?[] { CancellationToken.None }), new EnqueuedState());
        }

        return Enqueue;
    }

    private static readonly MethodInfo CreateEnqueueDelegateMethod =
        typeof(HangfireJobRegistrationCatalogBuilderExtensions).GetMethod(nameof(CreateEnqueueDelegate), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// Builds the enqueue delegate for <see cref="RegisterAllOptionsJobs"/>, where <typeparamref name="TOptions"/>
    /// is only known at runtime (via <see cref="MethodInfo.MakeGenericMethod"/>) rather than as a compile-time
    /// generic argument, unlike <see cref="RegisterJobs{TJobBase, TOptions}"/>'s statically-typed delegate.
    /// </summary>
    private static Func<TOptions, CancellationToken, string> CreateEnqueueDelegate<TOptions>(
        IBackgroundJobClient client, Type jobType, MethodInfo method)
    {
        string Enqueue(TOptions options, CancellationToken cancellationToken)
        {
            return client.Create(new Job(jobType, method, HangfireAttributeJobDiscovery.BuildArguments(method, options, CancellationToken.None)), new EnqueuedState());
        }

        return Enqueue;
    }

    private static OperationCatalogBuilder Register(
        OperationCatalogBuilder builder,
        IBackgroundJobClient backgroundJobClient,
        IEnumerable<Assembly> assemblies,
        Action<HangfireJobRegistrationOptions>? configure,
        Type jobBaseType,
        Func<IBackgroundJobClient, Type, MethodInfo, Delegate> implementationFactory)
    {
        if (builder is null)
        {
            throw new ArgumentNullException(nameof(builder));
        }

        if (backgroundJobClient is null)
        {
            throw new ArgumentNullException(nameof(backgroundJobClient));
        }

        if (assemblies is null)
        {
            throw new ArgumentNullException(nameof(assemblies));
        }

        if (jobBaseType is null)
        {
            throw new ArgumentNullException(nameof(jobBaseType));
        }

        if (implementationFactory is null)
        {
            throw new ArgumentNullException(nameof(implementationFactory));
        }

        var options = new HangfireJobRegistrationOptions();
        configure?.Invoke(options);

        var assemblyList = assemblies.ToArray();
        if (assemblyList.Any(static assembly => assembly is null))
        {
            throw new ArgumentException("Assemblies must not contain null values.", nameof(assemblies));
        }

        var jobTypes = GetLoadableTypes(assemblyList, options)
            .Where(type => IsConcreteClosedClass(type) && jobBaseType.IsAssignableFrom(type))
            .Distinct()
            .OrderBy(type => NormalizeName(options.NameFactory?.Invoke(type) ?? ToKebabCase(type.Name), options.Category), StringComparer.Ordinal)
            .ThenBy(type => type.FullName, StringComparer.Ordinal)
            .ToArray();

        foreach (var jobType in jobTypes)
        {
            if (options.Exclude?.Invoke(jobType) == true)
            {
                Report(options, jobType, "The job type was excluded by the configured predicate.", HangfireJobDiscoveryDisposition.Skipped);
                continue;
            }

            var method = SelectMethod(jobType, jobBaseType, options);
            if (method is null)
            {
                continue;
            }

            var name = options.NameFactory?.Invoke(jobType) ?? ToKebabCase(jobType.Name);
            var description = $"Enqueues a single execution of {jobType.FullName ?? jobType.Name}.";
            var metadata = new HangfireJobRegistrationMetadata(name, description, options.Category, options.SafetyLevel);
            options.Enrich?.Invoke(jobType, metadata);
            if (string.IsNullOrWhiteSpace(metadata.Name))
            {
                throw new InvalidOperationException($"Metadata enrichment produced an empty operation name for '{jobType.FullName}'.");
            }

            if (options.SafetyLevel == AgentSafetyLevel.Dangerous && metadata.SafetyLevel != AgentSafetyLevel.Dangerous)
            {
                metadata.SafetyLevel = AgentSafetyLevel.Dangerous;
            }

            AddJobOperation(builder, metadata, method, implementationFactory(backgroundJobClient, jobType, method), operation =>
            {
                operation.Category = metadata.Category;
                operation.SafetyLevel = metadata.SafetyLevel;
                operation.Aliases.AddRange(metadata.Aliases);
                operation.Examples.AddRange(metadata.Examples);
            });

            Report(options, jobType, "The job type was registered.", HangfireJobDiscoveryDisposition.Registered, method.Name, metadata.Name);
        }

        return builder;
    }

    private static void AddJobOperation(
        OperationCatalogBuilder builder,
        HangfireJobRegistrationMetadata metadata,
        MethodInfo jobMethod,
        Delegate implementation,
        Action<OperationRegistrationOptions> configure)
    {
        if (metadata.HasExplicitDescription)
        {
            builder.Add(metadata.Name, metadata.Description, implementation, configure);
            return;
        }

        builder.Add(metadata.Name, implementation, operation =>
        {
            configure(operation);
            operation.DocumentationMethod = jobMethod;
            operation.FallbackDescription = metadata.Description;
        });
    }

    private static MethodInfo? SelectMethod(Type jobType, Type jobBaseType, HangfireJobRegistrationOptions options)
    {
        var selected = options.MethodSelector?.Invoke(jobType);
        if (selected is not null)
        {
            if (IsValidExecutionMethod(selected, jobType, jobBaseType))
            {
                return selected;
            }

            Report(options, jobType, "The selected execution method must be a public instance method whose parameters are a CancellationToken and the options, in either order.", HangfireJobDiscoveryDisposition.Skipped, failInStrictMode: true);
            return null;
        }

        var candidates = jobType.GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(method => (method.Name == "Execute" || method.Name == "ExecuteAsync") && IsValidExecutionMethod(method, jobType, jobBaseType))
            .OrderBy(method => method.Name == "ExecuteAsync" ? 0 : 1)
            .ThenBy(method => method.MetadataToken)
            .ToArray();

        if (candidates.Length == 0)
        {
            Report(options, jobType, "No valid public Execute or ExecuteAsync method was found.", HangfireJobDiscoveryDisposition.Skipped, failInStrictMode: true);
            return null;
        }

        if (candidates.Length > 1)
        {
            Report(options, jobType, "Multiple valid Execute or ExecuteAsync methods were found; the deterministic conventional method was selected.", HangfireJobDiscoveryDisposition.Warning, failInStrictMode: true);
        }

        return candidates[0];
    }

    private static bool IsValidExecutionMethod(MethodInfo method, Type jobType, Type jobBaseType)
    {
        if (!method.IsPublic || method.IsStatic || method.ContainsGenericParameters || !method.DeclaringType!.IsAssignableFrom(jobType))
        {
            return false;
        }

        var parameters = method.GetParameters();
        var optionsBase = FindOptionsBase(jobBaseType);
        if (optionsBase is not null)
        {
            var optionType = optionsBase.GetGenericArguments()[0];
            return parameters.Length == 2
                && ((parameters[0].ParameterType == optionType && parameters[1].ParameterType == typeof(CancellationToken))
                    || (parameters[0].ParameterType == typeof(CancellationToken) && parameters[1].ParameterType == optionType));
        }

        return parameters.Length == 1 && parameters[0].ParameterType == typeof(CancellationToken);
    }

    private static IEnumerable<Type> GetLoadableTypes(IEnumerable<Assembly> assemblies, HangfireJobRegistrationOptions options)
    {
        var types = new List<Type>();
        foreach (var assembly in assemblies.Distinct())
        {
            try
            {
                types.AddRange(assembly.GetTypes());
            }
            catch (ReflectionTypeLoadException exception)
            {
                Report(
                    options,
                    null,
                    $"Could not load all types from assembly '{assembly.FullName}': {exception.Message}",
                    HangfireJobDiscoveryDisposition.Warning,
                    failInStrictMode: true);
                types.AddRange(exception.Types.Where(static type => type is not null).Cast<Type>());
            }
        }

        return types;
    }

    private static Type? FindOptionsBase(Type jobBaseType)
    {
        if (jobBaseType.IsGenericType && jobBaseType.GetGenericTypeDefinition() == typeof(IHangfireJob<>))
        {
            return jobBaseType;
        }

        for (var current = jobBaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(HangfireJobWithOptions<>))
            {
                return current;
            }
        }

        var optionsInterface = jobBaseType.GetInterfaces()
            .FirstOrDefault(static candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IHangfireJob<>));
        return optionsInterface;
    }

    private static bool IsConcreteClosedClass(Type type) => type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters;

    private static void Report(
        HangfireJobRegistrationOptions options,
        Type? jobType,
        string message,
        HangfireJobDiscoveryDisposition disposition = HangfireJobDiscoveryDisposition.Warning,
        string? method = null,
        string? operationName = null,
        bool failInStrictMode = false)
    {
        var effectiveDisposition = options.StrictValidation && failInStrictMode
            ? HangfireJobDiscoveryDisposition.Failed
            : disposition;

        options.DiscoveryReports.Add(new HangfireJobDiscoveryReport(
            jobType?.Assembly,
            jobType,
            message,
            method,
            operationName,
            effectiveDisposition,
            options.StrictValidation));

        if (disposition is not HangfireJobDiscoveryDisposition.Registered)
        {
            options.Diagnostics.Add(new HangfireJobRegistrationDiagnostic(jobType, message));
        }

        if (options.StrictValidation && failInStrictMode)
        {
            throw new OperationCatalogException($"Hangfire job discovery failed for '{jobType?.FullName ?? "assembly"}': {message}");
        }
    }

    private static string NormalizeName(string name, string? category) => string.Concat(category ?? string.Empty, "/", name).ToLowerInvariant();

    private static string ToKebabCase(string value)
    {
        var result = new System.Text.StringBuilder(value.Length + 8);
        for (var index = 0; index < value.Length; index++)
        {
            var current = value[index];
            if (index > 0 && char.IsUpper(current) && (char.IsLower(value[index - 1]) || char.IsDigit(value[index - 1]) || (index + 1 < value.Length && char.IsLower(value[index + 1]))))
            {
                result.Append('-');
            }

            result.Append(char.ToLowerInvariant(current));
        }

        return result.ToString();
    }
}
