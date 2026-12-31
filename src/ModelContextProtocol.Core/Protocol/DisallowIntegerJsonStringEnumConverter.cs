using System.ComponentModel;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Protocol;

/// <summary>
/// Provides a <see cref="JsonStringEnumConverter{TEnum}"/> that disallows integer values during deserialization
/// and throws when serializing undefined enum values.
/// </summary>
/// <typeparam name="TEnum">The enum type to convert.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class DisallowIntegerJsonStringEnumConverter<TEnum>()
    : JsonStringEnumConverter<TEnum>(namingPolicy: null, allowIntegerValues: false)
    where TEnum : struct, Enum;
