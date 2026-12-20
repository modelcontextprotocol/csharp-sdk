using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The HTTP side of <see cref="McpFilesClient"/>: validates targets, uploads files to them and downloads files from them.
/// Every failure surfaces as <see cref="McpFileTransferException"/>, except the caller's own cancellation.
/// </summary>
internal sealed class FileTransferClient : IDisposable
{
    private readonly McpFilesClientOptions _options;
    private readonly HttpClient _http;
    private readonly HttpClient _trustedHttp;
    private readonly TargetValidator _validator;

    /// <param name="options">The options; the caller keeps them unchanged for the lifetime of this instance.</param>
    public FileTransferClient(McpFilesClientOptions options)
    {
        _options = options;
        AddressPolicy policy;
        if (options.HttpMessageHandler is { } handler)
        {
            // The host's handler must follow the transfer rules itself; targets are still checked by resolving the name.
            _http = _trustedHttp = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            policy = AddressPolicy.CheckedOnValidation;
        }
        else
        {
            // credentials "omit": no cookies, default credentials or proxy; a redirect is a failed transfer; on .NET each
            // connection of _http checks the address it connects to. Trusted destinations (path targets, allowlisted
            // origins) use their own client, so that their connections are never pooled for an unchecked request.
            _http = new HttpClient(TransferHttpHandler.Create(checkAddresses: true)) { Timeout = Timeout.InfiniteTimeSpan };
            _trustedHttp = new HttpClient(TransferHttpHandler.Create(checkAddresses: false)) { Timeout = Timeout.InfiniteTimeSpan };
            policy = TransferHttpHandler.ChecksConnections ? AddressPolicy.CheckedOnConnect
                : options.AllowUncheckedConnections ? AddressPolicy.CheckedOnValidation
                : AddressPolicy.AllowlistOnly;
        }

        _validator = new TargetValidator(options.ServerAddress, options.CanonicalUri, options.AllowedOrigins, policy);
    }

    /// <summary>Checks a target against the draft's rules and the options; returns where to send it and through which client.</summary>
    public async ValueTask<(Uri Uri, bool Trusted)> ValidateAsync(JsonObject target, bool upload, CancellationToken cancellationToken)
    {
        try
        {
            return await _validator.ValidateAsync(target, upload, cancellationToken).ConfigureAwait(false);
        }
        catch (TargetRejectedException e)
        {
            throw new McpFileTransferException(e.Message, e);
        }
    }

