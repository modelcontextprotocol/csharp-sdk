using System.Net;
#if NET
using System.Net.Sockets;
#else
using System.Diagnostics;
#endif

namespace ModelContextProtocol.Extensions.Files;

/// <summary>Creates the HTTP handler <see cref="McpFilesClient"/> uses when the host supplies none.</summary>
/// <remarks>
/// No cookies, credentials, client certificates, proxy or redirects. On .NET, each connection resolves the host and
/// connects only to globally reachable addresses, so DNS rebinding cannot reach a private address. The netstandard2.0
/// build cannot check connections (see <see cref="AddressPolicy.AllowlistOnly"/>). Transfers do not carry the host's trace
/// context to an address the server chose; on .NET, HTTP client instrumentation does not record their URLs either.
/// </remarks>
internal static class TransferHttpHandler
{
    /// <summary>Creates a handler; with <paramref name="checkAddresses"/>, on .NET, each connection checks the address it connects to.</summary>
    public static HttpMessageHandler Create(bool checkAddresses)
    {
#if NET
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            UseProxy = false,

            // Sends no traceparent or baggage, and starts no activity, which would record the target's URL.
            ActivityHeadersPropagator = null,

            // size and digest describe the file after any Content-Encoding is removed; the download counts decoded bytes,
            // so its size check also bounds a compressed body.
            AutomaticDecompression = DecompressionMethods.All,
        };
        if (checkAddresses)
        {
            handler.ConnectCallback = ConnectAsync;
        }

        return handler;
#else
        return new NoAmbientActivityHandler(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false,
            Credentials = null,
            UseProxy = false,
            ClientCertificateOptions = ClientCertificateOption.Manual,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        });
#endif
    }

#if !NET
    /// <summary>
    /// Hides the host's current activity from the inner handler, which would send it as <c>traceparent</c> and
    /// <c>baggage</c> (.NET 8 and 9 load this build). An instrumented host still gets an activity of its own per request.
    /// </summary>
    private sealed class NoAmbientActivityHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Set in an async method, so the caller's own activity is back when it returns.
            Activity.Current = null;
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }
#endif

    /// <summary>
    /// Whether the created handler checks the address of every connection. Only the .NET build can.
    /// </summary>
    public static bool ChecksConnections =>
#if NET
        true;
#else
        false;
#endif

#if NET
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);

        if (addresses.Length == 0 || !addresses.All(SpecialPurposeAddresses.IsGloballyReachable))
        {
            throw new AddressNotAllowedException($"'{host}' resolves to an address that is not globally reachable.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
#endif
}

/// <summary>A connection was refused because its address is not globally reachable; retrying cannot help.</summary>
internal sealed class AddressNotAllowedException(string message) : IOException(message);
