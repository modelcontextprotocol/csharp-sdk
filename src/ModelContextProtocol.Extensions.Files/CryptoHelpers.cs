using System.Security.Cryptography;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>Hashing, random bytes, and stream helpers with one call for .NET and .NET Standard 2.0.</summary>
internal static class CryptoHelpers
{
    public static byte[] Sha256(ReadOnlySpan<byte> data)
    {
#if NET
        return SHA256.HashData(data);
#else
        using var sha = SHA256.Create();
        return sha.ComputeHash(data.ToArray());
#endif
    }

    public static byte[] Sha256(Stream stream)
    {
#if NET
        return SHA256.HashData(stream);
#else
        using var sha = SHA256.Create();
        return sha.ComputeHash(stream);
#endif
    }

    /// <summary>
    /// Reads <paramref name="stream"/> to its end and hashes it, stopping once more than <paramref name="maxLength"/>
    /// bytes were read (the returned length then exceeds it, and the hash covers only what was read).
    /// </summary>
    public static async ValueTask<(long Length, byte[] Sha256)> HashAsync(Stream stream, long maxLength, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long length = 0;
        int read;
        while (length <= maxLength && (read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
        {
            length += read;
            hash.AppendData(buffer, 0, read);
        }

        return (length, hash.GetHashAndReset());
    }

    public static byte[] RandomBytes(int count)
    {
#if NET
        return RandomNumberGenerator.GetBytes(count);
#else
        var bytes = new byte[count];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(bytes);
        return bytes;
#endif
    }

    public static string ToHex(byte[] bytes)
    {
#if NET
        return Convert.ToHexString(bytes);
#else
        return BitConverter.ToString(bytes).Replace("-", string.Empty);
#endif
    }

    public static async ValueTask ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer, offset, buffer.Length - offset, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            offset += read;
        }
    }
}
