using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ModelContextProtocol.Tests;

public static class BigIntegerSerializationTests
{
    public static TheoryData<string> IntegerValues => new()
    {
        "0",
        "-1",
        "9223372036854775807",
        "9223372036854775808",
        "-9223372036854775809",
        "123456789012345678901234567890",
        "-123456789012345678901234567890",
    };

    [Theory]
    [MemberData(nameof(IntegerValues))]
    public static void DefaultOptions_SerializesBigIntegerAsExactNumber(string text)
    {
        BigInteger value = BigInteger.Parse(text);

        Assert.Equal(text, JsonSerializer.Serialize(value, McpJsonUtilities.DefaultOptions));
        Assert.Equal(text, JsonSerializer.Serialize(value, McpJsonUtilities.ProtocolOptions));
    }

    [Theory]
    [MemberData(nameof(IntegerValues))]
    public static void DefaultOptions_DeserializesBigIntegerFromNumberAndString(string text)
    {
        BigInteger expected = BigInteger.Parse(text);

        Assert.Equal(expected, JsonSerializer.Deserialize<BigInteger>(text, McpJsonUtilities.DefaultOptions));
        Assert.Equal(expected, JsonSerializer.Deserialize<BigInteger>($"\"{text}\"", McpJsonUtilities.DefaultOptions));
    }

    [Fact]
    public static void DefaultOptions_RoundTripsNullableBigInteger()
    {
        BigInteger? value = BigInteger.Parse("98765432109876543210");

        Assert.Equal("98765432109876543210", JsonSerializer.Serialize(value, McpJsonUtilities.DefaultOptions));
        Assert.Equal(value, JsonSerializer.Deserialize<BigInteger?>("98765432109876543210", McpJsonUtilities.DefaultOptions));
        Assert.Equal("null", JsonSerializer.Serialize((BigInteger?)null, McpJsonUtilities.DefaultOptions));
        Assert.Null(JsonSerializer.Deserialize<BigInteger?>("null", McpJsonUtilities.DefaultOptions));
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("1.0")]
    [InlineData("1e3")]
    [InlineData("\"1.5\"")]
    [InlineData("\"abc\"")]
    [InlineData("\"\"")]
    [InlineData("\" 1\"")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    public static void DefaultOptions_RejectsNonIntegerBigInteger(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BigInteger>(json, McpJsonUtilities.DefaultOptions));
    }

    [Fact]
    public static void StrictNumberHandling_RejectsBigIntegerString()
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions) { NumberHandling = JsonNumberHandling.Strict };

        Assert.Equal(new BigInteger(5), JsonSerializer.Deserialize<BigInteger>("5", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BigInteger>("\"5\"", options));
    }

    [Fact]
    public static void WriteAsStringNumberHandling_WritesBigIntegerAsString()
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions) { NumberHandling = JsonNumberHandling.WriteAsString };

        Assert.Equal("\"123456789012345678901234567890\"", JsonSerializer.Serialize(BigInteger.Parse("123456789012345678901234567890"), options));
    }

    [Fact]
    public static void DefaultOptions_SerializesBigIntegerCollectionsAndProperties()
    {
        JsonSerializerOptions options = CreateReflectionOptions();
        BigInteger big = BigInteger.Parse("123456789012345678901234567890");
        var holder = new BigIntegerHolder(big, null, [1, big], new() { [big] = big });

        string json = JsonSerializer.Serialize(holder, options);

        Assert.Equal(
            """{"value":123456789012345678901234567890,"maybe":null,"many":[1,123456789012345678901234567890],"byKey":{"123456789012345678901234567890":123456789012345678901234567890}}""",
            json);

        BigIntegerHolder? roundTripped = JsonSerializer.Deserialize<BigIntegerHolder>(json, options);
        Assert.NotNull(roundTripped);
        Assert.Equal(big, roundTripped.Value);
        Assert.Null(roundTripped.Maybe);
        Assert.Equal([1, big], roundTripped.Many);
        Assert.Equal(big, roundTripped.ByKey[big]);
    }

    // Reflection is disabled for this test project, so user-defined types need an explicit reflection resolver.
    private static JsonSerializerOptions CreateReflectionOptions()
    {
        JsonSerializerOptions options = new(McpJsonUtilities.DefaultOptions);
        options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        return options;
    }

    private sealed record BigIntegerHolder(BigInteger Value, BigInteger? Maybe, List<BigInteger> Many, Dictionary<BigInteger, BigInteger> ByKey);
}
