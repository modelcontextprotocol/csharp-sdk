using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Tests.Utils;
using System.Buffers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;

namespace ModelContextProtocol.Tests.Protocol;

public class LargeContentSerializationTests
{
    private const int ChunkSize = 16 * 1024;

    private static string BuildLargeTextWithSurrogatesAtChunkBoundaries()
    {
        // Build a string > 64K with quotes, backslashes, non-ASCII text, and surrogate pairs
        // straddling multiple 16K segment boundaries (index ChunkSize - 1, 2 * ChunkSize - 1, etc.).
        const int targetLength = 80 * 1024;
        var sb = new StringBuilder(targetLength + 64);

        while (sb.Length < targetLength)
        {
            int nextBoundary = ((sb.Length / ChunkSize) + 1) * ChunkSize;
            int distanceToBoundary = nextBoundary - sb.Length;

            if (distanceToBoundary == 1)
            {
                // Place a surrogate pair ("😀" = 2 UTF-16 chars) across the exact 16K boundary.
                sb.Append("😀");
            }
            else if (distanceToBoundary <= 24)
            {
                sb.Append('a', distanceToBoundary - 1);
            }
            else
            {
                sb.Append("{\"name\":\"台積電\",\"quote\":\"\\\"ok\\\"\",\"path\":\"a\\\\b\"},");
            }
        }

        return sb.ToString();
    }

    private static byte[] BuildLargeBase64Payload()
    {
        // Deterministic raw bytes (> 64K when base64-encoded) that produce '+', '/', and '=' in base64.
        byte[] raw = new byte[60 * 1024];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = (byte)((i * 31 + 0xFB) & 0xFF);
        }

