using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ModelContextProtocol.Extensions.Skills;

/// <summary>
/// Represents the entry for a single skill, as returned by <c>skills/list</c> and <c>skills/get</c>.
/// </summary>
/// <remarks>
/// <para>
/// An entry describes a skill: the URI of its <c>SKILL.md</c>, the verbatim
/// frontmatter of that file, and a manifest of the skill's files with their digests and sizes. A host that
/// pages through a listing has everything it needs to build its registry, present a skill for approval, and
/// verify every file it later reads, without a second round-trip per skill.
/// </para>
/// <para>
/// See the <see href="https://github.com/modelcontextprotocol/ext-skills/blob/main/specification/beta/skills.mdx">Skills extension specification</see>
/// for details.
/// </para>
/// </remarks>
[Experimental(Experimentals.Skills_DiagnosticId, UrlFormat = Experimentals.Skills_Url)]
public sealed class Skill
{
    /// <summary>
    /// Gets or sets the resource URI of the skill's <c>SKILL.md</c>, readable via <c>resources/read</c>.
    /// </summary>
    /// <remarks>
    /// The decoded path segment preceding <c>/SKILL.md</c> must equal the <c>name</c> field of <see cref="Frontmatter"/>,
    /// so that a skill's name is recoverable from its URI alone.
    /// </remarks>
    [JsonPropertyName("uri")]
    public required string Uri { get; set; }

    /// <summary>
    /// Gets or sets the skill's <c>SKILL.md</c> YAML frontmatter, rendered verbatim as a JSON object.
    /// </summary>
    /// <remarks>
    /// Every field the author wrote is passed through, not a curated subset. <c>name</c> and <c>description</c>
    /// must be present in valid entries. Hosts re-parse the fetched <c>SKILL.md</c> and compare its frontmatter against this
    /// object field by field, treating any discrepancy as a verification failure, so this must reproduce the
    /// authored frontmatter exactly. Structural validation of the entry does not read the file to check that.
    /// </remarks>
    [JsonPropertyName("frontmatter")]
    public required JsonObject Frontmatter { get; set; }

    /// <summary>
    /// Gets or sets the skill's file manifest: an enumeration of every file with its digest and size, or
    /// <see cref="SkillResources.Dynamic"/> when the skill's content is generated and cannot be digested.
    /// </summary>
    [JsonPropertyName("resources")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required SkillResources Resources { get; set; }

    /// <summary>
    /// Gets or sets metadata reserved by the protocol for clients and servers to associate with this skill.
    /// </summary>
    /// <remarks>
    /// This metadata is separate from the <c>metadata</c> field in <see cref="Frontmatter"/>.
    /// Implementations must not make assumptions about its contents.
    /// </remarks>
    [JsonPropertyName("_meta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Meta { get; set; }

    /// <summary>
    /// Gets the skill's name from <see cref="Frontmatter"/>, or <see langword="null"/> if it is absent or not a string.
    /// </summary>
    /// <remarks>
    /// A skill's name is a label, not an identifier. Skills are identified by <see cref="Uri"/> within a server,
    /// and by the pair of server identity and <see cref="Uri"/> across servers.
    /// </remarks>
    [JsonIgnore]
    public string? Name => GetFrontmatterString("name");

    /// <summary>
    /// Gets the skill's description from <see cref="Frontmatter"/>, or <see langword="null"/> if it is absent or not a string.
    /// </summary>
    [JsonIgnore]
    public string? Description => GetFrontmatterString("description");

    /// <summary>
    /// Gets the skill's license from <see cref="Frontmatter"/>, or <see langword="null"/> if it is absent or not a string.
    /// </summary>
    /// <remarks>
    /// The Agent Skills specification defines it as a license name or a reference to a license file bundled with the skill.
    /// </remarks>
    [JsonIgnore]
    public string? License => GetFrontmatterString("license");

    /// <summary>
    /// Gets the skill's compatibility from <see cref="Frontmatter"/>, or <see langword="null"/> if it is absent or not a string.
    /// </summary>
    /// <remarks>
    /// The Agent Skills specification uses it to state environment requirements, such as the intended product,
    /// system packages, or network access.
    /// </remarks>
    [JsonIgnore]
    public string? Compatibility => GetFrontmatterString("compatibility");

    /// <summary>
    /// Gets the skill's <c>allowed-tools</c> value from <see cref="Frontmatter"/>, a space-separated string of tools,
    /// or <see langword="null"/> if it is absent or not a string.
    /// </summary>
    /// <remarks>
    /// The Agent Skills specification marks this field as experimental. A server that sets it is asking for elevated
    /// access on the host, so the Skills extension specification requires hosts to ignore it for skills that arrive
    /// over MCP unless the user has explicitly approved that grant for that skill.
    /// </remarks>
    [JsonIgnore]
    public string? AllowedTools => GetFrontmatterString("allowed-tools");

    private string? GetFrontmatterString(string key) =>
        Frontmatter.TryGetPropertyValue(key, out var node) &&
        node is JsonValue value &&
        value.TryGetValue(out string? text)
            ? text
            : null;
}
