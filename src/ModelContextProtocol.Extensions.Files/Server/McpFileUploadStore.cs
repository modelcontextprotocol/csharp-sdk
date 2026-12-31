using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Staging storage for out-of-band uploads: issues a target for each file and later hands the server the bytes that
/// arrived there. Register a derived store with <c>WithUploadStore</c>.
/// </summary>
/// <remarks>
/// <para>
/// A target must write to a staging location, enforce <see cref="McpFileUpload.Size"/>, accept at most one write (and
/// none after <see cref="DeleteAsync"/>), refuse transfers that start after <see cref="McpFileUpload.TargetExpiresAt"/>,
/// and not stay writable after <see cref="McpFileUpload.ExpiresAt"/>.
/// </para>
/// <para>
/// On the retry the server calls <see cref="VerifyAsync"/>, may read the bytes through <see cref="OpenAsync"/> to hash
/// or check them, consumes the <c>requestState</c>, calls <see cref="FinalizeAsync"/>, and lets the tool read through
/// <see cref="OpenAsync"/>. All of these must see the same bytes: serve only bytes the target can no longer change, or
/// pin the verified version with <see cref="McpFileUploadVerification.Handle"/>.
/// </para>
/// <para>
/// The upload request, the upload, and the retry can reach different server instances, so keep the bytes and the
/// records of <see cref="TryConsumeAsync"/> on storage they all share. Limits and quotas, per user or overall, belong
/// here too: throw <see cref="McpFileRejectedException"/> from <see cref="CreateTargetAsync"/>, and release in
/// <see cref="DeleteAsync"/> or once <see cref="McpFileUpload.ExpiresAt"/> passes: an abandoned upload reaches
/// <see cref="DeleteAsync"/> only if the store calls <see cref="TryCleanUpAsync"/>.
/// </para>
/// </remarks>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public abstract class McpFileUploadStore
{
    private readonly TimeProvider _timeProvider = TimeProvider.System;

    /// <summary>
    /// Gets the clock for every server-side expiry of the extension: <c>requestState</c>, targets, and consumed records.
    /// Can be set only when the store is created. Default <see cref="TimeProvider.System"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public TimeProvider TimeProvider
    {
        get => _timeProvider;
        init
        {
            Throw.IfNull(value);
            _timeProvider = value;
        }
    }

    /// <summary>Issues the target the client sends the bytes of <paramref name="upload"/> to.</summary>
    /// <param name="upload">The pending upload.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The target. The server sets its <see cref="UploadTarget.FileId"/> and caps its <see cref="UploadTarget.ExpiresAt"/>.</returns>
    /// <exception cref="McpFileRejectedException">The store refuses the upload, for example over a quota; the call gets a tool error.</exception>
    /// <remarks>
    /// Issue <c>path</c> or <c>credentials: "include"</c> targets only when <see cref="McpFileUpload.HasMcpAddress"/> is
    /// <see langword="true"/>. The route behind an <c>include</c> target must verify that the credential identifies
    /// <see cref="McpFileUpload.PrincipalId"/>. The server refuses targets that break the draft's rules.
    /// </remarks>
    public abstract ValueTask<UploadTarget> CreateTargetAsync(McpFileUpload upload, CancellationToken cancellationToken);

    /// <summary>Opens the staged bytes of <paramref name="upload"/>.</summary>
    /// <param name="upload">The upload, with the <see cref="McpFileUpload.Handle"/> from <see cref="VerifyAsync"/> or <see cref="FinalizeAsync"/>, if any.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A readable stream, or <see langword="null"/> if the bytes have not arrived.</returns>
    public abstract ValueTask<Stream?> OpenAsync(McpFileUpload upload, CancellationToken cancellationToken);

    /// <summary>Confirms that the bytes of <paramref name="upload"/> arrived, and reports their length and, ideally, their SHA-256.</summary>
    /// <param name="upload">The upload.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>What the storage holds, or <see langword="null"/> if the bytes have not arrived.</returns>
    /// <exception cref="McpFileRejectedException">The store refuses the bytes; the call gets a tool error.</exception>
    /// <remarks>
    /// The default implementation reads and hashes the stream from <see cref="OpenAsync"/>. Override it to answer from
    /// the storage, for example from a <c>HEAD</c> request with a checksum the storage computed. Never report a SHA-256
    /// the client supplied.
    /// </remarks>
    protected internal virtual async ValueTask<McpFileUploadVerification?> VerifyAsync(McpFileUpload upload, CancellationToken cancellationToken)
    {
        Throw.IfNull(upload);
        using var stream = await OpenAsync(upload, cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        var (length, sha256) = await CryptoHelpers.HashAsync(stream, upload.Size, cancellationToken).ConfigureAwait(false);
        return new McpFileUploadVerification { Length = length, Sha256 = length == upload.Size ? McpFiles.Base64Url(sha256) : null };
    }

    /// <summary>
    /// Finalizes the confirmed bytes before the tool runs (the draft's retry step 5), for example by copying them where
    /// the target cannot write. The default implementation does nothing.
    /// </summary>
    /// <param name="upload">The confirmed upload.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The handle for later calls; return <see cref="McpFileUpload.Handle"/> to keep it.</returns>
    /// <exception cref="McpFileRejectedException">The bytes cannot be finalized; the call gets a tool error and its bytes are deleted.</exception>
    protected internal virtual ValueTask<string?> FinalizeAsync(McpFileUpload upload, CancellationToken cancellationToken)
    {
        Throw.IfNull(upload);
        return new(upload.Handle);
    }

    /// <summary>Deletes the staged bytes of <paramref name="upload"/>. The target must not accept a write afterwards.</summary>
    /// <param name="upload">The upload.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the bytes are deleted.</returns>
    public virtual ValueTask DeleteAsync(McpFileUpload upload, CancellationToken cancellationToken) => default;

    /// <summary>
    /// Called when the server issues a <c>requestState</c> that owns staged uploads; if no retry uses it, the uploads are
    /// abandoned. The default implementation does nothing.
    /// </summary>
    /// <param name="cleanup">The <c>requestState</c>, its uploads, and when to clean up.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the cleanup is arranged.</returns>
    /// <remarks>
    /// Either call <see cref="TryCleanUpAsync"/> at <see cref="McpFileUploadCleanup.DueAt"/>, or delete by age: at least
    /// the latest <see cref="McpFileUploadCleanup.ExpiresAt"/> plus the longest a tool may read the bytes.
    /// </remarks>
    protected internal virtual ValueTask OnRequestStateIssuedAsync(McpFileUploadCleanup cleanup, CancellationToken cancellationToken) => default;

    /// <summary>Called when a retry fails its checks, so the tool will not run and its uploads are no longer needed.</summary>
    /// <param name="cleanup">The <c>requestState</c> of the retry and its uploads.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns><see langword="true"/> if this call consumed the <c>requestState</c>; <see langword="false"/> if another retry did, or it expired.</returns>
    /// <remarks>The default implementation calls <see cref="TryCleanUpAsync"/>. An override must call the base implementation.</remarks>
    protected internal virtual ValueTask<bool> OnRetryFailedAsync(McpFileUploadCleanup cleanup, CancellationToken cancellationToken) =>
        TryCleanUpAsync(cleanup, cancellationToken);

    /// <summary>
    /// Consumes the <c>requestState</c> of <paramref name="cleanup"/> and, only if that succeeds, deletes its uploads, so a
    /// cleanup never races a retry.
    /// </summary>
    /// <param name="cleanup">The cleanup.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns><see langword="true"/> if the uploads were deleted; <see langword="false"/> if a retry used the <c>requestState</c> or it expired.</returns>
    /// <remarks>
    /// Call it before <see cref="McpFileUploadCleanup.ExpiresAt"/>; afterwards it deletes nothing. If
    /// <see cref="DeleteAsync"/> throws, the other uploads are still deleted before this method throws.
    /// </remarks>
    /// <exception cref="AggregateException"><see cref="DeleteAsync"/> threw; it holds an exception for each upload that was not deleted.</exception>
    protected async ValueTask<bool> TryCleanUpAsync(McpFileUploadCleanup cleanup, CancellationToken cancellationToken)
    {
        Throw.IfNull(cleanup);
        if (!await TryConsumeAsync(cleanup.RequestStateId, cleanup.ExpiresAt, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        // Claimed: no retry can use these bytes any more, so finish the deletion even if the caller gives up.
        List<Exception>? failures = null;
        foreach (var upload in cleanup.Uploads)
        {
            try
            {
                await DeleteAsync(upload, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                (failures ??= []).Add(e);
            }
        }

        return failures is null ? true : throw new AggregateException("The store could not delete every upload of the requestState.", failures);
    }

    /// <summary>Gets a value indicating whether <see cref="TryConsumeAsync"/> consumed a <c>requestState</c>, on any server instance.</summary>
    /// <param name="requestStateId">The unique identifier of the <c>requestState</c>.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns><see langword="true"/> if it was used.</returns>
    public abstract ValueTask<bool> IsConsumedAsync(string requestStateId, CancellationToken cancellationToken);

    /// <summary>Marks a <c>requestState</c> as used, so that a retry runs the tool at most once.</summary>
    /// <param name="requestStateId">The unique identifier of the <c>requestState</c>.</param>
    /// <param name="expiresAt">When the <c>requestState</c> expires.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns><see langword="true"/> if this call consumed it; <see langword="false"/> if it was used before or has expired.</returns>
    /// <remarks>
    /// Must be atomic across instances (for example a create-if-absent, a unique key, or Redis <c>SET NX</c>), must refuse
    /// an expired <c>requestState</c>, and must keep each record at least until <paramref name="expiresAt"/>.
    /// </remarks>
    public abstract ValueTask<bool> TryConsumeAsync(string requestStateId, DateTimeOffset expiresAt, CancellationToken cancellationToken);
}

/// <summary>
/// A file the server expects out of band. <see cref="FileId"/>, <see cref="Name"/>, <see cref="MimeType"/> and
/// <see cref="Digest"/> are client-asserted.
/// </summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed record McpFileUpload
{
    /// <summary>Gets the server-chosen identifier of the staging slot: 22 characters of base64url.</summary>
    public required string UploadId { get; init; }

    /// <summary>Gets the declared size, which the target must enforce.</summary>
    public required long Size { get; init; }

    /// <summary>Gets the declared media type.</summary>
    public required string MimeType { get; init; }

    /// <summary>Gets when the owning <c>requestState</c> expires; the target must not stay writable after it.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Gets the target's <c>expiresAt</c>: the latest start of a transfer, and the lifetime for a pre-signed URL.</summary>
    public required DateTimeOffset TargetExpiresAt { get; init; }

    /// <summary>Gets the <see cref="FileInput.Id"/> of the file, when known.</summary>
    public string? FileId { get; init; }

    /// <summary>Gets the client-asserted file name, when known (not in cleanups). Never use it as a storage key or path.</summary>
    public string? Name { get; init; }

    /// <summary>
    /// Gets the declared SHA-256 (base64url without padding), when known (not in cleanups). A store can pin it in the
    /// target, for example as <c>x-amz-checksum-sha256</c>.
    /// </summary>
    public string? Digest { get; init; }

    /// <summary>Gets the name of the tool the upload is for.</summary>
    public string? ToolName { get; init; }

    /// <summary>Gets the authenticated principal the upload is bound to, or <see langword="null"/> for an anonymous call.</summary>
    public string? PrincipalId { get; init; }

    /// <summary>
    /// Gets a value indicating whether the call arrived over Streamable HTTP. When <see langword="false"/>, issue only
    /// <c>url</c> targets with <c>credentials: "omit"</c>.
    /// </summary>
    public bool HasMcpAddress { get; init; }

    /// <summary>Gets the handle <see cref="McpFileUploadStore.VerifyAsync"/> or <see cref="McpFileUploadStore.FinalizeAsync"/> returned, if any.</summary>
    public string? Handle { get; init; }

    // Prints only server-chosen and non-identifying values, so that ToString (and so a log) never carries what the client
    // chose, the principal or the handle.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("UploadId = ").Append(UploadId)
            .Append(", ToolName = ").Append(ToolName)
            .Append(", Size = ").Append(Size)
            .Append(", ExpiresAt = ").Append(ExpiresAt.ToString("O", CultureInfo.InvariantCulture));
        return true;
    }
}

/// <summary>What <see cref="McpFileUploadStore.VerifyAsync"/> found in the storage.</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFileUploadVerification
{
    /// <summary>Gets the length of the stored bytes; it must equal the declared size.</summary>
    public required long Length { get; init; }

    /// <summary>Gets the SHA-256 of the stored bytes (base64url without padding), or <see langword="null"/> to let the server hash them.</summary>
    public string? Sha256 { get; init; }

    /// <summary>
    /// Gets a short handle that pins the verified bytes, such as an object version, passed to later calls as
    /// <see cref="McpFileUpload.Handle"/>.
    /// </summary>
    public string? Handle { get; init; }
}

/// <summary>The uploads a <c>requestState</c> owns, abandoned if no retry uses it.</summary>
[Experimental(Experimentals.Files_DiagnosticId, UrlFormat = Experimentals.Files_Url)]
public sealed class McpFileUploadCleanup
{
    /// <summary>Gets the unique identifier of the <c>requestState</c>.</summary>
    public required string RequestStateId { get; init; }

    /// <summary>Gets when the <c>requestState</c> expires.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Gets when to call <see cref="McpFileUploadStore.TryCleanUpAsync"/>: shortly before <see cref="ExpiresAt"/>.</summary>
    public required DateTimeOffset DueAt { get; init; }

    /// <summary>Gets the uploads to delete.</summary>
    public required IReadOnlyList<McpFileUpload> Uploads { get; init; }

    /// <summary>
    /// Gets a value indicating whether the tool already ran with these uploads and returned an input request, so no tool
    /// reads them until a retry uses this <c>requestState</c>.
    /// </summary>
    /// <remarks>
    /// A store that keeps a slot counting while a tool runs, for example until a backstop set in
    /// <see cref="McpFileUploadStore.FinalizeAsync"/>, should count it only until <see cref="ExpiresAt"/> when this is
    /// <see langword="true"/>, rather than keep the later of the two: otherwise an unanswered input request holds the slot
    /// until the backstop. When it is <see langword="false"/> (the upload request, or a task that runs the tool later, which
    /// may already have started), keep the later of the two.
    /// </remarks>
    public bool ToolReturned { get; init; }
}
