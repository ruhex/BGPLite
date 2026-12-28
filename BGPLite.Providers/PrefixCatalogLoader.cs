using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BGPLite.Configuration;
using BGPLite.Protocol;
using Microsoft.Extensions.Logging;

namespace BGPLite.Providers;

/// <summary>Result of fetching a remote <c>manifest.json</c> prefix catalog.</summary>
public sealed record CatalogLoadResult(
    IReadOnlyList<PrefixSourceConfig> Sources,
    bool NotModified = false,
    string? ETag = null,
    DateTimeOffset? LastModified = null);

/// <summary>
/// Fetches and validates remote <c>manifest.json</c> prefix catalogs (schemaVersion 1), projecting
/// each entry into a standard HTTP <see cref="PrefixSourceConfig"/>. Uses the hardened
/// <see cref="HttpPrefixProvider.ClientName"/> HTTP client (SSRF connect callback, Polly resilience,
/// strict body cap) and enforces same-origin relative paths under <c>lists/</c> so a compromised
/// manifest cannot pivot the server to arbitrary external hosts.
/// </summary>
public sealed partial class PrefixCatalogLoader(
    IHttpClientFactory httpFactory,
    ILogger<PrefixCatalogLoader> logger,
    int defaultTimeoutSeconds = 30)
{
    private const int MaxManifestBytes = 1024 * 1024; // 1 MiB
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex EntryIdRegex();

    public async Task<CatalogLoadResult> LoadAsync(
        PrefixCatalogConfig catalog,
        uint defaultCommunityAsn,
        string? etag = null,
        DateTimeOffset? lastModified = null,
        CancellationToken ct = default)
    {
        var catalogName = LogSanitizer.SanitizeForLog(catalog.Name);
        if (!Uri.TryCreate(catalog.Url, UriKind.Absolute, out var manifestUri)
            || (manifestUri.Scheme != Uri.UriSchemeHttp && manifestUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"Prefix catalog '{catalogName}': invalid http(s) URL.");
        }

        var http = httpFactory.CreateClient(HttpPrefixProvider.ClientName);
        var seconds = catalog.Timeout is > 0 ? catalog.Timeout.Value : defaultTimeoutSeconds;
        using var timeoutCts = seconds > 0 ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        timeoutCts?.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = timeoutCts?.Token ?? ct;

        var request = new HttpRequestMessage(HttpMethod.Get, manifestUri);
        if (catalog.Headers is { Count: > 0 } headers)
            foreach (var (key, value) in headers)
                if (!request.Headers.TryAddWithoutValidation(key, value))
                    logger.LogWarning(
                        "Prefix catalog '{Catalog}': header '{Header}' could not be attached to request.",
                        catalogName, LogSanitizer.SanitizeForLog(key));

        if (etag is not null && EntityTagHeaderValue.TryParse(etag, out var parsedEtag))
            request.Headers.IfNoneMatch.Add(parsedEtag);
        if (lastModified is not null)
            request.Headers.IfModifiedSince = lastModified;

        var syntheticSource = new PrefixSourceConfig { Kind = "http", Name = catalog.Name, Url = catalog.Url };
        try
        {
            for (var hop = 0; ; hop++)
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    return new CatalogLoadResult(
                        [],
                        NotModified: true,
                        ETag: response.Headers.ETag?.ToString() ?? etag,
                        LastModified: response.Content.Headers.LastModified ?? lastModified);
                }

                if (response.StatusCode is >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest)
                {
                    if (hop == HttpPrefixProvider.MaxRedirects)
                        throw new InvalidOperationException(
                            $"Prefix catalog '{catalogName}': more than {HttpPrefixProvider.MaxRedirects} redirects — giving up.");
                    var target = HttpPrefixProvider.RedirectTarget(
                        syntheticSource, request.RequestUri!, response.StatusCode, response.Headers.Location);
                    request.Dispose();
                    request = new HttpRequestMessage(HttpMethod.Get, target);
                    continue;
                }

                response.EnsureSuccessStatusCode();

                var direct = hop == 0;
                var effectiveManifestUri = request.RequestUri!;

                if (response.Content.Headers.ContentLength is > MaxManifestBytes)
                    throw new InvalidOperationException($"Prefix catalog '{catalogName}' exceeds {MaxManifestBytes}-byte limit.");

                await using var stream = await response.Content.ReadAsStreamAsync(token);
                using var ms = new MemoryStream();
                var buf = ArrayPool<byte>.Shared.Rent(8192);
                try
                {
                    int read;
                    while ((read = await stream.ReadAsync(buf.AsMemory(0, 8192), token)) > 0)
                    {
                        if (ms.Length + read > MaxManifestBytes)
                            throw new InvalidOperationException($"Prefix catalog '{catalogName}' exceeds {MaxManifestBytes}-byte limit.");
                        ms.Write(buf, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }

                ms.Position = 0;
                var doc = await JsonSerializer.DeserializeAsync<CatalogManifest>(ms, JsonOptions, token)
                    ?? throw new InvalidOperationException($"Prefix catalog '{catalogName}' deserialized to null.");

                var sameOrigin = Uri.Compare(
                    manifestUri,
                    effectiveManifestUri,
                    UriComponents.SchemeAndServer,
                    UriFormat.Unescaped,
                    StringComparison.OrdinalIgnoreCase) == 0;
                var sources = ProjectEntries(
                    doc, catalog, effectiveManifestUri, defaultCommunityAsn, catalogName,
                    allowHeaders: sameOrigin);
                return new CatalogLoadResult(
                    sources,
                    NotModified: false,
                    ETag: direct ? response.Headers.ETag?.ToString() : null,
                    LastModified: direct ? response.Content.Headers.LastModified : null);
            }
        }
        finally
        {
            request.Dispose();
        }
    }

    internal IReadOnlyList<PrefixSourceConfig> ProjectEntries(
        CatalogManifest doc,
        PrefixCatalogConfig catalog,
        Uri manifestUri,
        uint defaultCommunityAsn,
        string catalogName,
        bool allowHeaders = true)
    {
        if (doc.SchemaVersion != 1)
            throw new InvalidOperationException(
                $"Prefix catalog '{catalogName}': unsupported schemaVersion {doc.SchemaVersion} (expected 1).");
        if (doc.Lists is null)
            throw new InvalidOperationException($"Prefix catalog '{catalogName}': missing 'lists' array.");

        var include = catalog.Include is { Count: > 0 } inc ? new HashSet<string>(inc, StringComparer.Ordinal) : null;
        var exclude = catalog.Exclude is { Count: > 0 } exc ? new HashSet<string>(exc, StringComparer.Ordinal) : null;
        var effectiveAsn = catalog.CommunityAsn ?? defaultCommunityAsn;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<PrefixSourceConfig>(doc.Lists.Count);

        foreach (var item in doc.Lists)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || !EntryIdRegex().IsMatch(item.Id))
            {
                logger.LogWarning("Prefix catalog '{Catalog}': skipping entry with invalid id.", catalogName);
                continue;
            }
            if (!seen.Add(item.Id))
            {
                logger.LogWarning("Prefix catalog '{Catalog}': skipping duplicate entry '{Id}'.", catalogName, item.Id);
                continue;
            }
            if (include is not null && !include.Contains(item.Id))
                continue;
            if (exclude is not null && exclude.Contains(item.Id))
                continue;

            if (!TryResolveEntryUrl(manifestUri, item.Path, out var entryUrl))
            {
                logger.LogWarning(
                    "Prefix catalog '{Catalog}': skipping entry '{Id}' with unsafe/invalid path.",
                    catalogName, item.Id);
                continue;
            }

            string? primaryCommunity = null;
            if (catalog.CommunityOverrides is not null && catalog.CommunityOverrides.TryGetValue(item.Id, out var overridden))
            {
                primaryCommunity = overridden;
            }
            else if (item.CommunityValue is >= 1 and <= ushort.MaxValue)
            {
                if (effectiveAsn is >= 1 and <= ushort.MaxValue)
                    primaryCommunity = $"{effectiveAsn}:{item.CommunityValue}";
                else
                    logger.LogWarning(
                        "Prefix catalog '{Catalog}': cannot form standard community for '{Id}' with ASN {Asn} > 65535.",
                        catalogName, item.Id, effectiveAsn);
            }
            else
            {
                logger.LogWarning(
                    "Prefix catalog '{Catalog}': entry '{Id}' has missing or out-of-range communityValue ({Value}) and no override — routes will be untagged.",
                    catalogName, item.Id, item.CommunityValue);
            }

            List<string>? deprecated = null;
            if (catalog.EmitDeprecatedCommunities && item.DeprecatedCommunities is { Count: > 0 } rawDeprecated)
            {
                deprecated = [];
                foreach (var dc in rawDeprecated)
                {
                    if (string.IsNullOrWhiteSpace(dc) || string.Equals(dc, primaryCommunity, StringComparison.Ordinal))
                        continue;
                    try
                    {
                        _ = CommunityCodec.Parse(dc);
                        if (!deprecated.Contains(dc, StringComparer.Ordinal))
                            deprecated.Add(dc);
                    }
                    catch (FormatException ex)
                    {
                        logger.LogWarning(ex,
                            "Prefix catalog '{Catalog}': ignoring invalid deprecated community '{Community}' on '{Id}'.",
                            catalogName, LogSanitizer.SanitizeForLog(dc), item.Id);
                    }
                }
                if (deprecated.Count == 0)
                    deprecated = null;
            }

            result.Add(new PrefixSourceConfig
            {
                Kind = "http",
                Name = item.Id,
                DisplayName = string.IsNullOrWhiteSpace(item.Name) ? item.Id : item.Name.Trim(),
                Description = string.IsNullOrWhiteSpace(item.Description) ? item.Name : item.Description.Trim(),
                Type = string.IsNullOrWhiteSpace(item.Type) ? "list" : item.Type.Trim().ToLowerInvariant(),
                Country = string.IsNullOrWhiteSpace(item.Country) ? null : item.Country.Trim().ToUpperInvariant(),
                Url = entryUrl,
                Community = primaryCommunity,
                DeprecatedCommunities = deprecated,
                Timeout = catalog.Timeout,
                Headers = allowHeaders ? catalog.Headers : null,
            });
        }

        return result;
    }

    internal static bool TryResolveEntryUrl(Uri manifestUri, string? relPath, out string resolvedUrl)
    {
        resolvedUrl = "";
        if (string.IsNullOrWhiteSpace(relPath))
            return false;
        if (relPath.StartsWith('/') || relPath.Contains("://", StringComparison.Ordinal) || relPath.Contains('\\'))
            return false;
        // Reject percent-encoding, query strings, and fragments so encoded dot segments (e.g. %2e%2e)
        // cannot escape lists/ after URI normalization or inject unexpected parameters.
        if (relPath.IndexOfAny(['%', '?', '#']) >= 0)
            return false;
        if (!relPath.StartsWith("lists/", StringComparison.Ordinal))
            return false;

        var segments = relPath.Split('/');
        if (segments.Any(s => s is "" or "." or ".."))
            return false;

        if (!Uri.TryCreate(manifestUri, relPath, out var combined))
            return false;
        if (!string.IsNullOrEmpty(combined.Query) || !string.IsNullOrEmpty(combined.Fragment))
            return false;
        // Same-origin and directory-confinement defense: resolved entry must stay on the exact
        // scheme/host/port AND remain under <manifest-dir>/lists/.
        if (!string.Equals(combined.Scheme, manifestUri.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(combined.Host, manifestUri.Host, StringComparison.OrdinalIgnoreCase)
            || combined.Port != manifestUri.Port)
            return false;

        var manifestPath = manifestUri.AbsolutePath;
        var lastSlash = manifestPath.LastIndexOf('/');
        var expectedPrefix = (lastSlash >= 0 ? manifestPath[..(lastSlash + 1)] : "/") + "lists/";
        if (!combined.AbsolutePath.StartsWith(expectedPrefix, StringComparison.Ordinal))
            return false;

        resolvedUrl = combined.AbsoluteUri;
        return true;
    }

    internal sealed class CatalogManifest
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; init; }

        [JsonPropertyName("lists")]
        public List<CatalogEntry>? Lists { get; init; }
    }

    internal sealed class CatalogEntry
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("description")]
        public string? Description { get; init; }

        [JsonPropertyName("type")]
        public string? Type { get; init; }

        [JsonPropertyName("country")]
        public string? Country { get; init; }

        [JsonPropertyName("path")]
        public string? Path { get; init; }

        [JsonPropertyName("communityValue")]
        public int? CommunityValue { get; init; }

        [JsonPropertyName("deprecatedCommunities")]
        public List<string>? DeprecatedCommunities { get; init; }
    }
}
