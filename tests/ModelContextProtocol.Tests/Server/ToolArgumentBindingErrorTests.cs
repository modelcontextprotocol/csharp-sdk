using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Tests.Server;

public class ToolArgumentBindingErrorTests(ITestOutputHelper testOutputHelper) : ClientServerTestBase(testOutputHelper)
{
    public enum IssueStatus
    {
        Open,
        Closed,
    }

    public sealed class FilterRequest
    {
        public string? Query { get; set; }
        public int Days { get; set; }
    }

    private Exception? _observedFilterException;

    protected override void ConfigureServices(ServiceCollection services, IMcpServerBuilder mcpServerBuilder)
    {
        var enumOptions = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions);
        enumOptions.Converters.Add(new JsonStringEnumConverter());

        var strictOptions = new JsonSerializerOptions(enumOptions)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };

        mcpServerBuilder.WithTools(
        [
            McpServerTool.Create(
                (IssueStatus status, int limit = 10) => $"{status}:{limit}",
                new() { Name = "list_issues", SerializerOptions = enumOptions }),

            McpServerTool.Create(
                (IssueStatus? status = null, int? limit = null) => $"{status}:{limit}",
                new() { Name = "list_issues_nullable", SerializerOptions = enumOptions }),

            McpServerTool.Create(
                (IssueStatus from, IssueStatus to) => $"{from}->{to}",
                new() { Name = "compare_status", SerializerOptions = enumOptions }),

            McpServerTool.Create(
                (Guid id) => id.ToString(),
                new() { Name = "get_by_id" }),

            McpServerTool.Create(
                (FilterRequest filter) => $"{filter.Query}:{filter.Days}",
                new() { Name = "search_items" }),

            McpServerTool.Create(
                (int[] ids) => string.Join(",", ids),
                new() { Name = "get_many" }),

            McpServerTool.Create(
                (IssueStatus status, int limit = 10) => $"{status}:{limit}",
                new() { Name = "list_issues_strict", SerializerOptions = strictOptions }),

            McpServerTool.Create(
                string (IssueStatus status, int limit = 10) => throw new ArgumentException("secret internal detail"),
                new() { Name = "throwing_arg_tool", SerializerOptions = enumOptions }),

            McpServerTool.Create(
                string (IssueStatus status, int limit = 10) => throw new JsonException("secret json detail"),
                new() { Name = "throwing_json_tool", SerializerOptions = enumOptions }),

            McpServerTool.Create(new CustomSchemaAIFunction()),
        ]);

        mcpServerBuilder.Services.Configure<McpServerOptions>(options =>
        {
            options.Filters.Request.CallToolFilters.Add(next => async (request, cancellationToken) =>
            {
                try
                {
                    return await next(request, cancellationToken);
                }
                catch (Exception ex)
                {
                    _observedFilterException = ex;
                    throw;
                }
            });
        });
    }

    private static CancellationTokenSource CreateTimeoutCts()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestConstants.DefaultTimeout);
        return cts;
    }

    [Fact]
    public async Task MissingRequiredArgument_ReturnsActionableError()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues",
            new Dictionary<string, object?> { ["limit"] = 5 },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'list_issues': Missing required argument 'status'.", text);
    }

    [Fact]
    public async Task NoArgumentsProvided_MissingRequiredArgument_ReturnsActionableError()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues",
            arguments: null,
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'list_issues': Missing required argument 'status'.", text);
    }

    [Fact]
    public async Task InvalidEnumArgument_ReturnsExpectedEnumValuesWithoutEchoingInput()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues",
            new Dictionary<string, object?> { ["status"] = "pending" },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'list_issues': Invalid value for argument 'status': expected one of \"Open\", \"Closed\".", text);
        Assert.DoesNotContain("pending", text);
    }

    [Fact]
    public async Task InvalidIntegerArgument_ReturnsExpectedTypeWithoutEchoingInput()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues",
            new Dictionary<string, object?> { ["status"] = "open", ["limit"] = "ten" },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'list_issues': Invalid value for argument 'limit': expected integer.", text);
        Assert.DoesNotContain("ten", text);
    }

    [Fact]
    public async Task ValidCaseInsensitiveEnumArgument_Succeeds()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues",
            new Dictionary<string, object?> { ["status"] = "open", ["limit"] = 5 },
            cancellationToken: cts.Token);

        Assert.NotEqual(true, result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("Open:5", text);
    }

    [Fact]
    public async Task MultipleBindingFailures_ReportsAllViolations()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues",
            new Dictionary<string, object?> { ["limit"] = "ten" },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal(
            "An error occurred invoking 'list_issues': Missing required argument 'status'. Invalid value for argument 'limit': expected integer.",
            text);
    }

    [Fact]
    public async Task IntegerOverflow_ReturnsExpectedIntegerWithoutEchoingValue()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues",
            new Dictionary<string, object?> { ["status"] = "open", ["limit"] = 3_000_000_000L },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'list_issues': Invalid value for argument 'limit': expected integer.", text);
        Assert.DoesNotContain("3000000000", text);
    }

    [Fact]
    public async Task FractionalNumberForInteger_ReturnsExpectedInteger()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues",
            new Dictionary<string, object?> { ["status"] = "open", ["limit"] = 1.5 },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'list_issues': Invalid value for argument 'limit': expected integer.", text);
    }

    [Fact]
    public async Task NullForNonNullableValueType_ReturnsExpectedInteger()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues",
            new Dictionary<string, object?> { ["status"] = "open", ["limit"] = null },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'list_issues': Invalid value for argument 'limit': expected integer.", text);
    }

    [Fact]
    public async Task NullableArguments_NullSucceedsAndInvalidReportsNullableSchema()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var okResult = await client.CallToolAsync(
            "list_issues_nullable",
            new Dictionary<string, object?> { ["status"] = null, ["limit"] = null },
            cancellationToken: cts.Token);
        Assert.NotEqual(true, okResult.IsError);

        var badLimit = await client.CallToolAsync(
            "list_issues_nullable",
            new Dictionary<string, object?> { ["limit"] = "ten" },
            cancellationToken: cts.Token);
        Assert.True(badLimit.IsError);
        var badLimitText = Assert.IsType<TextContentBlock>(Assert.Single(badLimit.Content)).Text;
        Assert.Equal("An error occurred invoking 'list_issues_nullable': Invalid value for argument 'limit': expected integer or null.", badLimitText);

        var badStatus = await client.CallToolAsync(
            "list_issues_nullable",
            new Dictionary<string, object?> { ["status"] = "pending" },
            cancellationToken: cts.Token);
        Assert.True(badStatus.IsError);
        var badStatusText = Assert.IsType<TextContentBlock>(Assert.Single(badStatus.Content)).Text;
        Assert.Equal("An error occurred invoking 'list_issues_nullable': Invalid value for argument 'status': expected one of \"Open\", \"Closed\", or null.", badStatusText);
    }

    [Fact]
    public async Task SharedEnumRef_ResolvesRefAndReportsEnumValues()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "compare_status",
            new Dictionary<string, object?> { ["from"] = "open", ["to"] = "pending" },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'compare_status': Invalid value for argument 'to': expected one of \"Open\", \"Closed\".", text);
    }

    [Fact]
    public async Task InvalidFormattedString_ReportsFormatWithoutEchoingValue()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "get_by_id",
            new Dictionary<string, object?> { ["id"] = "not-a-valid-guid" },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'get_by_id': Invalid value for argument 'id': expected string (format: uuid).", text);
        Assert.DoesNotContain("not-a-valid-guid", text);
    }

    [Fact]
    public async Task InvalidNestedObjectProperty_ReportsPropertyAndExpectedType()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "search_items",
            new Dictionary<string, object?>
            {
                ["filter"] = new Dictionary<string, object?> { ["query"] = "bugs", ["days"] = "ten" },
            },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal(
            "An error occurred invoking 'search_items': Invalid value for argument 'filter': invalid value for property 'days': expected integer.",
            text);
        Assert.DoesNotContain("ten", text);
    }

    [Fact]
    public async Task InvalidArrayElement_ReportsArrayItemType()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "get_many",
            new Dictionary<string, object?> { ["ids"] = new object[] { 1, "two", 3 } },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'get_many': Invalid value for argument 'ids': expected array of integer.", text);
        Assert.DoesNotContain("two", text);
    }

    [Fact]
    public async Task StrictUnmappedMemberHandling_UnknownArgument_ReportsNameOnly()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues_strict",
            new Dictionary<string, object?> { ["status"] = "open", ["unknown_arg"] = "secret-value" },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'list_issues_strict': Unknown argument 'unknown_arg'.", text);
        Assert.DoesNotContain("secret-value", text);
    }

    [Fact]
    public async Task ToolBodyThrowsArgumentException_WithValidArguments_DoesNotLeakExceptionMessage()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "throwing_arg_tool",
            new Dictionary<string, object?> { ["status"] = "open", ["limit"] = 5 },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'throwing_arg_tool'.", text);
        Assert.DoesNotContain("secret internal detail", text);
        Assert.IsType<ArgumentException>(_observedFilterException);
    }

    [Fact]
    public async Task ToolBodyThrowsJsonException_WithValidArguments_DoesNotLeakExceptionMessage()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "throwing_json_tool",
            new Dictionary<string, object?> { ["status"] = "open", ["limit"] = 5 },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("An error occurred invoking 'throwing_json_tool'.", text);
        Assert.DoesNotContain("secret json detail", text);
        Assert.IsType<JsonException>(_observedFilterException);
    }

    [Fact]
    public async Task CallToolFilter_ObservesMcpExceptionForBindingFailure()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var result = await client.CallToolAsync(
            "list_issues",
            new Dictionary<string, object?> { ["status"] = "pending" },
            cancellationToken: cts.Token);

        Assert.True(result.IsError);
        var mcpEx = Assert.IsType<McpException>(_observedFilterException);
        Assert.Equal("Invalid value for argument 'status': expected one of \"Open\", \"Closed\".", mcpEx.Message);
        Assert.NotNull(mcpEx.InnerException);
    }

    [Fact]
    public async Task CustomAIFunctionWithoutUnderlyingMethod_UsesInputSchemaForBindingDiagnostics()
    {
        using var cts = CreateTimeoutCts();
        await using var client = await CreateMcpClientForServer();

        var missingResult = await client.CallToolAsync(
            "custom_fn",
            new Dictionary<string, object?>(),
            cancellationToken: cts.Token);

        Assert.True(missingResult.IsError);
        var missingText = Assert.IsType<TextContentBlock>(Assert.Single(missingResult.Content)).Text;
        Assert.Equal("An error occurred invoking 'custom_fn': Missing required argument 'count'.", missingText);

        var badTypeResult = await client.CallToolAsync(
            "custom_fn",
            new Dictionary<string, object?> { ["count"] = "not-an-int" },
            cancellationToken: cts.Token);

        Assert.True(badTypeResult.IsError);
        var badTypeText = Assert.IsType<TextContentBlock>(Assert.Single(badTypeResult.Content)).Text;
        Assert.Equal("An error occurred invoking 'custom_fn': Invalid value for argument 'count': expected integer.", badTypeText);
    }

    private sealed class CustomSchemaAIFunction : AIFunction
    {
        private static readonly JsonElement s_schema = JsonDocument.Parse("""
            {
                "type": "object",
                "properties": {
                    "count": { "type": "integer" }
                },
                "required": ["count"]
            }
            """).RootElement.Clone();

        public override string Name => "custom_fn";
        public override JsonElement JsonSchema => s_schema;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            if (!arguments.TryGetValue("count", out object? raw) || raw is not JsonElement el || el.ValueKind != JsonValueKind.Number)
            {
                throw new ArgumentException("internal custom error");
            }

            return new ValueTask<object?>($"count={el.GetInt32()}");
        }
    }
}
