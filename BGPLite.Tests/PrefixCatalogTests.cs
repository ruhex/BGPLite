using System.Net;
using System.Net.Http.Headers;
using System.Text;
using BGPLite.Api;
using BGPLite.Configuration;
using BGPLite.Protocol;
using BGPLite.Providers;
using BGPLite.Routing;
using BGPLite.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace BGPLite.Tests;

public class PrefixCatalogTests
{
    private const string SampleManifest = """
        {
          "schemaVersion": 1,
          "lists": [
            {
              "id": "ru",
              "name": "Russia",
              "description": "Russia IPv4 prefixes",
              "type": "country",
              "country": "RU",
              "path": "lists/countries/ru.txt",
              "communityValue": 1643,
              "deprecatedCommunities": ["65445:643"]
            },
            {
              "id": "cloudflare",
              "name": "Cloudflare",
              "description": "Cloudflare CDN (AS13335)",
              "type": "cdn",
              "path": "lists/services/cloudflare.txt",
              "communityValue": 2001,
              "deprecatedCommunities": ["65444:810"]
            },
            {
              "id": "evil",
              "name": "Traversal",
              "description": "Should be skipped",
              "type": "service",
              "path": "../secrets.txt",
              "communityValue": 3999
            }
          ]
        }
        """;

    [Theory]
    [InlineData("lists/countries/ru.txt", "https://raw.githubusercontent.com/ruhex/prefix-lists/main/lists/countries/ru.txt")]
    [InlineData("lists/services/cloudflare.txt", "https://raw.githubusercontent.com/ruhex/prefix-lists/main/lists/services/cloudflare.txt")]
    public void TryResolveEntryUrl_AcceptsSafeRelativeListPaths(string relPath, string expected)
    {
        var manifestUri = new Uri("https://raw.githubusercontent.com/ruhex/prefix-lists/main/manifest.json");
        Assert.True(PrefixCatalogLoader.TryResolveEntryUrl(manifestUri, relPath, out var resolved));
        Assert.Equal(expected, resolved);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/lists/countries/ru.txt")]
    [InlineData("lists/../secrets.txt")]
    [InlineData("../manifest.json")]
    [InlineData("https://evil.example/lists/ru.txt")]
    [InlineData("rules/ru.exclude.txt")]
    [InlineData("lists\\countries\\ru.txt")]
    [InlineData("lists/countries//ru.txt")]
    [InlineData("lists/%2e%2e/manifest.json")]
    [InlineData("lists/%2E%2E/manifest.json")]
    [InlineData("lists/countries/ru.txt?token=1")]
    [InlineData("lists/countries/ru.txt#frag")]
    public void TryResolveEntryUrl_RejectsTraversalAndForeignOriginPaths(string? relPath)
    {
        var manifestUri = new Uri("https://raw.githubusercontent.com/ruhex/prefix-lists/main/manifest.json");
        Assert.False(PrefixCatalogLoader.TryResolveEntryUrl(manifestUri, relPath, out _));
    }

    [Fact]
    public void AppConfigValidate_ValidatesPrefixCatalogsAndAllowsDefaultFromCatalog()
    {
        var valid = new AppConfig
        {
            Bgp = new BgpConfig { Asn = 65444, RouterId = "10.0.0.1", KeepAlive = 60, HoldTime = 180 },
            DefaultPrefixSource = "ru",
            PrefixCatalogs =
            [
                new PrefixCatalogConfig
                {
                    Name = "official",
                    Url = "https://raw.githubusercontent.com/ruhex/prefix-lists/main/manifest.json",
                    CommunityOverrides = new Dictionary<string, string> { ["ru"] = "65445:643" }
                }
            ]
        };
        valid.Validate();

        var badUrl = new AppConfig
        {
            Bgp = valid.Bgp,
            PrefixCatalogs = [new PrefixCatalogConfig { Name = "official", Url = "ftp://example.com/manifest.json" }]
        };
        Assert.Throws<InvalidOperationException>(badUrl.Validate);

        var badAsn = new AppConfig
        {
            Bgp = valid.Bgp,
            PrefixCatalogs = [new PrefixCatalogConfig { Name = "official", Url = "https://example.com/manifest.json", CommunityAsn = 70000 }]
        };
        Assert.Throws<InvalidOperationException>(badAsn.Validate);

        var badOverride = new AppConfig
        {
            Bgp = valid.Bgp,
            PrefixCatalogs =
            [
                new PrefixCatalogConfig
                {
                    Name = "official",
                    Url = "https://example.com/manifest.json",
                    CommunityOverrides = new Dictionary<string, string> { ["ru"] = "not-a-community" }
                }
            ]
        };
        Assert.Throws<InvalidOperationException>(badOverride.Validate);
    }

    [Fact]
    public async Task CatalogLoader_LoadsManifest_HandlesEtag304_AndRespectsDeprecatedFlag()
    {
        var calls = 0;
        var handler = new StubHttpHandler(req =>
        {
            calls++;
            if (req.Headers.IfNoneMatch.Any(t => t.Tag == "\"v1\""))
                return new HttpResponseMessage(HttpStatusCode.NotModified);

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleManifest, Encoding.UTF8, "application/json")
            };
            resp.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return resp;
        });

