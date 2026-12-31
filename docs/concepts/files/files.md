---
title: Files
description: Pass files to tools inline or out of band, and offer downloads, with the Files extension.
uid: files
---

## Files

The Files extension lets a client pass files to tools and fetch files that a tool result offers. Small files travel inline as base64; larger files travel out of band over HTTP, so their bytes never enter JSON-RPC messages or model context.

The `ModelContextProtocol.Extensions.Files` package implements the draft [Files extension specification](https://github.com/modelcontextprotocol/experimental-ext-file-uploads/blob/de5d3fb0e82cbc6ed3c5f2644704f6d81897106b/specification/draft/file-uploads.md) (extension id `io.modelcontextprotocol/files`) and targets net10.0, net11.0 and netstandard2.0. It follows the draft as of commit `de5d3fb` (2026-12-18); later changes to the draft are not reflected until this package is updated.

> [!IMPORTANT]
> Files support is experimental. All public APIs use `[Experimental("MCPEXP006")]`. See [MCPEXP006](xref:list-of-diagnostics#mcpexp006).

### How it works

A tool parameter of type <xref:ModelContextProtocol.Extensions.Files.IMcpFile>, or an array of them, is a file argument. Its schema carries the `x-mcp-file` keyword, and the client fills it with a <xref:ModelContextProtocol.Extensions.Files.FileInput>: `id`, `name`, `mimeType`, `size` and, optionally, a SHA-256 `digest`. When the tool runs, `IMcpFile.OpenReadAsync` returns the bytes the server confirmed.

`IMcpFile` must be a top-level parameter; a file nested in another argument fails the call. Tools not created from a method, such as an `AIFunction`, take a `FileInput` instead and open it with <xref:ModelContextProtocol.Extensions.Files.McpToolFiles>.

- **Inline:** files that fit the server's `maxInlineBytes` travel as base64 in `data`.
- **Out of band:** the server answers with an `input_required` result listing upload targets. The client sends the bytes there, and the retry runs the tool once the server has confirmed size, digest and type. This needs protocol revision 2026-07-28 or later.
- **Downloads:** a tool adds targets with `McpToolFiles.AddDownload`, which throws unless `ClientAcceptsDownloads` is true (check it, or mark the tool `[McpRequiresDownload]`). The client removes them, so they never reach a model, and hands them to the host's download handler.

The server filter runs before the Tasks extension's, so the upload request comes before task creation. A file tool that needs more input must throw an `InputRequiredException` or return an `InputRequiredResult` (see [MRTR](xref:mrtr)); the extension wraps the tool's `requestState` in its own. It must not suspend in `ElicitAsync`, which resumes outside the filter pipeline.

### Server

```csharp
builder.Services.AddMcpServer()
    .WithHttpTransport()
    .WithFiles()
    .WithFileSystemUploadStore(stagingDirectory)
    .WithTools<Tools>(serializerOptions: McpFiles.SerializerOptions);

app.MapMcp("/mcp");

// The upload route: the MCP address plus the store's PathPrefix. The ticket in the header is the credential.
app.MapPut("/mcp/files/uploads", async (HttpContext context, FileSystemMcpFileUploadStore store) =>
{
    context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null; // ReceiveAsync enforces the size
    return Results.StatusCode(await store.ReceiveAsync(
        context.Request.Headers[FileSystemMcpFileUploadStore.TicketHeaderName],
        context.Request.Body, context.Request.ContentLength, context.RequestAborted));
}).AllowAnonymous();

[McpServerToolType]
class Tools
{
    [McpServerTool]
    public static async Task<string> Summarize(
        [McpFile(Accept = ["application/pdf"], MaxSize = 50_000_000)] IMcpFile file)
    {
        await using var pdf = await file.OpenReadAsync(); // confirmed bytes
        var name = file.SafeName;                          // never use file.Name as a path
        return "…";
    }

    [McpServerTool, McpRequiresDownload]
    public static string ExportReport(string reportId, McpToolFiles files, ReportStorage storage)
    {
        var report = storage.Get(reportId);
        files.AddDownload(new DownloadTarget
        {
            Name = report.FileName,
            MimeType = "application/pdf",
            Size = report.Size,
            Digest = new FileDigest { Value = report.Sha256Base64Url },
            Url = storage.CreateSignedUrl(report, TimeSpan.FromMinutes(10)).ToString(), // issued by your storage
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
        });
        return $"Exported {report.FileName}.";
    }
}
```

- The upload route must allow anonymous requests, even when the MCP endpoint requires authentication: the encrypted ticket in the `Mcp-Upload-Ticket` header authorizes the write. Rate-limit the route, and do not log that header.
- Only Streamable HTTP has an MCP address. On other transports, set the store's `UploadUrl` so it issues `url` targets; otherwise files that need an upload are refused with a tool error asking for inline data.
- <xref:ModelContextProtocol.Extensions.Files.McpFileAttribute> sets `Accept`, `MaxSize`, `RequireDigest` and `TrustDeclaredType`. Prefer exact types over patterns in `Accept`. Without `Accept`, the file's `MimeType` is only the client's claim.
- When a tool restricts types, the server checks the bytes: the signatures of PDF, PNG, JPEG, GIF, ZIP and Office Open XML, and UTF-8 without control characters for `text/plain`, `text/csv`, `text/markdown` and `text/tab-separated-values`. A tool that accepts an extension such as `.pdf` also gets the extension's type checked; the declared type must still be one the server can check, or `application/octet-stream`. Other types are refused before the upload unless you set `ContentInspector`, `[McpFile(TrustDeclaredType = true)]` (only on a tool that treats every file as untrusted bytes), or `TrustUnverifiedMediaTypes`.
- A tool marked `[McpRequiresDownload]` is answered with the `-32021` missing-capability error when the client did not declare `download`.
- Keep `McpServerOptions.ScopeRequests` enabled (the default): each call gets its own <xref:ModelContextProtocol.Extensions.Files.McpToolFiles>. The server deletes uploaded bytes when the tool returns: read an `IMcpFile` before then, or copy it.
- `requestState` and tickets are protected with [ASP.NET Core Data Protection](https://learn.microsoft.com/aspnet/core/security/data-protection/introduction). `requestState` binds the tool, the arguments, the principal and the staged files, and is accepted once. If one app hosts several MCP servers on one key ring, give each its own `McpFilesServerOptions.ProtectionDiscriminator` and `FileSystemMcpFileUploadStore.ProtectionDiscriminator`.
- The principal is identified by its name identifier, `sub` or `oid` claim. For schemes without one, such as API keys, add a name identifier claim; otherwise authenticated users can send files only inline.
- A schema that already carries `x-mcp-file` (for example from an `AIFunction`) is supported only on a top-level property or its `items`. Anywhere else, such as a union branch, a nested object or a `$ref`, the tool is listed like other file tools, but every call gets a tool error without running it. The same happens if `accept` is not an array of strings or `maxSize` is not a positive integer.
- Tools served by a custom `CallToolHandler` instead of `McpServerTool` are not analyzed, so their file arguments are not checked.
- `HideFileToolsFromClientsWithoutExtension` (default `true`) hides file tools from clients that do not declare the extension.
- On Unix, `FileSystemMcpFileUploadStore` creates its directories with mode 0700 and files with 0600, so instances that share the directory must run as the same user. On Windows and .NET Framework, restrict the staging directory to the server's account.

#### Custom stores

To stage in an object store, for example with pre-signed URLs, derive from <xref:ModelContextProtocol.Extensions.Files.McpFileUploadStore> and register it with `WithUploadStore`. The bytes the server checks must be the bytes the tool reads.

- A target must enforce `Size`, accept at most one write and none after `DeleteAsync`, refuse transfers that start after `TargetExpiresAt`, and stop accepting writes at `ExpiresAt`.
- <xref:ModelContextProtocol.Extensions.Files.McpFileUpload> carries `TargetExpiresAt` (the lifetime for a pre-signed URL), the declared `Digest`, `PrincipalId`, and `HasMcpAddress`: issue `path` or `credentials: "include"` targets only when it is true.
- Override `VerifyAsync` to answer from the storage (length and a checksum it computed), `FinalizeAsync` to move the bytes out of the target's reach, and return a `Handle` to pin a version.
- A store that issues `include` targets must verify on its route that the credential identifies `PrincipalId`.
- An exception from `DeleteAsync` does not fail the call: it is logged as a warning (`FilesStagedDeleteFailed`), and the bytes stay until the store removes expired files.
- The server validates every target a store or tool issues against the draft's rules.

For example, an upload through a custom store on Amazon S3 (or another S3-compatible storage) runs like this:

```mermaid
sequenceDiagram
    autonumber
    participant Client as MCP client
    participant Server as MCP server
    participant Store as S3UploadStore (custom McpFileUploadStore)
    participant S3 as Amazon S3

    Client->>Server: tools/call with a FileInput (id, size, mimeType, digest), no data
    Server->>Store: CreateTargetAsync(upload)
    Note over Store: Check the user's quota on shared storage.<br/>Sign a POST policy locally: fixed key,<br/>content-length-range = Size, expires at TargetExpiresAt.
    Store-->>Server: form target (url, fields, fileField)
    Server->>Store: OnRequestStateIssuedAsync(cleanup)
    Note over Store: Schedule TryCleanUpAsync at DueAt.
    Server-->>Client: input_required: upload request with targets and requestState

    Client->>S3: POST form with the file bytes
    S3-->>Client: 204 No Content

    Client->>Server: tools/call retry with requestState
    Server->>Store: VerifyAsync(upload)
    Store->>S3: GetObjectAttributes (checksum mode)
    S3-->>Store: length, SHA-256 computed by S3, versionId
    Store-->>Server: Length, Sha256 (base64url), Handle = versionId
    Note over Server: Compare size and digest with the FileInput.
    Server->>Store: TryConsumeAsync(requestStateId, expiresAt)
    Store->>S3: PUT consumed record, If-None-Match: *
    S3-->>Store: 200 OK (412 if another retry used it)
    Store-->>Server: true
    Server->>Store: FinalizeAsync(upload) (optional)

    Note over Server: The tool starts and opens its file<br/>with IMcpFile.OpenReadAsync.
    Server->>Store: OpenAsync(upload with Handle)
    Store->>S3: GetObject pinned to versionId
    S3-->>Store: verified bytes
    Store-->>Server: stream, handed to the tool
    Note over Server: The tool reads the stream and returns.
    Server->>Store: DeleteAsync(upload)
    Store->>S3: DeleteObject (all versions)
    Note over Store: Release the quota.
    Server-->>Client: tool result

    opt No retry arrives before DueAt
        Store->>Store: TryCleanUpAsync(cleanup): TryConsumeAsync, then DeleteAsync
        Store->>S3: PUT consumed record, then DeleteObject
    end
```

A pre-signed `PUT` cannot enforce `Size`, and `Digest` is optional, so `x-amz-checksum-sha256` alone does not bound it either; the `POST` policy's `content-length-range` does. Pinning `Handle` in `OpenAsync` makes the tool read exactly the bytes `VerifyAsync` checked. The consumed records can also live in a database with conditional writes, such as DynamoDB.

A pre-signed URL cannot be revoked: until `TargetExpiresAt`, it can write the key again after `DeleteAsync`. Pinning `Handle` keeps such a write away from tools, and a lifecycle rule removes the orphaned objects. Clients refuse targets on addresses that are not globally reachable, so storage on a private network (for example a local MinIO) works only for clients that list its origin in `AllowedOrigins`.

#### Limits

<xref:ModelContextProtocol.Extensions.Files.McpFilesServerOptions> bounds each call; a call over a limit gets a tool error before any target is issued.

| Option | Default | Limits |
| --- | --- | --- |
| `MaxInlineBytes` | 1 MiB | Inline data in one call. |
| `MaxFileSize` | 100 MiB | One file. |
| `MaxFilesPerCall` | 32 | File arguments in one call. |
| `RequestStateLifetime` | 30 minutes | Transfer plus retry. |
| `UploadTargetLifetime` | 15 minutes | Latest start of a transfer; must be shorter than `RequestStateLifetime`. |

How much staging may hold across calls, overall or per user, is covered in [Staging quotas](#staging-quotas).

### Client

One `McpFilesClient` serves one `McpClient`, and so one MCP server.

```csharp
using var files = new McpFilesClient(new()
{
    ServerAddress = new Uri("https://example.com/mcp"), // null for stdio
    GetAuthorizationAsync = cancellationToken => GetTokenAsync(cancellationToken),
    DownloadHandler = async (context, cancellationToken) =>
    {
        foreach (var download in context.Downloads)
        {
            var path = Path.GetTempFileName();
            try
            {
                await using (var destination = File.Create(path))
                {
                    await download.DownloadAsync(destination, cancellationToken);
                }
            }
            catch
            {
                File.Delete(path); // a download that fails a check must be discarded
                throw;
            }
        }
    },
});
var options = new McpClientOptions();
files.Register(options);
await using var client = await McpClient.CreateAsync(transport, options);

var report = await files.AddFileAsync("report.pdf");
try
{
    var result = await client.CallToolAsync(new CallToolRequestParams
    {
        Name = "summarize",
        Arguments = new Dictionary<string, JsonElement>
        {
            ["file"] = JsonSerializer.SerializeToElement(report, McpFilesJsonContext.Default.FileInput),
        },
    });
}
finally
{
    files.RemoveFile(report);
}
```

- `ServerAddress` is the MCP address `path` targets resolve against. `CanonicalUri` (default `ServerAddress`) is the origin `credentials: "include"` `url` targets must have; the `GetAuthorizationAsync` credential goes only to `include` targets, `path` ones included. Without a `ServerAddress`, only `url` targets with `credentials: "omit"` are accepted.
- Create one `McpFilesClient`, with its own `McpClientOptions`, for each `McpClient`, also when you reconnect: it serves the first client that sends `tools/list`, `tools/call` or `tasks/get`, and those requests fail for any other client with the same options. `Register` adds a [client request filter](xref:filters#client-request-filters); filters added before it must pass the request's `Context` through.
- Set `GetAuthorizationAsync` whenever the MCP connection is authenticated; the files client cannot read the transport's credential.
- Get the user's approval before adding a file. An added file stays registered until `RemoveFile` or `Dispose`.
- The filter fills added files only where the tool's schema has `x-mcp-file` on a top-level property or its `items`, listing the tools if it has not seen them. Its schema cache is not refreshed on `notifications/tools/list_changed`: list the tools again after one, or calls fail when a file argument moved.
- Files go inline while they fit the server's `maxInlineBytes` and the client's `MaxInlineBytes` (4 MiB); the rest go out of band, `MaxConcurrentUploads` (4) at a time. Without out-of-band uploads, at most `MaxInlineBytesWithoutUpload` (32 MiB) goes inline.
- `FileInput` values you build yourself are recognized by shape at `x-mcp-file` positions and sent as they are, except that `"data": null` is removed; the client cannot upload their bytes, so a call fails if the server asks for them.

#### Downloads

The filter removes the extension's entry from every final tool result, including a completed task's result from `tasks/get`, and passes valid targets to `DownloadHandler` before the call returns. The client declares `download` only when `DownloadHandler` is set. <xref:ModelContextProtocol.Extensions.Files.McpFileDownload> exposes `Name`, `MimeType`, `Size`, `Digest`, `ExpiresAt` and `DownloadAsync`, never the URL or headers. `DownloadAsync` checks size, `MaxDownloadBytes` (1 GiB) and digest. At most `MaxDownloadsPerResult` (32) targets are offered; `McpFileDownloadContext.OmittedCount` tells how many were left out, malformed ones included. An exception from the handler fails the call, although the tool ran. A result in a `notifications/tasks/status` notification is not filtered: do not pass its `_meta` to a model.

#### Validation and addresses

The client validates each target as the draft requires before sending anything: `https` only, no proxy, cookies or redirects, no forbidden headers, exactly the declared bytes, the credential only on `include` targets of this server, and `expiresAt` plus `ClockSkew` (30 seconds). It connects only to globally reachable addresses unless the origin is in `AllowedOrigins`. A non-empty `AllowedOrigins` is also the only place `omit` `url` targets may go; listed origins are not address-checked and may use `http` on loopback. An `include` `url` target on the server's own origin must still be globally reachable, so an intranet server that issues such targets must list its origin.

| Setup | Address check |
| --- | --- |
| net10.0 or net11.0, default handler | On every connection, for every resolved address, so DNS rebinding cannot reach a private address. |
| netstandard2.0 (loaded by .NET 8, .NET 9 and .NET Framework), default handler | Cannot check connections, so `omit` `url` targets outside `AllowedOrigins` are refused unless `AllowUncheckedConnections` is set. |
| Your own `HttpMessageHandler` | Only on validation. Your handler must refuse private addresses when it connects, follow no redirects, send no cookies, credentials or client certificates, use no system proxy (set `UseProxy = false`) or only a forward proxy that enforces the address rule, and decompress responses. |

#### Logging and tracing

On net10.0 and net11.0, the default handler sends no trace context (`traceparent`, `baggage`) to targets, and HTTP client instrumentation does not record their URLs. The netstandard2.0 build does not pass on the current activity, but instrumentation that listens to `HttpClient` still records and propagates an activity of its own there: exclude transfers from it. Your own `HttpMessageHandler` can send the host's trace context and have its URLs recorded: on a `SocketsHttpHandler`, set `ActivityHeadersPropagator = null`.

At `Trace` level the SDK logs whole JSON-RPC messages. It redacts `requestState`, and the Files package redacts the extension's `_meta` entries and inline `data` (see `McpLogRedaction`). Keep `Trace` off in production anyway.

### Running in production

#### Several instances and restarts

Uploads need a Data Protection key ring and staging storage that every instance shares. Otherwise a retry that reaches another instance, or a restarted process without persisted keys, rejects the ticket or `requestState`.

```csharp
builder.Services.AddDataProtection()
    .SetApplicationName("my-mcp-server")
    .PersistKeysToFileSystem(new DirectoryInfo("/mnt/shared/keys"))
    .ProtectKeysWithCertificate(certificate);
```

`FileSystemMcpFileUploadStore` keeps the bytes and the records of used `requestState` together, so instances can share its directory on a file system with atomic exclusive create (local disk, SMB, NFS 3 or later). A custom store must implement `TryConsumeAsync` atomically across instances, refuse an expired `requestState`, and keep each record until it expires; `IsConsumedAsync` must read the same records:

```csharp
// records: storage every instance shares, with an atomic add (a unique key, Redis SET NX, or If-None-Match: *).
public override async ValueTask<bool> TryConsumeAsync(string requestStateId, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
    expiresAt >= TimeProvider.GetUtcNow() && await records.TryAddAsync(requestStateId, expiresAt, cancellationToken);

public override async ValueTask<bool> IsConsumedAsync(string requestStateId, CancellationToken cancellationToken) =>
    await records.ContainsAsync(requestStateId, cancellationToken);
```

#### Cleaning up staged files

Bytes a retry used belong to the tool: the server deletes them when it returns, also in a task. Bytes no retry used are the store's to remove. `FileSystemMcpFileUploadStore` removes them in `DeleteExpired`, which the host runs periodically; set its grace period to the longest a tool or task may still read the bytes after their `requestState` expires:

```csharp
builder.Services.AddHostedService<StagingCleanup>();

sealed class StagingCleanup(FileSystemMcpFileUploadStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            store.DeleteExpired(TimeSpan.FromHours(1));
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
```

A custom store learns of each `requestState` that owns uploads through `OnRequestStateIssuedAsync`. It can call `TryCleanUpAsync` at `DueAt`, which never races a retry but deletes nothing after `ExpiresAt`, or delete by age: at least the latest `ExpiresAt` plus the longest tool run. When a retry fails its checks, `OnRetryFailedAsync` deletes the bytes at once; an override must call the base implementation.

`McpFileUploadCleanup.ToolReturned` tells the two kinds of later `requestState` apart. When it is `true`, the tool already ran and asked for input, so no tool reads the bytes until a retry: a slot that counted for a whole tool run (for example from a backstop set in `FinalizeAsync`) should now count only until `ExpiresAt`, or an unanswered input request holds it until the backstop. When it is `false`, the `requestState` is the upload request, or a task that runs the tool later and may already have started: keep the later of the slot's expiry and `ExpiresAt`.

#### Staging quotas

How much staging holds, overall or per user, is the store's decision. `FileSystemMcpFileUploadStore` counts slots per process with `MaxStagedBytes` (10 GiB) and `MaxPendingUploads` (1024); a slot stops counting when it is deleted, when `DeleteExpired` removes its bytes, or when its `requestState` expires. While a tool reads the bytes, the slot counts for up to a day after the tool started; once the tool returns an input request, it counts only until that new `requestState` expires. These limits bound slots, not the disk: unused bytes stay on disk, uncounted, until `DeleteExpired` removes them after its grace period. For a per-user quota, derive from the store and count in `CreateTargetAsync`, which gets `PrincipalId`, `Size` and `ExpiresAt`; throw <xref:ModelContextProtocol.Extensions.Files.McpFileRejectedException> to refuse. Release a slot in `DeleteAsync`, or once the latest `ExpiresAt` passes: the default store deletes abandoned uploads by age, without `DeleteAsync`, and `OnRequestStateIssuedAsync` reports a new `ExpiresAt` for each `requestState` that takes over the uploads, for example when a tool asks for more input. The server deletes the slots already issued for a refused call.

```csharp
sealed class QuotaStore(string directory, IDataProtectionProvider dataProtection) : FileSystemMcpFileUploadStore(directory, dataProtection)
{
    private const long Quota = 1024L * 1024 * 1024;
    private readonly Dictionary<string, (string Principal, long Size, DateTimeOffset ExpiresAt)> _slots = [];

    public override async ValueTask<UploadTarget> CreateTargetAsync(McpFileUpload upload, CancellationToken cancellationToken)
    {
        var principal = upload.PrincipalId ?? "anonymous";
        lock (_slots)
        {
            var now = TimeProvider.GetUtcNow();
            foreach (var id in _slots.Where(s => s.Value.ExpiresAt < now).Select(s => s.Key).ToList())
            {
                _slots.Remove(id);
            }

            if (_slots.Values.Where(s => s.Principal == principal).Sum(s => s.Size) + upload.Size > Quota)
            {
                throw new McpFileRejectedException("Your upload quota is used up.");
            }

            _slots[upload.UploadId] = (principal, upload.Size, upload.ExpiresAt);
        }

        try
        {
            return await base.CreateTargetAsync(upload, cancellationToken);
        }
        catch
        {
            Release(upload.UploadId); // for example, refused by MaxStagedBytes
            throw;
        }
    }

    protected override ValueTask OnRequestStateIssuedAsync(McpFileUploadCleanup cleanup, CancellationToken cancellationToken)
    {
        lock (_slots)
        {
            foreach (var upload in cleanup.Uploads)
            {
                if (_slots.TryGetValue(upload.UploadId, out var slot) && cleanup.ExpiresAt > slot.ExpiresAt)
                {
                    _slots[upload.UploadId] = slot with { ExpiresAt = cleanup.ExpiresAt };
                }
            }
        }

        return base.OnRequestStateIssuedAsync(cleanup, cancellationToken);
    }

    public override ValueTask DeleteAsync(McpFileUpload upload, CancellationToken cancellationToken)
    {
        Release(upload.UploadId);
        return base.DeleteAsync(upload, cancellationToken);
    }

    private void Release(string uploadId)
    {
        lock (_slots)
        {
            _slots.Remove(uploadId);
        }
    }
}
```

Register it in place of `WithFileSystemUploadStore`, and inject `QuotaStore` in the upload route and in `StagingCleanup`:

```csharp
.WithUploadStore(services => new QuotaStore(stagingDirectory, services.GetRequiredService<IDataProtectionProvider>()))
```

Counts in memory are per instance; keep counts that must hold across instances on shared storage.

### Not supported yet

- `x-mcp-file` in an `anyOf` or `oneOf` branch, although the draft allows it: the server refuses every call of such a tool, and the client does not fill files there.
- Resumable or chunked uploads.
- Server-side download hosting: tools add targets issued by their own storage.
