namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// The server's built-in content checks: the signatures of known binary formats, and plain text as UTF-8 without
/// control characters. Every other type cannot be checked.
/// </summary>
internal static class ContentVerifier
{
    private static readonly HashSet<string> s_textTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "text/plain", "text/csv", "text/markdown", "text/tab-separated-values",
    };

    /// <summary>Whether the server can check content of the base media type (such as <c>image/png</c>).</summary>
    public static bool CanVerify(string baseType) => MediaTypes.Signature(baseType) is not null || s_textTypes.Contains(baseType);

    /// <summary>
    /// Checks the bytes against the base media type: the leading bytes for a signature, every byte for text, which must
    /// be exactly <paramref name="size"/> bytes. Returns <see langword="null"/> if the type has no built-in check.
    /// </summary>
    public static async ValueTask<bool?> MatchesAsync(string baseType, long size, Func<CancellationToken, ValueTask<Stream>> open, CancellationToken cancellationToken)
    {
        var signature = MediaTypes.Signature(baseType);
        if (signature is null && !s_textTypes.Contains(baseType))
        {
            return null;
        }

        using var stream = await open(cancellationToken).ConfigureAwait(false);
        if (signature is not null)
        {
            var head = new byte[signature.Length];
            var length = 0;
            int read;
            while (length < head.Length && (read = await stream.ReadAsync(head, length, head.Length - length, cancellationToken).ConfigureAwait(false)) > 0)
            {
                length += read;
            }

            return length == head.Length && head.AsSpan().SequenceEqual(signature);
        }

        // Reads at most one byte more than declared, so a stream that disagrees with the verified size fails.
        var scanner = new TextScanner();
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while (scanner.Valid && total <= size &&
            (count = await stream.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, size + 1 - total), cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += count;
            scanner.Append(buffer.AsSpan(0, count));
        }

        return scanner.Complete() && total == size;
    }

    /// <summary>
    /// Checks a file, in as many pieces as it arrives, as UTF-8 (no overlong forms or surrogates; a byte order mark is
    /// the character U+FEFF) without control characters other than tab, line feed, form feed and carriage return.
    /// </summary>
    public sealed class TextScanner
    {
        // The start of a character that the previous piece cut off: at most 3 of its at most 4 bytes.
        private readonly byte[] _pending = new byte[4];
        private int _pendingLength;
        private bool _failed;

        /// <summary>Checks the next piece of the file.</summary>
        public void Append(ReadOnlySpan<byte> bytes)
        {
            if (_failed || bytes.IsEmpty)
            {
                return;
            }

            if (_pendingLength > 0)
            {
                var length = SequenceLength(_pending[0]);
                var take = Math.Min(length - _pendingLength, bytes.Length);
                bytes.Slice(0, take).CopyTo(_pending.AsSpan(_pendingLength));
                _pendingLength += take;
                bytes = bytes.Slice(take);
                if (_pendingLength < length)
                {
                    _failed = !AreContinuations(_pending.AsSpan(1, _pendingLength - 1));
                    return;
                }

                _pendingLength = 0;
                if (Scan(_pending.AsSpan(0, length)) != length)
                {
                    _failed = true;
                    return;
                }
            }

            var end = Scan(bytes);
            if (end < 0)
            {
                _failed = true;
                return;
            }

            // A character cut off at the end of the piece: keep its start for the next piece.
            bytes.Slice(end).CopyTo(_pending);
            _pendingLength = bytes.Length - end;
        }

        /// <summary>Whether the file read so far is text, a character cut off at its end included.</summary>
        public bool Valid => !_failed;

        /// <summary>Whether the whole file was text: no check failed and no character was cut off at its end.</summary>
        public bool Complete() => !_failed && _pendingLength == 0;

        /// <summary>
        /// Checks the characters of <paramref name="bytes"/>; returns where a character that does not end in it starts
        /// (its length if none does), or -1 if a check failed.
        /// </summary>
        private static int Scan(ReadOnlySpan<byte> bytes)
        {
            var i = 0;
            while (i < bytes.Length)
            {
                var b = bytes[i];
                if (b < 0x80)
                {
                    if ((b < 0x20 && b is not (0x09 or 0x0A or 0x0C or 0x0D)) || b == 0x7F)
                    {
                        return -1;
                    }

                    i++;
                    continue;
                }

                var length = SequenceLength(b);
                if (length == 0)
                {
                    return -1;
                }

                if (i + length > bytes.Length)
                {
                    return AreContinuations(bytes.Slice(i + 1)) ? i : -1;
                }

                var code = b & (0xFF >> (length + 1));
                for (var j = 1; j < length; j++)
                {
                    var next = bytes[i + j];
                    if ((next & 0xC0) != 0x80)
                    {
                        return -1;
                    }

                    code = (code << 6) | (next & 0x3F);
                }

                var min = length switch { 2 => 0x80, 3 => 0x800, _ => 0x10000 };
                if (code < min || code > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF || code is >= 0x80 and <= 0x9F)
                {
                    return -1; // overlong, out of range, a surrogate, or a C1 control character
                }

                i += length;
            }

            return i;
        }

        /// <summary>The length of the character a lead byte starts, or 0 if it starts none.</summary>
        private static int SequenceLength(byte lead) => lead switch
        {
            >= 0xC2 and <= 0xDF => 2,
            >= 0xE0 and <= 0xEF => 3,
            >= 0xF0 and <= 0xF4 => 4,
            _ => 0,
        };

        private static bool AreContinuations(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
            {
                if ((b & 0xC0) != 0x80)
                {
                    return false;
                }
            }

            return true;
        }
    }
}
