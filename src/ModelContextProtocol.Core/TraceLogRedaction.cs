using ModelContextProtocol.Protocol;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelContextProtocol;

/// <summary>
/// Formats JSON-RPC messages for <c>Trace</c>-level logs, redacting sensitive values. See <see cref="McpLogRedaction"/>.
/// </summary>
/// <remarks>
/// Callers must check that <c>Trace</c> logging is enabled first: formatting allocates, and redaction parses and copies.
/// </remarks>
internal static class TraceLogRedaction
{
    public const string RedactedValue = "[REDACTED]";

    private const string RequestStateProperty = "requestState";
    private const string RequestStateToken = "\"requestState\"";

    private static readonly object s_gate = new();
    private static Registration[] s_registrations = [];

    public static IDisposable AddRedactor(Action<JsonObject> redactor)
    {
        var registration = new Registration(redactor);
        lock (s_gate)
        {
            s_registrations = [.. s_registrations, registration];
        }

        return registration;
    }

    /// <summary>Formats a message for a <c>Trace</c>-level log.</summary>
    public static string Format(JsonRpcMessage message)
    {
        var registrations = Volatile.Read(ref s_registrations);
        if (registrations.Length == 0 && !HasRequestState(message))
        {
            return JsonSerializer.Serialize(message, McpJsonUtilities.JsonContext.Default.JsonRpcMessage);
        }

        return JsonSerializer.SerializeToNode(message, McpJsonUtilities.JsonContext.Default.JsonRpcMessage) is JsonObject copy
            ? RedactToString(copy, registrations, member: null)
            : JsonSerializer.Serialize(message, McpJsonUtilities.JsonContext.Default.JsonRpcMessage);
    }

    /// <summary>Formats the <c>result</c> of a response for a <c>Trace</c>-level log.</summary>
    public static string FormatResult(JsonRpcResponse response)
    {
        var registrations = Volatile.Read(ref s_registrations);
        if (registrations.Length == 0 && !HasRequestState(response))
        {
            return response.Result?.ToJsonString() ?? "null";
        }

        return JsonSerializer.SerializeToNode(response, McpJsonUtilities.JsonContext.Default.JsonRpcMessage) is JsonObject copy
            ? RedactToString(copy, registrations, member: "result")
            : response.Result?.ToJsonString() ?? "null";
    }

    /// <summary>Formats the text of a message, as read from or written to a transport, for a <c>Trace</c>-level log.</summary>
    public static string FormatText(string text)
    {
        var registrations = Volatile.Read(ref s_registrations);
        if (registrations.Length == 0 && text.IndexOf(RequestStateToken, StringComparison.Ordinal) < 0)
        {
            return text;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            // Not JSON, so there is no structure to redact, but it may still hold the values the redactors look for.
            return $"[{text.Length} characters of unparsable message text withheld]";
        }

        switch (node)
        {
            case JsonObject message:
                return RedactToString(message, registrations, member: null);

            case JsonArray batch:
                foreach (var element in batch)
                {
                    if (element is JsonObject batchMessage && !TryRedact(batchMessage, registrations))
                    {
                        return RedactionFailedPlaceholder;
                    }
                }

                return batch.ToJsonString();

            default:
                return text;
        }
    }

    private const string RedactionFailedPlaceholder = "[message withheld: a redactor failed]";

    private static string RedactToString(JsonObject message, Registration[] registrations, string? member)
    {
        if (!TryRedact(message, registrations))
        {
            return RedactionFailedPlaceholder;
        }

        return member is null ? message.ToJsonString() : message[member]?.ToJsonString() ?? "null";
    }

    private static bool TryRedact(JsonObject message, Registration[] registrations)
    {
        try
        {
            RedactRequestState(message["params"]);
            RedactRequestState(message["result"]);

            foreach (var registration in registrations)
            {
                registration.Redactor?.Invoke(message);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void RedactRequestState(JsonNode? node)
    {
        if (node is JsonObject obj && obj[RequestStateProperty] is not null)
        {
            obj[RequestStateProperty] = RedactedValue;
        }
    }

    private static bool HasRequestState(JsonRpcMessage message) => message switch
    {
        JsonRpcRequest request => request.Params is JsonObject parameters && parameters[RequestStateProperty] is not null,
        JsonRpcResponse response => response.Result is JsonObject result && result[RequestStateProperty] is not null,
        _ => false,
    };

    private sealed class Registration(Action<JsonObject> redactor) : IDisposable
    {
        public Action<JsonObject>? Redactor { get; private set; } = redactor;

        public void Dispose()
        {
            lock (s_gate)
            {
                Redactor = null;
                s_registrations = Array.FindAll(s_registrations, r => !ReferenceEquals(r, this));
            }
        }
    }
}
