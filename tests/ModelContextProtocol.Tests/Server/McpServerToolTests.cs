using Json.Schema;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using Moq;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Xunit.Sdk;

namespace ModelContextProtocol.Tests.Server;

public partial class McpServerToolTests
{
    private static JsonRpcRequest CreateTestJsonRpcRequest()
    {
        return new JsonRpcRequest
        {
            Id = new RequestId("test-id"),
            Method = "test/method",
            Params = null
        };
    }

    public McpServerToolTests()
    {
#if !NET
        Assert.SkipWhen(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "https://github.com/modelcontextprotocol/csharp-sdk/issues/587");
#endif
    }

    [Fact]
    public void Create_InvalidArgs_Throws()
    {
        Assert.Throws<ArgumentNullException>("function", () => McpServerTool.Create((AIFunction)null!));
        Assert.Throws<ArgumentNullException>("method", () => McpServerTool.Create((MethodInfo)null!));
        Assert.Throws<ArgumentNullException>("method", () => McpServerTool.Create((MethodInfo)null!, typeof(object)));
        Assert.Throws<ArgumentNullException>("createTargetFunc", () => McpServerTool.Create(typeof(McpServerToolTests).GetMethod(nameof(Create_InvalidArgs_Throws))!, null!));
        Assert.Throws<ArgumentNullException>("method", () => McpServerTool.Create((Delegate)null!));

        Assert.NotNull(McpServerTool.Create(typeof(DisposableToolType).GetMethod(nameof(DisposableToolType.InstanceMethod))!, new DisposableToolType()));
        Assert.NotNull(McpServerTool.Create(typeof(DisposableToolType).GetMethod(nameof(DisposableToolType.StaticMethod))!));
        Assert.Throws<ArgumentNullException>("target", () => McpServerTool.Create(typeof(DisposableToolType).GetMethod(nameof(DisposableToolType.InstanceMethod))!, target: null!));
    }

