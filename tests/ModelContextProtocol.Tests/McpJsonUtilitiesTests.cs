using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol.Protocol;

namespace ModelContextProtocol.Tests;

public static class McpJsonUtilitiesTests
{
    [Fact]
    public static void DefaultOptions_IsSingleton()
    {
        var options = McpJsonUtilities.DefaultOptions;

        Assert.NotNull(options);
        Assert.True(options.IsReadOnly);
        Assert.Same(options, McpJsonUtilities.DefaultOptions);
    }

    [Fact]
    public static void DefaultOptions_MatchesPropertyNamesCaseInsensitively()
    {
        var options = McpJsonUtilities.DefaultOptions;

        Assert.True(options.PropertyNameCaseInsensitive);

        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            var query = JsonSerializer.Deserialize<WeatherQuery>("""{"CITY":"Hefei"}""", options);
            Assert.Equal("Hefei", query?.City);
        }
    }

    private sealed class WeatherQuery
    {
        public string? City { get; set; }
    }

    [Fact]
    public static void ProtocolOptions_IsSingletonAndMatchesPropertyNamesCaseSensitively()
    {
        var options = McpJsonUtilities.ProtocolOptions;

        Assert.NotNull(options);
        Assert.True(options.IsReadOnly);
        Assert.Same(options, McpJsonUtilities.ProtocolOptions);
        Assert.NotSame(McpJsonUtilities.DefaultOptions, options);
        Assert.False(options.PropertyNameCaseInsensitive);
    }

    [Fact]
    public static void ProtocolOptions_DoesNotBindAlternatelyCasedErrorDetail()
    {
        const string Json = """{"jsonrpc":"2.0","id":1,"error":{"code":-32603,"message":"boom","Code":1,"Message":"other"}}""";

        var message = JsonSerializer.Deserialize(Json, McpJsonUtilities.ProtocolOptions.GetTypeInfo<JsonRpcMessage>());
        var error = Assert.IsType<JsonRpcError>(message);
        Assert.Equal(-32603, error.Error.Code);
        Assert.Equal("boom", error.Error.Message);

        // DefaultOptions keeps case-insensitive matching, so the later spelling wins there.
        message = JsonSerializer.Deserialize(Json, McpJsonUtilities.DefaultOptions.GetTypeInfo<JsonRpcMessage>());
        error = Assert.IsType<JsonRpcError>(message);
        Assert.Equal(1, error.Error.Code);
        Assert.Equal("other", error.Error.Message);
    }

    [Fact]
    public static void ProtocolOptions_DoesNotBindAlternatelyCasedCallToolResultFields()
    {
        const string Json = """{"content":[{"type":"text","text":"ok"}],"Content":[],"IsError":true}""";

        var result = JsonSerializer.Deserialize(Json, McpJsonUtilities.ProtocolOptions.GetTypeInfo<CallToolResult>());
        Assert.NotNull(result);
        Assert.Equal("ok", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Null(result.IsError);

        result = JsonSerializer.Deserialize(Json, McpJsonUtilities.DefaultOptions.GetTypeInfo<CallToolResult>());
        Assert.NotNull(result);
        Assert.Empty(result.Content);
        Assert.True(result.IsError);
    }

    [Fact]
    public static void DefaultOptions_UseReflectionWhenEnabled()
    {
        var options = McpJsonUtilities.DefaultOptions;
        Type anonType = new { Id = 42 }.GetType();

        Assert.Equal(JsonSerializer.IsReflectionEnabledByDefault, options.TryGetTypeInfo(anonType, out _));
    }

    [Fact]
    public static void DefaultOptions_UnknownEnumHandling()
    {
        var options = McpJsonUtilities.DefaultOptions;

        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            Assert.Equal("\"A\"", JsonSerializer.Serialize(EnumWithoutAnnotation.A, options));
            Assert.Equal("\"A\"", JsonSerializer.Serialize(EnumWithAnnotation.A, options));
        }
        else
        {
            options = new(options) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
            Assert.Equal("1", JsonSerializer.Serialize(EnumWithoutAnnotation.A, options));
            Assert.Equal("\"A\"", JsonSerializer.Serialize(EnumWithAnnotation.A, options));
        }
    }

    [Fact]
    public static void DefaultOptions_CanSerializeIEnumerableOfContentBlock()
    {
        var options = McpJsonUtilities.DefaultOptions;
        
        // Create an IEnumerable<ContentBlock> with different content types
        IEnumerable<ContentBlock> contentBlocks = new List<ContentBlock>
        {
            new TextContentBlock { Text = "Hello World" },
            new TextContentBlock { Text = "Test message" }
        };

        // Should not throw NotSupportedException
        string json = JsonSerializer.Serialize(contentBlocks, options);
        
        Assert.NotNull(json);
        Assert.Contains("Hello World", json);
        Assert.Contains("Test message", json);
        Assert.Contains("\"type\":\"text\"", json);
        
        // Should also be able to deserialize back
        var deserialized = JsonSerializer.Deserialize<IEnumerable<ContentBlock>>(json, options);
        Assert.NotNull(deserialized);
        var deserializedList = deserialized.ToList();
        Assert.Equal(2, deserializedList.Count);
        Assert.All(deserializedList, cb => Assert.Equal("text", cb.Type));
        
        var textBlocks = deserializedList.Cast<TextContentBlock>().ToArray();
        Assert.Equal("Hello World", textBlocks[0].Text);
        Assert.Equal("Test message", textBlocks[1].Text);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("42")]
    [InlineData("-7")]
    [InlineData("\"1\"")]
    [InlineData("\"42\"")]
    [InlineData("\"-7\"")]
    public static void DefaultOptions_RejectsIntegerValuesForUserDefinedEnums(string json)
    {
        if (!JsonSerializer.IsReflectionEnabledByDefault)
        {
            return;
        }

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<EnumWithoutAnnotation>(json, McpJsonUtilities.DefaultOptions));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<EnumWithoutAnnotation?>(json, McpJsonUtilities.DefaultOptions));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<EnumWithoutAnnotation[]>($"[{json}]", McpJsonUtilities.DefaultOptions));
    }

    [Fact]
    public static void DefaultOptions_AcceptsStringValuesAndRejectsUndefinedSerializationForUserDefinedEnums()
    {
        if (!JsonSerializer.IsReflectionEnabledByDefault)
        {
            return;
        }

        Assert.Equal(EnumWithoutAnnotation.A, JsonSerializer.Deserialize<EnumWithoutAnnotation>("\"A\"", McpJsonUtilities.DefaultOptions));
        Assert.Equal(EnumWithoutAnnotation.B, JsonSerializer.Deserialize<EnumWithoutAnnotation>("\"b\"", McpJsonUtilities.DefaultOptions));
        Assert.Null(JsonSerializer.Deserialize<EnumWithoutAnnotation?>("null", McpJsonUtilities.DefaultOptions));
        Assert.Equal([EnumWithoutAnnotation.A, EnumWithoutAnnotation.C], JsonSerializer.Deserialize<EnumWithoutAnnotation[]>("""["A","C"]""", McpJsonUtilities.DefaultOptions));

        Assert.Equal("\"Read, Write\"", JsonSerializer.Serialize(FlagsEnum.Read | FlagsEnum.Write, McpJsonUtilities.DefaultOptions));
        Assert.Equal(FlagsEnum.Read | FlagsEnum.Write, JsonSerializer.Deserialize<FlagsEnum>("\"Read, Write\"", McpJsonUtilities.DefaultOptions));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<FlagsEnum>("3", McpJsonUtilities.DefaultOptions));

        Assert.Throws<JsonException>(() => JsonSerializer.Serialize((EnumWithoutAnnotation)42, McpJsonUtilities.DefaultOptions));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("42")]
    [InlineData("-1")]
    [InlineData("\"0\"")]
    [InlineData("\"42\"")]
    public static void ProtocolEnums_RejectIntegerValues(string json)
    {
        foreach (JsonSerializerOptions options in new[] { McpJsonUtilities.DefaultOptions, McpJsonUtilities.ProtocolOptions })
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Role>(json, options));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LoggingLevel>(json, options));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CacheScope>(json, options));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ContextInclusion>(json, options));
        }

        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Role>(json, JsonSerializerOptions.Default));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LoggingLevel>(json, JsonSerializerOptions.Default));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<CacheScope>(json, JsonSerializerOptions.Default));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ContextInclusion>(json, JsonSerializerOptions.Default));
        }
    }

    [Fact]
    public static void ProtocolEnums_RoundTripValidStringsAndRejectUndefinedSerialization()
    {
        foreach (JsonSerializerOptions options in new[] { McpJsonUtilities.DefaultOptions, McpJsonUtilities.ProtocolOptions })
        {
            Assert.Equal("\"user\"", JsonSerializer.Serialize(Role.User, options));
            Assert.Equal(Role.Assistant, JsonSerializer.Deserialize<Role>("\"assistant\"", options));
            Assert.Throws<JsonException>(() => JsonSerializer.Serialize((Role)42, options));

            Assert.Equal("\"debug\"", JsonSerializer.Serialize(LoggingLevel.Debug, options));
            Assert.Equal(LoggingLevel.Critical, JsonSerializer.Deserialize<LoggingLevel>("\"critical\"", options));
            Assert.Throws<JsonException>(() => JsonSerializer.Serialize((LoggingLevel)99, options));

            Assert.Equal("\"public\"", JsonSerializer.Serialize(CacheScope.Public, options));
            Assert.Equal(CacheScope.Private, JsonSerializer.Deserialize<CacheScope>("\"private\"", options));
            Assert.Throws<JsonException>(() => JsonSerializer.Serialize((CacheScope)42, options));

            Assert.Equal("\"thisServer\"", JsonSerializer.Serialize(ContextInclusion.ThisServer, options));
            Assert.Equal(ContextInclusion.AllServers, JsonSerializer.Deserialize<ContextInclusion>("\"allServers\"", options));
            Assert.Throws<JsonException>(() => JsonSerializer.Serialize((ContextInclusion)42, options));
        }
    }

    public enum EnumWithoutAnnotation { A = 1, B = 2, C = 3 }

    [Flags]
    public enum FlagsEnum { None = 0, Read = 1, Write = 2 }

    [JsonConverter(typeof(JsonStringEnumConverter<EnumWithAnnotation>))]
    public enum EnumWithAnnotation { A = 1, B = 2, C = 3 }
}