        var factory = new SingleClientFactory(new HttpClient(handler));
        var loader = new PrefixCatalogLoader(factory, NullLogger<PrefixCatalogLoader>.Instance);
        var catalog = new PrefixCatalogConfig
        {
            Name = "official",
            Url = "https://raw.githubusercontent.com/ruhex/prefix-lists/main/manifest.json",
            EmitDeprecatedCommunities = true,
        };

        var first = await loader.LoadAsync(catalog, defaultCommunityAsn: 65444);
        Assert.False(first.NotModified);
        Assert.Equal("\"v1\"", first.ETag);
        Assert.Equal(2, first.Sources.Count); // "evil" traversal entry skipped!

        var ru = Assert.Single(first.Sources, s => s.Name == "ru");
        Assert.Equal("Russia", ru.DisplayName);
        Assert.Equal("country", ru.Type);
        Assert.Equal("RU", ru.Country);
        Assert.Equal("65444:1643", ru.Community);
        Assert.Equal(["65445:643"], ru.DeprecatedCommunities);

        var second = await loader.LoadAsync(catalog, defaultCommunityAsn: 65444, etag: first.ETag);
        Assert.True(second.NotModified);
        Assert.Equal(2, calls);

        var withoutDeprecated = await loader.LoadAsync(
            new PrefixCatalogConfig
            {
                Name = "official",
                Url = catalog.Url,
                EmitDeprecatedCommunities = false,
            },
            defaultCommunityAsn: 65444);
        Assert.Null(Assert.Single(withoutDeprecated.Sources, s => s.Name == "ru").DeprecatedCommunities);
    }

    [Fact]
    public async Task PrefixSourceService_LoadsCatalog_StaticWins_StaleOnFailure_AndDualCommunities()
    {
        var failManifest = false;
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("manifest.json", StringComparison.Ordinal))
            {
                if (failManifest)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(SampleManifest, Encoding.UTF8, "application/json")
                };
            }
            if (url.EndsWith("lists/countries/ru.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("2.16.20.0/23\n", Encoding.UTF8, "text/plain")
                };
            if (url.EndsWith("lists/services/cloudflare.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("1.1.1.0/24\n", Encoding.UTF8, "text/plain")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var httpFactory = new SingleClientFactory(new HttpClient(handler));
        var httpProvider = new HttpPrefixProvider(httpFactory, NullLogger<HttpPrefixProvider>.Instance);
        var providerFactory = new PrefixSourceProviderFactory([httpProvider]);
        var catalogLoader = new PrefixCatalogLoader(httpFactory, NullLogger<PrefixCatalogLoader>.Instance);

        var config = new AppConfig
        {
            Bgp = new BgpConfig { Asn = 65444, RouterId = "10.0.0.1", KeepAlive = 60, HoldTime = 180 },
            DefaultPrefixSource = "ru",
            // Static override for cloudflare must win over catalog's cloudflare entry.
            PrefixSources =
            [
                new PrefixSourceConfig
                {
                    Kind = "http",
                    Name = "cloudflare",
                    Description = "Local Cloudflare override",
                    Community = "65444:9999",
                    Url = "https://raw.githubusercontent.com/ruhex/prefix-lists/main/lists/services/cloudflare.txt"
                }
            ],
            PrefixCatalogs =
            [
                new PrefixCatalogConfig
                {
                    Name = "official",
                    Url = "https://raw.githubusercontent.com/ruhex/prefix-lists/main/manifest.json",
                }
            ]
        };

        var service = new PrefixSourceService(
            config,
            providerFactory,
            NullLogger<PrefixSourceService>.Instance,
            catalogLoader: catalogLoader);

        var ruPrefixes = await service.GetAsync("ru");
        Assert.Single(ruPrefixes);
        Assert.Equal("2.16.20.0/23", ruPrefixes[0].ToString());

        // Static override wins over catalog on name collision.
        Assert.True(service.TryGetSource("cloudflare", out var cfSource));
        Assert.Equal("65444:9999", cfSource!.Community);

        // Dual communities (primary + deprecated) resolved cleanly via ConfigCommunityResolver.
        var resolver = new ConfigCommunityResolver(
            config,
            config.Bgp,
            NullLogger<ConfigCommunityResolver>.Instance,
            dynamicSourceLookup: name => service.TryGetSource(name, out var s)
                ? (s!.Community, s.DeprecatedCommunities)
                : null);

        var ruComms = resolver.Resolve(new CommunitySource(CommunitySourceKind.PrefixSource, "ru"));
        Assert.Equal([CommunityCodec.Parse("65444:1643"), CommunityCodec.Parse("65445:643")], ruComms);

        // Subscription validation accepts catalog-imported names.
        Assert.Empty(ManagementApi.FindUnknownSubscriptionNames(["ru", "cloudflare"], config, service));
        Assert.Equal(["nonexistent"], ManagementApi.FindUnknownSubscriptionNames(["ru", "nonexistent"], config, service));

        // Stale-on-failure: catalog outage keeps previously loaded sources intact.
        failManifest = true;
        var changed = await service.RefreshCatalogsAsync();
        Assert.False(changed);
        Assert.True(service.TryGetSource("ru", out _));
    }

    [Fact]
    public void AppConfigValidate_RejectsDefaultPrefixSourceExcludedByAllCatalogs()
    {
        var bgp = new BgpConfig { Asn = 65444, RouterId = "10.0.0.1", KeepAlive = 60, HoldTime = 180 };

        var excluded = new AppConfig
        {
            Bgp = bgp,
            DefaultPrefixSource = "ru",
            PrefixCatalogs =
            [
                new PrefixCatalogConfig
                {
                    Name = "official",
                    Url = "https://example.com/manifest.json",
                    Exclude = ["ru"]
                }
            ]
        };
        Assert.Throws<InvalidOperationException>(excluded.Validate);

        var notIncluded = new AppConfig
        {
            Bgp = bgp,
            DefaultPrefixSource = "ru",
            PrefixCatalogs =
            [
                new PrefixCatalogConfig
                {
                    Name = "official",
                    Url = "https://example.com/manifest.json",
                    Include = ["cloudflare"]
                }
            ]
        };
        Assert.Throws<InvalidOperationException>(notIncluded.Validate);
    }

    [Fact]
    public async Task EnsureCatalogsPrimedAsync_RetriesAfterStartupFailureWithBackoff()
    {
        var manifestCalls = 0;
        var failManifest = true;
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("manifest.json", StringComparison.Ordinal))
            {
                manifestCalls++;
                if (failManifest)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(SampleManifest, Encoding.UTF8, "application/json")
                };
            }
            if (url.EndsWith("lists/countries/ru.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("2.16.20.0/23\n", Encoding.UTF8, "text/plain")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
        var httpFactory = new SingleClientFactory(new HttpClient(handler));
        var providerFactory = new PrefixSourceProviderFactory([new HttpPrefixProvider(httpFactory, NullLogger<HttpPrefixProvider>.Instance)]);
        var catalogLoader = new PrefixCatalogLoader(httpFactory, NullLogger<PrefixCatalogLoader>.Instance);

        var config = new AppConfig
        {
            Bgp = new BgpConfig { Asn = 65444, RouterId = "10.0.0.1", KeepAlive = 60, HoldTime = 180 },
            DefaultPrefixSource = "ru",
            // Include a static source to verify priming still runs when static sources exist.
            PrefixSources =
            [
                new PrefixSourceConfig { Kind = "http", Name = "static-cf", Url = "https://example.com/cf.txt" }
            ],
            PrefixCatalogs =
            [
                new PrefixCatalogConfig { Name = "official", Url = "https://example.com/manifest.json" }
            ]
        };

        var service = new PrefixSourceService(
            config,
            providerFactory,
            NullLogger<PrefixSourceService>.Instance,
            negativeTtl: TimeSpan.FromSeconds(30),
            timeProvider: time,
            catalogLoader: catalogLoader);

        // First attempt fails -> LoadDefaultAsync throws (never caches empty set positively).
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.LoadDefaultAsync());
        Assert.Equal(1, manifestCalls);

        // Immediate retry inside negative backoff does NOT hammer upstream.
        await service.EnsureCatalogsPrimedAsync();
        Assert.Equal(1, manifestCalls);

        // Once backoff elapses and upstream recovers, priming retries and resolves "ru".
        failManifest = false;
        time.Advance(TimeSpan.FromSeconds(31));
        var (prefixes, changed) = await service.LoadDefaultAsync();
        Assert.True(changed);
        Assert.Single(prefixes);
        Assert.Equal("2.16.20.0/23", prefixes[0].ToString());
        Assert.Equal(2, manifestCalls);

        // Once primed, EnsureCatalogsPrimedAsync is a no-op.
        await service.EnsureCatalogsPrimedAsync();
        Assert.Equal(2, manifestCalls);
    }

    [Fact]
    public async Task RefreshCatalogsAsync_CancellationMidPass_DoesNotCommitUnpublishedValidators()
    {
        var manifestACalls = 0;
        using var cts = new CancellationTokenSource();
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/a/manifest.json", StringComparison.Ordinal))
            {
                manifestACalls++;
                if (req.Headers.IfNoneMatch.Any())
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"schemaVersion":1,"lists":[{"id":"ru","name":"RU","path":"lists/ru.txt","communityValue":1643}]}
                        """, Encoding.UTF8, "application/json")
                };
                resp.Headers.ETag = new EntityTagHeaderValue("\"a1\"");
                return resp;
            }
            if (url.EndsWith("/b/manifest.json", StringComparison.Ordinal))
            {
                if (!cts.IsCancellationRequested)
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var httpFactory = new SingleClientFactory(new HttpClient(handler));
        var providerFactory = new PrefixSourceProviderFactory([new HttpPrefixProvider(httpFactory, NullLogger<HttpPrefixProvider>.Instance)]);
        var catalogLoader = new PrefixCatalogLoader(httpFactory, NullLogger<PrefixCatalogLoader>.Instance);

        var config = new AppConfig
        {
            Bgp = new BgpConfig { Asn = 65444, RouterId = "10.0.0.1", KeepAlive = 60, HoldTime = 180 },
            PrefixCatalogs =
            [
                new PrefixCatalogConfig { Name = "a", Url = "https://example.com/a/manifest.json" },
                new PrefixCatalogConfig { Name = "b", Url = "https://example.com/b/manifest.json" },
            ]
        };

        var service = new PrefixSourceService(
            config, providerFactory, NullLogger<PrefixSourceService>.Instance, catalogLoader: catalogLoader);

        // Pass 1 cancels while loading catalog B after catalog A succeeded.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RefreshCatalogsAsync(cts.Token));
        Assert.False(service.TryGetSource("ru", out _));

        // Pass 2 retries without cancellation: A must NOT send stale ETag "a1" (which would 304 and stay unpublished).
        var updated = await service.RefreshCatalogsAsync(CancellationToken.None);
        Assert.True(updated);
        Assert.True(service.TryGetSource("ru", out _));
        Assert.Equal(2, manifestACalls);
    }

    [Fact]
    public async Task RefreshCatalogsAsync_UrlChangeEvictsCacheDropsOldValidatorsAndNotifiesContentCommitted()
    {
        var manifestVersion = 1;
        string? seenIfNoneMatchForB = null;
        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("manifest.json", StringComparison.Ordinal))
            {
                var path = manifestVersion == 1 ? "lists/a.txt" : "lists/b.txt";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"schemaVersion":1,"lists":[{"id":"ru","name":"RU","path":"{{path}}","communityValue":1643}]}""",
                        Encoding.UTF8, "application/json")
                };
            }
            if (url.EndsWith("lists/a.txt", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("198.51.100.0/24\n", Encoding.UTF8, "text/plain")
                };
                resp.Headers.ETag = new EntityTagHeaderValue("\"etag-a\"");
                return resp;
            }
            if (url.EndsWith("lists/b.txt", StringComparison.Ordinal))
            {
                seenIfNoneMatchForB = req.Headers.IfNoneMatch.FirstOrDefault()?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("203.0.113.0/24\n", Encoding.UTF8, "text/plain")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var httpFactory = new SingleClientFactory(new HttpClient(handler));
        var providerFactory = new PrefixSourceProviderFactory([new HttpPrefixProvider(httpFactory, NullLogger<HttpPrefixProvider>.Instance)]);
        var catalogLoader = new PrefixCatalogLoader(httpFactory, NullLogger<PrefixCatalogLoader>.Instance);

        var config = new AppConfig
        {
            Bgp = new BgpConfig { Asn = 65444, RouterId = "10.0.0.1", KeepAlive = 60, HoldTime = 180 },
            DefaultPrefixSource = "ru",
            PrefixCatalogs =
            [
                new PrefixCatalogConfig { Name = "official", Url = "https://example.com/manifest.json" }
            ]
        };

        var service = new PrefixSourceService(
            config, providerFactory, NullLogger<PrefixSourceService>.Instance, catalogLoader: catalogLoader);
        var committed = new List<string>();
        service.ContentCommitted += name => committed.Add(name);

        var v1 = await service.GetAsync("ru");
        Assert.Equal("198.51.100.0/24", Assert.Single(v1).ToString());
        Assert.True(service.TryGetCached("ru", out _));
        committed.Clear();

        // Manifest repoints "ru" from lists/a.txt to lists/b.txt.
        manifestVersion = 2;
        Assert.True(await service.RefreshCatalogsAsync());
        Assert.Contains("ru", committed);
        Assert.False(service.TryGetCached("ru", out _));

        // Next GetAsync must fetch lists/b.txt cleanly without sending lists/a.txt's ETag.
        var v2 = await service.GetAsync("ru");
        Assert.Equal("203.0.113.0/24", Assert.Single(v2).ToString());
        Assert.Null(seenIfNoneMatchForB);
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
