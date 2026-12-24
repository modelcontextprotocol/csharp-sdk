using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Refuses a file of a tool call: the call is answered with a <c>CallToolResult</c> whose <c>isError</c> is
/// <see langword="true"/> and whose text is <see cref="Exception.Message"/>, and the tool does not run.
/// </summary>
/// <remarks>
/// <para>
/// The server throws it for a file that fails a check, such as an unaccepted type, a size over the limit, a digest
/// mismatch, or an exceeded staging quota. An <see cref="McpFileUploadStore"/> can throw it from
/// <see cref="McpFileUploadStore.CreateTargetAsync"/> to refuse a target (for example, because its own quota for the
/// principal is used up), and from <see cref="McpFileUploadStore.VerifyAsync"/> or
/// <see cref="McpFileUploadStore.FinalizeAsync"/> to refuse bytes; the server then deletes the staged bytes of the call.
/// Any other exception from a store fails the request with a JSON-RPC error.
/// </para>
/// <para>
/// The message is sent to the client. Do not put secrets, such as target URLs or storage keys, into it.
/// </para>
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFileRejectedException : Exception
{
    /// <summary>Initializes a new instance with a message for the client.</summary>
    /// <param name="message">Why the file was refused; sent to the client.</param>
    public McpFileRejectedException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance with a message for the client and the exception that caused it.</summary>
    /// <param name="message">Why the file was refused; sent to the client.</param>
    /// <param name="innerException">The cause, which is not sent to the client.</param>
    public McpFileRejectedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
