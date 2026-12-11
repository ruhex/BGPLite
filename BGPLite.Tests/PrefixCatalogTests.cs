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