    [Fact]
    public async Task SupportsMcpServer()
    {
        Mock<McpServer> mockServer = new();

        McpServerTool tool = McpServerTool.Create((McpServer server) =>
        {
            Assert.Same(mockServer.Object, server);
            return "42";
        });

        Assert.DoesNotContain("server", JsonSerializer.Serialize(tool.ProtocolTool.InputSchema, McpJsonUtilities.DefaultOptions));

        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);
        Assert.Equal("42", (result.Content[0] as TextContentBlock)?.Text);
    }

    [Fact]
    public async Task BindsNestedArgumentPropertiesCaseInsensitively()
    {
        Mock<McpServer> mockServer = new();

        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions);
        options.TypeInfoResolverChain.Add(JsonContext2.Default);
        McpServerTool tool = McpServerTool.Create(
            (WeatherRequest request) => $"{request.Location?.City}/{request.Days}",
            new() { SerializerOptions = options });

        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new()
            {
                Name = "",
                Arguments = new Dictionary<string, JsonElement>
                {
                    ["request"] = JsonDocument.Parse("""{"LOCATION":{"CITY":"Hefei"},"Days":3}""").RootElement,
                },
            }),
            TestContext.Current.CancellationToken);
        Assert.Equal("Hefei/3", (result.Content[0] as TextContentBlock)?.Text);
    }

    public sealed class WeatherRequest
    {
        public WeatherLocation? Location { get; set; }
        public int Days { get; set; }
    }

    public sealed class WeatherLocation
    {
        public string? City { get; set; }
    }

    [Fact]
    public async Task SupportsCtorInjection()
    {
        MyService expectedMyService = new();

        ServiceCollection sc = new();
        sc.AddSingleton(expectedMyService);
        IServiceProvider services = sc.BuildServiceProvider();

        Mock<McpServer> mockServer = new();
        mockServer.SetupGet(s => s.Services).Returns(services);

        MethodInfo? testMethod = typeof(HasCtorWithSpecialParameters).GetMethod(nameof(HasCtorWithSpecialParameters.TestTool));
        Assert.NotNull(testMethod);
        McpServerTool tool = McpServerTool.Create(testMethod, r =>
        {
            Assert.NotNull(r.Services);
            return ActivatorUtilities.CreateInstance(r.Services, typeof(HasCtorWithSpecialParameters));
        }, new() { Services = services });

        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.NotNull(result.Content);
        Assert.Single(result.Content);
        Assert.Equal("True True True True", Assert.IsType<TextContentBlock>(result.Content[0]).Text);
    }

    private sealed class HasCtorWithSpecialParameters
    {
        private readonly MyService _ms;
        private readonly McpServer _server;
        private readonly RequestContext<CallToolRequestParams> _request;
        private readonly IProgress<ProgressNotificationValue> _progress;

        public HasCtorWithSpecialParameters(MyService ms, McpServer server, RequestContext<CallToolRequestParams> request, IProgress<ProgressNotificationValue> progress)
        {
            Assert.NotNull(ms);
            Assert.NotNull(server);
            Assert.NotNull(request);
            Assert.NotNull(progress);

            _ms = ms;
            _server = server;
            _request = request;
            _progress = progress;
        }

        public string TestTool() => $"{_ms is not null} {_server is not null} {_request is not null} {_progress is not null}";
    }

    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public async Task SupportsServiceFromDI(ServiceLifetime injectedArgumentLifetime)
    {
        MyService singletonService = new();

        ServiceCollection sc = new();
        switch (injectedArgumentLifetime)
        {
            case ServiceLifetime.Singleton:
                sc.AddSingleton(singletonService);
                break;

            case ServiceLifetime.Scoped:
                sc.AddScoped(_ => new MyService());
                break;

            case ServiceLifetime.Transient:
                sc.AddTransient(_ => new MyService());
                break;
        }

        sc.AddSingleton(services =>
        {
            return McpServerTool.Create((MyService actualMyService) =>
            {
                Assert.NotNull(actualMyService);
                if (injectedArgumentLifetime == ServiceLifetime.Singleton)
                {
                    Assert.Same(singletonService, actualMyService);
                }

                return "42";
            }, new() { Services = services });
        });

        IServiceProvider services = sc.BuildServiceProvider();

        McpServerTool tool = services.GetRequiredService<McpServerTool>();

        Assert.DoesNotContain("actualMyService", JsonSerializer.Serialize(tool.ProtocolTool.InputSchema, McpJsonUtilities.DefaultOptions));

        Mock<McpServer> mockServer = new();

        var ex = await Assert.ThrowsAsync<ArgumentException>(async () => await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken));

        mockServer.SetupGet(s => s.Services).Returns(services);

        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }) { Services = services },
            TestContext.Current.CancellationToken);
        Assert.Equal("42", (result.Content[0] as TextContentBlock)?.Text);
    }

    [Fact]
    public async Task SupportsOptionalServiceFromDI()
    {
        MyService expectedMyService = new();

        ServiceCollection sc = new();
        sc.AddSingleton(expectedMyService);
        IServiceProvider services = sc.BuildServiceProvider();

        McpServerTool tool = McpServerTool.Create((MyService? actualMyService = null) =>
        {
            Assert.Null(actualMyService);
            return "42";
        }, new() { Services = services });

        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(new Mock<McpServer>().Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);
        Assert.Equal("42", (result.Content[0] as TextContentBlock)?.Text);
    }

    [Fact]
    public async Task SupportsDisposingInstantiatedDisposableTargets()
    {
        McpServerToolCreateOptions options = new() { SerializerOptions = JsonContext2.Default.Options };
        McpServerTool tool1 = McpServerTool.Create(
            typeof(DisposableToolType).GetMethod(nameof(DisposableToolType.InstanceMethod))!,
            _ => new DisposableToolType(),
            options);

        var result = await tool1.InvokeAsync(
            new RequestContext<CallToolRequestParams>(new Mock<McpServer>().Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);
        Assert.Equal("""{"disposals":1}""", (result.Content[0] as TextContentBlock)?.Text);
    }

    [Fact]
    public async Task SupportsAsyncDisposingInstantiatedAsyncDisposableTargets()
    {
        McpServerToolCreateOptions options = new() { SerializerOptions = JsonContext2.Default.Options };
        McpServerTool tool1 = McpServerTool.Create(
            typeof(AsyncDisposableToolType).GetMethod(nameof(AsyncDisposableToolType.InstanceMethod))!,
            _ => new AsyncDisposableToolType(),
            options);

        var result = await tool1.InvokeAsync(
            new RequestContext<CallToolRequestParams>(new Mock<McpServer>().Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);
        Assert.Equal("""{"asyncDisposals":1}""", (result.Content[0] as TextContentBlock)?.Text);
    }

    [Fact]
    public async Task SupportsAsyncDisposingInstantiatedAsyncDisposableAndDisposableTargets()
    {
        ServiceCollection sc = new();
        sc.AddSingleton<MyService>();
        IServiceProvider services = sc.BuildServiceProvider();

        McpServerToolCreateOptions options = new() { SerializerOptions = JsonContext2.Default.Options };
        McpServerTool tool1 = McpServerTool.Create(
            typeof(AsyncDisposableAndDisposableToolType).GetMethod(nameof(AsyncDisposableAndDisposableToolType.InstanceMethod))!,
            static r => ActivatorUtilities.CreateInstance(r.Services!, typeof(AsyncDisposableAndDisposableToolType)),
            options);

        var result = await tool1.InvokeAsync(
            new RequestContext<CallToolRequestParams>(new Mock<McpServer>().Object, CreateTestJsonRpcRequest(), new() { Name = "" }) { Services = services },
            TestContext.Current.CancellationToken);
        Assert.Equal("""{"asyncDisposals":1,"disposals":0}""", (result.Content[0] as TextContentBlock)?.Text);
    }


    [Fact]
    public async Task CanReturnCollectionOfAIContent()
    {
        Mock<McpServer> mockServer = new();
        McpServerTool tool = McpServerTool.Create((McpServer server) =>
        {
            Assert.Same(mockServer.Object, server);
            return new List<AIContent> {
                new TextContent("text"),
                new DataContent("data:image/png;base64,1234"),
                new DataContent("data:audio/wav;base64,1234")
            };
        }, new() { SerializerOptions = JsonContext2.Default.Options });

        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Content.Count);

        Assert.Equal("text", (result.Content[0] as TextContentBlock)?.Text);

        Assert.Equal("1234", System.Text.Encoding.UTF8.GetString((result.Content[1] as ImageContentBlock)?.Data.ToArray() ?? []));
        Assert.Equal("image/png", (result.Content[1] as ImageContentBlock)?.MimeType);

        Assert.Equal("1234", System.Text.Encoding.UTF8.GetString((result.Content[2] as AudioContentBlock)?.Data.ToArray() ?? []));
        Assert.Equal("audio/wav", (result.Content[2] as AudioContentBlock)?.MimeType);
    }

    [Theory]
    [InlineData("text", "text")]
    [InlineData("data:image/png;base64,1234", "image")]
    [InlineData("data:audio/wav;base64,1234", "audio")]
    public async Task CanReturnSingleAIContent(string data, string type)
    {
        Mock<McpServer> mockServer = new();
        McpServerTool tool = McpServerTool.Create((McpServer server) =>
        {
            Assert.Same(mockServer.Object, server);
            return type switch
            {
                "text" => (AIContent)new TextContent(data),
                "image" => new DataContent(data),
                "audio" => new DataContent(data),
                _ => throw new ArgumentException("Invalid type")
            };
        });

        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);

        Assert.Single(result.Content);
        Assert.Equal(type, result.Content[0].Type);

        if (result.Content[0] is TextContentBlock tc)
        {
            Assert.Equal(data, tc.Text);
        }
        else if (result.Content[0] is ImageContentBlock ic)
        {
            Assert.Equal(data.Split(',').Last(), System.Text.Encoding.UTF8.GetString(ic.Data.ToArray()));
            Assert.Equal("image/png", ic.MimeType);
        }
        else if (result.Content[0] is AudioContentBlock ac)
        {
            Assert.Equal(data.Split(',').Last(), System.Text.Encoding.UTF8.GetString(ac.Data.ToArray()));
            Assert.Equal("audio/wav", ac.MimeType);
        }
        else
        {
            throw new XunitException($"Unexpected content type: {result.Content[0].GetType()}");
        }
    }

    [Fact]
    public async Task CanReturnNullAIContent()
    {
        Mock<McpServer> mockServer = new();
        McpServerTool tool = McpServerTool.Create((McpServer server) =>
        {
            Assert.Same(mockServer.Object, server);
            return (string?)null;
        });
        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);
        Assert.Empty(result.Content);
    }

    [Fact]
    public async Task CanReturnString()
    {
        Mock<McpServer> mockServer = new();
        McpServerTool tool = McpServerTool.Create((McpServer server) =>
        {
            Assert.Same(mockServer.Object, server);
            return "42";
        });
        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);
        Assert.Single(result.Content);
        Assert.Equal("42", Assert.IsType<TextContentBlock>(result.Content[0]).Text);
    }

    [Fact]
    public async Task CanReturnCollectionOfStrings()
    {
        Mock<McpServer> mockServer = new();
        McpServerTool tool = McpServerTool.Create((McpServer server) =>
        {
            Assert.Same(mockServer.Object, server);
            return new List<string> { "42", "43" };
        }, new() { SerializerOptions = JsonContext2.Default.Options });
        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);
        Assert.Single(result.Content);
        Assert.Equal("""["42","43"]""", Assert.IsType<TextContentBlock>(result.Content[0]).Text);
    }

    [Fact]
    public async Task CanReturnMcpContent()
    {
        Mock<McpServer> mockServer = new();
        McpServerTool tool = McpServerTool.Create((McpServer server) =>
        {
            Assert.Same(mockServer.Object, server);
            return new TextContentBlock { Text = "42" };
        });
        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);
        Assert.Single(result.Content);
        Assert.Equal("42", Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        Assert.Equal("text", result.Content[0].Type);
    }

    [Fact]
    public async Task CanReturnCollectionOfMcpContent()
    {
        Mock<McpServer> mockServer = new();
        McpServerTool tool = McpServerTool.Create((McpServer server) =>
        {
            Assert.Same(mockServer.Object, server);
            return (IList<ContentBlock>)
            [
                new TextContentBlock { Text = "42" },
                ImageContentBlock.FromBytes((byte[])[1, 2, 3, 4], "image/png")
            ];
        });
        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Content.Count);
        Assert.Equal("42", Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        Assert.Equal((byte[])[1, 2, 3, 4], Assert.IsType<ImageContentBlock>(result.Content[1]).DecodedData.ToArray());
        Assert.Equal("image/png", Assert.IsType<ImageContentBlock>(result.Content[1]).MimeType);
    }

    [Fact]
    public async Task CanReturnCallToolResult()
    {
        CallToolResult response = new()
        {
            Content = [new TextContentBlock { Text = "text" }, ImageContentBlock.FromBytes((byte[])[1, 2, 3, 4], "image/png")]
        };

        Mock<McpServer> mockServer = new();
        McpServerTool tool = McpServerTool.Create((McpServer server) =>
        {
            Assert.Same(mockServer.Object, server);
            return response;
        });
        var result = await tool.InvokeAsync(
            new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new() { Name = "" }),
            TestContext.Current.CancellationToken);

        Assert.Same(response, result);

        Assert.Equal(2, result.Content.Count);
        Assert.Equal("text", Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        Assert.Equal((byte[])[1, 2, 3, 4], Assert.IsType<ImageContentBlock>(result.Content[1]).DecodedData.ToArray());
    }

    [Fact]
    public async Task SupportsSchemaCreateOptions()
    {
        AIJsonSchemaCreateOptions schemaCreateOptions = new()
        {
            TransformSchemaNode = (context, node) =>
            {
                node["text"] = "1234";
                return node;
            },
        };

        McpServerTool tool = McpServerTool.Create((int num, string str) =>
        {
            return "42";
        }, new() { SchemaCreateOptions = schemaCreateOptions });

        Assert.All(
            tool.ProtocolTool.InputSchema.GetProperty("properties").EnumerateObject(),
            x => Assert.True(x.Value.TryGetProperty("text", out JsonElement value) && value.ToString() == "1234")
        );
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task StructuredOutput_GeneratedSchema_PreservesRequiredNulls(string protocolVersion)
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder("42", null),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(protocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.False(result.StructuredContent.Value.TryGetProperty("optional", out _));
        Assert.DoesNotContain("\"note\"", Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_DefaultOptions_PreservesRequiredNulls()
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions);
        if (!JsonSerializer.IsReflectionEnabledByDefault)
        {
            options.TypeInfoResolverChain.Insert(0, JsonContext2.Default);
        }

        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder("42", null),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_GeneratedSchema_PreservesNullsAlongsideEmptyObject()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedWithEmpty("42", null, new()),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Object, result.StructuredContent.Value.GetProperty("extra").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_GeneratedSchema_PreservesRecursiveRequiredNulls()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedRecursive("42", null, null),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("next").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Theory]
    [InlineData("#")]
    [InlineData("")]
    public async Task StructuredOutput_GeneratedSchema_PreservesRequiredNullsForRootReference(string reference)
    {
        AIJsonSchemaCreateOptions schemaOptions = new()
        {
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj &&
                    obj["properties"] is JsonObject properties &&
                    properties.ContainsKey("next"))
                {
                    properties["next"] = new JsonObject { ["$ref"] = reference };
                }

                return node;
            },
        };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedRecursive("root", null, new ScopedRecursive("child", null, null)),
            new()
            {
                UseStructuredContent = true,
                SerializerOptions = ScopedOutputSerializerOptions(),
                SchemaCreateOptions = schemaOptions,
            });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("next").GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task StructuredOutput_GeneratedSchema_WithNoOpSchemaOptions_PreservesRequiredNulls()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder("42", null),
            new()
            {
                UseStructuredContent = true,
                SerializerOptions = ScopedOutputSerializerOptions(),
                SchemaCreateOptions = new AIJsonSchemaCreateOptions(),
            });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_GeneratedSchema_PreservesRequiredNullsForAsyncReturnTypes()
    {
        Func<Task<ScopedOrder>> task = static () => Task.FromResult(new ScopedOrder("42", null));
        McpServerTool taskTool = McpServerTool.Create(
            task,
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });
        CallToolResult taskResult = await taskTool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Func<ValueTask<ScopedOrder>> valueTask = static () => new(new ScopedOrder("43", null));
        McpServerTool valueTaskTool = McpServerTool.Create(
            valueTask,
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });
        CallToolResult valueTaskResult = await valueTaskTool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(taskResult.StructuredContent);
        Assert.Equal(JsonValueKind.Null, taskResult.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.NotNull(valueTaskResult.StructuredContent);
        Assert.Equal(JsonValueKind.Null, valueTaskResult.StructuredContent.Value.GetProperty("note").ValueKind);
        AssertMatchesJsonSchema(taskTool.ProtocolTool.OutputSchema!.Value, taskResult.StructuredContent);
        AssertMatchesJsonSchema(valueTaskTool.ProtocolTool.OutputSchema!.Value, valueTaskResult.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_GeneratedSchema_PreservesNonNullValues()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder("42", "hello"),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal("hello", result.StructuredContent.Value.GetProperty("note").GetString());
        Assert.False(result.StructuredContent.Value.TryGetProperty("optional", out _));
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_GeneratedSchema_PreservesNestedRequiredNulls()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedEnvelope(new ScopedParcel { Id = "42", Label = null }),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("parcel").GetProperty("label").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_GeneratedSchema_PreservesNestedAndSiblingRequiredNulls()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedMultipleNested(
                null,
                new ScopedParcel { Id = "first", Label = null },
                new ScopedParcel { Id = "second", Label = null }),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("first").GetProperty("label").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("second").GetProperty("label").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_GeneratedSchema_PreservesRequiredNullsInArrays()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder[] { new("42", null) },
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value[0].GetProperty("note").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_GeneratedSchema_PreservesRequiredNullsInDictionaries()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new Dictionary<string, ScopedOrder> { ["first"] = new("42", null) },
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("first").GetProperty("note").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_ExplicitSchema_DoesNotChangeOmittedNulls()
    {
        using JsonDocument schema = JsonDocument.Parse("""{"type":"object","properties":{"note":{"type":"string"}}}""");
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder("42", null),
            new() { UseStructuredContent = true, OutputSchema = schema.RootElement.Clone(), SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.False(result.StructuredContent.Value.TryGetProperty("note", out _));
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_SourceGeneratedMetadata_PreservesRequiredNulls()
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions) { TypeInfoResolver = JsonContext2.Default };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder("42", null),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.False(result.StructuredContent.Value.TryGetProperty("optional", out _));
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_ExplicitAIFunction_DoesNotChangeOmittedNulls()
    {
        AIFunction function = AIFunctionFactory.Create(
            (Func<ScopedOrder>)(() => new ScopedOrder("42", null)),
            new AIFunctionFactoryOptions { SerializerOptions = ScopedOutputSerializerOptions() });
        McpServerTool tool = McpServerTool.Create(function, new() { UseStructuredContent = true });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.False(result.StructuredContent.Value.TryGetProperty("note", out _));
    }

    [Fact]
    public async Task StructuredOutput_CustomTypeInfoResolver_DoesNotBreakSerialization()
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions) { TypeInfoResolver = new ScopedStrictResolver() };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder("42", "not-null"),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal("not-null", result.StructuredContent.Value.GetProperty("note").GetString());
    }

    [Fact]
    public async Task StructuredOutput_DefaultResolverModifier_IsNotWrapped()
    {
        DefaultJsonTypeInfoResolver resolver = new();
        resolver.Modifiers.Add(typeInfo =>
        {
            if (typeInfo.Type == typeof(ScopedOrder) && !ReferenceEquals(typeInfo.Options.TypeInfoResolver, resolver))
            {
                throw new InvalidOperationException("The configured resolver was replaced.");
            }
        });
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions) { TypeInfoResolver = resolver };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder("42", null),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.Null(result.IsError);
        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task StructuredOutput_DefaultResolverSubclass_IsNotWrapped()
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions)
        {
            TypeInfoResolver = new ScopedStrictDefaultResolver(),
        };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder("42", null),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.Null(result.IsError);
        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task StructuredOutput_RuntimeDerivedType_PreservesRequiredNulls()
    {
        McpServerTool tool = McpServerTool.Create(
            (Func<ScopedBaseOrder>)(static () => new ScopedDerivedOrder { Id = "42", Note = null }),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_RuntimeDerivedType_UsesDerivedPlanWhenBasePlanIsUnavailable()
    {
        DefaultJsonTypeInfoResolver resolver = new();
        resolver.Modifiers.Add(typeInfo =>
        {
            if (typeInfo.Type == typeof(ScopedBaseOrder))
            {
                typeInfo.Properties.Single(property => property.Name == "note").ShouldSerialize = static (_, _) => false;
            }
        });
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions) { TypeInfoResolver = resolver };
        ScopedDerivedOrder value = new() { Id = "42", Note = "present" };
        JsonElement ordinary = JsonSerializer.SerializeToElement(value, options.GetTypeInfo(typeof(object)));
        Assert.Equal("present", ordinary.GetProperty("note").GetString());
        value = new ScopedDerivedOrder { Id = "42", Note = null };

        McpServerTool tool = McpServerTool.Create(
            (Func<ScopedBaseOrder>)(() => value),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_RuntimeDerivedCustomBehavior_IsNotOverridden()
    {
        McpServerTool tool = McpServerTool.Create(
            (Func<ScopedBaseEnvelope>)(static () => new ScopedDerivedEnvelope
            {
                Normal = new() { Id = "normal", Label = null },
                Arbitrary = new ScopedParcel { Id = "opaque", Label = null },
                Custom = new ScopedParcel { Id = "converter", Label = null },
            }),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("normal").GetProperty("label").ValueKind);
        Assert.False(result.StructuredContent.Value.GetProperty("arbitrary").TryGetProperty("label", out _));
        Assert.Equal("omitted", result.StructuredContent.Value.GetProperty("custom").GetString());
    }

    [Fact]
    public async Task StructuredOutput_RuntimeDerivedScalarConverter_DoesNotObservePatches()
    {
        McpServerTool tool = McpServerTool.Create(
            (Func<ScopedBaseEnvelope>)(static () => new ScopedDerivedScalarConverter
            {
                Normal = new() { Id = "normal", Label = null },
            }),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("normal").GetProperty("label").ValueKind);
        Assert.Equal("omitted", result.StructuredContent.Value.GetProperty("extra").GetString());
    }

    [Fact]
    public async Task StructuredOutput_AlternatingRuntimeDerivedTypes_PreservesRequiredNulls()
    {
        int next = 0;
        Func<ScopedBaseOrder> method = () => next++ % 2 == 0
            ? new ScopedDerivedOrder { Id = "42", Note = null }
            : new ScopedOtherDerivedOrder { Id = "43", Note = null };
        McpServerTool tool = McpServerTool.Create(
            method,
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        for (int i = 0; i < 8; i++)
        {
            CallToolResult result = await tool.InvokeAsync(
                CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

            Assert.NotNull(result.StructuredContent);
            Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        }
    }

    [Fact]
    public async Task StructuredOutput_IgnoredOpaqueProperty_DoesNotDisableRecovery()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedIgnoredOpaque("42", null),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.False(result.StructuredContent.Value.TryGetProperty("arbitrary", out _));
    }

    [Fact]
    public async Task StructuredOutput_ExtensionData_RepairsSchemaMembersWithoutChangingExtensionValues()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedExtensionEnvelope
            {
                Normal = new() { Id = "normal", Label = null },
                Additional = new Dictionary<string, object?>
                {
                    ["arbitrary"] = new ScopedParcel { Id = "opaque", Label = null },
                },
            },
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("normal").GetProperty("label").ValueKind);
        Assert.False(result.StructuredContent.Value.GetProperty("arbitrary").TryGetProperty("label", out _));
    }

    [Fact]
    public async Task StructuredOutput_NullableEnum_PreservesRequiredNull()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedEnumOrder(null),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("status").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_IgnoreReadOnlyFields_DoesNotIgnoreReadOnlyProperties()
    {
        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.IgnoreReadOnlyFields = true;
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedReadOnlyOrder(null),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
    }

    [Theory]
    [InlineData("present", true, false, false)]
    [InlineData(null, true, false, false)]
    [InlineData(null, false, false, true)]
    [InlineData("present", false, true, true)]
    [InlineData(null, false, true, false)]
    public async Task StructuredOutput_SourceGeneratedReadOnlyFieldWithoutMemberInfo_IsConservative(
        string? note, bool ignoreFields, bool ignoreProperties, bool expectedProperty)
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions)
        {
            TypeInfoResolver = ScopedReadOnlyFieldsContext.Default.WithAddedModifier(static typeInfo =>
            {
                if (typeInfo.Type == typeof(ScopedReadOnlyScalarField))
                {
                    typeInfo.Properties.Single(p => p.Name == "note").AttributeProvider = null;
                }
            }),
            IncludeFields = true,
            IgnoreReadOnlyFields = ignoreFields,
            IgnoreReadOnlyProperties = ignoreProperties,
        };
        ScopedReadOnlyScalarField value = new(note);
        McpServerTool tool = McpServerTool.Create(
            () => value,
            new() { UseStructuredContent = true, SerializerOptions = options });

        JsonElement ordinary = JsonSerializer.SerializeToElement(value, options.GetTypeInfo(typeof(ScopedReadOnlyScalarField)));
        Assert.Equal(!ignoreFields && note is not null, ordinary.TryGetProperty("note", out _));
        Assert.Null(options.GetTypeInfo(typeof(ScopedReadOnlyScalarField)).Properties.Single(p => p.Name == "note").AttributeProvider);
        Assert.Contains(tool.ProtocolTool.OutputSchema!.Value.GetProperty("required").EnumerateArray(),
            static item => item.ValueEquals("note"));

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(expectedProperty, result.StructuredContent.Value.TryGetProperty("note", out JsonElement actual));
        if (expectedProperty)
        {
            Assert.Equal(note is null ? JsonValueKind.Null : JsonValueKind.String, actual.ValueKind);
        }
    }

    [Fact]
    public async Task StructuredOutput_SourceGeneratedReadOnlyCollectionWithoutMemberInfo_PreservesRequiredNull()
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions)
        {
            TypeInfoResolver = ScopedReadOnlyFieldsContext.Default.WithAddedModifier(static typeInfo =>
            {
                if (typeInfo.Type == typeof(ScopedReadOnlyCollectionField))
                {
                    typeInfo.Properties.Single(p => p.Name == "items").AttributeProvider = null;
                }
            }),
            IncludeFields = true,
            IgnoreReadOnlyFields = true,
            IgnoreReadOnlyProperties = true,
        };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedReadOnlyCollectionField(null),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("items").ValueKind);
    }

    [Fact]
    public async Task StructuredOutput_IgnoreReadOnlyFields_PreservesRequiredNullCollection()
    {
        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.IncludeFields = true;
        options.IgnoreReadOnlyFields = true;
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedReadOnlyCollectionField(null),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("items").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_IgnoreReadOnlyProperties_PreservesRequiredNullCollection()
    {
        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.IgnoreReadOnlyProperties = true;
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedReadOnlyCollection(null),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("items").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_RequiredNull_DoesNotReadGetterAgain()
    {
        ScopedCounting value = new() { Note = null };
        McpServerTool tool = McpServerTool.Create(
            () => value,
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.Equal(2, value.Reads);
    }

    [Fact]
    public async Task StructuredOutput_KeepNulls_RespectsSerializerOptions()
    {
        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOrder("42", null),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("optional").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuredOutput_ExplicitIgnoreAndConverter_AreNotOverridden(bool sourceGenerated)
    {
        JsonSerializerOptions options = sourceGenerated
            ? new(McpJsonUtilities.DefaultOptions) { TypeInfoResolver = JsonContext2.Default }
            : ScopedOutputSerializerOptions();
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOverrides { Ignore = null, Converted = null, Change = null },
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("change").ValueKind);
        Assert.False(result.StructuredContent.Value.TryGetProperty("ignore", out _));
        Assert.False(result.StructuredContent.Value.TryGetProperty("converted", out _));
    }

    [Fact]
    public async Task StructuredOutput_RootObjectConverter_IsNotOverridden()
    {
        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.Converters.Add(new ScopedObjectConverter());
        McpServerTool tool = McpServerTool.Create(
            (Func<ScopedBaseOrder>)(static () => new ScopedDerivedOrder { Id = "42", Note = null }),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal("custom", result.StructuredContent.Value.GetProperty("id").GetString());
        Assert.False(result.StructuredContent.Value.TryGetProperty("note", out _));
    }

    [Fact]
    public async Task StructuredOutput_RequiredNullsWithBooleanTrueSchemas_AreRestored()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedBooleanSchemaOutput(null, null, null),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        JsonElement schema = tool.ProtocolTool.OutputSchema!.Value;
        JsonElement properties = schema.GetProperty("properties");
        Assert.Equal(JsonValueKind.True, properties.GetProperty("arbitrary").ValueKind);
        Assert.Equal(JsonValueKind.True, properties.GetProperty("element").ValueKind);
        Assert.Equal(JsonValueKind.True, properties.GetProperty("node").ValueKind);

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("arbitrary").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("element").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("node").ValueKind);
    }

    [Fact]
    public async Task StructuredOutput_ExtensionDataDuplicateProperties_ArePreservedWhileRepairing()
    {
        using JsonDocument extensionValue = JsonDocument.Parse("\"extension\"");
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedDuplicateExtension
            {
                Id = "model",
                Note = null,
                Additional = new Dictionary<string, JsonElement> { ["id"] = extensionValue.RootElement.Clone() },
            },
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(2, result.StructuredContent.Value.EnumerateObject().Count(static property => property.Name == "id"));
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task StructuredOutput_UsesConfiguredMaxDepthWhenRepairing()
    {
        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.MaxDepth = 128;
        object deepValue = "leaf";
        for (int i = 0; i < 70; i++)
        {
            deepValue = new object?[] { deepValue };
        }

        McpServerTool tool = McpServerTool.Create(
            () => new ScopedDeepOutput(null, deepValue),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        JsonElement nested = result.StructuredContent.Value.GetProperty("deep");
        for (int i = 0; i < 70; i++)
        {
            nested = nested[0];
        }

        Assert.Equal("leaf", nested.GetString());
    }

    [Fact]
    public async Task StructuredOutput_RepairsRequiredNullsWithinSerializerDepth()
    {
        ScopedDeepRecursive value = new() { Note = null, Next = null };
        for (int i = 0; i < 40; i++)
        {
            value = new ScopedDeepRecursive { Note = "present", Next = value };
        }

        McpServerTool tool = McpServerTool.Create(
            () => value,
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        JsonElement nested = result.StructuredContent.Value;
        while (nested.TryGetProperty("next", out JsonElement next) && next.ValueKind == JsonValueKind.Object)
        {
            nested = next;
        }

        Assert.Equal(JsonValueKind.Null, nested.GetProperty("note").ValueKind);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema!.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_DeepRecoveryDoesNotOverflowTheCallStack()
    {
        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.MaxDepth = 4096;

        ScopedDeepRecursive nested = new() { Note = null, Next = null };
        for (int i = 0; i < 1100; i++)
        {
            nested = new ScopedDeepRecursive { Note = "present", Next = nested };
        }

        McpServerTool tool = McpServerTool.Create(
            () => nested,
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        JsonElement current = result.StructuredContent.Value;
        int depth = 0;
        while (current.TryGetProperty("next", out JsonElement next) && next.ValueKind == JsonValueKind.Object)
        {
            current = next;
            depth++;
        }

        Assert.Equal(1100, depth);
        Assert.Equal(JsonValueKind.Null, current.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, current.GetProperty("next").ValueKind);
    }

    [Fact]
    public async Task StructuredOutput_WideTypesDoNotExhaustRecoveryPlan()
    {
        const int precedingProperties = 1030;
        DefaultJsonTypeInfoResolver resolver = new();
        resolver.Modifiers.Add(typeInfo =>
        {
            if (typeInfo.Type != typeof(ScopedWideOutput))
            {
                return;
            }

            JsonPropertyInfo child = typeInfo.Properties.Single(property => property.Name == "child");
            typeInfo.Properties.Remove(child);
            for (int i = 0; i < precedingProperties; i++)
            {
                JsonPropertyInfo property = typeInfo.CreateJsonPropertyInfo(typeof(string), $"p{i}");
                property.Get = static _ => "value";
                typeInfo.Properties.Add(property);
            }

            typeInfo.Properties.Add(child);
        });

        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.TypeInfoResolver = resolver;
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedWideOutput { Child = new() { Note = null } },
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("child").GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task StructuredOutput_EncodedLocalReferenceSeparatorPreservesRequiredNull()
    {
        AIJsonSchemaCreateOptions schemaOptions = new()
        {
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj &&
                    obj["properties"] is JsonObject properties &&
                    properties.ContainsKey("note"))
                {
                    properties["note"] = JsonNode.Parse("""{"$ref":"#%2F$defs%2Fvalue"}""");
                    obj["$defs"] = JsonNode.Parse("""{"value":{"type":["string","null"]}}""");
                }

                return node;
            },
        };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedReferenceOutput(null),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions(), SchemaCreateOptions = schemaOptions });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StructuredOutput_EncodedLocalReferenceUsesUriDecodedPointer(bool allowsNull)
    {
        AIJsonSchemaCreateOptions schemaOptions = new()
        {
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj &&
                    obj["properties"] is JsonObject properties &&
                    properties.ContainsKey("note"))
                {
                    properties["note"] = JsonNode.Parse("""{"$ref":"#/$defs/a%2F$defs%2Fb"}""");
                    obj["$defs"] = JsonNode.Parse(allowsNull
                        ? """{"a":{"$defs":{"b":{"type":["string","null"]}}},"a/$defs/b":{"type":"string"}}"""
                        : """{"a":{"$defs":{"b":{"type":"string"}}},"a/$defs/b":{"type":["string","null"]}}""");
                }

                return node;
            },
        };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedReferenceOutput(null),
            new()
            {
                UseStructuredContent = true,
                SerializerOptions = ScopedOutputSerializerOptions(),
                SchemaCreateOptions = schemaOptions,
            });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(allowsNull, result.StructuredContent.Value.TryGetProperty("note", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuredOutput_ReferencesToBooleanSchemasDoNotDisableSiblingRecovery(bool allowsNull)
    {
        AIJsonSchemaCreateOptions schemaOptions = new()
        {
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj && obj["properties"] is JsonObject properties && properties.ContainsKey("change"))
                {
                    obj["$defs"] = new JsonObject { ["value"] = JsonValue.Create(allowsNull) };
                    properties["note"] = new JsonObject { ["$ref"] = "#/$defs/value" };
                }

                return node;
            },
        };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedPredicate(null, null),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions(), SchemaCreateOptions = schemaOptions });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(allowsNull, result.StructuredContent.Value.TryGetProperty("note", out _));
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("change").ValueKind);
    }

    [Fact]
    public async Task StructuredOutput_FollowsReferenceChainsForNestedRecovery()
    {
        AIJsonSchemaCreateOptions schemaOptions = new()
        {
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj && obj["properties"] is JsonObject properties && properties["nested"] is { } nested)
                {
                    JsonObject definitions = obj["$defs"] as JsonObject ?? new();
                    definitions["alias"] = new JsonObject { ["$ref"] = "#/$defs/nestedSchema" };
                    definitions["nestedSchema"] = nested.DeepClone();
                    obj["$defs"] = definitions;
                    properties["nested"] = new JsonObject { ["$ref"] = "#/$defs/alias" };
                }

                return node;
            },
        };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedReferenceEnvelope(new ScopedReferenceOutput(null)),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions(), SchemaCreateOptions = schemaOptions });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("nested").GetProperty("note").ValueKind);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 4096)]
    [InlineData(true, 4096)]
    public async Task StructuredOutput_LongReferenceChainDoesNotOverflowTheCallStack(bool cyclic, int maxDepth)
    {
        AIJsonSchemaCreateOptions schemaOptions = new()
        {
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj && obj["properties"] is JsonObject properties && properties.ContainsKey("note"))
                {
                    JsonObject definitions = [];
                    for (int i = 0; i < 600; i++)
                    {
                        definitions[$"r{i}"] = new JsonObject { ["$ref"] = $"#/$defs/r{i + 1}" };
                    }

                    definitions["r600"] = cyclic
                        ? new JsonObject { ["$ref"] = "#/$defs/r0" }
                        : JsonNode.Parse("""{"type":["string","null"]}""");
                    obj["$defs"] = definitions;
                    properties["note"] = new JsonObject { ["$ref"] = "#/$defs/r0" };
                }

                return node;
            },
        };
        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.MaxDepth = maxDepth;
        TaskCompletionSource<McpServerTool> created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            try
            {
                created.SetResult(McpServerTool.Create(
                    () => new ScopedReferenceOutput(null),
                    new() { UseStructuredContent = true, SerializerOptions = options, SchemaCreateOptions = schemaOptions }));
            }
            catch (Exception exception)
            {
                created.SetException(exception);
            }
        }, 256 * 1024)
        { IsBackground = true };
        thread.Start();

        McpServerTool tool = await created.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(!cyclic, result.StructuredContent.Value.TryGetProperty("note", out JsonElement note));
        if (!cyclic)
        {
            Assert.Equal(JsonValueKind.Null, note.ValueKind);
        }
    }

    [Fact]
    public async Task StructuredOutput_DeepReferencePlanDoesNotOverflowTheCallStack()
    {
        AIJsonSchemaCreateOptions schemaOptions = new()
        {
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj && obj["properties"] is JsonObject properties && properties.ContainsKey("next"))
                {
                    JsonObject definitions = [];
                    for (int i = 0; i < 600; i++)
                    {
                        definitions[$"r{i}"] = new JsonObject
                        {
                            ["type"] = new JsonArray("object", "null"),
                            ["properties"] = new JsonObject
                            {
                                ["note"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                                ["next"] = new JsonObject { ["$ref"] = $"#/$defs/r{i + 1}" },
                            },
                            ["required"] = new JsonArray("note", "next"),
                        };
                    }

                    definitions["r600"] = new JsonObject
                    {
                        ["type"] = new JsonArray("object", "null"),
                        ["properties"] = new JsonObject
                        {
                            ["note"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                        },
                        ["required"] = new JsonArray("note"),
                    };
                    obj["$defs"] = definitions;
                    properties["next"] = new JsonObject { ["$ref"] = "#/$defs/r0" };
                }

                return node;
            },
        };
        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.MaxDepth = 4096;
        TaskCompletionSource<McpServerTool> created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            try
            {
                created.SetResult(McpServerTool.Create(
                    () => new ScopedDeepRecursive { Note = null, Next = null },
                    new() { UseStructuredContent = true, SerializerOptions = options, SchemaCreateOptions = schemaOptions }));
            }
            catch (Exception exception)
            {
                created.SetException(exception);
            }
        }, 256 * 1024)
        { IsBackground = true };
        thread.Start();

        McpServerTool tool = await created.Task.WaitAsync(TestConstants.DefaultTimeout, TestContext.Current.CancellationToken);
        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("next").ValueKind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StructuredOutput_EmbeddedLocalReferenceUsesItsResourceScope(bool allowsNull)
    {
        AIJsonSchemaCreateOptions schemaOptions = new()
        {
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj && obj["properties"] is JsonObject properties)
                {
                    if (properties.ContainsKey("note"))
                    {
                        obj["$id"] = allowsNull ? "https://example.test/inner-nullable" : "https://example.test/inner-nonnullable";
                        obj["$defs"] = JsonNode.Parse(allowsNull
                            ? """{"x":{"type":["string","null"]}}"""
                            : """{"x":{"type":"string"}}""");
                        properties["note"] = JsonNode.Parse("""{"$ref":"#/$defs/x"}""");
                    }
                    else if (properties.ContainsKey("nested"))
                    {
                        obj["$defs"] = JsonNode.Parse(allowsNull
                            ? """{"x":{"type":"string"}}"""
                            : """{"x":{"type":["string","null"]}}""");
                    }
                }

                return node;
            },
        };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedReferenceEnvelope(new ScopedReferenceOutput(null)),
            new()
            {
                UseStructuredContent = true,
                SerializerOptions = ScopedOutputSerializerOptions(),
                SchemaCreateOptions = schemaOptions,
            });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(allowsNull, result.StructuredContent.Value.GetProperty("nested").TryGetProperty("note", out _));
    }

    [Fact]
    public async Task StructuredOutput_NullableTypeConverterIsNotTraversed()
    {
        JsonSerializerOptions options = ScopedOutputSerializerOptions();
        options.Converters.Add(new ScopedNullableStructConverter());
        AIJsonSchemaCreateOptions schemaOptions = new()
        {
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj && obj["properties"] is JsonObject properties && properties.ContainsKey("item"))
                {
                    properties["item"] = JsonNode.Parse(
                        """{"type":["object","null"],"properties":{"note":{"type":["string","null"]}},"required":["note"]}""");
                }

                return node;
            },
        };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedNullableStructEnvelope(new ScopedNullableStruct { Note = "actual" }, null),
            new()
            {
                UseStructuredContent = true,
                SerializerOptions = options,
                SchemaCreateOptions = schemaOptions,
            });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal("custom", result.StructuredContent.Value.GetProperty("item").GetProperty("id").GetString());
        Assert.False(result.StructuredContent.Value.GetProperty("item").TryGetProperty("note", out _));
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("marker").ValueKind);
    }

    [Fact]
    public async Task StructuredOutput_CustomConverterDoesNotObserveNullOverrides()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedConverterEnvelope(new ScopedParcel { Id = "normal", Label = null }, new ScopedParcel { Id = "custom", Label = null }),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("normal").GetProperty("label").ValueKind);
        Assert.Equal("omitted", result.StructuredContent.Value.GetProperty("custom").GetString());
    }

    [Fact]
    public async Task StructuredOutput_OpaqueObjectDoesNotObserveNullOverrides()
    {
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedOpaqueEnvelope(null, new ScopedOrder("42", null)),
            new() { UseStructuredContent = true, SerializerOptions = ScopedOutputSerializerOptions() });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("note").ValueKind);
        Assert.False(result.StructuredContent.Value.GetProperty("arbitrary").TryGetProperty("note", out _));
    }

    [Fact]
    public async Task StructuredOutput_CustomShouldSerialize_IsNotOverridden()
    {
        DefaultJsonTypeInfoResolver resolver = new();
        resolver.Modifiers.Add(typeInfo =>
        {
            if (typeInfo.Type == typeof(ScopedPredicate))
            {
                typeInfo.Properties.Single(p => p.Name == "note").ShouldSerialize = static (_, _) => false;
            }
        });
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions) { TypeInfoResolver = resolver };
        McpServerTool tool = McpServerTool.Create(
            () => new ScopedPredicate(null, null),
            new() { UseStructuredContent = true, SerializerOptions = options });

        CallToolResult result = await tool.InvokeAsync(
            CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion), TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Null, result.StructuredContent.Value.GetProperty("change").ValueKind);
        Assert.False(result.StructuredContent.Value.TryGetProperty("note", out _));
    }

    private static JsonSerializerOptions ScopedOutputSerializerOptions() =>
        new(McpJsonUtilities.DefaultOptions) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private sealed record ScopedOrder(string Id, string? Note, string? Optional = null);
    private class ScopedBaseOrder
    {
        public required string Id { get; init; }
        public required string? Note { get; init; }
    }
    private sealed class ScopedDerivedOrder : ScopedBaseOrder;
    private sealed class ScopedOtherDerivedOrder : ScopedBaseOrder;
    private class ScopedBaseEnvelope
    {
        public required ScopedParcel Normal { get; init; }
    }
    private sealed class ScopedDerivedEnvelope : ScopedBaseEnvelope
    {
        public required object Arbitrary { get; init; }

        [JsonConverter(typeof(ScopedNestedConverter))]
        public required ScopedParcel Custom { get; init; }
    }
    private sealed class ScopedDerivedScalarConverter : ScopedBaseEnvelope
    {
        [JsonConverter(typeof(ScopedReentrantStringConverter))]
        public string Extra { get; init; } = "value";
    }
    private sealed class ScopedIgnoredOpaque(string id, string? note)
    {
        public string Id { get; } = id;
        public string? Note { get; } = note;

        [JsonIgnore]
        public object? Arbitrary => null;
    }
    private sealed class ScopedExtensionEnvelope
    {
        public required ScopedParcel Normal { get; init; }

        [JsonExtensionData]
        public Dictionary<string, object?>? Additional { get; init; }
    }
    private sealed record ScopedEnumOrder(ScopedStatus? Status);
    private enum ScopedStatus { Pending, Completed }
    private sealed class ScopedReadOnlyOrder(string? note)
    {
        public string? Note { get; } = note;
    }
    private sealed class ScopedReadOnlyCollection(List<string>? items)
    {
        public List<string>? Items { get; } = items;
    }
    private sealed record ScopedConverterEnvelope(ScopedParcel Normal, [property: JsonConverter(typeof(ScopedNestedConverter))] ScopedParcel Custom);
    private sealed record ScopedOpaqueEnvelope(string? Note, object Arbitrary);
    private sealed record ScopedWithEmpty(string Id, string? Note, ScopedEmpty Extra);
    private sealed class ScopedEmpty;
    private sealed record ScopedRecursive(string Id, string? Note, ScopedRecursive? Next);
    private sealed record ScopedPredicate(string? Note, string? Change);
    private sealed record ScopedEnvelope(ScopedParcel Parcel);
    private sealed record ScopedMultipleNested(string? Note, ScopedParcel First, ScopedParcel Second);
    private sealed class ScopedDuplicateExtension
    {
        public required string Id { get; init; }
        public required string? Note { get; init; }
        [JsonExtensionData]
        public Dictionary<string, JsonElement> Additional { get; init; } = [];
    }
    private sealed record ScopedDeepOutput(string? Note, object Deep);
    private sealed record ScopedBooleanSchemaOutput(object? Arbitrary, JsonElement? Element, JsonNode? Node);
    private sealed class ScopedWideOutput
    {
        public ScopedWideChild? Child { get; set; }
    }
    private sealed class ScopedWideChild
    {
        public required string? Note { get; set; }
    }
    private sealed record ScopedReferenceOutput(string? Note);
    private sealed record ScopedReferenceEnvelope(ScopedReferenceOutput Nested);
    private sealed record ScopedNullableStructEnvelope(ScopedNullableStruct? Item, string? Marker);
    private struct ScopedNullableStruct
    {
        public string? Note { get; init; }
    }
    private sealed class ScopedDeepRecursive
    {
        public required string? Note { get; init; }
        public required ScopedDeepRecursive? Next { get; init; }
    }
    private sealed class ScopedReadOnlyCollectionField(List<string>? items)
    {
        public readonly List<string>? Items = items;
    }
    private sealed class ScopedReadOnlyScalarField(string? note)
    {
        public readonly string? Note = note;
    }
    private sealed class ScopedCounting
    {
        [JsonIgnore]
        public int Reads { get; private set; }

        public required string? Note
        {
            get { Reads++; return null; }
            init { }
        }
    }
    private sealed class ScopedParcel
    {
        public required string Id { get; init; }
        public required string? Label { get; init; }
    }
    private sealed class ScopedOverrides
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public required string? Ignore { get; init; }

        [JsonConverter(typeof(ScopedNullConverter))]
        public required string? Converted { get; init; }

        public required string? Change { get; init; }
    }
    private sealed class ScopedNullConverter : JsonConverter<string?>
    {
        public override bool HandleNull => true;
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) => writer.WriteStringValue(value ?? "converted");
    }
    private sealed class ScopedObjectConverter : JsonConverter<object>
    {
        public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("id", "custom");
            writer.WriteEndObject();
        }
    }
    private sealed class ScopedNullableStructConverter : JsonConverter<ScopedNullableStruct?>
    {
        public override ScopedNullableStruct? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, ScopedNullableStruct? value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("id", "custom");
            writer.WriteEndObject();
        }
    }
    private sealed class ScopedNestedConverter : JsonConverter<ScopedParcel>
    {
        public override ScopedParcel? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, ScopedParcel value, JsonSerializerOptions options)
        {
            JsonElement nested = JsonSerializer.SerializeToElement(value, options);
            writer.WriteStringValue(nested.TryGetProperty("label", out _) ? "present" : "omitted");
        }
    }
    private sealed class ScopedReentrantStringConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            JsonElement nested = JsonSerializer.SerializeToElement(
                new ScopedParcel { Id = "converter", Label = null }, options);
            writer.WriteStringValue(nested.TryGetProperty("label", out _) ? "present" : "omitted");
        }
    }
    private sealed class ScopedStrictResolver : IJsonTypeInfoResolver
    {
        private readonly DefaultJsonTypeInfoResolver _inner = new();

        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            if (!ReferenceEquals(options.TypeInfoResolver, this))
            {
                throw new InvalidOperationException("The configured resolver was replaced.");
            }

            return _inner.GetTypeInfo(type, options);
        }
    }
    private sealed class ScopedStrictDefaultResolver : DefaultJsonTypeInfoResolver
    {
        public override JsonTypeInfo GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            if (type == typeof(ScopedOrder) && !ReferenceEquals(options.TypeInfoResolver, this))
            {
                throw new InvalidOperationException("The configured resolver was replaced.");
            }

            return base.GetTypeInfo(type, options);
        }
    }

    [Theory]
    [MemberData(nameof(StructuredOutput_ReturnsExpectedSchema_Inputs))]
    public async Task StructuredOutput_Enabled_ReturnsExpectedSchema<T>(T value)
    {
        // Per SEP-2106 the output schema's top-level "type" matches the natural shape of the
        // return value (e.g. "string", "integer", "array") rather than always being "object".
        // The strict round-trip check is AssertMatchesJsonSchema below, which proves the
        // emitted structuredContent validates against the published schema.
        //
        // Pinned to a SEP-2106 negotiated version because the assertion compares the natural
        // in-memory schema against the emitted value. Under a legacy negotiated version the
        // emitted value would be re-wrapped in {"result": <value>} for backward compatibility
        // and would no longer validate against the natural schema.
        JsonSerializerOptions options = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        McpServerTool tool = McpServerTool.Create(() => value, new() { Name = "tool", UseStructuredContent = true, SerializerOptions = options });
        var request = CreateRequestContextWithProtocolVersion(Sep2106ProtocolVersion);

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.NotNull(result.StructuredContent);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema.Value, result.StructuredContent);
    }

    [Fact]
    public async Task StructuredOutput_Enabled_VoidReturningTools_ReturnsExpectedSchema()
    {
        McpServerTool tool = McpServerTool.Create(() => { });
        var mockServer = new Mock<McpServer>();
        var request = new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new CallToolRequestParams { Name = "tool" });

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.Null(tool.ProtocolTool.OutputSchema);
        Assert.Null(result.StructuredContent);

        tool = McpServerTool.Create(() => Task.CompletedTask);
        request = new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new CallToolRequestParams { Name = "tool" });

        result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.Null(tool.ProtocolTool.OutputSchema);
        Assert.Null(result.StructuredContent);

        tool = McpServerTool.Create(() => default(ValueTask));
        request = new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new CallToolRequestParams { Name = "tool" });

        result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.Null(tool.ProtocolTool.OutputSchema);
        Assert.Null(result.StructuredContent);
    }

    [Theory]
    [MemberData(nameof(StructuredOutput_ReturnsExpectedSchema_Inputs))]
    public async Task StructuredOutput_Disabled_ReturnsExpectedSchema<T>(T value)
    {
        JsonSerializerOptions options = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        McpServerTool tool = McpServerTool.Create(() => value, new() { UseStructuredContent = false, SerializerOptions = options });
        var mockServer = new Mock<McpServer>();
        var request = new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new CallToolRequestParams { Name = "tool" });

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.Null(tool.ProtocolTool.OutputSchema);
        Assert.Null(result.StructuredContent);
    }

    [Fact]
    public void OutputSchema_Options_OverridesReturnTypeSchema()
    {
        // When OutputSchema is set on options, it should be used instead of the return type's schema
        JsonElement outputSchema = JsonDocument.Parse("""{"type":"object","properties":{"name":{"type":"string"},"age":{"type":"integer"}},"required":["name","age"]}""").RootElement;
        McpServerTool tool = McpServerTool.Create(() => "result", new()
        {
            UseStructuredContent = true,
            OutputSchema = outputSchema,
        });

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.True(tool.ProtocolTool.OutputSchema.Value.TryGetProperty("properties", out var properties));
        Assert.True(properties.TryGetProperty("name", out _));
        Assert.True(properties.TryGetProperty("age", out _));
    }

    [Fact]
    public void OutputSchema_Options_WithCallToolResultReturn()
    {
        // When the tool returns CallToolResult, OutputSchema on options provides the advertised schema
        JsonElement outputSchema = JsonDocument.Parse("""{"type":"object","properties":{"result":{"type":"string"}},"required":["result"]}""").RootElement;
        McpServerTool tool = McpServerTool.Create(() => new CallToolResult() { Content = [] }, new()
        {
            UseStructuredContent = true,
            OutputSchema = outputSchema,
        });

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.Equal("object", tool.ProtocolTool.OutputSchema.Value.GetProperty("type").GetString());
        Assert.True(tool.ProtocolTool.OutputSchema.Value.TryGetProperty("properties", out var properties));
        Assert.True(properties.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task OutputSchema_Options_CallToolResult_PreservesStructuredContent()
    {
        // When tool returns CallToolResult with StructuredContent, it's preserved in the response
        JsonElement outputSchema = JsonDocument.Parse("""{"type":"object","properties":{"value":{"type":"integer"}},"required":["value"]}""").RootElement;
        JsonElement structuredContent = JsonDocument.Parse("""{"value":42}""").RootElement;
        McpServerTool tool = McpServerTool.Create(() => new CallToolResult()
        {
            Content = [new TextContentBlock { Text = "42" }],
            StructuredContent = structuredContent,
        }, new()
        {
            Name = "tool",
            UseStructuredContent = true,
            OutputSchema = outputSchema,
        });
        var mockServer = new Mock<McpServer>();
        var request = new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new CallToolRequestParams { Name = "tool" });

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.NotNull(result.StructuredContent);
        Assert.Equal(42, result.StructuredContent.Value.GetProperty("value").GetInt32());
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema.Value, result.StructuredContent);
    }

    [Fact]
    public void OutputSchema_Options_RequiresUseStructuredContent()
    {
        // OutputSchema without UseStructuredContent=true should not produce an output schema
        JsonElement outputSchema = JsonDocument.Parse("""{"type":"object","properties":{"name":{"type":"string"}}}""").RootElement;
        McpServerTool tool = McpServerTool.Create(() => "result", new()
        {
            UseStructuredContent = false,
            OutputSchema = outputSchema,
        });

        Assert.Null(tool.ProtocolTool.OutputSchema);
    }

    [Fact]
    public void OutputSchema_Options_NonObjectSchema_PassesThrough()
    {
        // Per SEP-2106, outputSchema may be any valid JSON Schema document — including
        // non-object schemas. The SDK no longer wraps non-object schemas in a
        // {"type":"object","properties":{"result":<schema>}} envelope.
        JsonElement outputSchema = JsonDocument.Parse("""{"type":"string"}""").RootElement;
        McpServerTool tool = McpServerTool.Create(() => "result", new()
        {
            UseStructuredContent = true,
            OutputSchema = outputSchema,
        });

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.Equal("string", tool.ProtocolTool.OutputSchema.Value.GetProperty("type").GetString());
        Assert.False(tool.ProtocolTool.OutputSchema.Value.TryGetProperty("properties", out _));
    }

    [Fact]
    public void OutputSchema_Options_NullableObjectSchema_PassesThrough()
    {
        // Per SEP-2106, the SDK no longer normalizes ["object","null"] type-arrays down
        // to just "object". The schema author's intent is preserved on the wire.
        JsonElement outputSchema = JsonDocument.Parse("""{"type":["object","null"],"properties":{"name":{"type":"string"}}}""").RootElement;
        McpServerTool tool = McpServerTool.Create(() => "result", new()
        {
            UseStructuredContent = true,
            OutputSchema = outputSchema,
        });

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        var typeProperty = tool.ProtocolTool.OutputSchema.Value.GetProperty("type");
        Assert.Equal(JsonValueKind.Array, typeProperty.ValueKind);
        Assert.Collection(typeProperty.EnumerateArray(),
            t => Assert.Equal("object", t.GetString()),
            t => Assert.Equal("null", t.GetString()));
    }

    [Fact]
    public void OutputSchema_Create_StringReturn_NoEnvelope()
    {
        // End-to-end check: a tool with a string return type and UseStructuredContent
        // produces an outputSchema describing the string directly (no "result" envelope)
        // and emits the raw string value as structuredContent.
        McpServerTool tool = McpServerTool.Create(() => "hello", new() { UseStructuredContent = true });

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.Equal("string", tool.ProtocolTool.OutputSchema.Value.GetProperty("type").GetString());
        Assert.False(tool.ProtocolTool.OutputSchema.Value.TryGetProperty("properties", out _));
    }

    // SEP-2106 backward-compat: for clients negotiating a pre-2026-07-28 protocol version,
    // non-object structured content is wrapped in the legacy {"result": <value>} envelope.
    // Clients on the SEP-2106 protocol ("2026-07-28" and later) see the
    // natural value shape. In-memory storage stays natural in both modes; only the wire
    // emission flips.
    private const string LegacyProtocolVersion = "2025-11-25";
    private const string Sep2106ProtocolVersion = "2026-07-28";

    [Theory]
    [InlineData(LegacyProtocolVersion, true)]
    [InlineData(null, true)]
    [InlineData(Sep2106ProtocolVersion, false)]
    public async Task StructuredContent_StringReturn_WrapsForLegacyClients(string? protocolVersion, bool expectWrapped)
    {
        McpServerTool tool = McpServerTool.Create(() => "hello", new() { Name = "tool", UseStructuredContent = true });
        var request = CreateRequestContextWithProtocolVersion(protocolVersion);

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        if (expectWrapped)
        {
            Assert.Equal(JsonValueKind.Object, result.StructuredContent.Value.ValueKind);
            Assert.True(result.StructuredContent.Value.TryGetProperty("result", out var inner));
            Assert.Equal("hello", inner.GetString());
        }
        else
        {
            Assert.Equal(JsonValueKind.String, result.StructuredContent.Value.ValueKind);
            Assert.Equal("hello", result.StructuredContent.Value.GetString());
        }
    }

    [Theory]
    [InlineData(LegacyProtocolVersion, true)]
    [InlineData(null, true)]
    [InlineData(Sep2106ProtocolVersion, false)]
    public async Task StructuredContent_IntegerReturn_WrapsForLegacyClients(string? protocolVersion, bool expectWrapped)
    {
        McpServerTool tool = McpServerTool.Create(() => 42, new() { Name = "tool", UseStructuredContent = true });
        var request = CreateRequestContextWithProtocolVersion(protocolVersion);

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        if (expectWrapped)
        {
            Assert.Equal(JsonValueKind.Object, result.StructuredContent.Value.ValueKind);
            Assert.True(result.StructuredContent.Value.TryGetProperty("result", out var inner));
            Assert.Equal(42, inner.GetInt32());
        }
        else
        {
            Assert.Equal(JsonValueKind.Number, result.StructuredContent.Value.ValueKind);
            Assert.Equal(42, result.StructuredContent.Value.GetInt32());
        }
    }

    [Theory]
    [InlineData(LegacyProtocolVersion, true)]
    [InlineData(null, true)]
    [InlineData(Sep2106ProtocolVersion, false)]
    public async Task StructuredContent_ArrayReturn_WrapsForLegacyClients(string? protocolVersion, bool expectWrapped)
    {
        McpServerTool tool = McpServerTool.Create(() => new[] { "a", "b" }, new() { Name = "tool", UseStructuredContent = true });
        var request = CreateRequestContextWithProtocolVersion(protocolVersion);

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        if (expectWrapped)
        {
            Assert.Equal(JsonValueKind.Object, result.StructuredContent.Value.ValueKind);
            Assert.True(result.StructuredContent.Value.TryGetProperty("result", out var inner));
            Assert.Equal(JsonValueKind.Array, inner.ValueKind);
            Assert.Equal(2, inner.GetArrayLength());
        }
        else
        {
            Assert.Equal(JsonValueKind.Array, result.StructuredContent.Value.ValueKind);
            Assert.Equal(2, result.StructuredContent.Value.GetArrayLength());
        }
    }

    [Theory]
    [InlineData(LegacyProtocolVersion)]
    [InlineData(null)]
    [InlineData(Sep2106ProtocolVersion)]
    public async Task StructuredContent_ObjectReturn_NeverWrapped(string? protocolVersion)
    {
        // Object-typed return: the stored schema is type:"object" — already the form
        // expected by clients on protocol versions older than 2026-07-28, so no envelope
        // is applied at any protocol version. Wire shape must be identical across versions.
        McpServerTool tool = McpServerTool.Create(() => new Person("John", 27), new()
        {
            Name = "tool",
            UseStructuredContent = true,
            SerializerOptions = CreateSerializerOptionsWithPerson(),
        });
        var request = CreateRequestContextWithProtocolVersion(protocolVersion);

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Object, result.StructuredContent.Value.ValueKind);
        Assert.False(result.StructuredContent.Value.TryGetProperty("result", out _));
        Assert.Equal("John", result.StructuredContent.Value.GetProperty("name").GetString());
        Assert.Equal(27, result.StructuredContent.Value.GetProperty("age").GetInt32());
    }

    [Theory]
    [InlineData(LegacyProtocolVersion)]
    [InlineData(null)]
    [InlineData(Sep2106ProtocolVersion)]
    public async Task StructuredContent_NullableObjectReturn_NeverWrapped(string? protocolVersion)
    {
        // type:["object","null"]: for clients on protocol versions older than 2026-07-28,
        // the SCHEMA is normalized to plain type:"object" (verified in
        // Sep2106ListToolsBackCompatTests), but the value side is never envelope-wrapped at
        // any protocol version. So the emitted structured content stays a plain object
        // across versions.
        JsonElement outputSchema = JsonDocument.Parse(
            """{"type":["object","null"],"properties":{"name":{"type":"string"}}}""").RootElement;
        McpServerTool tool = McpServerTool.Create(() => new Person("John", 27), new()
        {
            Name = "tool",
            UseStructuredContent = true,
            OutputSchema = outputSchema,
            SerializerOptions = CreateSerializerOptionsWithPerson(),
        });
        var request = CreateRequestContextWithProtocolVersion(protocolVersion);

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal(JsonValueKind.Object, result.StructuredContent.Value.ValueKind);
        Assert.False(result.StructuredContent.Value.TryGetProperty("result", out _));
        Assert.Equal("John", result.StructuredContent.Value.GetProperty("name").GetString());
    }

    private static RequestContext<CallToolRequestParams> CreateRequestContextWithProtocolVersion(string? protocolVersion)
    {
        var mockServer = new Mock<McpServer>();
        mockServer.SetupGet(s => s.NegotiatedProtocolVersion).Returns(protocolVersion);
        return new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new CallToolRequestParams { Name = "tool" });
    }

    [Fact]
    public void OutputSchema_Attribute_WithType_GeneratesSchema()
    {
        McpServerTool tool = McpServerTool.Create(ToolWithOutputSchemaAttribute, new() { SerializerOptions = CreateSerializerOptionsWithPerson() });

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.Equal("object", tool.ProtocolTool.OutputSchema.Value.GetProperty("type").GetString());
        Assert.True(tool.ProtocolTool.OutputSchema.Value.TryGetProperty("properties", out var properties));
        Assert.True(properties.TryGetProperty("name", out _));
        Assert.True(properties.TryGetProperty("age", out _));
    }

    [Fact]
    public async Task OutputSchema_Attribute_CallToolResult_PreservesStructuredContent()
    {
        McpServerTool tool = McpServerTool.Create(ToolWithOutputSchemaAttribute, new() { SerializerOptions = CreateSerializerOptionsWithPerson() });

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.Equal("object", tool.ProtocolTool.OutputSchema.Value.GetProperty("type").GetString());

        var mockServer = new Mock<McpServer>();
        var request = new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new CallToolRequestParams { Name = "tool" });

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(result.StructuredContent);
        Assert.Equal("John", result.StructuredContent.Value.GetProperty("name").GetString());
        Assert.Equal(27, result.StructuredContent.Value.GetProperty("age").GetInt32());
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema.Value, result.StructuredContent);
    }

    [Fact]
    public void OutputSchema_Attribute_WithoutUseStructuredContent_NoSchema()
    {
        // If UseStructuredContent is false but OutputSchema type is set, no output schema should be generated
        McpServerTool tool = McpServerTool.Create(ToolWithOutputSchemaButNoStructuredContent, new() { SerializerOptions = CreateSerializerOptionsWithPerson() });

        Assert.Null(tool.ProtocolTool.OutputSchema);
    }

    [Fact]
    public void OutputSchema_Options_TakesPrecedenceOverAttribute()
    {
        // Options.OutputSchema should take precedence over attribute-derived schema
        JsonElement outputSchema = JsonDocument.Parse("""{"type":"object","properties":{"custom":{"type":"boolean"}},"required":["custom"]}""").RootElement;
        McpServerTool tool = McpServerTool.Create(ToolWithOutputSchemaAttribute, new()
        {
            OutputSchema = outputSchema,
        });

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.True(tool.ProtocolTool.OutputSchema.Value.TryGetProperty("properties", out var properties));
        Assert.True(properties.TryGetProperty("custom", out _));
        // Should not have Person's properties
        Assert.False(properties.TryGetProperty("name", out _));
    }

    [Fact]
    public void OutputSchema_Options_Clone_PreservesValue()
    {
        // Verify that Clone() preserves the OutputSchema property
        JsonElement outputSchema = JsonDocument.Parse("""{"type":"object","properties":{"x":{"type":"integer"}}}""").RootElement;
        McpServerTool tool1 = McpServerTool.Create(() => "result", new()
        {
            Name = "tool1",
            UseStructuredContent = true,
            OutputSchema = outputSchema,
        });

        // The output schema should be present since we set it
        Assert.NotNull(tool1.ProtocolTool.OutputSchema);
        Assert.True(tool1.ProtocolTool.OutputSchema.Value.TryGetProperty("properties", out var props));
        Assert.True(props.TryGetProperty("x", out _));
    }

    [Fact]
    public async Task OutputSchema_Options_PersonType_WithCallToolResult()
    {
        // Create output schema from Person type, tool returns CallToolResult with matching structured content
        JsonSerializerOptions serializerOptions = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        JsonElement outputSchema = AIJsonUtilities.CreateJsonSchema(typeof(Person), serializerOptions: serializerOptions);
        Person person = new("Alice", 30);
        JsonElement structuredContent = JsonSerializer.SerializeToElement(person, serializerOptions);
        McpServerTool tool = McpServerTool.Create(() => new CallToolResult()
        {
            Content = [new TextContentBlock { Text = "Alice, 30" }],
            StructuredContent = structuredContent,
        }, new()
        {
            Name = "tool",
            UseStructuredContent = true,
            OutputSchema = outputSchema,
            SerializerOptions = serializerOptions,
        });
        var mockServer = new Mock<McpServer>();
        var request = new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new CallToolRequestParams { Name = "tool" });

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.NotNull(result.StructuredContent);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema.Value, result.StructuredContent);
    }

    [Fact]
    public async Task OutputSchema_Options_OverridesReturnTypeSchema_InvokeAndValidate()
    {
        // OutputSchema overrides return type schema; result should match the original return type, but schema is the override
        JsonSerializerOptions serializerOptions = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        JsonElement outputSchema = AIJsonUtilities.CreateJsonSchema(typeof(Person), serializerOptions: serializerOptions);
        McpServerTool tool = McpServerTool.Create(() => new Person("Bob", 25), new()
        {
            Name = "tool",
            UseStructuredContent = true,
            OutputSchema = outputSchema,
            SerializerOptions = serializerOptions,
        });
        var mockServer = new Mock<McpServer>();
        var request = new RequestContext<CallToolRequestParams>(mockServer.Object, CreateTestJsonRpcRequest(), new CallToolRequestParams { Name = "tool" });

        var result = await tool.InvokeAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.NotNull(result.StructuredContent);
        AssertMatchesJsonSchema(tool.ProtocolTool.OutputSchema.Value, result.StructuredContent);
    }

    [McpServerTool(UseStructuredContent = true, OutputSchemaType = typeof(Person))]
    private static CallToolResult ToolWithOutputSchemaAttribute()
    {
        var person = new Person("John", 27);
        return new CallToolResult()
        {
            Content = [new TextContentBlock { Text = $"{person.Name}, {person.Age}" }],
            StructuredContent = JsonSerializer.SerializeToElement(person, JsonContext2.Default.Person),
        };
    }

    [McpServerTool(UseStructuredContent = false, OutputSchemaType = typeof(Person))]
    private static CallToolResult ToolWithOutputSchemaButNoStructuredContent()
    {
        return new CallToolResult()
        {
            Content = [new TextContentBlock { Text = "result" }],
        };
    }

    [Theory]
    [InlineData(JsonNumberHandling.Strict)]
    [InlineData(JsonNumberHandling.AllowReadingFromString)]
    public async Task ToolWithNullableParameters_ReturnsExpectedSchema(JsonNumberHandling nunmberHandling)
    {
        JsonSerializerOptions options = new(JsonContext2.Default.Options) { NumberHandling = nunmberHandling };
        McpServerTool tool = McpServerTool.Create((int? x = 42, DateTimeOffset? y = null) => { }, new() { SerializerOptions = options });

        JsonElement expectedSchema = JsonDocument.Parse("""
            {
                "type": "object",
                "properties": {
                    "x": { "type": ["integer", "null"], "default": 42 },
                    "y": { "type": ["string", "null"], "format": "date-time", "default": null }
                }
            }
            """).RootElement;

        Assert.True(JsonElement.DeepEquals(expectedSchema, tool.ProtocolTool.InputSchema));
    }

    public static IEnumerable<object[]> StructuredOutput_ReturnsExpectedSchema_Inputs()
    {
        yield return new object[] { "string" };
        yield return new object[] { 42 };
        yield return new object[] { 3.14 };
        yield return new object[] { true };
        yield return new object[] { new() };
        yield return new object[] { new List<string> { "item1", "item2" } };
        yield return new object[] { new Dictionary<string, int> { ["key1"] = 1, ["key2"] = 2 } };
        yield return new object[] { new Person("John", 27) };
    }

    private sealed class MyService;

    private class DisposableToolType : IDisposable
    {
        public int Disposals { get; private set; }

        public void Dispose()
        {
            Disposals++;
        }

        public object InstanceMethod()
        {
            if (Disposals != 0)
            {
                throw new InvalidOperationException("Dispose was called");
            }

            return this;
        }

        public static object StaticMethod()
        {
            return "42";
        }
    }

    private class AsyncDisposableToolType : IAsyncDisposable
    {
        public int AsyncDisposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            AsyncDisposals++;
            return default;
        }

        public object InstanceMethod()
        {
            if (AsyncDisposals != 0)
            {
                throw new InvalidOperationException("DisposeAsync was called");
            }

            return this;
        }
    }

    private class AsyncDisposableAndDisposableToolType : IAsyncDisposable, IDisposable
    {
        public AsyncDisposableAndDisposableToolType(MyService service)
        {
            Assert.NotNull(service);
        }

        [JsonPropertyOrder(0)]
        public int AsyncDisposals { get; private set; }

        [JsonPropertyOrder(1)]
        public int Disposals { get; private set; }

        public void Dispose()
        {
            Disposals++;
        }

        public ValueTask DisposeAsync()
        {
            AsyncDisposals++;
            return default;
        }

        public object InstanceMethod()
        {
            if (Disposals != 0)
            {
                throw new InvalidOperationException("Dispose was called");
            }

            if (AsyncDisposals != 0)
            {
                throw new InvalidOperationException("DisposeAsync was called");
            }

            return this;
        }
    }

    private static void AssertMatchesJsonSchema(JsonElement schemaDoc, JsonElement? value)
    {
        JsonSchema schema = JsonSerializer.Deserialize(schemaDoc, JsonContext2.Default.JsonSchema)!;
        EvaluationOptions options = new() { OutputFormat = OutputFormat.List };
        EvaluationResults results = schema.Evaluate(value!.Value, options);
        if (!results.IsValid)
        {
            IEnumerable<string> errors = (results.Details ?? [])
                .Where(d => d.Errors?.Count > 0)
                .SelectMany(d => d.Errors!.Select(error => $"Path:${d.InstanceLocation} {error.Key}:{error.Value}"));

            throw new XunitException($"""
                Instance JSON document does not match the specified schema.
                Schema:
                {JsonSerializer.Serialize(schema)}
                Instance:
                {value?.ToString() ?? "null"}
                Errors:
                {string.Join(Environment.NewLine, errors)}
                """);
        }
    }

    record Person(string Name, int Age);

    private static JsonSerializerOptions CreateSerializerOptionsWithPerson()
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions);
        options.TypeInfoResolverChain.Add(JsonContext2.Default);
        return options;
    }

    [Fact]
    public void SupportsIconsInCreateOptions()
    {
        var icons = new List<Icon>
        {
            new() { Source = "https://example.com/icon.png", MimeType = "image/png", Sizes = ["48x48"] },
            new() { Source = "https://example.com/icon.svg", MimeType = "image/svg+xml", Sizes = ["any"] }
        };

        McpServerTool tool = McpServerTool.Create(() => "test", new McpServerToolCreateOptions
        {
            Icons = icons
        });

        Assert.NotNull(tool.ProtocolTool.Icons);
        Assert.Equal(2, tool.ProtocolTool.Icons.Count);
        Assert.Equal("https://example.com/icon.png", tool.ProtocolTool.Icons[0].Source);
        Assert.Equal("image/png", tool.ProtocolTool.Icons[0].MimeType);
        Assert.NotNull(tool.ProtocolTool.Icons[0].Sizes);
        Assert.Single(tool.ProtocolTool.Icons[0].Sizes!);
        Assert.Equal("48x48", tool.ProtocolTool.Icons[0].Sizes![0]);
        Assert.Equal("https://example.com/icon.svg", tool.ProtocolTool.Icons[1].Source);
        Assert.Equal("image/svg+xml", tool.ProtocolTool.Icons[1].MimeType);
        Assert.NotNull(tool.ProtocolTool.Icons[1].Sizes);
        Assert.Single(tool.ProtocolTool.Icons[1].Sizes!);
        Assert.Equal("any", tool.ProtocolTool.Icons[1].Sizes![0]);
    }

    [Fact]
    public void SupportsIconSourceInAttribute()
    {
        McpServerTool tool = McpServerTool.Create([McpServerTool(IconSource = "https://example.com/tool-icon.png")] () => "result");

        var icon = Assert.Single(tool.ProtocolTool.Icons!);
        Assert.Equal("https://example.com/tool-icon.png", icon.Source);
        Assert.Null(icon.MimeType);
        Assert.Null(icon.Sizes);
    }

    [Fact]
    public void CreateOptionsIconsOverrideAttributeIconSource()
    {
        var optionsIcons = new List<Icon>
        {
            new() { Source = "https://example.com/override-icon.svg", MimeType = "image/svg+xml" }
        };

        McpServerTool tool = McpServerTool.Create([McpServerTool(IconSource = "https://example.com/tool-icon.png")] () => "result", new McpServerToolCreateOptions
        {
            Icons = optionsIcons
        });

        var icon = Assert.Single(tool.ProtocolTool.Icons!);
        Assert.Equal("https://example.com/override-icon.svg", icon.Source);
        Assert.Equal("image/svg+xml", icon.MimeType);
    }

    [Fact]
    public void SupportsToolWithoutIcons()
    {
        McpServerTool tool = McpServerTool.Create([McpServerTool] () => "result");

        Assert.Null(tool.ProtocolTool.Icons);
    }

    [Fact]
    public void ReturnDescription_StructuredOutputDisabled_IncludedInToolDescription()
    {
        // When UseStructuredContent is false (default), return description should be appended to tool description
        McpServerTool tool = McpServerTool.Create(ToolWithReturnDescription);

        Assert.Equal("Tool that returns data.\nReturns: The computed result", tool.ProtocolTool.Description);
        Assert.Null(tool.ProtocolTool.OutputSchema);
    }

    [Fact]
    public void ReturnDescription_StructuredOutputEnabled_NotIncludedInToolDescription()
    {
        // When UseStructuredContent is true, return description should be in the output schema, not in tool description.
        // Per SEP-2106 the schema is no longer wrapped in a {"result": <schema>} envelope, so the description
        // sits directly on the (non-object) output schema.
        McpServerTool tool = McpServerTool.Create(ToolWithReturnDescription, new() { UseStructuredContent = true });

        Assert.Equal("Tool that returns data.", tool.ProtocolTool.Description);
        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        Assert.Equal("string", tool.ProtocolTool.OutputSchema.Value.GetProperty("type").GetString());
        Assert.True(tool.ProtocolTool.OutputSchema.Value.TryGetProperty("description", out var description));
        Assert.Equal("The computed result", description.GetString());
    }

    [Fact]
    public void ReturnDescription_NoFunctionDescription_OnlyReturnsDescription()
    {
        // When there's no function description but there's a return description
        McpServerTool tool = McpServerTool.Create(ToolWithOnlyReturnDescription);

        Assert.Equal("Returns: The computed result", tool.ProtocolTool.Description);
        Assert.Null(tool.ProtocolTool.OutputSchema);
    }

    [Fact]
    public void ReturnDescription_ExplicitDescriptionOption_SynthesizesWithReturnDescription()
    {
        // When Description is explicitly set in options and there's a return description,
        // the return description should be appended since UseStructuredContent is false
        McpServerTool tool = McpServerTool.Create(ToolWithReturnDescription, new() { Description = "Custom description" });

        Assert.Equal("Custom description\nReturns: The computed result", tool.ProtocolTool.Description);
        Assert.Null(tool.ProtocolTool.OutputSchema);
    }

    [Fact]
    public void ReturnDescription_NoReturnDescription_NoChange()
    {
        // When there's no return description, the tool description should remain unchanged
        McpServerTool tool = McpServerTool.Create(ToolWithoutReturnDescription);

        Assert.Equal("Tool without return description.", tool.ProtocolTool.Description);
        Assert.Null(tool.ProtocolTool.OutputSchema);
    }

    [Fact]
    public void ReturnDescription_StructuredOutputEnabled_WithExplicitDescription_NoSynthesis()
    {
        // When UseStructuredContent is true and Description is set, return description goes to output schema
        McpServerTool tool = McpServerTool.Create(ToolWithReturnDescription, new()
        {
            Description = "Custom description",
            UseStructuredContent = true
        });

        // Description should not have the return description appended
        Assert.Equal("Custom description", tool.ProtocolTool.Description);
        Assert.NotNull(tool.ProtocolTool.OutputSchema);
    }

    [Fact]
    public async Task EnablePollingAsync_ThrowsInvalidOperationException_WhenTransportIsNotStreamableHttpPost()
    {
        // Arrange
        Mock<McpServer> mockServer = new();
        var jsonRpcRequest = CreateTestJsonRpcRequest();

        // The JsonRpcRequest has no Context, so RelatedTransport will be null
        var requestContext = new RequestContext<CallToolRequestParams>(mockServer.Object, jsonRpcRequest, new() { Name = "" });

        // Act & Assert
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => requestContext.EnablePollingAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("Streamable HTTP", exception.Message);
    }

    [Description("Tool that returns data.")]
    [return: Description("The computed result")]
    private static string ToolWithReturnDescription() => "result";

    [return: Description("The computed result")]
    private static string ToolWithOnlyReturnDescription() => "result";

    [Description("Tool without return description.")]
    private static string ToolWithoutReturnDescription() => "result";

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(JsonNode))]
    [JsonSerializable(typeof(DisposableToolType))]
    [JsonSerializable(typeof(AsyncDisposableToolType))]
    [JsonSerializable(typeof(AsyncDisposableAndDisposableToolType))]
    [JsonSerializable(typeof(JsonSchema))]
    [JsonSerializable(typeof(List<AIContent>))]
    [JsonSerializable(typeof(List<string>))]
    [JsonSerializable(typeof(int?))]
    [JsonSerializable(typeof(DateTimeOffset?))]
    [JsonSerializable(typeof(Person))]
    [JsonSerializable(typeof(WeatherRequest))]
    [JsonSerializable(typeof(ScopedOrder))]
    [JsonSerializable(typeof(ScopedRecursive))]
    [JsonSerializable(typeof(ScopedOverrides))]
    partial class JsonContext2 : JsonSerializerContext;

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, IncludeFields = true)]
    [JsonSerializable(typeof(ScopedReadOnlyScalarField))]
    [JsonSerializable(typeof(ScopedReadOnlyCollectionField))]
    partial class ScopedReadOnlyFieldsContext : JsonSerializerContext;

    // ===== x-mcp-header tests =====

    [Fact]
    public void Create_WithMcpHeaderAttribute_AddsXMcpHeaderExtension()
    {
        var tool = McpServerTool.Create(typeof(McpHeaderToolType).GetMethod(nameof(McpHeaderToolType.ToolWithSingleHeader))!);
        var schema = tool.ProtocolTool.InputSchema;
        var props = schema.GetProperty("properties");
        var regionProp = props.GetProperty("region");
        Assert.True(regionProp.TryGetProperty("x-mcp-header", out var headerValue));
        Assert.Equal("Region", headerValue.GetString());
    }

    [Fact]
    public void Create_WithMultipleMcpHeaderAttributes_AddsAllExtensions()
    {
        var tool = McpServerTool.Create(typeof(McpHeaderToolType).GetMethod(nameof(McpHeaderToolType.ToolWithMultipleHeaders))!);
        var schema = tool.ProtocolTool.InputSchema;
        var props = schema.GetProperty("properties");

        var regionProp = props.GetProperty("region");
        Assert.True(regionProp.TryGetProperty("x-mcp-header", out var regionHeader));
        Assert.Equal("Region", regionHeader.GetString());

        var tenantProp = props.GetProperty("tenantId");
        Assert.True(tenantProp.TryGetProperty("x-mcp-header", out var tenantHeader));
        Assert.Equal("TenantId", tenantHeader.GetString());
    }

    [Fact]
    public void Create_WithDuplicateHeaderNames_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() =>
            McpServerTool.Create(typeof(McpHeaderToolType).GetMethod(nameof(McpHeaderToolType.ToolWithDuplicateHeaders))!));
    }

    [Fact]
    public void Create_WithMcpHeaderOnNonPrimitiveType_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() =>
            McpServerTool.Create(typeof(McpHeaderToolType).GetMethod(nameof(McpHeaderToolType.ToolWithNonPrimitiveHeader))!));
    }

    [Fact]
    public void Create_WithMcpHeaderOnUInt64Type_ThrowsInvalidOperationException()
    {
        // ulong is excluded per SEP-2243 because its domain extends beyond the JavaScript safe
        // integer range (and beyond long), so it cannot be represented as a signed integer header.
        Assert.Throws<InvalidOperationException>(() =>
            McpServerTool.Create(typeof(McpHeaderToolType).GetMethod(nameof(McpHeaderToolType.ToolWithUInt64Header))!));
    }

    [Fact]
    public void Create_WithMcpHeaderOnNumericType_AddsExtension()
    {
        var tool = McpServerTool.Create(typeof(McpHeaderToolType).GetMethod(nameof(McpHeaderToolType.ToolWithNumericHeader))!);
        var schema = tool.ProtocolTool.InputSchema;
        var props = schema.GetProperty("properties");
        var countProp = props.GetProperty("count");
        Assert.True(countProp.TryGetProperty("x-mcp-header", out var headerValue));
        Assert.Equal("Count", headerValue.GetString());
    }

    [Fact]
    public void Create_WithMcpHeaderOnBooleanType_AddsExtension()
    {
        var tool = McpServerTool.Create(typeof(McpHeaderToolType).GetMethod(nameof(McpHeaderToolType.ToolWithBooleanHeader))!);
        var schema = tool.ProtocolTool.InputSchema;
        var props = schema.GetProperty("properties");
        var flagProp = props.GetProperty("flag");
        Assert.True(flagProp.TryGetProperty("x-mcp-header", out var headerValue));
        Assert.Equal("Flag", headerValue.GetString());
    }

    [Fact]
    public void Create_WithMcpHeaderOnNullableType_AddsExtension()
    {
        var tool = McpServerTool.Create(typeof(McpHeaderToolType).GetMethod(nameof(McpHeaderToolType.ToolWithNullableHeader))!);
        var schema = tool.ProtocolTool.InputSchema;
        var props = schema.GetProperty("properties");
        var countProp = props.GetProperty("count");
        Assert.True(countProp.TryGetProperty("x-mcp-header", out var headerValue));
        Assert.Equal("Count", headerValue.GetString());
    }

    [Fact]
    public void Create_WithoutMcpHeaderAttribute_NoXMcpHeaderExtension()
    {
        var tool = McpServerTool.Create(typeof(McpHeaderToolType).GetMethod(nameof(McpHeaderToolType.ToolWithoutHeaders))!);
        var schema = tool.ProtocolTool.InputSchema;
        var props = schema.GetProperty("properties");
        var regionProp = props.GetProperty("region");
        Assert.False(regionProp.TryGetProperty("x-mcp-header", out _));
    }

    private static class McpHeaderToolType
    {
        [McpServerTool]
        public static string ToolWithSingleHeader(
            [McpHeader("Region")] string region,
            string query)
            => "result";

        [McpServerTool]
        public static string ToolWithMultipleHeaders(
            [McpHeader("Region")] string region,
            [McpHeader("TenantId")] string tenantId,
            string query)
            => "result";

        [McpServerTool]
        public static string ToolWithDuplicateHeaders(
            [McpHeader("Region")] string region1,
            [McpHeader("REGION")] string region2)
            => "result";

        [McpServerTool]
        public static string ToolWithNonPrimitiveHeader(
            [McpHeader("Data")] object data)
            => "result";

        [McpServerTool]
        public static string ToolWithNumericHeader(
            [McpHeader("Count")] int count)
            => "result";

        [McpServerTool]
        public static string ToolWithBooleanHeader(
            [McpHeader("Flag")] bool flag)
            => "result";

        [McpServerTool]
        public static string ToolWithNullableHeader(
            [McpHeader("Count")] int? count)
            => "result";

        [McpServerTool]
        public static string ToolWithoutHeaders(string region, string query)
            => "result";

        [McpServerTool]
        public static string ToolWithUInt64Header(
            [McpHeader("Count")] ulong count)
            => "result";
    }
}
