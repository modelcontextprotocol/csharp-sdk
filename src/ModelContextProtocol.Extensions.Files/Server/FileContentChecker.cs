namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Checks the content of a file whose tool restricts types: the built-in check of the declared type (and of the type
/// of the name's extension, if the tool accepts that extension), then the configured inspector. A declared type without
/// a built-in check needs the inspector's approval or a trusted declaration, even if the extension's type was checked: the
/// tool sees the declared type. Only <c>application/octet-stream</c>, which claims nothing, relies on the extension.
/// </summary>
internal sealed class FileContentChecker(Func<McpFileInspectionContext, CancellationToken, ValueTask<bool>>? inspector)
{
    /// <summary>Refuses, before the upload, a file whose content could not be accepted after it.</summary>
    /// <exception cref="McpFileRejectedException">Neither a built-in check, the inspector nor a trusted declaration covers the file.</exception>
    public void EnsureCheckable(ParsedFile file)
    {
        if (file.Parameter.RestrictsType && inspector is null && !file.Parameter.TrustDeclaredType &&
            !CheckedTypes(file).Any(t => t.Confirms && ContentVerifier.CanVerify(t.Type)))
        {
            throw Unverifiable(file);
        }
    }

    /// <summary>Checks the content of a file, reading it through <paramref name="open"/> as often as the checks need.</summary>
    /// <exception cref="McpFileRejectedException">The content does not match, or cannot be checked.</exception>
    public async ValueTask CheckAsync(string toolName, ParsedFile file, Func<CancellationToken, ValueTask<Stream>> open, CancellationToken cancellationToken)
    {
        if (!file.Parameter.RestrictsType)
        {
            return;
        }

        // Every type with a built-in check must match.
        var verified = false;
        foreach (var (type, confirms) in CheckedTypes(file))
        {
            switch (await ContentVerifier.MatchesAsync(type, file.Size, open, cancellationToken).ConfigureAwait(false))
            {
                case false:
                    throw Mismatch(file);
                case true:
                    verified |= confirms;
                    break;
            }
        }

        if (inspector is not null)
        {
            var metadata = new FileInput
            {
                Id = file.Id,
                Name = file.Name,
                MimeType = file.MimeType,
                Size = file.Size,
                Digest = file.Digest is { } digest ? new FileDigest { Value = digest } : null,
            };

            if (!await inspector(new McpFileInspectionContext(toolName, file.Parameter.Name, metadata, file.Parameter.Accept, verified, open), cancellationToken).ConfigureAwait(false))
            {
                throw Mismatch(file);
            }
        }
        else if (!verified && !file.Parameter.TrustDeclaredType)
        {
            throw Unverifiable(file);
        }
    }

    /// <summary>
    /// The declared base type, and the type of the name's extension if the tool accepts files by that extension; and
    /// whether content that matches the type confirms what the file declares.
    /// </summary>
    private static IEnumerable<(string Type, bool Confirms)> CheckedTypes(ParsedFile file)
    {
        var declared = MediaTypes.BaseType(file.MimeType);
        yield return (declared, true);

        if (file.Name is { } name && name.LastIndexOf('.') is var dot and >= 0 &&
            name.Substring(dot) is var extension && file.Parameter.Accept.Contains(extension, StringComparer.OrdinalIgnoreCase) &&
            MediaTypes.FromFileName(extension) is var byExtension && byExtension != declared)
        {
            yield return (byExtension, declared == "application/octet-stream");
        }
    }

    private static McpFileRejectedException Mismatch(ParsedFile file) =>
        new($"The content of file '{file.Id}' does not match its declared type.");

    private static McpFileRejectedException Unverifiable(ParsedFile file) =>
        new($"File '{file.Id}' declares the type '{file.MimeType}', which this server cannot check against the file's content; the tool accepts only types it can check.");
}
