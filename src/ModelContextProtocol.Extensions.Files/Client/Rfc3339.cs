using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ModelContextProtocol.Extensions.Files;

/// <summary>
/// Parses RFC 3339 <c>date-time</c> values, which always carry a time zone (<c>Z</c> or an offset). A leap second
/// (<c>:60</c>) is read as <c>:59</c>.
/// </summary>
internal static partial class Rfc3339
{
    private const string DateTimeRegex = @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?([Zz]|[+-][0-9]{2}:[0-9]{2})\z";

#if NET
    [GeneratedRegex(DateTimeRegex, RegexOptions.CultureInvariant)]
    private static partial Regex DateTimePattern();
#else
    private static readonly Regex s_dateTimePattern = new(DateTimeRegex, RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static Regex DateTimePattern() => s_dateTimePattern;
#endif

    /// <summary>Reads a JSON string member as an RFC 3339 <c>date-time</c>; <see langword="null"/> if it is absent or not one.</summary>
    public static DateTimeOffset? Parse(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) && TryParse(text, out var parsed) ? parsed : null;

    public static bool TryParse(string? text, out DateTimeOffset value)
    {
        value = default;
        if (text is null || !DateTimePattern().IsMatch(text))
        {
            return false;
        }

        // .NET parses at most seven fractional digits; more precision than 100 ns does not matter here.
        var normalized = text.ToUpperInvariant();

        // RFC 3339 allows a leap second (:60), which .NET does not represent; it compares as :59.
        if (normalized[17] == '6' && normalized[18] == '0')
        {
            normalized = normalized.Substring(0, 17) + "59" + normalized.Substring(19);
        }

        var dot = normalized.IndexOf('.');
        if (dot > 0)
        {
            var end = dot + 1;
            while (end < normalized.Length && char.IsDigit(normalized[end]))
            {
                end++;
            }

            if (end - dot - 1 > 7)
            {
                normalized = normalized.Substring(0, dot + 8) + normalized.Substring(end);
            }
        }

        // RFC 3339 allows offsets up to ±23:59, .NET only up to ±14:00: parse the wall time as UTC, then apply the offset.
        var offset = TimeSpan.Zero;
        if (normalized[normalized.Length - 1] != 'Z')
        {
            var hours = int.Parse(normalized.Substring(normalized.Length - 5, 2), CultureInfo.InvariantCulture);
            var minutes = int.Parse(normalized.Substring(normalized.Length - 2, 2), CultureInfo.InvariantCulture);
            if (hours > 23 || minutes > 59)
            {
                return false;
            }

            offset = new TimeSpan(hours, minutes, 0);
            if (normalized[normalized.Length - 6] == '-')
            {
                offset = -offset;
            }

            normalized = normalized.Substring(0, normalized.Length - 6) + "Z";
        }

        if (!DateTimeOffset.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var wallTime))
        {
            return false;
        }

        var ticks = wallTime.UtcTicks - offset.Ticks;
        if (ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return false;
        }

        value = new DateTimeOffset(ticks, TimeSpan.Zero);
        return true;
    }
}
