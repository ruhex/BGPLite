using System.Collections.Concurrent;
using System.Text;
using BGPLite.Configuration;
using BGPLite.Protocol;
using BGPLite.Routing;
using Microsoft.Extensions.Logging;

namespace BGPLite.Server;

/// <summary>
/// Resolves communities from static config: <see cref="AsnList.Community"/> (AsnList/Country),
/// <see cref="PrefixSourceConfig.Community"/> (PrefixSource, incl. the default source), and two
/// static per-category communities for the per-peer custom paths — custom prefixes (<c>&lt;Asn&gt;:100</c>)
/// and custom AS (<c>&lt;Asn&gt;:200</c>), each overridable via <see cref="AppConfig.CustomPrefixCommunity"/>
/// / <see cref="AppConfig.CustomAsnCommunity"/>. Malformed values are logged and fall back to the
/// default (never throw during a peer send).
/// </summary>
public sealed class ConfigCommunityResolver : ICommunityResolver
{
    private readonly AppConfig _config;
    private readonly ILogger<ConfigCommunityResolver>? _logger;
    // ConfigCommunityResolver is a DI singleton shared by every BgpSession: Resolve() →
    // ParseCached() runs on every SendAllRoutesAsync, so ≥2 concurrently-establishing peers race a
    // plain Dictionary on TryGetValue + indexer-set — torn bucket-chain reads can crash or corrupt.
    // ConcurrentDictionary + GetOrAdd makes the cache thread-safe.
    private readonly ConcurrentDictionary<string, uint[]> _parsed = new();
    private readonly ConcurrentDictionary<string, uint[]> _combinedCache = new(StringComparer.Ordinal);
    private static readonly uint[] Empty = [];

    // Static communities for the per-peer custom categories, resolved once in the ctor.
    private readonly uint[] _customPrefixComms;
    private readonly uint[] _customAsnComms;
    // Local ASN, captured for UserSource auto-generation (<Asn>:5XX).
    private readonly uint _asn;
    // Pre-built name→community lookups (replaces per-Resolve linear FirstOrDefault scans).
    private readonly Dictionary<string, string?> _asnListCommunities;
    private readonly Dictionary<string, (string? Community, IReadOnlyList<string>? DeprecatedCommunities)> _prefixSourceCommunities;
    private readonly Func<string, (string? Community, IReadOnlyList<string>? DeprecatedCommunities)?>? _dynamicSourceLookup;

    public ConfigCommunityResolver(
        AppConfig config,
        BgpConfig bgpConfig,
        ILogger<ConfigCommunityResolver>? logger = null,
        Func<string, (string? Community, IReadOnlyList<string>? DeprecatedCommunities)?>? dynamicSourceLookup = null)
    {
        _config = config;
        _logger = logger;
        _dynamicSourceLookup = dynamicSourceLookup;
        _asn = bgpConfig.Asn;
        _customPrefixComms = ResolveStaticCommunity(config.CustomPrefixCommunity, bgpConfig.Asn, 100, nameof(config.CustomPrefixCommunity));
        _customAsnComms = ResolveStaticCommunity(config.CustomAsnCommunity, bgpConfig.Asn, 200, nameof(config.CustomAsnCommunity));
        // Build name→community dictionaries once in the ctor (the config is immutable).
        // PrefixSources duplicate names are rejected by PrefixSourceService's ctor; AsnLists have
        // no such check, so use ToDictionary with a last-wins resolver to avoid a throw on dups.
        _asnListCommunities = (config.RipeStat?.AsnLists ?? [])
            .GroupBy(l => l.Name)
            .ToDictionary(g => g.Key, g => g.Last().Community);
        // "PrefixSources:" (YAML null) is a documented-valid "no sources" config — treat it
        // as empty instead of crashing DI resolution (same idiom as the AsnLists line above).
        _prefixSourceCommunities = (config.PrefixSources ?? [])
            .ToDictionary(s => s.Name, s => (s.Community, (IReadOnlyList<string>?)s.DeprecatedCommunities));
    }