        return Encoding.UTF8.GetBytes(Convert.ToBase64String(raw));
    }

    [Fact]
    public void TextContentBlock_LargeTextWithBoundarySurrogates_RoundTripsAndMatchesSingleWrite()
    {
        string largeText = BuildLargeTextWithSurrogatesAtChunkBoundaries();
        var block = new TextContentBlock { Text = largeText };

        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes<ContentBlock>(block, McpJsonUtilities.DefaultOptions);

        // Verify byte-for-byte identity against unsegmented Utf8JsonWriter.WriteString.
        var expectedBuffer = new ArrayBufferWriter<byte>(serialized.Length);
        using (var writer = new Utf8JsonWriter(expectedBuffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("text", largeText);
            writer.WriteEndObject();
        }

        Assert.Equal(expectedBuffer.WrittenSpan.ToArray(), serialized);

        var roundTripped = JsonSerializer.Deserialize<ContentBlock>(serialized, McpJsonUtilities.DefaultOptions);
        var textBlock = Assert.IsType<TextContentBlock>(roundTripped);
        Assert.Equal(largeText, textBlock.Text);
    }

    [Fact]
    public void ImageContentBlock_LargeBase64Data_RoundTripsAndMatchesSingleWrite()
    {
        byte[] base64Bytes = BuildLargeBase64Payload();
        var block = new ImageContentBlock { Data = base64Bytes, MimeType = "image/png" };

        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes<ContentBlock>(block, McpJsonUtilities.DefaultOptions);

        var expectedBuffer = new ArrayBufferWriter<byte>(serialized.Length);
        using (var writer = new Utf8JsonWriter(expectedBuffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "image");
            writer.WriteString("data", base64Bytes);
            writer.WriteString("mimeType", "image/png");
            writer.WriteEndObject();
        }

        Assert.Equal(expectedBuffer.WrittenSpan.ToArray(), serialized);

        var roundTripped = JsonSerializer.Deserialize<ContentBlock>(serialized, McpJsonUtilities.DefaultOptions);
        var imageBlock = Assert.IsType<ImageContentBlock>(roundTripped);
        Assert.Equal(base64Bytes, imageBlock.Data.ToArray());
        Assert.Equal("image/png", imageBlock.MimeType);
    }

    [Fact]
    public void AudioContentBlock_LargeBase64Data_RoundTrips()
    {
        byte[] base64Bytes = BuildLargeBase64Payload();
        var block = new AudioContentBlock { Data = base64Bytes, MimeType = "audio/wav" };

        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes<ContentBlock>(block, McpJsonUtilities.DefaultOptions);
        var roundTripped = JsonSerializer.Deserialize<ContentBlock>(serialized, McpJsonUtilities.DefaultOptions);

        var audioBlock = Assert.IsType<AudioContentBlock>(roundTripped);
        Assert.Equal(base64Bytes, audioBlock.Data.ToArray());
        Assert.Equal("audio/wav", audioBlock.MimeType);
    }

    [Fact]
    public void TextResourceContents_LargeTextWithBoundarySurrogates_RoundTrips()
    {
        string largeText = BuildLargeTextWithSurrogatesAtChunkBoundaries();
        var resource = new TextResourceContents
        {
            Uri = "file:///large.json",
            MimeType = "application/json",
            Text = largeText,
        };

        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes<ResourceContents>(resource, McpJsonUtilities.DefaultOptions);
        var roundTripped = JsonSerializer.Deserialize<ResourceContents>(serialized, McpJsonUtilities.DefaultOptions);

        var textResource = Assert.IsType<TextResourceContents>(roundTripped);
        Assert.Equal("file:///large.json", textResource.Uri);
        Assert.Equal("application/json", textResource.MimeType);
        Assert.Equal(largeText, textResource.Text);
    }

    [Fact]
    public void BlobResourceContents_LargeBase64Blob_RoundTrips()
    {
        byte[] base64Bytes = BuildLargeBase64Payload();
        var resource = new BlobResourceContents
        {
            Uri = "file:///large.bin",
            MimeType = "application/octet-stream",
            Blob = base64Bytes,
        };

        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes<ResourceContents>(resource, McpJsonUtilities.DefaultOptions);
        var roundTripped = JsonSerializer.Deserialize<ResourceContents>(serialized, McpJsonUtilities.DefaultOptions);

        var blobResource = Assert.IsType<BlobResourceContents>(roundTripped);
        Assert.Equal("file:///large.bin", blobResource.Uri);
        Assert.Equal("application/octet-stream", blobResource.MimeType);
        Assert.Equal(base64Bytes, blobResource.Blob.ToArray());
    }

    [Fact]
    public async Task SseResponseStreamTransport_LargeJsonRpcResponse_FramesValidSingleLineSseEvent()
    {
        string largeText = BuildLargeTextWithSurrogatesAtChunkBoundaries();
        var callToolResult = new CallToolResult
        {
            Content = [new TextContentBlock { Text = largeText }],
        };

        var message = new JsonRpcResponse
        {
            Id = new RequestId(42),
            Result = JsonSerializer.SerializeToNode(callToolResult, McpJsonUtilities.DefaultOptions),
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestConstants.DefaultTimeout);

        using var responseStream = new MemoryStream();
        await using var transport = new SseResponseStreamTransport(responseStream, "/messages");
        var runTask = transport.RunAsync(cts.Token);

        await transport.SendMessageAsync(message, cts.Token);
        await transport.DisposeAsync();
        await runTask;

        responseStream.Position = 0;
        var events = new List<SseItem<string>>();
        await foreach (var sseItem in SseParser.Create(responseStream).EnumerateAsync(cts.Token))
        {
            events.Add(sseItem);
        }

        // First event is the endpoint event; second event is the JSON-RPC message.
        Assert.Equal(2, events.Count);
        Assert.Equal("endpoint", events[0].EventType);
        Assert.Equal("message", events[1].EventType);
        Assert.DoesNotContain('\n', events[1].Data);
        Assert.DoesNotContain('\r', events[1].Data);

        var roundTrippedMessage = JsonSerializer.Deserialize<JsonRpcResponse>(events[1].Data, McpJsonUtilities.DefaultOptions);
        Assert.NotNull(roundTrippedMessage);
        Assert.Equal(new RequestId(42), roundTrippedMessage.Id);

        var roundTrippedResult = JsonSerializer.Deserialize<CallToolResult>(roundTrippedMessage.Result, McpJsonUtilities.DefaultOptions);
        Assert.NotNull(roundTrippedResult);
        var textBlock = Assert.IsType<TextContentBlock>(Assert.Single(roundTrippedResult.Content));
        Assert.Equal(largeText, textBlock.Text);
    }

#if NET10_0_OR_GREATER
    [Fact]
    public void TextContentBlock_LargeTextSerialization_BoundsEscapeScratchAllocation()
    {
        // Build a ~1 MB payload rich in quotes and non-ASCII characters that require escaping.
        var sb = new StringBuilder(1_048_576);
        while (sb.Length < 1_000_000)
        {
            sb.Append("{\"name\":\"台積電\",\"quote\":\"\\\"value\\\"\"},");
        }
        string payload = sb.ToString();
        var block = new TextContentBlock { Text = payload };

        // Pre-size output buffer for worst-case \uXXXX escaping (6 bytes/char) so allocations
        // measure only converter/writer scratch overhead and not output buffer growth.
        var outputBuffer = new ArrayBufferWriter<byte>(payload.Length * 6 + 256);
        using var writer = new Utf8JsonWriter(outputBuffer);

        // Warm up type metadata before measuring.
        JsonSerializer.Serialize(writer, (ContentBlock)new TextContentBlock { Text = "warmup" }, McpJsonUtilities.DefaultOptions);
        outputBuffer.Clear();
        writer.Reset(outputBuffer);

        long before = GC.GetAllocatedBytesForCurrentThread();
        JsonSerializer.Serialize(writer, (ContentBlock)block, McpJsonUtilities.DefaultOptions);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Without segmented writes, escaping 1M chars rents/allocates an 8-16 MB scratch buffer.
        // With 16K segmented writes, scratch allocation stays well under 1 MB.
        Assert.True(allocated < 1_024 * 1_024, $"Expected < 1 MiB scratch allocation, got {allocated:N0} bytes.");
    }
#endif
}
