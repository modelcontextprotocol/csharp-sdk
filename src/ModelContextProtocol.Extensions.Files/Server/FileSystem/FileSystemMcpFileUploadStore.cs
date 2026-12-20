using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
#if !NET
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
#endif

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Stages uploads in a local directory. Each target carries an expiring, encrypted ticket in the
/// <see cref="TicketHeaderName"/> header (never in the URL), and the host's upload route passes it to
/// <see cref="ReceiveAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// Map <c>PUT {mcp address}{<see cref="PathPrefix"/>}</c> without authentication (the ticket is the credential), or set
/// <see cref="UploadUrl"/> to issue <c>url</c> targets, which also work on stdio. Do not log the ticket header.
/// </para>
/// <para>
/// Call <see cref="DeleteExpired"/> periodically: it removes bytes that no retry used, and the records each call leaves.
/// Instances can share the store if they share the directory (on a file system with atomic exclusive create) and the
/// Data Protection key ring. On Unix, files are created with mode 0600 and directories with 0700.
/// </para>
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public class FileSystemMcpFileUploadStore : McpFileUploadStore
{
    /// <summary>The request header that carries the upload ticket.</summary>
    public const string TicketHeaderName = "Mcp-Upload-Ticket";

    private const string TicketPrefix = "mcpu2.";
    private const string TicketPurpose = "ModelContextProtocol.Extensions.Files.UploadTicket.v2";
    private const string PartSuffix = ".part";

    /// <summary>The least time a <c>.part</c> file must be idle before <see cref="DeleteExpired"/> removes it.</summary>
    private static readonly TimeSpan s_minPartAge = TimeSpan.FromHours(1);

    /// <summary>How many bytes an upload writes between checks whether its slot was deleted meanwhile.</summary>
    internal const int DeletionCheckInterval = 1024 * 1024;

    /// <summary>The longest delay for which an upload arms a timer for its expiry; a later expiry is checked per read.</summary>
    private static readonly TimeSpan s_maxExpiryTimer = TimeSpan.FromDays(30);

    /// <summary>How long a slot handed to a tool counts toward the limits if it is never deleted: a backstop.</summary>
    private static readonly TimeSpan s_maxToolRunTime = TimeSpan.FromDays(1);

    /// <summary>The mode of the store's directories on Unix: read, write and search for the owner only (0700).</summary>
    private const int PrivateDirectoryMode = 0x1C0;

    /// <summary>The mode of the store's files on Unix: read and write for the owner only (0600).</summary>
    private const int PrivateFileMode = 0x180;

    // rwx for group and others: 0077.
    private const int GroupAndOtherBits = 0x3F;

    private readonly string _directory;
    private readonly string _doneDirectory;
    private readonly string _consumedDirectory;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private TokenProtector? _tickets;
    private string? _protectionDiscriminator;
    private string _pathPrefix = "/files/uploads";
    private Uri? _uploadUrl;
    private long _maxStagedBytes = 10L * 1024 * 1024 * 1024;
    private int _maxPendingUploads = 1024;

    // The slots this process issued or extended and has not deleted yet, with when they stop counting at the latest.
    private readonly object _slotLock = new();
    private readonly Dictionary<string, (long Size, DateTimeOffset ExpiresAt)> _slots = new(StringComparer.Ordinal);
    private long _slotBytes;

    /// <summary>Initializes a new instance that stages files in <paramref name="directory"/>.</summary>
    /// <param name="directory">The staging directory, used only by this store; created if it does not exist.</param>
    /// <param name="dataProtectionProvider">The application's Data Protection provider, which protects the upload tickets.</param>
    public FileSystemMcpFileUploadStore(string directory, IDataProtectionProvider dataProtectionProvider)
    {
        Throw.IfNullOrWhiteSpace(directory);
        Throw.IfNull(dataProtectionProvider);
        _directory = Path.GetFullPath(directory);
        _doneDirectory = Path.Combine(_directory, "done");
        _consumedDirectory = Path.Combine(_directory, "consumed");
        _dataProtectionProvider = dataProtectionProvider;
        CreatePrivateDirectory(_directory);
        CreatePrivateDirectory(_doneDirectory);
        CreatePrivateDirectory(_consumedDirectory);
    }

    /// <summary>Gets or sets the upload route's path relative to the MCP address, for <c>path</c> targets. Default <c>/files/uploads</c>.</summary>
    /// <exception cref="ArgumentException">The value does not match the draft's <c>path</c> grammar.</exception>
    public string PathPrefix
    {
        get => _pathPrefix;
        set
        {
            Throw.IfNull(value);
            var trimmed = value.TrimEnd('/');
            if (!TargetRules.IsValidPath(trimmed))
            {
                throw new ArgumentException("The path must be one or more \"/segment\" of ASCII letters, digits, '-', '_', '~' and '.', without '.' or '..' segments.", nameof(value));
            }

            _pathPrefix = trimmed;
        }
    }

    /// <summary>
    /// Gets or sets the absolute URL of the upload route, to issue <c>url</c> targets that work on every transport, or
    /// <see langword="null"/> (the default) to issue <c>path</c> targets, which need Streamable HTTP.
    /// </summary>
    /// <exception cref="ArgumentException">The URL is not absolute https (or http on loopback), or has userinfo, a query, or a fragment.</exception>
    public Uri? UploadUrl
    {
        get => _uploadUrl;
        set
        {
            if (value is not null && (ServerTargetChecks.CheckUrl(value.OriginalString) is not null || !string.IsNullOrEmpty(value.Query)))
            {
                throw new ArgumentException("The upload URL must be absolute https (or http on loopback), without userinfo, query, or fragment.", nameof(value));
            }

            _uploadUrl = value;
        }
    }

    /// <summary>
    /// Gets or sets a value that isolates this store's tickets from other stores that share the Data Protection key
    /// ring. Set it before the first ticket.
    /// </summary>
    public string? ProtectionDiscriminator
    {
        get => _protectionDiscriminator;
        set
        {
            if (Volatile.Read(ref _tickets) is not null)
            {
                throw new InvalidOperationException("The protection discriminator cannot change once the store has used a ticket.");
            }

            _protectionDiscriminator = value;
        }
    }

    /// <summary>
    /// Gets or sets the most declared bytes of open slots in this process; 0 means no limit. Default 10 GiB.
    /// </summary>
    /// <remarks>
    /// A slot counts from <see cref="CreateTargetAsync"/> until <see cref="DeleteAsync"/>, or until its
    /// <c>requestState</c> expires (once a tool has its bytes, until a day after the tool started). A call over the limit
    /// gets a tool error. The count is per process, and it bounds slots, not the disk: bytes no retry used stay on disk,
    /// uncounted, until <see cref="DeleteExpired"/> removes them.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long MaxStagedBytes
    {
        get => _maxStagedBytes;
        set => _maxStagedBytes = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "The limit must not be negative.");
    }

    /// <summary>
    /// Gets or sets the most slots this store has open at once in this process; 0 means no limit. Default 1024.
    /// </summary>
    /// <remarks>Slots count as for <see cref="MaxStagedBytes"/>.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int MaxPendingUploads
    {
        get => _maxPendingUploads;
        set => _maxPendingUploads = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "The limit must not be negative.");
    }

    private TokenProtector Tickets =>
        LazyInitializer.EnsureInitialized(ref _tickets, () => new TokenProtector(_dataProtectionProvider, TicketPurpose, TicketPrefix, _protectionDiscriminator))!;

    /// <inheritdoc/>
    /// <exception cref="McpFileRejectedException">
    /// The call needs a <c>url</c> target but <see cref="UploadUrl"/> is not set, or a limit would be exceeded.
    /// </exception>
    public override ValueTask<UploadTarget> CreateTargetAsync(McpFileUpload upload, CancellationToken cancellationToken)
    {
        Throw.IfNull(upload);
        if (_uploadUrl is null && !upload.HasMcpAddress)
        {
            throw new McpFileRejectedException("This server accepts out-of-band uploads only over Streamable HTTP; send the file inline.");
        }

        ReserveSlot(upload);

        var ticket = Tickets.Protect(
            new UploadTicket { UploadId = upload.UploadId, Size = upload.Size, TargetExpiresAt = upload.TargetExpiresAt, ExpiresAt = upload.ExpiresAt },
            FileSystemStoreJsonContext.Default.UploadTicket);
        return new(new UploadTarget
        {
            FileId = upload.FileId ?? string.Empty,
            Url = _uploadUrl?.AbsoluteUri,
            Path = _uploadUrl is null ? _pathPrefix : null,
            Method = "PUT",
            Headers = new Dictionary<string, string>
            {
                ["Content-Type"] = IsValidMediaType(upload.MimeType) ? upload.MimeType : "application/octet-stream",
                [TicketHeaderName] = ticket,
            },
            Credentials = "omit",
            ExpiresAt = upload.TargetExpiresAt,
        });
    }

    /// <summary>Writes the body of an upload request to its staging slot, once and exactly the declared size.</summary>
    /// <param name="ticket">The value of the <see cref="TicketHeaderName"/> header, or <see langword="null"/> if it is absent.</param>
    /// <param name="body">The request body.</param>
    /// <param name="contentLength">The request's <c>Content-Length</c>, or <see langword="null"/> for a streamed body.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>
    /// The HTTP status code: 201 when staged; 404 for a missing, unknown or expired ticket, or when the
    /// <c>requestState</c> expires mid-transfer; 409 when the slot was already written or is deleted mid-transfer; 400
    /// when the length differs from the declared size.
    /// </returns>
    public async Task<int> ReceiveAsync(string? ticket, Stream body, long? contentLength, CancellationToken cancellationToken = default)
    {
        Throw.IfNull(body);
        if (string.IsNullOrEmpty(ticket))
        {
            return 404;
        }

        var upload = Tickets.Unprotect(ticket!, FileSystemStoreJsonContext.Default.UploadTicket);
        if (upload is null || upload.TargetExpiresAt < TimeProvider.GetUtcNow() || !IsSafeId(upload.UploadId))
        {
            return 404;
        }

        if (contentLength is not null && contentLength != upload.Size)
        {
            return 400;
        }

        var final = StagedPath(upload.UploadId);
        var done = DonePath(upload.UploadId);
        var part = final + PartSuffix;
        if (File.Exists(final) || File.Exists(done))
        {
            return 409;
        }

        // The bytes may arrive only while the requestState lives: after that, the limits no longer count them.
        var remaining = upload.ExpiresAt - TimeProvider.GetUtcNow();
        using var expiry = remaining <= s_maxExpiryTimer ? CreateTimeout(remaining) : null;
        using var linked = expiry is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        var token = linked?.Token ?? cancellationToken;

        FileStream output;
        try
        {
            output = CreatePrivateFile(part, useAsync: true);
        }
        catch (IOException) when (File.Exists(part))
        {
            return 409;
        }

        var complete = false;
        try
        {
            long written = 0;
            long sinceCheck = 0;
            using (output)
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await body.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                {
                    written += read;
                    if (written > upload.Size)
                    {
                        return 400;
                    }

                    // Also for a body that ignores cancellation.
                    if (TimeProvider.GetUtcNow() > upload.ExpiresAt)
                    {
                        return 404;
                    }

                    sinceCheck += read;
                    if (sinceCheck >= DeletionCheckInterval)
                    {
                        sinceCheck = 0;
                        if (File.Exists(done))
                        {
                            // The slot was cleaned up while this write was in flight: it accepts no write after that.
                            return 409;
                        }
                    }

                    await output.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                }
            }

            if (written != upload.Size)
            {
                return 400;
            }

            // The staged file's time is the expiry of its requestState, for DeleteExpired. Set before the move: a scan
            // that saw the staged file with the time of its last write could delete it at once.
            TrySetTime(part, upload.ExpiresAt);
            File.Move(part, final); // never replaces an existing file
            complete = true;
            if (File.Exists(done))
            {
                // Deleted while this write was in flight: the slot accepts no write after that.
                TryDelete(final);
                return 409;
            }

            return 201;
        }
        catch (IOException) when (File.Exists(final))
        {
            return 409;
        }
        catch (OperationCanceledException) when (expiry?.IsCancellationRequested is true && !cancellationToken.IsCancellationRequested)
        {
            return 404;
        }
        finally
        {
            if (!complete)
            {
                TryDelete(part);
            }
        }
    }

    /// <inheritdoc/>
    public override ValueTask<Stream?> OpenAsync(McpFileUpload upload, CancellationToken cancellationToken)
    {
        Throw.IfNull(upload);
        var path = StagedPath(upload.UploadId);
        try
        {
            // The final file is written once and never replaced, so every open reads the same bytes.
            return new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new((Stream?)null);
        }
    }

    /// <summary>
    /// Reports the length of the staged file without reading it; the server hashes the bytes itself when needed. The
    /// file is written once and never replaced, so no handle is needed.
    /// </summary>
    /// <param name="upload">The upload.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The length; <see langword="null"/> if the bytes have not arrived.</returns>
    protected internal override ValueTask<McpFileUploadVerification?> VerifyAsync(McpFileUpload upload, CancellationToken cancellationToken)
    {
        Throw.IfNull(upload);
        var file = new FileInfo(StagedPath(upload.UploadId));
        return new(file.Exists ? new McpFileUploadVerification { Length = file.Length } : null);
    }

    /// <inheritdoc/>
    public override ValueTask DeleteAsync(McpFileUpload upload, CancellationToken cancellationToken)
    {
        Throw.IfNull(upload);

        // The tombstone first, so that the ticket cannot write the slot again. It records when the ticket expires.
        var done = DonePath(upload.UploadId);
        try
        {
            WriteExpiry(CreatePrivateFile(done, useAsync: false, FileMode.OpenOrCreate), done, upload.TargetExpiresAt);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        TryDelete(StagedPath(upload.UploadId));
        ReleaseSlot(upload.UploadId);
        return default;
    }

    /// <summary>
    /// Keeps the slot counting toward the limits while the tool reads it; returns the handle unchanged.
    /// </summary>
    /// <param name="upload">The confirmed upload.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns><see cref="McpFileUpload.Handle"/>.</returns>
    protected internal override ValueTask<string?> FinalizeAsync(McpFileUpload upload, CancellationToken cancellationToken)
    {
        Throw.IfNull(upload);
        ExtendSlot(upload.UploadId, upload.Size, TimeProvider.GetUtcNow() + s_maxToolRunTime);
        return base.FinalizeAsync(upload, cancellationToken);
    }

    /// <inheritdoc/>
    public override ValueTask<bool> IsConsumedAsync(string requestStateId, CancellationToken cancellationToken)
    {
        Throw.IfNull(requestStateId);
        return new(File.Exists(ConsumedPath(requestStateId)));
    }

    /// <summary>
    /// Records <paramref name="requestStateId"/> as used with an exclusive create in the staging directory, so only one
    /// instance that shares the directory can succeed.
    /// </summary>
    /// <param name="requestStateId">The unique identifier of the <c>requestState</c>.</param>
    /// <param name="expiresAt">When the <c>requestState</c> expires.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>
    /// <see langword="true"/> if this call consumed it; <see langword="false"/> if it was used before or has expired.
    /// </returns>
    /// <remarks><see cref="DeleteExpired"/> removes the record once <paramref name="expiresAt"/> has passed.</remarks>
    public override ValueTask<bool> TryConsumeAsync(string requestStateId, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        Throw.IfNull(requestStateId);
        if (expiresAt < TimeProvider.GetUtcNow())
        {
            return new(false);
        }

        var path = ConsumedPath(requestStateId);
        FileStream record;
        try
        {
            record = CreatePrivateFile(path, useAsync: false);
        }
        catch (IOException) when (File.Exists(path))
        {
            return new(false);
        }

        try
        {
            WriteExpiry(record, path, expiresAt);
        }
        catch
        {
            // Without its expiry, the record could be deleted too early; the tool has not run, so a retry may try again.
            TryDelete(path);
            throw;
        }

        return new(true);
    }

    /// <summary>
    /// Extends the life of the staged files to the new <c>requestState</c>'s expiry, for <see cref="DeleteExpired"/>,
    /// and keeps their slots counting until then. Unused bytes are removed by <see cref="DeleteExpired"/>.
    /// </summary>
    /// <param name="cleanup">The <c>requestState</c> and its uploads.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A completed task.</returns>
    protected internal override ValueTask OnRequestStateIssuedAsync(McpFileUploadCleanup cleanup, CancellationToken cancellationToken)
    {
        Throw.IfNull(cleanup);
        foreach (var upload in cleanup.Uploads)
        {
            var staged = StagedPath(upload.UploadId);
            if (File.Exists(staged))
            {
                TrySetTime(staged, cleanup.ExpiresAt);
            }

            // After the tool returned an input request, the backstop for its run (FinalizeAsync) no longer applies: the
            // slot counts until the new requestState expires, so that an unanswered request frees it then, not in a day.
            ExtendSlot(upload.UploadId, upload.Size, cleanup.ExpiresAt, replace: cleanup.ToolReturned);
        }

        return default;
    }

    private void ReserveSlot(McpFileUpload upload)
    {
        lock (_slotLock)
        {
            DropExpiredSlotsLocked(TimeProvider.GetUtcNow());
            if ((_maxStagedBytes > 0 && upload.Size > _maxStagedBytes - _slotBytes) ||
                (_maxPendingUploads > 0 && _slots.Count >= _maxPendingUploads))
            {
                throw new McpFileRejectedException("This server has too many pending uploads; try again later. The tool did not run.");
            }

            _slots[upload.UploadId] = (upload.Size, upload.ExpiresAt);
            _slotBytes += upload.Size;
        }
    }

    /// <summary>
    /// Moves the latest time a slot counts to <paramref name="expiresAt"/> if that is later (or in any case if
    /// <paramref name="replace"/>), or starts counting a slot another instance issued: over the limits if need be, since
    /// its bytes exist already.
    /// </summary>
    private void ExtendSlot(string uploadId, long size, DateTimeOffset expiresAt, bool replace = false)
    {
        lock (_slotLock)
        {
            if (_slots.TryGetValue(uploadId, out var slot))
            {
                if (replace || expiresAt > slot.ExpiresAt)
                {
                    _slots[uploadId] = (slot.Size, expiresAt);
                }
            }
            else
            {
                _slots[uploadId] = (size, expiresAt);
                _slotBytes += size;
            }
        }
    }

    private void ReleaseSlot(string uploadId)
    {
        lock (_slotLock)
        {
            if (_slots.TryGetValue(uploadId, out var slot))
            {
                _slots.Remove(uploadId);
                _slotBytes -= slot.Size;
            }
        }
    }

    /// <summary>Stops counting the slots whose latest time has passed. No timers: it runs when a slot is reserved.</summary>
    private void DropExpiredSlotsLocked(DateTimeOffset now)
    {
        List<string>? expired = null;
        foreach (var entry in _slots)
        {
            if (entry.Value.ExpiresAt < now)
            {
                (expired ??= []).Add(entry.Key);
            }
        }

        foreach (var id in expired ?? [])
        {
            _slotBytes -= _slots[id].Size;
            _slots.Remove(id);
        }
    }

    /// <summary>
    /// Deletes staged files, used-<c>requestState</c> records and slot records whose expiry passed at least
    /// <paramref name="gracePeriod"/> ago, and partial uploads idle that long (at least an hour). Call it periodically:
    /// it is how bytes that no retry used are removed.
    /// </summary>
    /// <param name="gracePeriod">
    /// The longest a tool or task may still read bytes after its <c>requestState</c> expired. It also delays the removal of
    /// bytes no retry used, so keep it no longer than needed. On a file share that does not let a client set a file's time,
    /// staged files count from when they were written, and a new <c>requestState</c> cannot extend them: there, it must also
    /// cover <see cref="McpFilesServerOptions.RequestStateLifetime"/> once for every round of input requests a call can have.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gracePeriod"/> is negative.</exception>
    public void DeleteExpired(TimeSpan gracePeriod)
    {
        if (gracePeriod < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(gracePeriod), "The grace period must not be negative.");
        }

        var now = TimeProvider.GetUtcNow();
        var cutoff = (now - gracePeriod).UtcDateTime;
        var partCutoff = (now - (gracePeriod > s_minPartAge ? gracePeriod : s_minPartAge)).UtcDateTime;
        foreach (var directory in new[] { _directory, _doneDirectory, _consumedDirectory })
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                var isPart = file.Name.EndsWith(PartSuffix, StringComparison.Ordinal);
                var name = isPart ? file.Name.Substring(0, file.Name.Length - PartSuffix.Length) : file.Name;
                if (!IsSafeId(name) || !HasExpired(file, isPart ? partCutoff : cutoff))
                {
                    continue;
                }

                if (directory != _directory)
                {
                    if (RecordHasExpired(file.FullName, cutoff))
                    {
                        TryDelete(file.FullName);
                    }
                }
                else
                {
                    TryDelete(file.FullName);

                    // Staged bytes (whole or partial) that are gone no longer count toward the limits, whatever the slot's
                    // backstop said, for example of a task that never started. A partial upload may just have become whole.
                    var staged = StagedPath(name);
                    if (!File.Exists(staged + PartSuffix) && !File.Exists(staged)) // in this order, since the one becomes the other
                    {
                        ReleaseSlot(name);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Whether the file is there and its time has passed. One that disappears during the scan, such as a partial upload
    /// that is renamed when it completes, can report a time of 1601: it has not expired.
    /// </summary>
    private static bool HasExpired(FileInfo file, DateTime cutoff)
    {
        var time = file.LastWriteTimeUtc;
        return file.Exists && time < cutoff;
    }

    /// <summary>
    /// Writes to a record when it expires, and sets that as its time too, so that <see cref="DeleteExpired"/> opens only
    /// records that may have expired. The content decides: some file shares do not let a client set a file's time.
    /// </summary>
    private static void WriteExpiry(FileStream record, string path, DateTimeOffset expiresAt)
    {
        try
        {
            using (record)
            {
                var text = Encoding.ASCII.GetBytes(expiresAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                record.Write(text, 0, text.Length);
            }
        }
        finally
        {
            // Also if the write failed, for example on a full disk: then the time is all a tombstone has.
            TrySetTime(path, expiresAt);
        }
    }

    /// <summary>
    /// Whether the expiry in a record, whose time has passed, has passed too. A record without one was left by a
    /// write that failed or was interrupted, so its time decides; one that cannot be read is kept until the next run.
    /// </summary>
    private static bool RecordHasExpired(string path, DateTime cutoff)
    {
        try
        {
            return !DateTime.TryParseExact(File.ReadAllText(path), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt) ||
                expiresAt < cutoff;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string StagedPath(string uploadId) =>
        IsSafeId(uploadId) ? Path.Combine(_directory, uploadId) : throw new ArgumentException("Invalid upload id.", nameof(uploadId));

    private string DonePath(string uploadId) =>
        IsSafeId(uploadId) ? Path.Combine(_doneDirectory, uploadId) : throw new ArgumentException("Invalid upload id.", nameof(uploadId));

    // The record of a requestState is named after the hash of its id, so that any id gives a safe file name.
    private string ConsumedPath(string requestStateId) =>
        Path.Combine(_consumedDirectory, McpFiles.Base64Url(CryptoHelpers.Sha256(Encoding.UTF8.GetBytes(requestStateId))));

    // Upload ids are server-generated base64url, and record names 43 characters of base64url; "done" and "consumed" are
    // neither, since generated ids are 22 characters.
    private static bool IsSafeId(string id) =>
        id.Length is >= 16 and <= 64 && id.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_');

    private static bool IsValidMediaType(string value) =>
        value.All(c => c is > ' ' and < '\x7f' or ' ' or '\t') && MediaTypeHeaderValue.TryParse(value, out _);

    /// <summary>A source that is canceled after <paramref name="delay"/> on <see cref="McpFileUploadStore.TimeProvider"/>.</summary>
    private CancellationTokenSource CreateTimeout(TimeSpan delay)
    {
        delay = delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
#if NET
        return new CancellationTokenSource(delay, TimeProvider);
#else
        return TimeProvider.CreateCancellationTokenSource(delay);
#endif
    }

    /// <summary>
    /// Creates a directory with mode 0700 on Unix, or takes an existing one, tightening its mode to 0700 if group or
    /// others have access and the process may change it.
    /// </summary>
    /// <remarks>
    /// An existing directory that is already private is left as it is. One whose mode cannot be changed, such as a volume
    /// mount owned by root, is used as it is: the store's files are created with mode 0600, so their content stays private,
    /// and only their names (random upload ids) may be listed by others.
    /// </remarks>
    private static void CreatePrivateDirectory(string path)
    {
#if NET
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        Directory.CreateDirectory(path, (UnixFileMode)PrivateDirectoryMode);
        if (((int)File.GetUnixFileMode(path) & GroupAndOtherBits) != 0)
        {
            try
            {
                File.SetUnixFileMode(path, (UnixFileMode)PrivateDirectoryMode);
            }
            catch (UnauthorizedAccessException)
            {
                // Not ours to change; the files in it are private regardless.
            }
        }
#else
        Directory.CreateDirectory(path);
        if (UnixFileModes.IsSupported && (UnixFileModes.Get(path) & GroupAndOtherBits) != 0)
        {
            try
            {
                UnixFileModes.Set(path, PrivateDirectoryMode);
            }
            catch (UnauthorizedAccessException)
            {
                // Not ours to change; the files in it are private regardless.
            }
        }
#endif
    }

    /// <summary>Creates a file with mode 0600 on Unix, restricted before anything is written to it.</summary>
    private static FileStream CreatePrivateFile(string path, bool useAsync, FileMode mode = FileMode.CreateNew)
    {
        var share = mode == FileMode.CreateNew ? FileShare.None : FileShare.ReadWrite | FileShare.Delete;
#if NET
        if (!OperatingSystem.IsWindows())
        {
            return new FileStream(path, new FileStreamOptions
            {
                Mode = mode,
                Access = FileAccess.Write,
                Share = share,
                BufferSize = 81920,
                Options = useAsync ? FileOptions.Asynchronous : FileOptions.None,
                UnixCreateMode = (UnixFileMode)PrivateFileMode,
            });
        }

        return new FileStream(path, mode, FileAccess.Write, share, 81920, useAsync);
#else
        var stream = new FileStream(path, mode, FileAccess.Write, share, 81920, useAsync);
        if (UnixFileModes.IsSupported)
        {
            try
            {
                // Created with the process umask, empty: restricted before the first byte is written.
                UnixFileModes.Set(stream.SafeFileHandle, PrivateFileMode);
            }
            catch
            {
                stream.Dispose();
                if (mode == FileMode.CreateNew)
                {
                    TryDelete(path);
                }

                throw;
            }
        }

        return stream;
#endif
    }

#if !NET
    /// <summary>
    /// <c>File.SetUnixFileMode</c> of .NET 7 and later, found at run time: the .NET Standard build runs on them too
    /// (.NET 8 and 9 load it), and must not leave staged files to the process umask there. Not supported on Windows
    /// and .NET Framework.
    /// </summary>
    private static class UnixFileModes
    {
        private static readonly Type? s_modeType = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? null
            : typeof(File).Assembly.GetType("System.IO.UnixFileMode", throwOnError: false);

        private static readonly MethodInfo? s_byPath = s_modeType is null ? null : typeof(File).GetMethod("SetUnixFileMode", [typeof(string), s_modeType]);
        private static readonly MethodInfo? s_byHandle = s_modeType is null ? null : typeof(File).GetMethod("SetUnixFileMode", [typeof(SafeFileHandle), s_modeType]);
        private static readonly MethodInfo? s_get = s_modeType is null ? null : typeof(File).GetMethod("GetUnixFileMode", [typeof(string)]);

        public static bool IsSupported => s_byPath is not null && s_byHandle is not null && s_get is not null;

        public static int Get(string path)
        {
            try
            {
                return Convert.ToInt32(s_get!.Invoke(null, [path]), System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (TargetInvocationException e) when (e.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }

        public static void Set(string path, int mode) => Invoke(s_byPath!, path, mode);

        public static void Set(SafeFileHandle handle, int mode) => Invoke(s_byHandle!, handle, mode);

        private static void Invoke(MethodInfo method, object target, int mode)
        {
            try
            {
                method.Invoke(null, [target, Enum.ToObject(s_modeType!, mode)]);
            }
            catch (TargetInvocationException e) when (e.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            }
        }
    }
#endif

    private static void TrySetTime(string path, DateTimeOffset time)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, time.UtcDateTime);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (ArgumentOutOfRangeException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class UploadTicket
{
    [JsonPropertyName("u")] public required string UploadId { get; init; }
    [JsonPropertyName("s")] public required long Size { get; init; }

    /// <summary>The latest start of a transfer.</summary>
    [JsonPropertyName("e")] public required DateTimeOffset TargetExpiresAt { get; init; }

    /// <summary>When the <c>requestState</c> expires: the staged file's time, for <see cref="FileSystemMcpFileUploadStore.DeleteExpired"/>.</summary>
    [JsonPropertyName("x")] public required DateTimeOffset ExpiresAt { get; init; }
}

[JsonSerializable(typeof(UploadTicket))]
internal sealed partial class FileSystemStoreJsonContext : JsonSerializerContext;
