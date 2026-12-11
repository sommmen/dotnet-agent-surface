using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using DotNetAgentSurface.Core;
using Hangfire;
using Hangfire.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotNetAgentSurface.Hangfire;

/// <summary>
/// Adds operations that execute Hangfire jobs in-process and capture their logs for workflow testing.
/// </summary>
public static class HangfireWorkflowTestCatalogBuilderExtensions
{
    /// <summary>
    /// Discovers concrete implementations of <typeparamref name="TJobBase"/> and registers a direct workflow-test operation for each one.
    /// </summary>
    public static OperationCatalogBuilder RegisterWorkflowTests<TJobBase>(
        this OperationCatalogBuilder builder,
        IServiceProvider services,
        IEnumerable<Assembly> assemblies,
        Action<HangfireWorkflowTestRegistrationOptions>? configure = null)
        where TJobBase : IHangfireJob
    {
        ThrowIfNull(builder);
        ThrowIfNull(services);
        ThrowIfNull(assemblies);

        var options = new HangfireWorkflowTestRegistrationOptions();
        configure?.Invoke(options);
        Validate(options);

        var jobBaseType = typeof(TJobBase);
        foreach (var jobType in GetLoadableTypes(assemblies)
                     .Where(type => IsConcreteClosedClass(type) && jobBaseType.IsAssignableFrom(type))
                     .Where(type => options.Exclude?.Invoke(type) != true)
                     .OrderBy(type => NormalizeName(options.NameFactory?.Invoke(type) ?? ToKebabCase(type.Name), options.Category), StringComparer.Ordinal))
        {
            var method = SelectMethod(jobType, jobBaseType, options);
            var name = options.NameFactory?.Invoke(jobType) ?? ToKebabCase(jobType.Name);
            var runner = new WorkflowTestRunner(services, jobType, method, options);
            builder.Add(name, Describe(jobType, options, jobType.Name), (Func<CancellationToken, Task<HangfireWorkflowTestResult>>)runner.RunAsync, registration => ConfigureRegistration(registration, options, optionsType: null));

        }

        return builder;
    }

    /// <summary>
    /// Discovers concrete implementations of <typeparamref name="TJobBase"/> that accept <typeparamref name="TOptions"/> and registers a direct workflow-test operation for each one.
    /// </summary>
    public static OperationCatalogBuilder RegisterWorkflowTests<TJobBase, TOptions>(
        this OperationCatalogBuilder builder,
        IServiceProvider services,
        IEnumerable<Assembly> assemblies,
        Action<HangfireWorkflowTestRegistrationOptions>? configure = null)
        where TJobBase : IHangfireJob<TOptions>
    {
        ThrowIfNull(builder);
        ThrowIfNull(services);
        ThrowIfNull(assemblies);

        var options = new HangfireWorkflowTestRegistrationOptions();
        configure?.Invoke(options);
        Validate(options);

        var jobBaseType = typeof(TJobBase);
        foreach (var jobType in GetLoadableTypes(assemblies)
                     .Where(type => IsConcreteClosedClass(type) && jobBaseType.IsAssignableFrom(type))
                     .Where(type => options.Exclude?.Invoke(type) != true)
                     .OrderBy(type => NormalizeName(options.NameFactory?.Invoke(type) ?? ToKebabCase(type.Name), options.Category), StringComparer.Ordinal))
        {
            var method = SelectMethod(jobType, jobBaseType, options);
            var name = options.NameFactory?.Invoke(jobType) ?? ToKebabCase(jobType.Name);
            var runner = new WorkflowTestRunner(services, jobType, method, options);
            builder.Add(name, Describe(jobType, options, jobType.Name), (Func<TOptions, CancellationToken, Task<HangfireWorkflowTestResult>>)runner.RunAsync, registration => ConfigureRegistration(registration, options, typeof(TOptions)));

        }

        return builder;
    }

