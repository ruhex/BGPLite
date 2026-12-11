using YamlDotNet.Serialization;

namespace BGPLite.Configuration;

/// <summary>
/// A remote JSON prefix catalog (<c>manifest.json</c>) whose entries are dynamically projected into
/// HTTP <see cref="PrefixSourceConfig"/> items with ETag/304 refresh and stale-on-failure caching.
/// </summary>
public sealed class PrefixCatalogConfig
{
    /// <summary>Unique catalog name (used in logs and error messages).</summary>
    [YamlMember(Alias = "Name")]
    public string Name { get; init; } = "";

    /// <summary>Absolute HTTP(S) URL of the catalog's <c>manifest.json</c>.</summary>
    [YamlMember(Alias = "Url")]
    public string Url { get; init; } = "";

    /// <summary>
    /// Optional 16-bit ASN combined with each entry's <c>communityValue</c> (<c>&lt;Asn&gt;:&lt;Value&gt;</c>).
    /// When omitted, defaults to <see cref="BgpConfig.Asn"/> (when &lt;= 65535).
    /// </summary>
    [YamlMember(Alias = "CommunityAsn")]
    public uint? CommunityAsn { get; init; }

    /// <summary>
    /// When <c>true</c> (default), also attaches each entry's <c>deprecatedCommunities</c> alongside
    /// the primary community so existing peers migrate without breaking route filters.
    /// </summary>
    [YamlMember(Alias = "EmitDeprecatedCommunities")]
    public bool EmitDeprecatedCommunities { get; init; } = true;

    /// <summary>Per-request HTTP timeout in seconds for the manifest and its list files.</summary>
    [YamlMember(Alias = "Timeout")]
    public int? Timeout { get; init; }

    /// <summary>Optional HTTP request headers sent when fetching the manifest and its list files.</summary>
    [YamlMember(Alias = "Headers")]
    public Dictionary<string, string>? Headers { get; init; }

    /// <summary>Optional allowlist of catalog entry IDs. Empty/null includes all entries not in <see cref="Exclude"/>.</summary>
    [YamlMember(Alias = "Include")]
    public List<string>? Include { get; init; }

    /// <summary>Optional denylist of catalog entry IDs skipped when importing this catalog.</summary>
    [YamlMember(Alias = "Exclude")]
    public List<string>? Exclude { get; init; }

    /// <summary>Optional per-entry primary community overrides (<c>entryId -&gt; "ASN:VALUE"</c>).</summary>
    [YamlMember(Alias = "CommunityOverrides")]
    public Dictionary<string, string>? CommunityOverrides { get; init; }
}
