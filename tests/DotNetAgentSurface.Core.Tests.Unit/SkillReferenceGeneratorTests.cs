using System.Text;

namespace DotNetAgentSurface.Core.Tests.Unit;

public sealed class SkillReferenceGeneratorTests : IDisposable
{
    private readonly string _outputDirectory = Path.Combine(Path.GetTempPath(), $"dotnet-agent-surface-{Guid.NewGuid():N}");

    [Fact]
    public void Generate_creates_deterministic_reference_files_and_check_detects_changes()
    {
        var catalog = OperationCatalog.Discover(typeof(ReferenceOperations));
        var generator = new SkillReferenceGenerator();

        generator.Generate(catalog, _outputDirectory);

        Assert.True(generator.IsCurrent(catalog, _outputDirectory));
        Assert.Contains("`greet`", File.ReadAllText(Path.Combine(_outputDirectory, "SKILL.md")));
        Assert.Contains("--name", File.ReadAllText(Path.Combine(_outputDirectory, "references", "commands.md")));
        Assert.Contains("\"greet\"", File.ReadAllText(Path.Combine(_outputDirectory, "references", "schemas.json")));

        File.AppendAllText(Path.Combine(_outputDirectory, "SKILL.md"), "stale");
        Assert.False(generator.IsCurrent(catalog, _outputDirectory));
    }

    [Fact]
    public void Generate_renders_positional_parameters_in_the_command_reference_and_leaves_others_unchanged()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("get", "Gets a path", (string path, string? filter = null) => path, options => options.PositionalParameters.Add("path"))
            .Add("plain", "Plain", (string name) => name)
            .Build();

        new SkillReferenceGenerator().Generate(catalog, _outputDirectory);