    /// <summary>
    /// Discovers every concrete job that implements exactly one closed <see cref="IHangfireJob{TOptions}"/> interface and
    /// registers a direct workflow-test operation for each job. The operations execute in-process and capture their
    /// <see cref="ILogger"/> transcript; they do not enqueue a Hangfire job.
    /// </summary>
    /// <remarks>
    /// This overload is intended for a CLI integration-test surface that should automatically include every
    /// options-based job in the supplied assemblies. A job that implements more than one closed
    /// <see cref="IHangfireJob{TOptions}"/> interface is skipped because one operation cannot infer which options
    /// type to expose. Use <see cref="RegisterWorkflowTests{TJobBase, TOptions}"/> for such a job.
    /// </remarks>
    public static OperationCatalogBuilder RegisterAllOptionsJobs(
        this OperationCatalogBuilder builder,
        IServiceProvider services,
        IEnumerable<Assembly> assemblies,
        Action<HangfireWorkflowTestRegistrationOptions>? configure = null)
    {
        ThrowIfNull(builder);
        ThrowIfNull(services);
        ThrowIfNull(assemblies);

        var options = new HangfireWorkflowTestRegistrationOptions();
        configure?.Invoke(options);
        Validate(options);

        var assemblyList = assemblies.ToArray();
        if (assemblyList.Any(static assembly => assembly is null))
        {
            throw new ArgumentException("Assemblies must not contain null values.", nameof(assemblies));
        }

        var candidates = new List<(Type JobType, Type OptionsInterface)>();
        foreach (var jobType in GetLoadableTypes(assemblyList, options).Where(IsConcreteClosedClass).Distinct())
        {
            // Check Exclude predicate first, before inspecting interfaces, so an excluded type
            // is skipped silently and never triggers an ambiguity report.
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
                Report(options, jobType, "Multiple closed IHangfireJob<TOptions> interfaces were found; use RegisterWorkflowTests<TJobBase, TOptions> to register this job explicitly.", HangfireJobDiscoveryDisposition.Skipped, failInStrictMode: true);
                continue;
            }

            if (optionsInterfaces.Length == 1)
            {
                candidates.Add((jobType, optionsInterfaces[0]));
            }
        }

        foreach (var (jobType, optionsInterface) in candidates
                     .OrderBy(pair => NormalizeName(options.NameFactory?.Invoke(pair.JobType) ?? ToKebabCase(pair.JobType.Name), options.Category), StringComparer.Ordinal)
                     .ThenBy(pair => pair.JobType.FullName, StringComparer.Ordinal))
        {
            var method = SelectMethodOrReport(jobType, optionsInterface, options);
            if (method is null)
            {
                continue;
            }

            var name = options.NameFactory?.Invoke(jobType) ?? ToKebabCase(jobType.Name);
            var runner = new WorkflowTestRunner(services, jobType, method, options);
            var implementation = (Delegate)CreateWorkflowTestDelegateMethod
                .MakeGenericMethod(optionsInterface.GetGenericArguments()[0])
                .Invoke(null, [runner])!;

            builder.Add(name, Describe(jobType, options), implementation, registration => ConfigureRegistration(registration, options, optionsInterface.GetGenericArguments()[0]));


            Report(options, jobType, "The job type was registered.", HangfireJobDiscoveryDisposition.Registered, method.Name, name);
        }