    /// <summary>Downloads a target, as the server sent it, into <paramref name="destination"/>, checking its size and digest.</summary>
    public async Task DownloadAsync(JsonObject target, Stream destination, CancellationToken cancellationToken)
    {
        var (uri, trusted) = await ValidateAsync(target, upload: false, cancellationToken).ConfigureAwait(false);
        if (IsExpired(Rfc3339.Parse(target["expiresAt"])))
        {
            throw new McpFileTransferException("The download target expired before the download started.");
        }

        _ = JsonNodes.TryGetInteger(target["size"], out var size);
        if (_options.MaxDownloadBytes > 0 && size > _options.MaxDownloadBytes)
        {
            throw new McpFileTransferException($"The download has {size} bytes, more than the allowed {_options.MaxDownloadBytes}.");
        }

        var headers = target["headers"]?.Deserialize(McpFilesJsonContext.Default.IDictionaryStringString);
        var credentials = target["credentials"]!.GetValue<string>();
        var digest = target["digest"]?["value"]?.GetValue<string>();

        using var timeout = CreateTimeout(cancellationToken);
        var token = timeout.Token;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            await AddHeadersAsync(request, null, headers, credentials, token).ConfigureAwait(false);
            using var response = await SendAsync(request, uri, trusted, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new McpFileTransferException($"The download answered {(int)response.StatusCode}.");
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using (input)
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    received += read;
                    if (received > size)
                    {
                        throw new McpFileTransferException($"The download exceeds its declared size of {size} bytes.");
                    }

                    hash.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
            }

            if (received != size)
            {
                throw new McpFileTransferException($"The download has {received} bytes but declares {size}.");
            }

            if (digest is not null && McpFiles.Base64Url(hash.GetHashAndReset()) != digest)
            {
                throw new McpFileTransferException("The download fails its digest check.");
            }
        }
        catch (Exception e) when (Wrap(e, cancellationToken, "The download") is { } wrapped)
        {
            throw wrapped;
        }
    }

    /// <summary>Uploads a file to a target that <see cref="ValidateAsync"/> accepted; a <c>PUT</c> is retried on failure.</summary>
    public async Task UploadAsync(JsonObject target, Uri uri, bool trusted, RegisteredFile file, CancellationToken cancellationToken)
    {
        var method = target["method"]?.GetValue<string>() ?? "PUT";
        var form = target["form"] as JsonObject;
        var headers = target["headers"]?.Deserialize(McpFilesJsonContext.Default.IDictionaryStringString);
        var credentials = target["credentials"]!.GetValue<string>();
        var expiresAt = Rfc3339.Parse(target["expiresAt"]);
        var description = $"The transfer of file '{file.Input.Id}'";

        // A PUT may be repeated; a POST is never resent automatically.
        var attempts = method == "PUT" ? _options.MaxPutAttempts : 1;
        for (var attempt = 1; ; attempt++)
        {
            if (attempt > 1)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt - 1)), cancellationToken).ConfigureAwait(false);
            }

            // Checked after the backoff, so that no attempt starts after expiresAt.
            if (IsExpired(expiresAt))
            {
                throw new McpFileTransferException(attempt == 1
                    ? $"The target for file '{file.Input.Id}' expired before the transfer started."
                    : $"{description} failed, and the target expired before it could be tried again.");
            }

            using var timeout = CreateTimeout(cancellationToken);
            var token = timeout.Token;
            try
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), uri);

                // Never more, or fewer, bytes than the declared size, and only the bytes the digest describes. The request
                // owns the stream from here on: disposing the request disposes its content.
                var stream = await file.OpenCheckedAsync(token).ConfigureAwait(false);
                HttpContent content;
                try
                {
                    content = form is null ? new FileBodyContent(stream, file.Input.Size) : new MultipartFileContent(form, stream, file.Input);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }

                request.Content = content;
                content.Headers.ContentLength ??= file.Input.Size;

                await AddHeadersAsync(request, content, headers, credentials, token).ConfigureAwait(false);

                // Only the status counts: the body, from a host the server chose, is never read.
                using var response = await SendAsync(request, uri, trusted, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                if ((int)response.StatusCode < 500 || attempt >= attempts)
                {
                    throw new McpFileTransferException($"{description} answered {(int)response.StatusCode}.");
                }
            }
            catch (Exception e) when (attempt < attempts && e is HttpRequestException or IOException &&
                                      FindInner<FileChangedException>(e) is null && FindInner<AddressNotAllowedException>(e) is null &&
                                      FindInner<BodyResentException>(e) is null &&
                                      !cancellationToken.IsCancellationRequested && !timeout.IsCancellationRequested)
            {
                // A network failure of a PUT: try again.
            }
            catch (Exception e) when (Wrap(e, cancellationToken, description) is { } wrapped)
            {
                throw wrapped;
            }
        }
    }

    /// <summary>Releases the HTTP clients; a caller-supplied handler is left open.</summary>
    public void Dispose()
    {
        _http.Dispose();
        _trustedHttp.Dispose();
    }

    /// <summary>Whether a transfer may no longer start: <paramref name="expiresAt"/>, plus the allowed clock skew, has passed.</summary>
    /// <remarks>Compares the difference: adding the skew to a time near <see cref="DateTimeOffset.MaxValue"/> would overflow.</remarks>
    private bool IsExpired(DateTimeOffset? expiresAt) =>
        expiresAt is { } value && _options.TimeProvider.GetUtcNow() - value > _options.ClockSkew;

    /// <summary>
    /// Sends a transfer request and fails if a caller-supplied handler followed a redirect. That is detection only: the
    /// request has reached the redirect destination, though never with the file body a second time.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, Uri uri, bool trusted, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        var response = await (trusted ? _trustedHttp : _http).SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri is { } final && !final.Equals(uri))
        {
            response.Dispose();
            throw new McpFileTransferException("The transfer was redirected; redirects are not followed.");
        }

        return response;
    }

    private async ValueTask AddHeadersAsync(
        HttpRequestMessage request, HttpContent? content, IDictionary<string, string>? headers, string credentials, CancellationToken cancellationToken)
    {
        if (headers is not null)
        {
            foreach (var header in headers)
            {
                // A null member is absent.
                if (header.Value is null)
                {
                    continue;
                }

                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value) &&
                    content?.Headers.TryAddWithoutValidation(header.Key, header.Value) != true)
                {
                    throw new McpFileTransferException($"Header '{header.Key}' cannot be sent with this request.");
                }
            }
        }

        if (credentials == "include" && _options.GetAuthorizationAsync is { } getAuthorization)
        {
            // Without a callback, the MCP requests carry no credential the client knows of, so none is attached.
            var authorization = await getAuthorization(cancellationToken).ConfigureAwait(false);
            if (authorization is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
            }
        }
    }

    private CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.TransferTimeout != Timeout.InfiniteTimeSpan)
        {
            source.CancelAfter(_options.TransferTimeout);
        }

        return source;
    }

    /// <summary>
    /// Turns a failure during a transfer into <see cref="McpFileTransferException"/>; the caller's own cancellation and
    /// exceptions that already are transfer failures pass through.
    /// </summary>
    private static McpFileTransferException? Wrap(Exception e, CancellationToken cancellationToken, string description) =>
        e switch
        {
            McpFileTransferException => null,
            OperationCanceledException when cancellationToken.IsCancellationRequested => null,
            _ when FindInner<FileChangedException>(e) is { } change => new McpFileTransferException($"{description} failed: {change.Message}", e),
            _ when FindInner<AddressNotAllowedException>(e) is { } address => new McpFileTransferException($"{description} failed: {address.Message}", e),
            _ when FindInner<BodyResentException>(e) is { } resent => new McpFileTransferException($"{description} failed: {resent.Message}", e),
            OperationCanceledException => new McpFileTransferException($"{description} timed out.", e),
            _ => new McpFileTransferException($"{description} failed.", e),
        };

    /// <summary>Finds <paramref name="e"/> or its first inner exception of type <typeparamref name="T"/>.</summary>
    private static T? FindInner<T>(Exception? e)
        where T : Exception
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is T match)
            {
                return match;
            }
        }

        return null;
    }
}
