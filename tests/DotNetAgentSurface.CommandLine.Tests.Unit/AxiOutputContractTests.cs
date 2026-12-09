using System.Text.Json.Nodes;
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.CommandLine.Tests.Unit;

public sealed class AxiOutputContractTests
{
    [Fact]
    public async Task Defaults_to_toon_with_projected_list_count()
    {
        var result = await CreateAdapter().ExecuteAsync(["list"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("count: 2", result.Output);
        Assert.Contains("items[2]", result.Output);
        Assert.DoesNotContain("ignored", result.Output);
    }

    [Fact]
    public async Task Json_output_includes_requested_fields()
    {
        var result = await CreateAdapter().ExecuteAsync(["list", "--fields", "name,description", "--output", "json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(2, output["count"]!.GetValue<int>());
        var firstItem = output["items"]!.AsArray()[0]!.AsObject();
        Assert.Equal("first", firstItem["name"]!.GetValue<string>());
        Assert.NotNull(firstItem["description"]);
        Assert.Null(firstItem["id"]);
    }

    [Fact]
    public async Task Unknown_requested_field_returns_usage_error()
    {
        var result = await CreateAdapter().ExecuteAsync(["list", "--fields", "missing"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unknown output field(s): missing", result.Error);
    }

    [Fact]
    public async Task Fields_on_primitive_list_returns_usage_error()
    {
        var result = await CreateAdapter().ExecuteAsync(["numbers", "--fields", "value"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("only applies to list results made up of objects", result.Error);
    }

    [Fact]
    public async Task Truncates_large_strings_unless_full_is_requested()
    {
        var truncated = await CreateAdapter().ExecuteAsync(["long", "--output", "json"], TestContext.Current.CancellationToken);
        var full = await CreateAdapter().ExecuteAsync(["long", "--output", "json", "--full"], TestContext.Current.CancellationToken);

        Assert.Contains("truncated, showing 1000 of 1001 chars", truncated.Output);
        Assert.Contains("Use --full", truncated.Output);
        Assert.DoesNotContain("truncated, showing", full.Output);
        Assert.Contains(new string('x', 1001), full.Output);
    }

    [Fact]
    public async Task Empty_list_has_count_and_explicit_message()
    {
        var result = await CreateAdapter().ExecuteAsync(["empty", "--output", "json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(0, output["count"]!.GetValue<int>());
        Assert.Equal("No results.", output["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Legacy_constructor_preserves_raw_json()
    {
        var operations = new OutputOperations();
        var catalog = OperationCatalog.Discover(typeof(OutputOperations));
        var adapter = new OperationCommandLineAdapter(catalog, new OperationInvoker(new SingleServiceProvider(operations)));

        var result = await adapter.ExecuteAsync(["empty"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[]", result.Output);
    }

    [Fact]
    public async Task Nested_list_items_are_trimmed_to_default_columns()
    {
        var items = await RunNestedItems(["nested", "--output", "json"]);

        Assert.All(items, item => Assert.Equal(4, item!.AsObject().Count));
    }

    [Fact]
    public async Task Full_keeps_every_column_of_nested_list_items()
    {
        var items = await RunNestedItems(["nested", "--output", "json", "--full"]);

        Assert.All(items, item => Assert.Equal(6, item!.AsObject().Count));
    }

    [Fact]
    public async Task Full_keeps_every_column_of_top_level_list_items()
    {
        var result = await CreateAdapter().ExecuteAsync(["list", "--output", "json", "--full"], TestContext.Current.CancellationToken);

        var firstItem = JsonNode.Parse(result.Output)!["items"]![0]!.AsObject();
        Assert.Equal("ignored", firstItem["ignored"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("items.id,items.name")]
    [InlineData("Body.items.id,Body.items.name")]
    [InlineData("id,name")]
    public async Task Fields_select_columns_of_nested_list(string fields)
    {
        var result = await CreateAdapter().ExecuteAsync(["nested", "--output", "json", "--fields", fields], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(200, output["StatusCode"]!.GetValue<int>());
        Assert.Equal(2, output["Body"]!["totalCount"]!.GetValue<int>());
        var items = output["Body"]!["items"]!.AsArray();
        Assert.All(items, item => Assert.Equal(["id", "name"], item!.AsObject().Select(static property => property.Key)));
    }

    [Fact]
    public async Task Fields_keep_requested_order_and_combine_with_full()
    {
        var result = await CreateAdapter().ExecuteAsync(["nested", "--output", "json", "--full", "--fields", "items.name,items.id"], TestContext.Current.CancellationToken);

        var items = JsonNode.Parse(result.Output)!["Body"]!["items"]!.AsArray();
        Assert.All(items, item => Assert.Equal(["name", "id"], item!.AsObject().Select(static property => property.Key)));
    }

    [Fact]
    public async Task Fields_can_address_several_collections()
    {
        var result = await CreateAdapter().ExecuteAsync(["two-lists", "--output", "json", "--fields", "first.id,second.label"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(["id"], output["first"]![0]!.AsObject().Select(static property => property.Key));
        Assert.Equal(["label"], output["second"]![0]!.AsObject().Select(static property => property.Key));
    }

    [Fact]
    public async Task Unknown_field_in_nested_list_returns_usage_error()
    {
        var result = await CreateAdapter().ExecuteAsync(["nested", "--fields", "items.missing"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unknown output field(s): missing", result.Error);
    }

    [Fact]
    public async Task Unknown_collection_path_returns_usage_error_naming_the_path()
    {
        var result = await CreateAdapter().ExecuteAsync(["nested", "--fields", "nope.id"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("nope", result.Error);
        Assert.Contains("Body.items", result.Error);
    }

    [Fact]
    public async Task Fields_select_top_level_properties_of_object_without_lists()
    {
        var result = await CreateAdapter().ExecuteAsync(["person", "--output", "json", "--fields", "name"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["name"], JsonNode.Parse(result.Output)!.AsObject().Select(static property => property.Key));
    }

    [Fact]
    public async Task Unknown_field_on_object_without_lists_returns_usage_error()
    {
        var result = await CreateAdapter().ExecuteAsync(["person", "--fields", "missing"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unknown output field(s): missing", result.Error);
    }

    [Fact]
    public async Task Plain_fields_tolerate_an_empty_primary_list()
    {
        var result = await CreateAdapter().ExecuteAsync(["empty-page", "--output", "json", "--fields", "id,name"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Empty(output["items"]!.AsArray());
        Assert.Equal(0, output["totalCount"]!.GetValue<int>());
    }

    [Fact]
    public async Task Plain_fields_ignore_empty_lists_without_a_list_response_shape()
    {
        var result = await CreateAdapter().ExecuteAsync(["country", "--output", "json", "--fields", "id,code"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(200, output["StatusCode"]!.GetValue<int>());
        Assert.Equal("application/json; charset=utf-8", output["ContentType"]!.GetValue<string>());
        Assert.Equal(["id", "code"], output["Body"]!.AsObject().Select(static property => property.Key));
    }

    [Fact]
    public async Task Unknown_plain_field_beside_empty_lists_lists_the_main_object_fields()
    {
        var result = await CreateAdapter().ExecuteAsync(["country", "--fields", "nope"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unknown output field(s): nope. Available fields: code, id, lengthUnit, massUnit, phoneCountryCodes, spokenLanguages, timeZones, vatPrefix, volumeUnit.", result.Error);
    }

    [Fact]
    public async Task Plain_fields_prefer_a_deeper_list_of_objects_over_an_empty_list()
    {
        var result = await CreateAdapter().ExecuteAsync(["tagged", "--output", "json", "--fields", "id"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal("x", output["name"]!.GetValue<string>());
        Assert.Equal(["id"], output["detail"]!["entries"]![0]!.AsObject().Select(static property => property.Key));
    }

    [Fact]
    public async Task Plain_fields_tolerate_an_empty_list_named_like_a_result_list()
    {
        var result = await CreateAdapter().ExecuteAsync(["empty-results", "--output", "json", "--fields", "id,name"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(JsonNode.Parse(result.Output)!["results"]!.AsArray());
    }

    [Fact]
    public async Task Default_columns_prefer_identifying_fields_over_foreign_keys()
    {
        var result = await CreateAdapter().ExecuteAsync(["stores", "--output", "json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var item = JsonNode.Parse(result.Output)!["items"]![0]!.AsObject();
        Assert.Equal(["id", "code", "name", "createdOn"], item.Select(static property => property.Key));
    }

    [Fact]
    public async Task Default_columns_rank_suffixed_names_before_plain_scalars()
    {
        var result = await CreateAdapter().ExecuteAsync(["orders", "--output", "json"], TestContext.Current.CancellationToken);

        var item = JsonNode.Parse(result.Output)!["items"]![0]!.AsObject();
        Assert.Equal(["displayName", "orderNumber", "quantity", "note"], item.Select(static property => property.Key));
    }

    [Fact]
    public async Task Default_columns_use_properties_missing_from_the_first_item()
    {
        var result = await CreateAdapter().ExecuteAsync(["sparse", "--output", "json"], TestContext.Current.CancellationToken);

        var item = JsonNode.Parse(result.Output)!["items"]![0]!.AsObject();
        Assert.Equal(["a"], item.Select(static property => property.Key));
        var second = JsonNode.Parse(result.Output)!["items"]![1]!.AsObject();
        Assert.Equal(["name", "a"], second.Select(static property => property.Key));
    }

    [Fact]
    public async Task Column_note_is_added_only_when_columns_were_dropped()
    {
        var trimmed = await CreateAdapter().ExecuteAsync(["stores", "--output", "json"], TestContext.Current.CancellationToken);
        var full = await CreateAdapter().ExecuteAsync(["stores", "--output", "json", "--full"], TestContext.Current.CancellationToken);
        var narrow = await CreateAdapter().ExecuteAsync(["sparse", "--output", "json"], TestContext.Current.CancellationToken);

        Assert.Equal("Showing 4 of 7 columns per item; use --full or --fields to choose.", JsonNode.Parse(trimmed.Output)!["columns"]!.GetValue<string>());
        Assert.Null(JsonNode.Parse(full.Output)!["columns"]);
        Assert.Null(JsonNode.Parse(narrow.Output)!["columns"]);
    }
    [Fact]
    public async Task Plain_fields_select_properties_of_the_main_object()
    {
        var result = await CreateAdapter().ExecuteAsync(["endpoint", "--output", "json", "--fields", "id,code"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(200, output["StatusCode"]!.GetValue<int>());
        Assert.Equal("application/json", output["ContentType"]!.GetValue<string>());
        Assert.Equal(["id", "code"], output["Body"]!.AsObject().Select(static property => property.Key));
    }

    [Fact]
    public async Task Unknown_plain_field_lists_the_main_object_fields()
    {
        var result = await CreateAdapter().ExecuteAsync(["endpoint", "--fields", "nope"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unknown output field(s): nope. Available fields: code, id, name, vatRate.", result.Error);
    }

    [Fact]
    public async Task Dotted_fields_select_properties_of_an_object()
    {
        var result = await CreateAdapter().ExecuteAsync(["endpoint", "--output", "json", "--fields", "Body.code,Body.id"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(200, output["StatusCode"]!.GetValue<int>());
        Assert.Equal(["code", "id"], output["Body"]!.AsObject().Select(static property => property.Key));
    }

    [Fact]
    public async Task Plain_field_naming_a_root_property_falls_back_to_the_root()
    {
        var result = await CreateAdapter().ExecuteAsync(["endpoint", "--output", "json", "--fields", "StatusCode"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["StatusCode"], JsonNode.Parse(result.Output)!.AsObject().Select(static property => property.Key));
    }

    [Fact]
    public async Task Main_object_and_root_fields_can_be_combined()
    {
        var result = await CreateAdapter().ExecuteAsync(["endpoint", "--output", "json", "--fields", "id,StatusCode"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(["StatusCode", "Body"], output.Select(static property => property.Key));
        Assert.Equal(["id"], output["Body"]!.AsObject().Select(static property => property.Key));
    }

    [Fact]
    public async Task Unknown_dotted_object_path_returns_usage_error()
    {
        var result = await CreateAdapter().ExecuteAsync(["endpoint", "--fields", "Nope.id"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Nope", result.Error);
    }
    [Fact]
    public async Task Repeated_fields_flag_appends_fields()
    {
        var result = await CreateAdapter().ExecuteAsync(["list", "--output", "json", "--fields", "name", "--fields", "description"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["name", "description"], FirstItemKeys(result.Output));
    }

    [Fact]
    public async Task Fields_accept_space_separated_values_after_the_operation()
    {
        var result = await CreateAdapter().ExecuteAsync(["list", "--output", "json", "--fields", "name", "description"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["name", "description"], FirstItemKeys(result.Output));
    }

    [Fact]
    public async Task Fields_accept_a_single_space_joined_token()
    {
        var result = await CreateAdapter().ExecuteAsync(["list", "--output", "json", "--fields", "name description"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["name", "description"], FirstItemKeys(result.Output));
    }

    [Fact]
    public async Task Space_separated_fields_mix_with_comma_lists_and_later_flags()
    {
        var result = await CreateAdapter().ExecuteAsync(["list", "--output", "json", "--fields", "name,id", "description", "--full"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["name", "id", "description"], FirstItemKeys(result.Output));
    }

    [Fact]
    public async Task Space_separated_fields_are_consumed_once_the_positional_is_filled()
    {
        var result = await CreatePositionalAdapter().ExecuteAsync(["find", "order/1", "--output", "json", "--fields", "id", "code"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["id", "code"], FirstItemKeys(result.Output));
    }

    [Fact]
    public async Task Fields_leave_a_following_token_to_an_unfilled_positional()
    {
        var result = await CreatePositionalAdapter().ExecuteAsync(["find", "--output", "json", "--fields", "id", "order/1"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["id"], FirstItemKeys(result.Output));
        Assert.Equal("order/1", JsonNode.Parse(result.Output)!["items"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Fields_before_the_operation_name_do_not_consume_the_command()
    {
        var result = await CreateAdapter().ExecuteAsync(["--fields", "name", "list", "--output", "json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["name"], FirstItemKeys(result.Output));
    }
    private static string[] FirstItemKeys(string json) =>
        JsonNode.Parse(json)!["items"]![0]!.AsObject().Select(static property => property.Key).ToArray();

    private static OperationCommandLineAdapter CreatePositionalAdapter()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("find", "Finds items", (string path) => new[] { new { id = path, code = "A", name = "n", extra = true } }, registration => registration.PositionalParameters.Add("path"))
            .Build();
        return new OperationCommandLineAdapter(catalog, new OperationInvoker(new SingleServiceProvider(new object())), new ToonAgentOutputRenderer());
    }
    private static async Task<JsonArray> RunNestedItems(string[] args)
    {
        var result = await CreateAdapter().ExecuteAsync(args, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        return JsonNode.Parse(result.Output)!["Body"]!["items"]!.AsArray();
    }

    private static OperationCommandLineAdapter CreateAdapter()
    {
        var operations = new OutputOperations();
        var catalog = OperationCatalog.Discover(typeof(OutputOperations));
        return new OperationCommandLineAdapter(catalog, new OperationInvoker(new SingleServiceProvider(operations)), new ToonAgentOutputRenderer());
    }

    private sealed class OutputOperations
    {
        [AgentOperation("list", "Lists output objects")]
        public object[] List() =>
        [
            new { id = 1, name = "first", description = "first description", active = true, ignored = "ignored" },
            new { id = 2, name = "second", description = "second description", active = false, ignored = "ignored" },
        ];

        [AgentOperation("stores", "Lists stores")]
        public object[] Stores() =>
        [
            new { bingId = 9, addressPageContentId = 8, id = 1, name = "s", code = "S1", createdOn = "2026-01-01", isActive = true },
        ];

        [AgentOperation("orders", "Lists orders")]
        public object[] Orders() =>
        [
            new { quantity = 2, note = "x", createdOn = "2026-01-01", displayName = "Order", orderNumber = "O-1", tagUrl = "u" },
        ];

        [AgentOperation("sparse", "Lists sparse items")]
        public object[] Sparse() =>
        [
            new Dictionary<string, object?> { ["a"] = 1 },
            new Dictionary<string, object?> { ["a"] = 2, ["name"] = "n" },
        ];
        [AgentOperation("endpoint", "Returns an endpoint-style single object")]
        public object Endpoint() => new
        {
            StatusCode = 200,
            ContentType = "application/json",
            Body = new { id = 1, code = "NL", name = "Netherlands", vatRate = 21 },
        };
        [AgentOperation("numbers", "Lists numbers")]
        public int[] Numbers() => [1, 2];

        [AgentOperation("long", "Returns long text")]
        public object Long() => new { text = new string('x', 1001) };

        [AgentOperation("nested", "Returns an endpoint-style response")]
        public object Nested() => new
        {
            StatusCode = 200,
            Body = new
            {
                items = new[]
                {
                    new { id = 1, name = "a", code = "A", country = "NL", createdAt = "2026-01-01", isActive = true },
                    new { id = 2, name = "b", code = "B", country = "DE", createdAt = "2026-01-02", isActive = false },
                },
                totalCount = 2,
            },
        };

        [AgentOperation("two-lists", "Returns two lists")]
        public object TwoLists() => new
        {
            first = new[] { new { id = 1, name = "a" } },
            second = new[] { new { label = "x", other = 1 } },
        };

        [AgentOperation("person", "Returns an object without lists")]
        public object Person() => new { name = "ann", age = 30 };

        [AgentOperation("country", "Returns a country wrapped like a Management API response")]
        public object Country() => new
        {
            StatusCode = 200,
            ContentType = "application/json; charset=utf-8",
            Body = new
            {
                id = "3fa85f64-5717-4562-b3fc-2c963f66afa6",
                code = "NL",
                vatPrefix = "NL",
                phoneCountryCodes = new[] { 0 },
                spokenLanguages = Array.Empty<object>(),
                timeZones = Array.Empty<object>(),
                lengthUnit = 0,
                massUnit = 0,
                volumeUnit = 0,
            },
        };

        [AgentOperation("tagged", "Returns an empty tags list and a deeper list of objects")]
        public object Tagged() => new
        {
            name = "x",
            tags = Array.Empty<object>(),
            detail = new { entries = new[] { new { id = 1, label = "a" }, new { id = 2, label = "b" } } },
        };

        [AgentOperation("empty-results", "Returns an empty results list without paging siblings")]
        public object EmptyResults() => new { results = Array.Empty<object>() };

        [AgentOperation("empty-page", "Returns a page with no items")]
        public object EmptyPage() => new { items = Array.Empty<object>(), totalCount = 0 };

        [AgentOperation("empty", "Returns no objects")]
        public object[] Empty() => [];
    }

    private sealed class SingleServiceProvider(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }
}
