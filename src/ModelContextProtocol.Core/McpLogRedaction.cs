using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace ModelContextProtocol;

/// <summary>
/// Redacts sensitive values from the JSON-RPC messages that the SDK writes to <c>Trace</c>-level logs.
/// </summary>
/// <remarks>
/// Before a message is logged at <c>Trace</c> level, the SDK redacts <c>requestState</c> and then runs the redactors
/// registered with <see cref="AddRedactor"/>, on a copy of the message. Received text that is not valid JSON is withheld
/// if it contains a member name (<c>"name":</c>), which a value to redact could follow, and either a redactor is registered
/// or the text contains <c>"requestState"</c>. Any other text is logged as it is.
/// </remarks>
[Experimental(Experimentals.Extensibility_DiagnosticId, UrlFormat = Experimentals.Extensibility_Url)]
public static class McpLogRedaction
{
    /// <summary>The value that replaces a redacted value in a logged message.</summary>
    public const string RedactedValue = TraceLogRedaction.RedactedValue;

    /// <summary>
    /// Registers a redactor that runs on every JSON-RPC message the SDK logs at <c>Trace</c> level, in this process.
    /// </summary>
    /// <param name="redactor">
    /// A callback that receives a private copy of one JSON-RPC message (a request, notification, response or error, with
    /// its <c>jsonrpc</c>, <c>id</c>, <c>method</c>, <c>params</c>, <c>result</c> and <c>error</c> members as they were
    /// sent or received) and replaces sensitive values in it, in place, for example with <see cref="RedactedValue"/>.
    /// </param>
    /// <returns>An object that unregisters the redactor when disposed.</returns>
    /// <remarks>
    /// Redactors are process-wide, so register each once. They run in registration order, possibly concurrently, must
    /// leave values they do not recognize alone, and must not throw: a message whose redaction throws is logged as a
    /// placeholder.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="redactor"/> is <see langword="null"/>.</exception>
    public static IDisposable AddRedactor(Action<JsonObject> redactor)
    {
        Throw.IfNull(redactor);
        return TraceLogRedaction.AddRedactor(redactor);
    }
}
