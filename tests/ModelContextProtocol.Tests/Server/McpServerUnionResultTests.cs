using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

#if !NET11_0_OR_GREATER
// The SDK's current test targets predate the runtime interface implemented by C# unions.
// This shim exercises the same contract without requiring .NET 11 in the CI matrix.
namespace System.Runtime.CompilerServices
{
    public interface IUnion
    {
        object? Value { get; }
    }
}
#endif

namespace ModelContextProtocol.Tests.Server
{
    public class McpServerUnionResultTests
    {
        private static readonly JsonSerializerOptions s_serializerOptions = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

        private sealed record ValueContainer(string Value);

        private readonly struct TestUnion(object? value) : System.Runtime.CompilerServices.IUnion
        {
            object? System.Runtime.CompilerServices.IUnion.Value => value;
        }

        private static RequestContext<CallToolRequestParams> ToolRequest(string? protocolVersion = null)
        {
            Mock<McpServer> server = new();
            server.SetupGet(s => s.NegotiatedProtocolVersion).Returns(protocolVersion);
            return new(server.Object, new JsonRpcRequest { Method = "tools/call" }, new() { Name = "union" });
        }

        [Fact]
        public async Task Tool_UnionString_UsesTextContent()
        {
            McpServerTool tool = McpServerTool.Create(() => new TestUnion("hello"), new() { Name = "union", SerializerOptions = s_serializerOptions });

            CallToolResult result = await tool.InvokeAsync(ToolRequest(), TestContext.Current.CancellationToken);

            Assert.Equal("hello", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        }

        [Fact]
        public async Task Tool_NonUnionValueProperty_IsNotUnwrapped()
        {
            McpServerTool tool = McpServerTool.Create(() => new ValueContainer("hello"), new() { Name = "value", SerializerOptions = s_serializerOptions });

            CallToolResult result = await tool.InvokeAsync(ToolRequest(), TestContext.Current.CancellationToken);

            Assert.StartsWith("{", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        }

        [Fact]
        public async Task Tool_UnionImage_PreservesImageContent()
        {
            ImageContentBlock image = ImageContentBlock.FromBytes(new byte[] { 1, 2, 3 }, "image/png");
            McpServerTool tool = McpServerTool.Create(() => new TestUnion(image), new() { Name = "union", SerializerOptions = s_serializerOptions });

            CallToolResult result = await tool.InvokeAsync(ToolRequest(), TestContext.Current.CancellationToken);

            Assert.Same(image, Assert.IsType<ImageContentBlock>(Assert.Single(result.Content)));
        }

        [Fact]
        public async Task Tool_UnionCallToolResult_PassesThroughResult()
        {
            CallToolResult expected = new()
            {
                Content = [new TextContentBlock { Text = "failed" }],
                IsError = true,
                StructuredContent = JsonDocument.Parse("""{"reason":"test"}""").RootElement.Clone(),
            };
            McpServerTool tool = McpServerTool.Create(() => new TestUnion(expected), new() { Name = "union", SerializerOptions = s_serializerOptions });

            CallToolResult result = await tool.InvokeAsync(ToolRequest(), TestContext.Current.CancellationToken);

            Assert.Same(expected, result);
        }

        [Theory]
        [InlineData("2025-11-25", true)]
        [InlineData("2026-07-28", false)]
        public async Task Tool_UnionStructuredString_UsesActiveValue(string protocolVersion, bool expectEnvelope)
        {
            McpServerTool tool = McpServerTool.Create(() => new TestUnion("hello"), new()
            {
                Name = "union",
                SerializerOptions = s_serializerOptions,
                UseStructuredContent = true,
                OutputSchema = JsonDocument.Parse("""{"type":"string"}""").RootElement.Clone(),
            });

            CallToolResult result = await tool.InvokeAsync(ToolRequest(protocolVersion), TestContext.Current.CancellationToken);

            Assert.Equal("hello", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
            Assert.NotNull(result.StructuredContent);
            JsonElement content = result.StructuredContent.Value;
            Assert.Equal("hello", expectEnvelope ? content.GetProperty("result").GetString() : content.GetString());
            Assert.Equal(expectEnvelope ? JsonValueKind.Object : JsonValueKind.String, content.ValueKind);
        }

        [Fact]
        public async Task Prompt_UnionString_UsesTextMessage()
        {
            McpServerPrompt prompt = McpServerPrompt.Create(() => new TestUnion("hello"), new() { Name = "union", SerializerOptions = s_serializerOptions });
            Mock<McpServer> server = new();
            RequestContext<GetPromptRequestParams> request = new(server.Object, new JsonRpcRequest { Method = "prompts/get" }, new() { Name = "union" });

            GetPromptResult result = await prompt.GetAsync(request, TestContext.Current.CancellationToken);

            Assert.Equal("hello", Assert.IsType<TextContentBlock>(Assert.Single(result.Messages).Content).Text);
        }

        [Fact]
        public async Task Prompt_UnionPromptMessage_PreservesMessage()
        {
            PromptMessage expected = new() { Role = Role.Assistant, Content = new TextContentBlock { Text = "hello" } };
            McpServerPrompt prompt = McpServerPrompt.Create(() => new TestUnion(expected), new() { Name = "union", SerializerOptions = s_serializerOptions });
            Mock<McpServer> server = new();
            RequestContext<GetPromptRequestParams> request = new(server.Object, new JsonRpcRequest { Method = "prompts/get" }, new() { Name = "union" });

            GetPromptResult result = await prompt.GetAsync(request, TestContext.Current.CancellationToken);

            Assert.Same(expected, Assert.Single(result.Messages));
        }

        [Fact]
        public async Task Resource_UnionString_UsesTextResource()
        {
            McpServerResource resource = McpServerResource.Create(() => new TestUnion("hello"), new() { Name = "union", SerializerOptions = s_serializerOptions });
            Mock<McpServer> server = new();
            RequestContext<ReadResourceRequestParams> request = new(server.Object, new JsonRpcRequest { Method = "resources/read" }, new() { Uri = "resource://mcp/union" });

            ReadResourceResult result = await resource.ReadAsync(request, TestContext.Current.CancellationToken);

            Assert.Equal("hello", Assert.IsType<TextResourceContents>(Assert.Single(result.Contents)).Text);
        }

        [Fact]
        public async Task Resource_UnionResourceContents_PreservesResource()
        {
            TextResourceContents expected = new() { Uri = "resource://mcp/union", Text = "hello" };
            McpServerResource resource = McpServerResource.Create(() => new TestUnion(expected), new() { Name = "union", SerializerOptions = s_serializerOptions });
            Mock<McpServer> server = new();
            RequestContext<ReadResourceRequestParams> request = new(server.Object, new JsonRpcRequest { Method = "resources/read" }, new() { Uri = expected.Uri });

            ReadResourceResult result = await resource.ReadAsync(request, TestContext.Current.CancellationToken);

            Assert.Same(expected, Assert.Single(result.Contents));
        }
    }
}
