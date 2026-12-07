using ModelContextProtocol.Protocol;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Extensions.Skills;

/// <summary>
/// Represents a server's response to a <c>skills/get</c> request, containing one skill's entry.
/// </summary>
/// <remarks>
/// <para>
/// A server answers for every skill it serves, whether or not that skill appears in its <c>skills/list</c>
/// result. The result carries no pagination cursor.
/// </para>
/// <para>
/// See the <see href="https://github.com/modelcontextprotocol/ext-skills/blob/main/specification/beta/skills.mdx">Skills extension specification</see>
/// for details.
/// </para>
/// </remarks>
[Experimental(Experimentals.Skills_DiagnosticId, UrlFormat = Experimentals.Skills_Url)]
public sealed class GetSkillResult : Result, ICacheableResult
{
    /// <summary>
    /// Gets or sets the skill's entry, identical in shape and meaning to an entry of <c>skills/list</c>.
    /// </summary>
    [JsonPropertyName("skill")]
    public required Skill Skill { get; set; }

    /// <inheritdoc />
    [JsonPropertyName("ttlMs")]
    [JsonConverter(typeof(TimeSpanMillisecondsConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TimeSpan? TimeToLive { get; set; }

    /// <inheritdoc />
    [JsonPropertyName("cacheScope")]
    [JsonConverter(typeof(CacheScopeConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CacheScope? CacheScope { get; set; }
}
