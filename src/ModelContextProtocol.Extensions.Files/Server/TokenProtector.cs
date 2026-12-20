using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.DataProtection;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Protects small JSON payloads with ASP.NET Core Data Protection: <c>{prefix}{protected payload}</c>, base64url. The
/// payload is encrypted and authenticated, so the client can neither read nor change it. Every instance that shares the
/// application's key ring can unprotect it, also after the key ring rotated its keys.
/// </summary>
/// <remarks>
/// The prefix tells this extension's tokens apart from other values in the same place (a tool's own <c>requestState</c>);
/// the purpose isolates them cryptographically from each other and from every other use of the key ring.
/// </remarks>
internal sealed class TokenProtector
{
    private readonly string _prefix;
    private readonly IDataProtector _protector;

    /// <param name="provider">The application's Data Protection provider.</param>
    /// <param name="purpose">The purpose of the tokens.</param>
    /// <param name="prefix">The prefix that marks the tokens.</param>
    /// <param name="discriminator">A sub-purpose that isolates one server's tokens from another's in the same key ring, or <see langword="null"/>.</param>
    public TokenProtector(IDataProtectionProvider provider, string purpose, string prefix, string? discriminator = null)
    {
        Throw.IfNull(provider);
        _prefix = prefix;
        _protector = provider.CreateProtector(purpose);
        if (discriminator is not null)
        {
            _protector = _protector.CreateProtector(discriminator);
        }
    }

    public string Protect<T>(T value, JsonTypeInfo<T> typeInfo) =>
        _prefix + McpFiles.Base64Url(_protector.Protect(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo)));

    public bool IsOurs(string token) => token.StartsWith(_prefix, StringComparison.Ordinal);

    /// <summary>Returns the payload, or <see langword="null"/> for a token that is not ours, was changed, or whose key is unknown or revoked.</summary>
    public T? Unprotect<T>(string token, JsonTypeInfo<T> typeInfo) where T : class
    {
        if (!IsOurs(token))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(_protector.Unprotect(FromBase64Url(token.Substring(_prefix.Length))), typeInfo);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    public static string NewId() => McpFiles.Base64Url(CryptoHelpers.RandomBytes(16));

    private static byte[] FromBase64Url(string text)
    {
        var base64 = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }
}
