using System.Globalization;
using System.Text.Json;
using DotNetAgentSurface.CommandLine;

namespace DotNetAgentSurface.Core.Tests.Unit;

public sealed class ParameterExpansionTests
{
    public sealed record StoreOptions(Guid StoreId, bool DryRun = true, string? Note = null);

    public sealed class SettableOptions
    {
        public bool DryRun { get; set; }

        public string? StoreKey { get; init; }

        public required string Region { get; set; }

        public int BatchSize { get; set; } = 25;
    }

    private static readonly Guid SampleStoreId = Guid.Parse("3f2504e0-4f89-11d3-9a0c-0305e82c3301");

    private static OperationCatalog Catalog<T>(Func<T, CancellationToken, Task<string>> implementation) =>
        new OperationCatalogBuilder()
            .Add("run", "Runs.", implementation, registration => registration.ExpandedParameters.Add("options"))
            .Build();

    private static OperationCommandLineAdapter Adapter(OperationCatalog catalog) =>
        new(catalog, new OperationInvoker(new EmptyServices()));

    [Fact]
    public void Expanded_record_exposes_one_input_per_constructor_parameter()
    {
        var operation = Catalog<StoreOptions>((options, _) => Task.FromResult(options.ToString())).Operations.Single();

        var inputs = operation.Parameters.Where(static parameter => !parameter.IsAmbient).ToArray();
        Assert.Equal(["storeId", "dryRun", "note"], inputs.Select(static parameter => parameter.Name));
        Assert.All(inputs, static parameter => Assert.Equal("options", parameter.ExpandedFrom));
        Assert.True(inputs[0].IsRequired);
        Assert.False(inputs[1].IsRequired);
        Assert.Equal(true, inputs[1].DefaultValue);
        Assert.False(inputs[2].IsRequired);
    }

    [Fact]
    public async Task Cli_binds_individual_flags_into_the_record_and_applies_defaults()
    {
        var catalog = Catalog<StoreOptions>((options, _) => Task.FromResult($"{options.StoreId}|{options.DryRun}|{options.Note ?? "none"}"));

        var result = await Adapter(catalog).ExecuteAsync(["run", "--store-id", SampleStoreId.ToString()], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"{SampleStoreId}|True|none", result.Output);
    }

