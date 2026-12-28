using System.Buffers;
using System.Net;
using System.Text.Json;
using BGPLite.Configuration;
using BGPLite.Protocol;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace BGPLite.Providers;

public sealed class RipeStatProvider
{
    /// <summary>Named-client key registered with <c>IHttpClientFactory</c>.</summary>
    public const string ClientName = "ripestat";

    /// <summary>Maximum response body size (10 MB) — same bound as HttpPrefixProvider.</summary>
    internal const int MaxResponseBytes = 10 * 1024 * 1024;

    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<RipeStatProvider> _logger;
    private readonly RipeStatConfig _config;

    public RipeStatProvider(IHttpClientFactory httpFactory, ILogger<RipeStatProvider> logger, RipeStatConfig? config = null)
    {
        _httpFactory = httpFactory;
        _logger = logger;
        _config = config ?? new RipeStatConfig();
    }

    /// <summary>
    /// Fetches the IPv4 AND IPv6 prefixes originated by <paramref name="asn"/> from RIPEstat.
    /// The named client's resilience handler (registered in Program.cs) retries transient HTTP
    /// failures (429/5xx/timeouts/network errors) with exponential backoff + circuit breaker, so
    /// this method performs a single attempt — a transient failure propagates only after the
    /// resilience pipeline is exhausted. The ris-prefixes endpoint can take minutes for large
    /// origin ASes (e.g. AS3356).
    /// </summary>
    public async Task<IReadOnlyList<IpPrefix>> GetPrefixesAsync(uint asn, CancellationToken ct = default)
    {
        var url = $"https://stat.ripe.net/data/ris-prefixes/data.json?resource=AS{asn}&list_prefixes=true";
        var http = _httpFactory.CreateClient(ClientName);
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        // Bound the body like every other fetch path (HttpPrefixProvider caps URL sources at
        // 10 MB) — ReadAsStringAsync would fully buffer whatever arrives before
        // parsing. Fast Content-Length check first, then a hard cap while streaming.
        if (response.Content.Headers.ContentLength is long declared && declared > MaxResponseBytes)
            throw new InvalidOperationException(
                $"RIPEstat response for AS{asn} too large ({declared} bytes, max {MaxResponseBytes}).");
        // The resilience pipeline clips at the response headers
        // (ResponseHeadersRead), so the body loop needs its own deadline — a slow-dripping origin
        // must not hold the fetch open; size alone bounds memory, not time.
        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Math.Max mirrors the pipeline's clamp (Program.cs) — a configured 0/negative must mean
        // "the minimum", not CancelAfter(0) silently cancelling every body read.
        bodyCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, _config.TimeoutSeconds)));
        await using var stream = await response.Content.ReadAsStreamAsync(bodyCts.Token);
        using var buffered = new MemoryStream();
        var readBuffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(readBuffer.AsMemory(0, 8192), bodyCts.Token)) > 0)
            {
                buffered.Write(readBuffer, 0, read);
                if (buffered.Length > MaxResponseBytes)
                    throw new InvalidOperationException(
                        $"RIPEstat response for AS{asn} exceeded {MaxResponseBytes} bytes during stream.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
        }
        using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffered.GetBuffer(), 0, (int)buffered.Length));

        var data = doc.RootElement.GetProperty("data").GetProperty("prefixes");
        var v4 = ParseFamily(asn, data, "v4");
        var v6 = ParseFamily(asn, data, "v6");
        var result = new List<IpPrefix>(v4.Count + v6.Count);
        result.AddRange(v4);
        result.AddRange(v6);

        _logger.LogInformation("AS{Asn}: fetched {Count} prefixes ({V4} IPv4 + {V6} IPv6)",
            asn, result.Count, v4.Count, v6.Count);
        return result;
    }

    /// <summary>Parses one family's <c>originating</c> array through the canonical parser.
    /// Returns an empty list when the section is absent. Each entry is validated independently —
    /// a single non-canonical prefix skips without taking the whole ASN fetch down.</summary>
    private List<IpPrefix> ParseFamily(uint asn, JsonElement data, string family)
    {
        if (!data.TryGetProperty(family, out var familySection) ||
            !familySection.TryGetProperty("originating", out var prefixes) ||
            prefixes.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<IpPrefix>(prefixes.GetArrayLength());
        foreach (var element in prefixes.EnumerateArray())
        {
            // The canonical parser every other prefix input path uses: host-bit masking,
            // /0 rejection, per-family length range. RIS collectors return what
            // third parties ANNOUNCED — non-canonical NLRI ("10.0.0.1/8") must not reach the route
            // table under a corrupt key, and "0.0.0.0/0"/"::/0" must not become a default-route
            // leak (URL-supplied lists run through the same parser). Skip + warn, like stored custom
            // prefixes; a null element, garbage string, or NON-STRING JSON element (GetString
            // throws InvalidOperationException on numbers/objects) is skipped without taking the
            // whole ASN fetch down with it.
            var cidr = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
            if (!PrefixCidr.TryParse(cidr, out var prefix))
            {
                _logger.LogWarning("AS{Asn}: RIPEstat returned a non-canonical prefix '{Cidr}'; skipped", asn, cidr);
                continue;
            }

            result.Add(prefix);
        }

        return result;
    }
}