        var commands = File.ReadAllText(Path.Combine(_outputDirectory, "references", "commands.md"));
        Assert.Contains("- `<path>` / `--path` (string), required, positional 1", commands);
        Assert.Contains("- `--filter` (string), optional", commands);
        Assert.Contains("- `--name` (string), required", commands);
    }
    [Fact]
    public void Generate_renders_positional_parameters_in_category_shards()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("one", "One", (string path) => path, options =>
            {
                options.Category = "alpha";
                options.PositionalParameters.Add("path");
            })
            .Add("two", "Two", (string name) => name, options => options.Category = "beta")
            .Build();

        new SkillReferenceGenerator().Generate(catalog, _outputDirectory);

        var shard = Directory.GetFiles(_outputDirectory, "*.md", SearchOption.AllDirectories).Single(file => File.ReadAllText(file).Contains("## `one`"));
        Assert.Contains("- `<path>` / `--path` (string), required, positional 1", File.ReadAllText(shard));
    }

    [Fact]
    public void Generate_succeeds_for_cyclic_deep_and_json_dom_models()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("cyclic", "Takes a cyclic model", (OperationSchemaGeneratorTests.CyclicA model) => 1)
            .Add("deep", "Takes a deep model", (OperationSchemaGeneratorTests.DeepChain.L0 model) => 1)
            .Add("patch", "Takes a JSON document", (Newtonsoft.Json.Linq.JObject body) => 1)
            .Build();
        var generator = new SkillReferenceGenerator();

        generator.Generate(catalog, _outputDirectory);

        var commands = File.ReadAllText(Path.Combine(_outputDirectory, "references", "commands.md"));
        Assert.Contains("--body` (json)", commands);
        using var schemas = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDirectory, "references", "schemas.json")));
        Assert.Equal(["cyclic", "deep", "patch"], schemas.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.True(generator.IsCurrent(catalog, _outputDirectory));
    }

    [Fact]
    public void Generate_is_byte_identical_regardless_of_xml_doc_line_endings_and_whitespace()
    {
        var method = typeof(XmlDocumentedOperations).GetMethod(nameof(XmlDocumentedOperations.Greet))!;
        var id = "M:DotNetAgentSurface.Core.Tests.Unit.SkillReferenceGeneratorTests.XmlDocumentedOperations.Greet(System.String)";

        var crlfPath = Path.Combine(_outputDirectory, "crlf.xml");
        var lfPath = Path.Combine(_outputDirectory, "lf.xml");
        Directory.CreateDirectory(_outputDirectory);
        try
        {
            File.WriteAllText(crlfPath,
                $"<doc><members><member name=\"{id}\">\r\n<summary>\r\n  Greets   a\r\n  person.\r\n</summary>\r\n<param name=\"name\"> The person's   name. </param>\r\n</member></members></doc>");
            File.WriteAllText(lfPath,
                $"<doc><members><member name=\"{id}\"><summary>Greets a person.</summary><param name=\"name\">The person's name.</param></member></members></doc>");

            var crlfCatalog = OperationCatalog.Discover(new XmlOperationDocumentationSource(crlfPath), typeof(XmlDocumentedOperations));
            var lfCatalog = OperationCatalog.Discover(new XmlOperationDocumentationSource(lfPath), typeof(XmlDocumentedOperations));

            var crlfOutput = Path.Combine(_outputDirectory, "crlf-output");
            var lfOutput = Path.Combine(_outputDirectory, "lf-output");
            var generator = new SkillReferenceGenerator();
            var options = new SkillGenerationOptions("xml-doc-determinism", "Determinism probe", "xml-doc-determinism");
            generator.Generate(crlfCatalog, crlfOutput, options);
            generator.Generate(lfCatalog, lfOutput, options);

            Assert.Equal(
                File.ReadAllBytes(Path.Combine(crlfOutput, "SKILL.md")),
                File.ReadAllBytes(Path.Combine(lfOutput, "SKILL.md")));
            Assert.Equal(
                File.ReadAllBytes(Path.Combine(crlfOutput, "references", "commands.md")),
                File.ReadAllBytes(Path.Combine(lfOutput, "references", "commands.md")));

            // The CRLF/whitespace-heavy source is the one actually generated against; the LF-generated
            // output must still be considered current, proving normalization collapses both variants to
            // the same canonical, byte-exact description text before it reaches the descriptor.
            Assert.True(generator.IsCurrent(lfCatalog, crlfOutput, options));
        }
        finally
        {
            if (Directory.Exists(_outputDirectory))
            {
                Directory.Delete(_outputDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void Generate_renders_examples_with_full_category_prefixed_command_path()
    {
        var catalog = OperationCatalog.Discover(typeof(CategorizedOperations));
        var generator = new SkillReferenceGenerator();
        var options = new SkillGenerationOptions("categorized-cli", "Categorized skill", "categorized-cli");

        generator.Generate(catalog, _outputDirectory, options);

        var skill = File.ReadAllText(Path.Combine(_outputDirectory, "SKILL.md"));
        var commands = File.ReadAllText(Path.Combine(_outputDirectory, "references", "commands.md"));

        Assert.Contains("`categorized-cli projects archived archive --id 42`", skill);
        Assert.Contains("`categorized-cli projects archived archive --id 42`", commands);
        Assert.DoesNotContain("`categorized-cli archive --id 42`", skill);
        Assert.DoesNotContain("`categorized-cli archive --id 42`", commands);
    }

    [Fact]
    public void Generate_keeps_SKILL_md_within_the_documented_size_budget_for_large_catalogs()
    {
        var catalog = BuildSyntheticCatalog(categoryCount: 6, operationsPerCategory: 10);
        var generator = new SkillReferenceGenerator();
        var options = new SkillGenerationOptions("large-cli", "A skill with a large, sharded catalog", "large-cli");

        generator.Generate(catalog, _outputDirectory, options);

        var skill = File.ReadAllText(Path.Combine(_outputDirectory, "SKILL.md"));
        var lineCount = skill.TrimEnd('\r', '\n').Split('\n').Length;
        var byteCount = Encoding.UTF8.GetByteCount(skill);

        Assert.True(lineCount < 150, $"Expected SKILL.md to stay under 150 lines but it had {lineCount}.");
        Assert.True(byteCount < 4096, $"Expected SKILL.md to stay under ~4KB but it was {byteCount} bytes.");

        // The detail lives under references/ instead of being inlined into SKILL.md.
        Assert.True(Directory.EnumerateFiles(Path.Combine(_outputDirectory, "references", "commands")).Any());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_keeps_SKILL_md_within_the_documented_size_budget_for_large_XML_sourced_catalogs(bool includeRemarks)
    {
        var xmlPath = Path.Combine(_outputDirectory, "large-catalog.xml");
        Directory.CreateDirectory(_outputDirectory);
        File.WriteAllText(xmlPath, BuildLargeCatalogDocumentationXml());

        var catalog = OperationCatalog.Discover(
            new XmlOperationDocumentationSource(xmlPath),
            new OperationDocumentationOptions { IncludeRemarks = includeRemarks },
            typeof(LargeXmlDocumentedOperations));
        var generator = new SkillReferenceGenerator();
        var options = new SkillGenerationOptions("large-xml-cli", "A skill with a large, XML-documented catalog", "large-xml-cli");

        generator.Generate(catalog, _outputDirectory, options);

        Assert.Equal(120, catalog.Operations.Count);
        Assert.All(catalog.Operations, operation => Assert.StartsWith("Operation ", operation.Description, StringComparison.Ordinal));
        Assert.All(catalog.Operations, operation => Assert.Equal(includeRemarks, operation.Description.Contains("Remarks for operation ", StringComparison.Ordinal)));

        var skill = File.ReadAllText(Path.Combine(_outputDirectory, "SKILL.md"));
        var lineCount = skill.TrimEnd('\r', '\n').Split('\n').Length;
        var byteCount = Encoding.UTF8.GetByteCount(skill);

        Assert.True(lineCount < 150, $"Expected SKILL.md to stay under 150 lines but it had {lineCount}.");
        Assert.True(byteCount < 4096, $"Expected SKILL.md to stay under ~4KB but it was {byteCount} bytes.");
        Assert.True(Directory.EnumerateFiles(Path.Combine(_outputDirectory, "references", "commands")).Any());
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    public void Generate_shards_commands_only_once_the_operation_count_threshold_is_exceeded(int operationCount, bool expectSharded)
    {
        var catalog = BuildSyntheticCatalog(categoryCount: 1, operationsPerCategory: operationCount);
        var generator = new SkillReferenceGenerator();
        var options = new SkillGenerationOptions("threshold-cli", "A skill used to probe the sharding threshold", "threshold-cli", categoryShardThreshold: 20);

        generator.Generate(catalog, _outputDirectory, options);

        var commandDirectory = Path.Combine(_outputDirectory, "references", "commands");
        var shardFiles = Directory.Exists(commandDirectory) ? Directory.EnumerateFiles(commandDirectory).ToArray() : [];
        var commands = File.ReadAllText(Path.Combine(_outputDirectory, "references", "commands.md"));

        if (expectSharded)
        {
            Assert.NotEmpty(shardFiles);
            Assert.DoesNotContain("## `category0-op0`", commands);
        }
        else
        {
            Assert.Empty(shardFiles);
            Assert.Contains("## `category0-op0`", commands);
        }
    }

    [Fact]
    public void Generate_removes_orphaned_category_files_and_check_reports_them_as_stale()
    {
        var catalog = BuildSyntheticCatalog(categoryCount: 3, operationsPerCategory: 10);
        var generator = new SkillReferenceGenerator();
        var options = new SkillGenerationOptions("orphan-cli", "A skill used to probe orphan detection", "orphan-cli");

        generator.Generate(catalog, _outputDirectory, options);
        Assert.True(generator.IsCurrent(catalog, _outputDirectory, options));

        var commandDirectory = Path.Combine(_outputDirectory, "references", "commands");
        var orphanFile = Path.Combine(commandDirectory, "removed-category.md");
        File.WriteAllText(orphanFile, "# Stale category" + Environment.NewLine);

        Assert.False(generator.IsCurrent(catalog, _outputDirectory, options));

        generator.Generate(catalog, _outputDirectory, options);

        Assert.False(File.Exists(orphanFile));
        Assert.True(generator.IsCurrent(catalog, _outputDirectory, options));
    }

    [Fact]
    public void Generate_writes_valid_YAML_frontmatter_with_non_empty_name_and_description()
    {
        var catalog = OperationCatalog.Discover(typeof(ReferenceOperations));
        var generator = new SkillReferenceGenerator();
        var options = new SkillGenerationOptions("frontmatter-cli", "Description used for frontmatter validation", "frontmatter-cli");

        generator.Generate(catalog, _outputDirectory, options);

        var skill = File.ReadAllText(Path.Combine(_outputDirectory, "SKILL.md"));
        var lines = skill.Replace("\r\n", "\n").Split('\n');

        Assert.Equal("---", lines[0]);
        var closingIndex = Array.IndexOf(lines, "---", 1);
        Assert.True(closingIndex > 0, "Expected a closing '---' frontmatter delimiter.");

        var frontmatter = lines[1..closingIndex];
        Assert.Contains(frontmatter, line => line.StartsWith("name: \"", StringComparison.Ordinal) && line.Length > "name: \"\"".Length);
        Assert.Contains(frontmatter, line => line.StartsWith("description: \"", StringComparison.Ordinal) && line.Length > "description: \"\"".Length);
        Assert.Contains(frontmatter, line => line.StartsWith("executable: \"", StringComparison.Ordinal) && line.Length > "executable: \"\"".Length);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(1)]
    public void Generate_and_check_support_the_same_operation_name_in_different_categories(int shardThreshold)
    {
        var catalog = new OperationCatalogBuilder()
            .Add("get", "Gets a country", (string id) => id, options => options.Category = "api country")
            .Add("get", "Gets an order", (int number) => number, options => options.Category = "api order")
            .Build();
        var generator = new SkillReferenceGenerator();
        var options = new SkillGenerationOptions("dupe-cli", "Same names in two categories", "dupe-cli", shardThreshold);

        generator.Generate(catalog, _outputDirectory, options);

        Assert.True(generator.IsCurrent(catalog, _outputDirectory, options));
        var schemas = ReadSchemas(_outputDirectory);
        Assert.Equal(["api country get", "api order get"], schemas.Keys.Order(StringComparer.Ordinal));
        Assert.True(schemas["api country get"].GetProperty("properties").TryGetProperty("id", out _));
        Assert.True(schemas["api order get"].GetProperty("properties").TryGetProperty("number", out _));
    }

    [Fact]
    public void Generate_shards_schemas_per_category_and_check_detects_orphaned_schema_files()
    {
        var catalog = BuildSyntheticCatalog(categoryCount: 3, operationsPerCategory: 10);
        var generator = new SkillReferenceGenerator();
        var options = new SkillGenerationOptions("schema-shard-cli", "Schema sharding probe", "schema-shard-cli");
        var references = Path.Combine(_outputDirectory, "references");
        Directory.CreateDirectory(references);
        File.WriteAllText(Path.Combine(references, "schemas.json"), "{}");

        generator.Generate(catalog, _outputDirectory, options);

        Assert.False(File.Exists(Path.Combine(references, "schemas.json")));
        Assert.Equal(
            ["category0.json", "category1.json", "category2.json"],
            Directory.EnumerateFiles(Path.Combine(references, "schemas")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(30, ReadSchemas(_outputDirectory).Count);
        Assert.Contains("../schemas/category1.json", File.ReadAllText(Path.Combine(references, "commands", "category1.md")));
        Assert.True(generator.IsCurrent(catalog, _outputDirectory, options));

        var orphan = Path.Combine(references, "schemas", "removed.json");
        File.WriteAllText(orphan, "{}");
        Assert.False(generator.IsCurrent(catalog, _outputDirectory, options));
        generator.Generate(catalog, _outputDirectory, options);
        Assert.False(File.Exists(orphan));
        Assert.True(generator.IsCurrent(catalog, _outputDirectory, options));
    }

    private static Dictionary<string, System.Text.Json.JsonElement> ReadSchemas(string outputDirectory)
    {
        var references = Path.Combine(outputDirectory, "references");
        var files = Directory.EnumerateFiles(references, "*.json", SearchOption.AllDirectories);
        var schemas = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            foreach (var property in document.RootElement.EnumerateObject())
            {
                schemas.Add(property.Name, property.Value.Clone());
            }
        }

        return schemas;
    }

    [Fact]
    public void Generate_prints_csharp_type_names_instead_of_clr_names()
    {
        var catalog = OperationCatalog.Discover(typeof(TypedOperations));
        var generator = new SkillReferenceGenerator();

        generator.Generate(catalog, _outputDirectory);

        var skill = File.ReadAllText(Path.Combine(_outputDirectory, "SKILL.md"));
        var commands = File.ReadAllText(Path.Combine(_outputDirectory, "references", "commands.md"));
        Assert.Contains("(int)", commands);
        Assert.Contains("(int?)", commands);
        Assert.Contains("(string[])", commands);
        Assert.DoesNotContain("`1", commands);
        Assert.DoesNotContain("Int32", commands);
        Assert.DoesNotContain("Int32", skill);
    }

    private sealed class TypedOperations
    {
        [AgentOperation("typed", "Typed parameters")]
        public void Typed(int a, int? b, List<string> c)
        {
        }
    }

    private static OperationCatalog BuildSyntheticCatalog(int categoryCount, int operationsPerCategory)
    {
        var builder = new OperationCatalogBuilder();
        for (var categoryIndex = 0; categoryIndex < categoryCount; categoryIndex++)
        {
            var category = categoryCount > 1 ? $"category{categoryIndex}" : null;
            for (var operationIndex = 0; operationIndex < operationsPerCategory; operationIndex++)
            {
                var name = $"category{categoryIndex}-op{operationIndex}";
                builder.Add(name, $"Synthetic operation {operationIndex} in category {categoryIndex}", () => "ok", configure: options =>
                {
                    options.Category = category;
                });
            }
        }

        return builder.Build();
    }

    public void Dispose()
    {
        if (Directory.Exists(_outputDirectory))
        {
            Directory.Delete(_outputDirectory, recursive: true);
        }
    }

    private sealed class ReferenceOperations
    {
        [AgentOperation("greet", "Greets a person")]
        public string Greet(string name) => $"Hello, {name}";
    }

    private sealed class CategorizedOperations
    {
        [AgentOperation("archive", "Archives a project", Category = "projects archived", Examples = ["--id 42"])]
        public string Archive(int id) => $"Archived {id}";
    }

    private static string BuildLargeCatalogDocumentationXml()
    {
        var members = new StringBuilder();
        for (var index = 0; index < 120; index++)
        {
            var id = $"M:DotNetAgentSurface.Core.Tests.Unit.SkillReferenceGeneratorTests.LargeXmlDocumentedOperations.Op{index:000}(System.String)";
            members.Append($"<member name=\"{id}\"><summary>Operation {index} summarises a long but realistic description of what this command does for the caller.</summary><remarks>Remarks for operation {index} describe edge cases, side effects and the expected output in additional detail.</remarks><param name=\"name\">The name of the item that operation {index} acts upon.</param></member>");
        }
        return $"<doc><members>{members}</members></doc>";
    }

    private sealed class LargeXmlDocumentedOperations
    {
        [AgentOperation("op000", Category = "group0")]
        public string Op000(string name) => name;

        [AgentOperation("op001", Category = "group0")]
        public string Op001(string name) => name;

        [AgentOperation("op002", Category = "group0")]
        public string Op002(string name) => name;

        [AgentOperation("op003", Category = "group0")]
        public string Op003(string name) => name;

        [AgentOperation("op004", Category = "group0")]
        public string Op004(string name) => name;

        [AgentOperation("op005", Category = "group0")]
        public string Op005(string name) => name;

        [AgentOperation("op006", Category = "group0")]
        public string Op006(string name) => name;

        [AgentOperation("op007", Category = "group0")]
        public string Op007(string name) => name;

        [AgentOperation("op008", Category = "group0")]
        public string Op008(string name) => name;

        [AgentOperation("op009", Category = "group0")]
        public string Op009(string name) => name;

        [AgentOperation("op010", Category = "group0")]
        public string Op010(string name) => name;

        [AgentOperation("op011", Category = "group0")]
        public string Op011(string name) => name;

        [AgentOperation("op012", Category = "group0")]
        public string Op012(string name) => name;

        [AgentOperation("op013", Category = "group0")]
        public string Op013(string name) => name;

        [AgentOperation("op014", Category = "group0")]
        public string Op014(string name) => name;

        [AgentOperation("op015", Category = "group0")]
        public string Op015(string name) => name;

        [AgentOperation("op016", Category = "group0")]
        public string Op016(string name) => name;

        [AgentOperation("op017", Category = "group0")]
        public string Op017(string name) => name;

        [AgentOperation("op018", Category = "group0")]
        public string Op018(string name) => name;

        [AgentOperation("op019", Category = "group0")]
        public string Op019(string name) => name;

        [AgentOperation("op020", Category = "group1")]
        public string Op020(string name) => name;

        [AgentOperation("op021", Category = "group1")]
        public string Op021(string name) => name;

        [AgentOperation("op022", Category = "group1")]
        public string Op022(string name) => name;

        [AgentOperation("op023", Category = "group1")]
        public string Op023(string name) => name;

        [AgentOperation("op024", Category = "group1")]
        public string Op024(string name) => name;

        [AgentOperation("op025", Category = "group1")]
        public string Op025(string name) => name;

        [AgentOperation("op026", Category = "group1")]
        public string Op026(string name) => name;

        [AgentOperation("op027", Category = "group1")]
        public string Op027(string name) => name;

        [AgentOperation("op028", Category = "group1")]
        public string Op028(string name) => name;

        [AgentOperation("op029", Category = "group1")]
        public string Op029(string name) => name;

        [AgentOperation("op030", Category = "group1")]
        public string Op030(string name) => name;

        [AgentOperation("op031", Category = "group1")]
        public string Op031(string name) => name;

        [AgentOperation("op032", Category = "group1")]
        public string Op032(string name) => name;

        [AgentOperation("op033", Category = "group1")]
        public string Op033(string name) => name;

        [AgentOperation("op034", Category = "group1")]
        public string Op034(string name) => name;

        [AgentOperation("op035", Category = "group1")]
        public string Op035(string name) => name;

        [AgentOperation("op036", Category = "group1")]
        public string Op036(string name) => name;

        [AgentOperation("op037", Category = "group1")]
        public string Op037(string name) => name;

        [AgentOperation("op038", Category = "group1")]
        public string Op038(string name) => name;

        [AgentOperation("op039", Category = "group1")]
        public string Op039(string name) => name;

        [AgentOperation("op040", Category = "group2")]
        public string Op040(string name) => name;

        [AgentOperation("op041", Category = "group2")]
        public string Op041(string name) => name;

        [AgentOperation("op042", Category = "group2")]
        public string Op042(string name) => name;

        [AgentOperation("op043", Category = "group2")]
        public string Op043(string name) => name;

        [AgentOperation("op044", Category = "group2")]
        public string Op044(string name) => name;

        [AgentOperation("op045", Category = "group2")]
        public string Op045(string name) => name;

        [AgentOperation("op046", Category = "group2")]
        public string Op046(string name) => name;

        [AgentOperation("op047", Category = "group2")]
        public string Op047(string name) => name;

        [AgentOperation("op048", Category = "group2")]
        public string Op048(string name) => name;

        [AgentOperation("op049", Category = "group2")]
        public string Op049(string name) => name;

        [AgentOperation("op050", Category = "group2")]
        public string Op050(string name) => name;

        [AgentOperation("op051", Category = "group2")]
        public string Op051(string name) => name;

        [AgentOperation("op052", Category = "group2")]
        public string Op052(string name) => name;

        [AgentOperation("op053", Category = "group2")]
        public string Op053(string name) => name;

        [AgentOperation("op054", Category = "group2")]
        public string Op054(string name) => name;

        [AgentOperation("op055", Category = "group2")]
        public string Op055(string name) => name;

        [AgentOperation("op056", Category = "group2")]
        public string Op056(string name) => name;

        [AgentOperation("op057", Category = "group2")]
        public string Op057(string name) => name;

        [AgentOperation("op058", Category = "group2")]
        public string Op058(string name) => name;

        [AgentOperation("op059", Category = "group2")]
        public string Op059(string name) => name;

        [AgentOperation("op060", Category = "group3")]
        public string Op060(string name) => name;

        [AgentOperation("op061", Category = "group3")]
        public string Op061(string name) => name;

        [AgentOperation("op062", Category = "group3")]
        public string Op062(string name) => name;

        [AgentOperation("op063", Category = "group3")]
        public string Op063(string name) => name;

        [AgentOperation("op064", Category = "group3")]
        public string Op064(string name) => name;

        [AgentOperation("op065", Category = "group3")]
        public string Op065(string name) => name;

        [AgentOperation("op066", Category = "group3")]
        public string Op066(string name) => name;

        [AgentOperation("op067", Category = "group3")]
        public string Op067(string name) => name;

        [AgentOperation("op068", Category = "group3")]
        public string Op068(string name) => name;

        [AgentOperation("op069", Category = "group3")]
        public string Op069(string name) => name;

        [AgentOperation("op070", Category = "group3")]
        public string Op070(string name) => name;

        [AgentOperation("op071", Category = "group3")]
        public string Op071(string name) => name;

        [AgentOperation("op072", Category = "group3")]
        public string Op072(string name) => name;

        [AgentOperation("op073", Category = "group3")]
        public string Op073(string name) => name;

        [AgentOperation("op074", Category = "group3")]
        public string Op074(string name) => name;

        [AgentOperation("op075", Category = "group3")]
        public string Op075(string name) => name;

        [AgentOperation("op076", Category = "group3")]
        public string Op076(string name) => name;

        [AgentOperation("op077", Category = "group3")]
        public string Op077(string name) => name;

        [AgentOperation("op078", Category = "group3")]
        public string Op078(string name) => name;

        [AgentOperation("op079", Category = "group3")]
        public string Op079(string name) => name;

        [AgentOperation("op080", Category = "group4")]
        public string Op080(string name) => name;

        [AgentOperation("op081", Category = "group4")]
        public string Op081(string name) => name;

        [AgentOperation("op082", Category = "group4")]
        public string Op082(string name) => name;

        [AgentOperation("op083", Category = "group4")]
        public string Op083(string name) => name;

        [AgentOperation("op084", Category = "group4")]
        public string Op084(string name) => name;

        [AgentOperation("op085", Category = "group4")]
        public string Op085(string name) => name;

        [AgentOperation("op086", Category = "group4")]
        public string Op086(string name) => name;

        [AgentOperation("op087", Category = "group4")]
        public string Op087(string name) => name;

        [AgentOperation("op088", Category = "group4")]
        public string Op088(string name) => name;

        [AgentOperation("op089", Category = "group4")]
        public string Op089(string name) => name;

        [AgentOperation("op090", Category = "group4")]
        public string Op090(string name) => name;

        [AgentOperation("op091", Category = "group4")]
        public string Op091(string name) => name;

        [AgentOperation("op092", Category = "group4")]
        public string Op092(string name) => name;

        [AgentOperation("op093", Category = "group4")]
        public string Op093(string name) => name;

        [AgentOperation("op094", Category = "group4")]
        public string Op094(string name) => name;

        [AgentOperation("op095", Category = "group4")]
        public string Op095(string name) => name;

        [AgentOperation("op096", Category = "group4")]
        public string Op096(string name) => name;

        [AgentOperation("op097", Category = "group4")]
        public string Op097(string name) => name;

        [AgentOperation("op098", Category = "group4")]
        public string Op098(string name) => name;

        [AgentOperation("op099", Category = "group4")]
        public string Op099(string name) => name;

        [AgentOperation("op100", Category = "group5")]
        public string Op100(string name) => name;

        [AgentOperation("op101", Category = "group5")]
        public string Op101(string name) => name;

        [AgentOperation("op102", Category = "group5")]
        public string Op102(string name) => name;

        [AgentOperation("op103", Category = "group5")]
        public string Op103(string name) => name;

        [AgentOperation("op104", Category = "group5")]
        public string Op104(string name) => name;

        [AgentOperation("op105", Category = "group5")]
        public string Op105(string name) => name;

        [AgentOperation("op106", Category = "group5")]
        public string Op106(string name) => name;

        [AgentOperation("op107", Category = "group5")]
        public string Op107(string name) => name;

        [AgentOperation("op108", Category = "group5")]
        public string Op108(string name) => name;

        [AgentOperation("op109", Category = "group5")]
        public string Op109(string name) => name;

        [AgentOperation("op110", Category = "group5")]
        public string Op110(string name) => name;

        [AgentOperation("op111", Category = "group5")]
        public string Op111(string name) => name;

        [AgentOperation("op112", Category = "group5")]
        public string Op112(string name) => name;

        [AgentOperation("op113", Category = "group5")]
        public string Op113(string name) => name;

        [AgentOperation("op114", Category = "group5")]
        public string Op114(string name) => name;

        [AgentOperation("op115", Category = "group5")]
        public string Op115(string name) => name;

        [AgentOperation("op116", Category = "group5")]
        public string Op116(string name) => name;

        [AgentOperation("op117", Category = "group5")]
        public string Op117(string name) => name;

        [AgentOperation("op118", Category = "group5")]
        public string Op118(string name) => name;

        [AgentOperation("op119", Category = "group5")]
        public string Op119(string name) => name;
    }

    private sealed class XmlDocumentedOperations
    {
        [AgentOperation("greet")]
        public string Greet(string name) => $"Hello, {name}";
    }
}