    [Fact]
    public async Task Cli_reports_a_missing_required_member_as_a_usage_error()
    {
        var catalog = Catalog<StoreOptions>((options, _) => Task.FromResult(options.ToString()));

        var result = await Adapter(catalog).ExecuteAsync(["run", "--dry-run", "false"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--store-id", result.Error);
    }

    [Fact]
    public async Task Cli_help_lists_the_member_flags()
    {
        var catalog = Catalog<StoreOptions>((options, _) => Task.FromResult(options.ToString()));

        var result = await Adapter(catalog).ExecuteAsync(["run", "--help"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--store-id", result.Output);
        Assert.Contains("--dry-run", result.Output);
        Assert.Contains("--options <json>", result.Output);
    }

    [Fact]
    public async Task Settable_class_binds_setters_and_keeps_initializer_defaults()
    {
        var catalog = Catalog<SettableOptions>((options, _) => Task.FromResult($"{options.DryRun}|{options.StoreKey ?? "none"}|{options.Region}|{options.BatchSize}"));
        var operation = catalog.Operations.Single();
        Assert.Equal(["dryRun", "storeKey", "region", "batchSize"], operation.Parameters.Where(static p => !p.IsAmbient).Select(static p => p.Name));
        Assert.True(operation.Parameters.Single(static p => p.Name == "region").IsRequired);
        Assert.False(operation.Parameters.Single(static p => p.Name == "dryRun").IsRequired);

        var result = await Adapter(catalog).ExecuteAsync(["run", "--dry-run", "--region", "eu"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("True|none|eu|25", result.Output);
    }

    public sealed class StoreIdOptions
    {
        public Guid StoreId { get; init; }

        public int Retries { get; set; } = 3;
    }

    [Fact]
    public async Task Value_type_property_without_initializer_is_required()
    {
        var catalog = Catalog<StoreIdOptions>((options, _) => Task.FromResult($"{options.StoreId}|{options.Retries}"));
        var operation = catalog.Operations.Single();
        Assert.True(operation.Parameters.Single(static p => p.Name == "storeId").IsRequired);
        Assert.False(operation.Parameters.Single(static p => p.Name == "retries").IsRequired);

        var missing = await Adapter(catalog).ExecuteAsync(["run"], TestContext.Current.CancellationToken);
        var supplied = await Adapter(catalog).ExecuteAsync(["run", "--store-id", SampleStoreId.ToString()], TestContext.Current.CancellationToken);

        Assert.Equal(2, missing.ExitCode);
        Assert.Equal(0, supplied.ExitCode);
        Assert.Equal($"{SampleStoreId}|3", supplied.Output);
    }

    public sealed record PositionalWithInitializer(Guid StoreId)
    {
        public string Mode { get; init; } = "fast";
    }

    [Fact]
    public async Task Positional_record_keeps_initializer_defaults_of_extra_properties()
    {
        var catalog = Catalog<PositionalWithInitializer>((options, _) => Task.FromResult($"{options.StoreId}|{options.Mode}"));
        var mode = catalog.Operations.Single().Parameters.Single(static p => p.Name == "mode");
        Assert.False(mode.IsRequired);
        Assert.Equal("fast", mode.DefaultValue);

        var result = await Adapter(catalog).ExecuteAsync(["run", "--store-id", SampleStoreId.ToString()], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"{SampleStoreId}|fast", result.Output);
    }

    public enum SyncMode
    {
        Full,
        Delta,
    }

    public sealed class MixedOptions
    {
        public required Guid StoreId { get; init; }

        public required string StoreKey { get; init; }

        public SyncMode Mode { get; set; } = SyncMode.Delta;

        public DateTime? Since { get; set; }

        public bool DryRun { get; set; }
    }

    public sealed record GuidRecord(Guid StoreId);

    [Fact]
    public async Task Binds_required_init_enum_guid_nullable_datetime_and_bool_members()
    {
        var catalog = Catalog<MixedOptions>((options, _) =>
            Task.FromResult($"{options.StoreId}|{options.StoreKey}|{options.Mode}|{options.Since?.ToString("O", CultureInfo.InvariantCulture) ?? "none"}|{options.DryRun}"));
        var inputs = catalog.Operations.Single().Parameters.Where(static p => !p.IsAmbient).ToDictionary(static p => p.Name);
        Assert.True(inputs["storeId"].IsRequired);
        Assert.True(inputs["storeKey"].IsRequired);
        Assert.False(inputs["mode"].IsRequired);
        Assert.False(inputs["since"].IsRequired);
        Assert.False(inputs["dryRun"].IsRequired);

        var minimal = await Adapter(catalog).ExecuteAsync(["run", "--store-id", SampleStoreId.ToString(), "--store-key", "nl"], TestContext.Current.CancellationToken);
        var full = await Adapter(catalog).ExecuteAsync(
            ["run", "--store-id", SampleStoreId.ToString(), "--store-key", "nl", "--mode", "full", "--since", "2026-01-02T03:04:05", "--dry-run"],
            TestContext.Current.CancellationToken);
        var missing = await Adapter(catalog).ExecuteAsync(["run", "--store-key", "nl"], TestContext.Current.CancellationToken);

        Assert.True(minimal.ExitCode == 0, minimal.Error);
        Assert.Equal($"{SampleStoreId}|nl|Delta|none|False", minimal.Output);
        Assert.True(full.ExitCode == 0, full.Error);
        Assert.Equal($"{SampleStoreId}|nl|Full|2026-01-02T03:04:05.0000000|True", full.Output);
        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("--store-id", missing.Error);
    }

    [Fact]
    public async Task Binds_a_guid_record_constructor_parameter()
    {
        var catalog = Catalog<GuidRecord>((options, _) => Task.FromResult(options.StoreId.ToString()));

        var result = await Adapter(catalog).ExecuteAsync(["run", "--store-id", SampleStoreId.ToString()], TestContext.Current.CancellationToken);
        var invalid = await Adapter(catalog).ExecuteAsync(["run", "--store-id", "not-a-guid"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(SampleStoreId.ToString(), result.Output);
        Assert.NotEqual(0, invalid.ExitCode);
    }

    [Fact]
    public void Schema_is_flat_with_required_members_only()
    {
        var operation = Catalog<StoreOptions>((options, _) => Task.FromResult(options.ToString())).Operations.Single();

        using var schema = new OperationSchemaGenerator().GenerateInputSchema(operation);

        var properties = schema.RootElement.GetProperty("properties");
        Assert.Equal(["storeId", "dryRun", "note"], properties.EnumerateObject().Select(static property => property.Name));
        Assert.False(properties.TryGetProperty("options", out _));
        Assert.Equal(["storeId"], schema.RootElement.GetProperty("required").EnumerateArray().Select(static item => item.GetString()));
    }

    [Fact]
    public async Task Invoker_composes_the_object_from_json_inputs()
    {
        var operation = Catalog<StoreOptions>((options, _) => Task.FromResult($"{options.StoreId}|{options.DryRun}")).Operations.Single();
        var inputs = new Dictionary<string, JsonElement>
        {
            ["storeId"] = JsonSerializer.SerializeToElement(SampleStoreId),
            ["dryRun"] = JsonSerializer.SerializeToElement(false),
        };

        var result = await new OperationInvoker(new EmptyServices()).InvokeAsync(operation, inputs, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal($"{SampleStoreId}|False", result.Value);
    }

    public struct FieldOptions
    {
        public Guid StoreId;

        public bool DryRun;

        public readonly int Ignored;

        public FieldOptions() => Ignored = 1;
    }

    [Fact]
    public async Task Fields_only_struct_expands_public_writable_fields()
    {
        var catalog = Catalog<FieldOptions>((options, _) => Task.FromResult($"{options.StoreId}|{options.DryRun}"));
        var inputs = catalog.Operations.Single().Parameters.Where(static p => !p.IsAmbient).ToDictionary(static p => p.Name);
        Assert.Equal(["storeId", "dryRun"], inputs.Keys);
        Assert.True(inputs["storeId"].IsRequired);
        Assert.False(inputs["dryRun"].IsRequired);

        var supplied = await Adapter(catalog).ExecuteAsync(["run", "--store-id", SampleStoreId.ToString(), "--dry-run"], TestContext.Current.CancellationToken);
        var missing = await Adapter(catalog).ExecuteAsync(["run"], TestContext.Current.CancellationToken);

        Assert.True(supplied.ExitCode == 0, supplied.Error);
        Assert.Equal($"{SampleStoreId}|True", supplied.Output);
        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("--store-id", missing.Error);
    }

    public record struct AttemptOptions
    {
        public Guid ProductId { get; init; }

        public int Attempt { get; init; }

        public DateTime NotBefore { get; init; }

        [System.ComponentModel.DataAnnotations.Required]
        public int Priority { get; init; }
    }

    [Fact]
    public async Task Zero_valued_non_guid_members_stay_optional_unless_marked_required()
    {
        var catalog = Catalog<AttemptOptions>((options, _) => Task.FromResult($"{options.ProductId}|{options.Attempt}|{options.Priority}"));
        var inputs = catalog.Operations.Single().Parameters.Where(static p => !p.IsAmbient).ToDictionary(static p => p.Name);
        Assert.True(inputs["productId"].IsRequired);
        Assert.False(inputs["attempt"].IsRequired);
        Assert.False(inputs["notBefore"].IsRequired);
        Assert.True(inputs["priority"].IsRequired);

        var result = await Adapter(catalog).ExecuteAsync(
            ["run", "--product-id", SampleStoreId.ToString(), "--priority", "2"],
            TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Equal($"{SampleStoreId}|0|2", result.Output);
    }

    public sealed class NoMembers
    {
        public int Value { get; } = 1;
    }

    [Fact]
    public void A_type_without_expandable_members_cannot_be_expanded()
    {
        Assert.False(OperationRegistrationOptions.CanExpand(typeof(NoMembers)));
        Assert.True(OperationRegistrationOptions.CanExpand(typeof(FieldOptions)));

        var exception = Assert.Throws<OperationCatalogException>(() => Catalog<NoMembers>((options, _) => Task.FromResult(options.Value.ToString(CultureInfo.InvariantCulture))));
        Assert.Contains("has no constructor parameters, public settable properties or public writable fields", exception.Message);
    }

    [Fact]
    public void Expanding_an_unknown_parameter_fails_the_registration()
    {
        var builder = new OperationCatalogBuilder();

        Assert.Throws<OperationCatalogException>(() => builder.Add(
            "run",
            "Runs.",
            (Func<StoreOptions, Task<string>>)(options => Task.FromResult(options.ToString())),
            registration => registration.ExpandedParameters.Add("missing")));
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
