using System.Diagnostics.CodeAnalysis;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Marks a tool that can only return its result as a download target: a <c>tools/call</c> request that did not declare
/// the <c>download</c> setting of the files extension is answered with a <c>-32021</c> (missing required client
/// capability) error before the tool runs.
/// </summary>
/// <remarks>
/// Put it on the tool's method, or add an instance to <c>McpServerToolCreateOptions.Metadata</c> for a tool created
/// another way. Without it, a tool checks <see cref="McpToolFiles.ClientAcceptsDownloads"/> itself.
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class McpRequiresDownloadAttribute : Attribute;
