using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>A file transfer failed or a target was rejected. When it ends a tool call, the tool did not run, but some bytes may have been stored at the target.</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFileTransferException : McpException
{
    /// <summary>Initializes a new instance of the <see cref="McpFileTransferException"/> class.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The inner exception.</param>
    public McpFileTransferException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
