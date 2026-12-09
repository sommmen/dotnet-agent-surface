using System.Text.Json;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Transport;
using Microsoft.Extensions.DependencyInjection;
using Savorboard.CAP.InMemoryMessageQueue;

namespace DotNetAgentSurface.Cap.Tests.Unit;

internal static class CapTestHost
{
    public static ServiceProvider BuildProvider(Action<IServiceCollection>? configure = null, Action<CapOptions>? capOptions = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<RecordingSink>();
        services.AddScoped<ScopeMarker>();
        foreach (var type in typeof(CapTestHost).Assembly.GetTypes()
                     .Where(static type => type is { IsClass: true, IsAbstract: false } && typeof(ICapSubscribe).IsAssignableFrom(type)))
        {
            services.AddTransient(typeof(ICapSubscribe), type);
        }

        services.AddCap(options =>
        {
            options.UseInMemoryStorage();
            options.UseInMemoryMessageQueue();
            options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
            capOptions?.Invoke(options);
        });
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    public static ServiceProvider BuildPublisherProvider(
        Action<CapPublisherRuntimeOptions>? runtime = null,
        Action<IServiceCollection>? configure = null,
        Action<CapOptions>? capOptions = null) =>
        BuildProvider(
            services =>
            {
                services.AddSingleton<RecordingTransport>();
                services.AddSingleton<ITransport>(static provider => provider.GetRequiredService<RecordingTransport>());
                configure?.Invoke(services);
                services.AddAgentSurfaceCapPublisher(runtime);
            },
            capOptions);

    public static OperationInvoker CreateInvoker(IServiceProvider services)
    {
        var options = new OperationInvokerOptions();
        foreach (var filter in services.GetServices<IOperationInvocationFilter>())
        {
            options.Filters.Add(filter);
        }

        return new(services, policies: [new DangerousOperationConfirmationPolicy()], options: options);
    }

    public static IReadOnlyDictionary<string, JsonElement> Inputs(object value) =>
        JsonSerializer.SerializeToElement(value).EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());

    public static OperationDescriptor Operation(OperationCatalog catalog, string name) =>
        Assert.Single(catalog.Operations, operation => operation.Name == name);

    public static ValueTask<OperationInvocationResult> RunAsync(
        IServiceProvider services,
        OperationCatalog catalog,
        string name,
        object? inputs = null,
        bool confirmed = true) =>
        CreateInvoker(services).InvokeAsync(
            Operation(catalog, name),
            inputs is null ? null : Inputs(inputs),
            TestContext.Current.CancellationToken,
            confirmed ? OperationConfirmation.Confirmed : null);

    public static JsonElement InputSchema(OperationDescriptor operation) =>
        new OperationSchemaGenerator().GenerateInputSchema(operation).RootElement.GetProperty("properties");
}