    public uint[] Resolve(CommunitySource source) => source.Kind switch
    {
        CommunitySourceKind.AsnList => ParseOrDefault(FindAsnListCommunity(source.ListName)),
        CommunitySourceKind.Country => ParseOrDefault(FindAsnListCommunity(source.ListName)),
        CommunitySourceKind.PrefixSource => ResolvePrefixSourceCommunities(source.ListName ?? _config.DefaultPrefixSource),
        CommunitySourceKind.Custom => _customPrefixComms,
        CommunitySourceKind.CustomAsn => _customAsnComms,
        // User-supplied URL source: explicit Community overrides; otherwise auto-generated from
        // the reserved 500-599 range via a deterministic FNV-1a hash of the source name (stable
        // across restarts). Reuses ResolveStaticCommunity so an invalid explicit value falls back
        // to the auto-gen default and asn>0xFFFF yields Empty — identical semantics to
        // Custom/CustomAsn.
        CommunitySourceKind.UserSource => ResolveStaticCommunity(
            source.Community, _asn, 500 + (int)(StableHash(source.ListName ?? "") % 100), "user-source community"),
        _ => Empty, // Default
    };

    private uint[] ParseOrDefault(string? raw) => string.IsNullOrWhiteSpace(raw) ? Empty : ParseCached(raw!);

    /// <summary>
    /// Deterministic 32-bit FNV-1a hash over the UTF-8 bytes of <paramref name="s"/>. Required because
    /// <see cref="string.GetHashCode()"/> is randomized per-process, which would make auto-generated
    /// user-source communities drift across restarts and silently break receiving peers' filters.
    /// </summary>
    private static uint StableHash(string s)
    {
        unchecked
        {
            uint hash = 2166136261u;
            foreach (var b in Encoding.UTF8.GetBytes(s))
            {
                hash ^= b;
                hash *= 16777619u;
            }
            return hash;
        }
    }

    private string? FindAsnListCommunity(string? name) =>
        name is null ? null : _asnListCommunities.TryGetValue(name, out var c) ? c : null;

    private uint[] ResolvePrefixSourceCommunities(string? name)
    {
        if (name is null) return Empty;
        (string? Community, IReadOnlyList<string>? DeprecatedCommunities) entry;
        if (_prefixSourceCommunities.TryGetValue(name, out var staticEntry))
            entry = staticEntry;
        else if (_dynamicSourceLookup?.Invoke(name) is { } dynamicEntry)
            entry = dynamicEntry;
        else
            return Empty;

        if (entry.DeprecatedCommunities is not { Count: > 0 } deprecated)
            return ParseOrDefault(entry.Community);

        // Cache key includes primary + deprecated strings so dynamic catalog updates invalidate cleanly.
        var cacheKey = $"{entry.Community}|{string.Join(",", deprecated)}";
        return _combinedCache.GetOrAdd(cacheKey, _ =>
        {
            var combined = new List<uint>(1 + deprecated.Count);
            foreach (var c in ParseOrDefault(entry.Community))
                combined.Add(c);
            foreach (var dep in deprecated)
                foreach (var c in ParseOrDefault(dep))
                    if (!combined.Contains(c))
                        combined.Add(c);
            if (combined.Count == 0)
                return Empty;
            combined.Sort();
            return [.. combined];
        });
    }

    /// <summary>
    /// Static category community: the config override if set and valid, otherwise the hardcoded
    /// default <c>"&lt;Asn&gt;:&lt;defaultValue&gt;"</c>. Returns empty if the local ASN exceeds 16 bits.
    /// </summary>
    private uint[] ResolveStaticCommunity(string? overrideValue, uint asn, int defaultValue, string fieldName)
    {
        if (!string.IsNullOrWhiteSpace(overrideValue))
        {
            try { return [CommunityCodec.Parse(overrideValue!)]; }
            catch (FormatException ex)
            {
                _logger?.LogWarning(ex,
                    "Invalid community '{Community}' in config ({Field}); falling back to default {Asn}:{Default}.",
                    overrideValue, fieldName, asn, defaultValue);
            }
        }
        if (asn > 0xFFFF)
        {
            _logger?.LogWarning("Local ASN {Asn} > 65535; cannot form the default {Field} community '{Asn}:{Default}' — these prefixes will be untagged.",
                asn, fieldName, asn, defaultValue);
            return Empty;
        }
        return [(asn << 16) | (uint)(defaultValue & 0xFFFF)];
    }

    private uint[] ParseCached(string community)
    {
        // GetOrAdd is thread-safe: under concurrent first-access for the same key, multiple callers
        // may run the factory, but only one value is published — no torn writes. The factory is pure,
        // so duplicate work is harmless (a redundant parse + log on an invalid community at worst).
        return _parsed.GetOrAdd(community, key =>
        {
            try { return [CommunityCodec.Parse(key)]; }
            catch (FormatException ex)
            {
                _logger?.LogWarning(ex,
                    "Invalid community '{Community}' in config; prefixes from this list will be advertised untagged.",
                    key);
                return Empty;
            }
        });
    }
}