        return builder;
    }

    /// <summary>
    /// Discovers every concrete class across <paramref name="assemblies"/> marked with <see cref="HangfireJobAttribute"/>
    /// and registers a direct workflow-test operation for each one whose public <c>Execute</c>/<c>ExecuteAsync</c>
    /// method matches the structurally-typed parameterless or <c>(TOptions, CancellationToken)</c> shape — without
    /// requiring the type to implement <see cref="IHangfireJob"/> or <see cref="IHangfireJob{TOptions}"/> at all.
    /// This is the attribute-based, duck-typed counterpart to
    /// <see cref="RegisterWorkflowTests{TJobBase}"/>/<see cref="RegisterWorkflowTests{TJobBase, TOptions}"/>/
    /// <see cref="RegisterAllOptionsJobs(OperationCatalogBuilder, IServiceProvider, IEnumerable{Assembly}, Action{HangfireWorkflowTestRegistrationOptions}?)"/>:
    /// it lets a pre-existing job base class that already implements its own, unrelated marker interface adopt
    /// discovery by adding <c>[HangfireJob]</c> instead of changing its interface list. <see cref="HangfireJobAttribute"/>
    /// is <see cref="AttributeUsageAttribute.Inherited"/>, so annotating a shared base class is enough to make every
    /// concrete subclass discoverable. A job exposing more than one differently-shaped execution method (for
    /// example, both a parameterless and an options-based method) is skipped and reported as ambiguous; annotate it
    /// with <c>[HangfireJob(typeof(TOptions))]</c> or configure a <see cref="HangfireWorkflowTestRegistrationOptions.MethodSelector"/>
    /// to disambiguate.
    /// </summary>
    public static OperationCatalogBuilder RegisterAttributeWorkflowTests(
        this OperationCatalogBuilder builder,
        IServiceProvider services,
        IEnumerable<Assembly> assemblies,
        Action<HangfireWorkflowTestRegistrationOptions>? configure = null)
    {
        ThrowIfNull(builder);
        ThrowIfNull(services);
        ThrowIfNull(assemblies);

        var options = new HangfireWorkflowTestRegistrationOptions();
        configure?.Invoke(options);
        Validate(options);

        var assemblyList = assemblies.ToArray();
        if (assemblyList.Any(static assembly => assembly is null))
        {
            throw new ArgumentException("Assemblies must not contain null values.", nameof(assemblies));
        }

        var candidates = new List<(Type JobType, MethodInfo Method, Type? OptionsType)>();
        foreach (var jobType in GetLoadableTypes(assemblyList, options).Where(IsConcreteClosedClass).Distinct())
        {
            var attribute = HangfireAttributeJobDiscovery.GetAttribute(jobType);
            if (attribute is null)
            {
                continue;
            }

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
                     .OrderBy(candidate => NormalizeName(options.NameFactory?.Invoke(candidate.JobType) ?? ToKebabCase(candidate.JobType.Name), options.Category), StringComparer.Ordinal)
                     .ThenBy(candidate => candidate.JobType.FullName, StringComparer.Ordinal))
        {
            var name = options.NameFactory?.Invoke(jobType) ?? ToKebabCase(jobType.Name);
            var runner = new WorkflowTestRunner(services, jobType, method, options);
            var description = Describe(jobType, options);

            Delegate implementation = optionsType is null
                ? (Func<CancellationToken, Task<HangfireWorkflowTestResult>>)runner.RunAsync
                : (Delegate)CreateWorkflowTestDelegateMethod.MakeGenericMethod(optionsType).Invoke(null, [runner])!;

            builder.Add(name, description, implementation, registration => ConfigureRegistration(registration, options, optionsType));


            Report(options, jobType, "The job type was registered.", HangfireJobDiscoveryDisposition.Registered, method.Name, name);
        }

        return builder;
    }

    /// <summary>
    /// Registers a direct workflow-test operation for every concrete, closed class in <paramref name="assemblies"/> that
    /// derives from or implements one of <paramref name="baseTypes"/>, without requiring a marker attribute or interface on
    /// the job types. A base type may be an open generic definition such as <c>typeof(JobBase&lt;&gt;)</c>, a closed class
    /// or an interface.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The execution method is the single public <c>Execute</c>/<c>ExecuteAsync</c> method shaped
    /// <c>(CancellationToken)</c> or <c>(TOptions, CancellationToken)</c>; non-public overloads such as a protected abstract
    /// <c>ExecuteAsync(JobContext, CancellationToken)</c> are ignored. Operation names are the kebab-cased type names.
    /// </para>
    /// <para>
    /// <paramref name="services"/> is invoked at most once, on the first run, so help and skill generation never build the
    /// service graph. Every run resolves the job from its own <see cref="AsyncServiceScope"/>, and also substitutes
    /// <see cref="global::Hangfire.Server.PerformContext"/>, <see cref="IJobCancellationToken"/>, <see cref="ILogger{TCategoryName}"/>
    /// and <see cref="ILoggerFactory"/>, whose output becomes the transcript.
    /// </para>
    /// <para>
    /// Unlike the other registration methods, this one defaults <see cref="HangfireWorkflowTestRegistrationOptions.ExpandOptions"/>
    /// and <see cref="HangfireWorkflowTestRegistrationOptions.FailOnUnsuccessful"/> to <see langword="true"/>, so options
    /// members become individual inputs and an unsuccessful run fails the operation.
    /// </para>
    /// </remarks>
    public static OperationCatalogBuilder RegisterDerivedWorkflowTests(
        this OperationCatalogBuilder builder,
        Func<IServiceProvider> services,
        IEnumerable<Assembly> assemblies,
        IEnumerable<Type> baseTypes,
        Action<HangfireWorkflowTestRegistrationOptions>? configure = null)
    {
        ThrowIfNull(builder);
        ThrowIfNull(services);
        ThrowIfNull(assemblies);
        ThrowIfNull(baseTypes);

        var bases = baseTypes.ToArray();
        if (bases.Length == 0 || bases.Any(static type => type is null))
        {
            throw new ArgumentException("At least one base type is required, and base types must not be null.", nameof(baseTypes));
        }

        var assemblyList = assemblies.ToArray();
        if (assemblyList.Any(static assembly => assembly is null))
        {
            throw new ArgumentException("Assemblies must not contain null values.", nameof(assemblies));
        }

        var options = new HangfireWorkflowTestRegistrationOptions { ExpandOptions = true, FailOnUnsuccessful = true };
        configure?.Invoke(options);
        Validate(options);

        var provider = new Lazy<IServiceProvider>(() => services() ?? throw new InvalidOperationException("The service provider factory returned null."));
        var candidates = new List<(Type JobType, MethodInfo Method, Type? OptionsType)>();
        foreach (var jobType in GetLoadableTypes(assemblyList, options).Where(IsConcreteClosedClass).Distinct())
        {
            if (!bases.Any(baseType => DerivesFrom(jobType, baseType)))
            {
                continue;
            }

            if (options.Exclude?.Invoke(jobType) == true)
            {
                Report(options, jobType, "The job type was excluded by the configured predicate.", HangfireJobDiscoveryDisposition.Skipped);
                continue;
            }

            var selection = HangfireAttributeJobDiscovery.SelectExecutionMethod(jobType, null, options.MethodSelector);
            if (selection.Method is null)
            {
                Report(options, jobType, selection.Reason!, HangfireJobDiscoveryDisposition.Skipped, failInStrictMode: true);
                continue;
            }

            if (selection.MultipleCandidates)
            {
                Report(options, jobType, selection.Reason!, failInStrictMode: true);
            }

            candidates.Add((jobType, selection.Method, selection.OptionsType));
        }

        foreach (var (jobType, method, optionsType) in candidates
                     .OrderBy(candidate => NormalizeName(options.NameFactory?.Invoke(candidate.JobType) ?? ToKebabCase(candidate.JobType.Name), options.Category), StringComparer.Ordinal)
                     .ThenBy(candidate => candidate.JobType.FullName, StringComparer.Ordinal))
        {
            var name = options.NameFactory?.Invoke(jobType) ?? ToKebabCase(jobType.Name);
            var runner = new WorkflowTestRunner(provider, jobType, method, options);
            Delegate implementation = optionsType is null
                ? (Func<CancellationToken, Task<HangfireWorkflowTestResult>>)runner.RunAsync
                : (Delegate)CreateWorkflowTestDelegateMethod.MakeGenericMethod(optionsType).Invoke(null, [runner])!;

            builder.Add(name, Describe(jobType, options), implementation, registration => ConfigureRegistration(registration, options, optionsType));


            Report(options, jobType, "The job type was registered.", HangfireJobDiscoveryDisposition.Registered, method.Name, name);
        }

        return builder;
    }

    /// <summary>
    /// Registers a direct workflow-test operation for every recurring job that <paramref name="registerRecurringJobs"/> adds,
    /// which runs the job in-process with the arguments the registration supplied, the way the recurring trigger would. Pass the
    /// host's own registration code, for example <c>manager =&gt; RecurringJobs.Register(manager)</c>: it runs against a recording
    /// <see cref="IRecurringJobManager"/>, so nothing is written to Hangfire storage. Registrations made through the static
    /// <see cref="RecurringJob"/> class are not seen.
    /// </summary>
    /// <remarks>
    /// Operation names are the kebab-cased recurring job ids and the operations take no inputs. A <see cref="PerformContext"/>,
    /// <see cref="IJobCancellationToken"/> or <see cref="CancellationToken"/> argument is substituted at run time, as Hangfire does.
    /// Service resolution, the transcript, progress capture and the defaults of <see cref="HangfireWorkflowTestRegistrationOptions.FailOnUnsuccessful"/>
    /// (<see langword="true"/>) and <see cref="HangfireWorkflowTestRegistrationOptions.Category"/> (<c>Hangfire recurring jobs</c>) follow
    /// <see cref="RegisterDerivedWorkflowTests"/>; <see cref="HangfireWorkflowTestRegistrationOptions.Exclude"/> and
    /// <see cref="HangfireWorkflowTestRegistrationOptions.NameFactory"/> receive the job's type.
    /// </remarks>
    public static OperationCatalogBuilder RegisterRecurringJobRuns(
        this OperationCatalogBuilder builder,
        Func<IServiceProvider> services,
        Action<IRecurringJobManager> registerRecurringJobs,
        Action<HangfireWorkflowTestRegistrationOptions>? configure = null)
    {
        ThrowIfNull(builder);
        ThrowIfNull(services);
        ThrowIfNull(registerRecurringJobs);

        var options = new HangfireWorkflowTestRegistrationOptions { Category = "Hangfire recurring jobs", FailOnUnsuccessful = true };
        configure?.Invoke(options);
        Validate(options);

        var recorder = new RecordingRecurringJobManager();
        registerRecurringJobs(recorder);

        var provider = new Lazy<IServiceProvider>(() => services() ?? throw new InvalidOperationException("The service provider factory returned null."));
        foreach (var entry in recorder.Jobs.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            var id = entry.Key;
            var job = entry.Value;
            if (options.Exclude?.Invoke(job.Type) == true)
            {
                continue;
            }

            var name = options.NameFactory?.Invoke(job.Type) ?? ToOperationName(id);
            var snapshot = global::Hangfire.Storage.InvocationData.SerializeJob(job);
            var runner = new WorkflowTestRunner(provider, job.Type, job.Method, options, (context, token) => SubstituteArguments(job.Method, snapshot.DeserializeJob().Args.ToArray(), context, token));
            var description = options.DescriptionFactory?.Invoke(job.Type) is { } custom && !string.IsNullOrWhiteSpace(custom)
                ? custom
                : $"Runs recurring job '{id}' ({job.Type.Name}.{job.Method.Name}) directly with its registered arguments and captures its log transcript.";
            builder.Add(name, description, (Func<CancellationToken, Task<HangfireWorkflowTestResult>>)runner.RunAsync, registration => ConfigureRegistration(registration, options, optionsType: null));
        }

        return builder;
    }

    private static object?[] SubstituteArguments(MethodInfo method, object?[] arguments, SyntheticPerformContext context, CancellationToken cancellationToken)
    {
        var parameters = method.GetParameters();
        var result = new object?[parameters.Length];
        for (var index = 0; index < parameters.Length; index++)
        {
            var type = parameters[index].ParameterType;
            result[index] = type == typeof(PerformContext) ? context.Context
                : type == typeof(IJobCancellationToken) ? context.JobCancellationToken
                : type == typeof(CancellationToken) ? cancellationToken
                : index < arguments.Length ? arguments[index] : null;
        }

        return result;
    }

    private static string ToOperationName(string recurringJobId)
    {
        var kebab = ToKebabCase(recurringJobId);
        var sanitized = new StringBuilder(kebab.Length);
        foreach (var character in kebab)
        {
            sanitized.Append(char.IsLetterOrDigit(character) ? character : '-');
        }

        var name = System.Text.RegularExpressions.Regex.Replace(sanitized.ToString(), "-{2,}", "-").Trim('-');
        return name.Length == 0 ? "recurring-job" : name;
    }

    private sealed class RecordingRecurringJobManager : IRecurringJobManager
    {
        public Dictionary<string, global::Hangfire.Common.Job> Jobs { get; } = new(StringComparer.Ordinal);

        public void AddOrUpdate(string recurringJobId, global::Hangfire.Common.Job job, string cronExpression, RecurringJobOptions options) =>
            Jobs[recurringJobId] = job;

        public void Trigger(string recurringJobId)
        {
        }

        public void RemoveIfExists(string recurringJobId) => Jobs.Remove(recurringJobId);
    }

    private static void ConfigureRegistration(OperationRegistrationOptions registration, HangfireWorkflowTestRegistrationOptions options, Type? optionsType)
    {
        registration.Category = options.Category;
        registration.SafetyLevel = options.SafetyLevel;
        if (optionsType is not null && options.ExpandOptions && OperationRegistrationOptions.CanExpand(optionsType))
        {
            registration.ExpandedParameters.Add(WorkflowOptionsParameterName);
        }
    }

    private const string WorkflowOptionsParameterName = "workflowOptions";

    private static string Describe(Type jobType, HangfireWorkflowTestRegistrationOptions options, string? displayName = null)
    {
        var description = options.DescriptionFactory?.Invoke(jobType);
        return string.IsNullOrWhiteSpace(description)
            ? $"Runs {displayName ?? jobType.FullName ?? jobType.Name} directly and captures its log transcript."
            : description!;
    }

    private static bool DerivesFrom(Type type, Type baseType)
    {
        if (!baseType.IsGenericTypeDefinition)
        {
            return baseType.IsAssignableFrom(type);
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == baseType)
            {
                return true;
            }
        }

        return baseType.IsInterface
            && type.GetInterfaces().Any(candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == baseType);
    }

    private static readonly MethodInfo CreateWorkflowTestDelegateMethod =
        typeof(HangfireWorkflowTestCatalogBuilderExtensions).GetMethod(nameof(CreateWorkflowTestDelegate), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static Func<TOptions, CancellationToken, Task<HangfireWorkflowTestResult>> CreateWorkflowTestDelegate<TOptions>(WorkflowTestRunner runner)
        => runner.RunAsync<TOptions>;

    private static void Report(
        HangfireWorkflowTestRegistrationOptions options,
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
            throw new OperationCatalogException($"Hangfire workflow test discovery failed for '{jobType?.FullName ?? "assembly"}': {message}");
        }
    }

    private static void Validate(HangfireWorkflowTestRegistrationOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Category))
        {
            throw new ArgumentException("The workflow test category cannot be empty.", nameof(options.Category));
        }
        if (options.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.Timeout), "The workflow test timeout must be positive.");
        }
    }

    private static MethodInfo SelectMethod(Type jobType, Type jobBaseType, HangfireWorkflowTestRegistrationOptions options)
    {
        var method = options.MethodSelector?.Invoke(jobType)
            ?? jobType.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .Where(method => method.Name is "ExecuteAsync" or "Execute")
                .Where(method => IsValidExecutionMethod(method, jobType, jobBaseType))
                .OrderByDescending(method => method.Name == "ExecuteAsync")
                .ThenBy(method => method.MetadataToken)
                .FirstOrDefault();

        return method is not null && IsValidExecutionMethod(method, jobType, jobBaseType)
            ? method
            : throw new InvalidOperationException($"No supported public ExecuteAsync or Execute method was found on Hangfire job '{jobType.FullName}'.");
    }

    /// <summary>
    /// Selects the execution method for <paramref name="jobType"/> the same way <see cref="SelectMethod"/> does, but
    /// reports a diagnosable failure (honoring <see cref="HangfireWorkflowTestRegistrationOptions.StrictValidation"/>)
    /// instead of unconditionally throwing when no valid, unambiguous method is found. Used by
    /// <see cref="RegisterAllOptionsJobs"/>, which discovers many job types in one call and must be able to skip an
    /// individual candidate in permissive mode rather than aborting the whole registration.
    /// </summary>
    private static MethodInfo? SelectMethodOrReport(Type jobType, Type jobBaseType, HangfireWorkflowTestRegistrationOptions options)
    {
        var selected = options.MethodSelector?.Invoke(jobType);
        if (selected is not null)
        {
            if (IsValidExecutionMethod(selected, jobType, jobBaseType))
            {
                return selected;
            }

            Report(options, jobType, "The selected execution method must be a public instance method returning Task or ValueTask whose parameters are a CancellationToken and the options, in either order.", HangfireJobDiscoveryDisposition.Skipped, failInStrictMode: true);
            return null;
        }

        var candidates = jobType.GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(method => (method.Name == "Execute" || method.Name == "ExecuteAsync") && IsValidExecutionMethod(method, jobType, jobBaseType))
            .OrderByDescending(method => method.Name == "ExecuteAsync")
            .ThenBy(method => method.MetadataToken)
            .ToArray();

        if (candidates.Length == 0)
        {
            Report(options, jobType, "No supported public ExecuteAsync or Execute method was found.", HangfireJobDiscoveryDisposition.Skipped, failInStrictMode: true);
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
        if (!method.IsPublic || method.IsStatic || method.ContainsGenericParameters || method.DeclaringType is null ||
            !method.DeclaringType.IsAssignableFrom(jobType) || !jobBaseType.IsAssignableFrom(method.DeclaringType) ||
            (method.ReturnType != typeof(Task) && method.ReturnType != typeof(ValueTask)))
        {
            return false;
        }

        var parameters = method.GetParameters();
        var optionsType = FindOptionsType(jobBaseType);
        return optionsType is null
            ? parameters.Length == 1 && parameters[0].ParameterType == typeof(CancellationToken)
            : parameters.Length == 2
                && ((parameters[0].ParameterType == optionsType && parameters[1].ParameterType == typeof(CancellationToken))
                    || (parameters[0].ParameterType == typeof(CancellationToken) && parameters[1].ParameterType == optionsType));
    }

    private static Type? FindOptionsType(Type jobBaseType)
    {
        var interfaceType = jobBaseType.GetInterfaces().Append(jobBaseType)
            .FirstOrDefault(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IHangfireJob<>));
        return interfaceType?.GetGenericArguments()[0];
    }

    // The closed-generic RegisterWorkflowTests overloads document that they always throw on an invalid method
    // and do not consult StrictValidation/DiscoveryReports, so they use this non-reporting variant and keep
    // their existing behavior of silently continuing with only the loadable types.
    private static IEnumerable<Type> GetLoadableTypes(IEnumerable<Assembly> assemblies)
    {
        foreach (var assembly in assemblies.Distinct())
        {
            if (assembly is null)
            {
                throw new ArgumentException("The supplied assemblies enumerable contains a null entry.", nameof(assemblies));
            }

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                types = exception.Types.Where(static type => type is not null).Cast<Type>().ToArray();
            }

            foreach (var type in types)
            {
                yield return type;
            }
        }
    }

    // RegisterAllOptionsJobs and RegisterAttributeWorkflowTests consult StrictValidation/DiscoveryReports, so
    // this variant mirrors the enqueue-oriented discovery and reports an assembly-load failure (honoring strict
    // mode) instead of silently continuing with only the loadable types.
    private static IEnumerable<Type> GetLoadableTypes(IEnumerable<Assembly> assemblies, HangfireWorkflowTestRegistrationOptions options)
    {
        foreach (var assembly in assemblies.Distinct())
        {
            if (assembly is null)
            {
                throw new ArgumentException("The supplied assemblies enumerable contains a null entry.", nameof(assemblies));
            }

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                Report(
                    options,
                    null,
                    $"Could not load all types from assembly '{assembly.FullName}': {exception.Message}",
                    HangfireJobDiscoveryDisposition.Warning,
                    failInStrictMode: true);
                types = exception.Types.Where(static type => type is not null).Cast<Type>().ToArray();
            }

            foreach (var type in types)
            {
                yield return type;
            }
        }
    }

    private static bool IsConcreteClosedClass(Type type) => type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters;

    private static string NormalizeName(string name, string category) => $"{category}\u001f{name}";

    private static string ToKebabCase(string value)
    {
        var result = new StringBuilder(value.Length + 8);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsUpper(character) && index > 0 && (char.IsLower(value[index - 1]) || (index + 1 < value.Length && char.IsLower(value[index + 1]))))
            {
                result.Append('-');
            }

            result.Append(char.ToLowerInvariant(character));
        }

        return result.ToString();
    }

    private static void ThrowIfNull([NotNull] object? argument, [CallerArgumentExpression(nameof(argument))] string? paramName = null)
    {
        if (argument is null)
        {
            throw new ArgumentNullException(paramName);
        }
    }

    private sealed class WorkflowTestRunner
    {
        private readonly Lazy<IServiceProvider> _services;
        private readonly Type _jobType;
        private readonly MethodInfo _method;
        private readonly HangfireWorkflowTestRegistrationOptions _options;
        private readonly Func<SyntheticPerformContext, CancellationToken, object?[]>? _presetArguments;

        public WorkflowTestRunner(IServiceProvider services, Type jobType, MethodInfo method, HangfireWorkflowTestRegistrationOptions options)
            : this(new Lazy<IServiceProvider>(() => services), jobType, method, options)
        {
        }

        public WorkflowTestRunner(
            Lazy<IServiceProvider> services,
            Type jobType,
            MethodInfo method,
            HangfireWorkflowTestRegistrationOptions options,
            Func<SyntheticPerformContext, CancellationToken, object?[]>? presetArguments = null)
        {
            _services = services;
            _jobType = jobType;
            _method = method;
            _options = options;
            _presetArguments = presetArguments;
        }

        public Task<HangfireWorkflowTestResult> RunAsync(CancellationToken cancellationToken) => RunAsync<object?>(null, cancellationToken);

        public async Task<HangfireWorkflowTestResult> RunAsync<TOptions>(TOptions workflowOptions, CancellationToken cancellationToken)
        {
            var result = await RunCoreAsync(workflowOptions, cancellationToken).ConfigureAwait(false);
            if (!_options.FailOnUnsuccessful || result.Status == HangfireWorkflowTestStatus.Succeeded)
            {
                return result;
            }

            if (result.Status == HangfireWorkflowTestStatus.Cancelled)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            throw new HangfireWorkflowTestFailedException(result);
        }

        private async Task<HangfireWorkflowTestResult> RunCoreAsync<TOptions>(TOptions workflowOptions, CancellationToken cancellationToken)
        {
            var jobType = _jobType;
            var options = _options;
            var transcript = new List<HangfireWorkflowTranscriptEntry>();
            using var loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(new TranscriptLoggerProvider(transcript)));
            using var timeout = new CancellationTokenSource(options.Timeout);
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            using var performContext = SyntheticPerformContextFactory.Create(linkedCancellation.Token, jobType.FullName ?? jobType.Name);
            var stopwatch = Stopwatch.StartNew();
            HangfireWorkflowTestStatus status;
            string? error = null;
            AsyncServiceScope? serviceScope = null;
            var consoleProgress = HangfireConsoleProgress.TryStart(performContext.Context, jobType, options.ConsoleAssemblyName);
            IReadOnlyList<HangfireWorkflowProgressEntry> progress = [];

            try
            {
                var root = _services.Value;
                serviceScope = root.GetService<IServiceScopeFactory>()?.CreateAsyncScope();
                var scope = new WorkflowTestServiceProvider(serviceScope?.ServiceProvider ?? root, loggerFactory, performContext);
                var method = _method;
                var job = method.IsStatic ? null : scope.GetService(jobType) ?? ActivatorUtilities.CreateInstance(scope, jobType);
                var arguments = _presetArguments is { } preset
                    ? preset(performContext, linkedCancellation.Token)
                    : HangfireAttributeJobDiscovery.BuildArguments(method, workflowOptions, linkedCancellation.Token);
                var invocation = method.Invoke(job, arguments);
                if (invocation is Task task)
                {
                    await task.ConfigureAwait(false);
                }
                else if (invocation is ValueTask valueTask)
                {
                    await valueTask.ConfigureAwait(false);
                }

                status = HangfireWorkflowTestStatus.Succeeded;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                status = HangfireWorkflowTestStatus.TimedOut;
                error = $"The workflow test exceeded its {options.Timeout} timeout.";
            }
            catch (OperationCanceledException)
            {
                status = HangfireWorkflowTestStatus.Cancelled;
                error = "The workflow test was cancelled.";
            }
            catch (Exception exception)
            {
                var actual = exception is TargetInvocationException { InnerException: not null } ? exception.InnerException : exception;
                status = HangfireWorkflowTestStatus.Failed;
                error = actual.ToString();
            }
            finally
            {
                if (serviceScope is { } created)
                {
                    await created.DisposeAsync().ConfigureAwait(false);
                }

                progress = consoleProgress?.Read() ?? [];
            }

            stopwatch.Stop();
            HangfireWorkflowTranscriptEntry[] entries;
            lock (transcript)
            {
                entries = transcript.ToArray();
            }

            var result = new HangfireWorkflowTestResult(jobType.FullName ?? jobType.Name, status, stopwatch.Elapsed, null, error, progress, entries);
            return result with { ArtifactPath = WriteArtifact(result.TranscriptText) };
        }

        private string? WriteArtifact(string transcript)
        {
            if (_options.ArtifactDirectory is not { } directory || string.IsNullOrWhiteSpace(directory))
            {
                return null;
            }

            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory,  $"{ToKebabCase(_jobType.Name)}-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.log");
            File.WriteAllText(path, transcript);
            return path;
        }
    }

    // Does not own loggerFactory or performContext; the caller (WorkflowTestRunner.RunAsync) creates and disposes
    // them via its own `using` declarations, so this wrapper does not implement IDisposable.
    private sealed class WorkflowTestServiceProvider(IServiceProvider inner, ILoggerFactory loggerFactory, SyntheticPerformContext performContext) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(ILoggerFactory))
            {
                return loggerFactory;
            }

            if (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>))
            {
                // ActivatorUtilities.CreateInstance/constructor injection require the closed ILogger<T> type
                // itself (not merely something assignable to it), so wrap the factory-created logger in the
                // concrete Logger<T> the framework normally injects instead of returning a plain ILogger.
                return Activator.CreateInstance(typeof(Logger<>).MakeGenericType(serviceType.GetGenericArguments()[0]), loggerFactory);
            }

            // Mirrors the three constructor-parameter types Hangfire's own CoreBackgroundJobPerformer substitutes
            // when constructing a real job instance for background execution, so job base classes written for
            // production Hangfire execution (e.g. ones using PerformContext for Hangfire.Console progress
            // logging) can be constructed here too, without a bespoke IServiceProvider from the caller.
            if (serviceType == typeof(PerformContext))
            {
                return performContext.Context;
            }

            if (serviceType == typeof(IJobCancellationToken))
            {
                return performContext.JobCancellationToken;
            }

            if (serviceType == typeof(CancellationToken))
            {
                return performContext.JobCancellationToken.ShutdownToken;
            }

            // ActivatorUtilities consults IServiceProviderIsService when choosing a constructor; report the substituted
            // types as services so a constructor taking PerformContext is not passed over.
            if (serviceType == typeof(IServiceProviderIsService) && inner.GetService(serviceType) is IServiceProviderIsService isService)
            {
                return new SubstitutedServices(isService);
            }

            return inner.GetService(serviceType);
        }
    }

    private sealed class SubstitutedServices(IServiceProviderIsService inner) : IServiceProviderIsService
    {
        public bool IsService(Type serviceType) =>
            serviceType == typeof(ILoggerFactory)
            || serviceType == typeof(PerformContext)
            || serviceType == typeof(IJobCancellationToken)
            || serviceType == typeof(CancellationToken)
            || (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>))
            || inner.IsService(serviceType);
    }

    private sealed class TranscriptLoggerProvider(List<HangfireWorkflowTranscriptEntry> transcript) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new TranscriptLogger(categoryName, transcript);
        public void Dispose() { }
    }

    private sealed class TranscriptLogger(string categoryName, List<HangfireWorkflowTranscriptEntry> transcript) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            var entry = new HangfireWorkflowTranscriptEntry(
                DateTimeOffset.UtcNow,
                logLevel.ToString(),
                categoryName,
                exception is null ? message : message + Environment.NewLine + exception);
            lock (transcript)
            {
                transcript.Add(entry);
            }
        }
    }
}
