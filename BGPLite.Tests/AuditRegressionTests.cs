using System.Net;
using BGPLite.Configuration;
using BGPLite.Contracts;
using BGPLite.Protocol;
using BGPLite.Providers;
using BGPLite.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BGPLite.Tests;

/// <summary>
/// Regression tests for the findings addressed across issues #669–#675.
/// </summary>
public class AuditRegressionTests
{
    private sealed class RecordingOwner : IRouteOwner
    {
        public List<(UInt128 Prefix, byte Length, bool IsIpv4)> Lost { get; } = [];
        public void OnOwnershipLost((UInt128 Prefix, byte Length, bool IsIpv4) key) => Lost.Add(key);
    }

    [Fact]
    public void ExactUnionAggregator_HighIpv6Prefix_DoesNotOverflow()
    {
        var aggregator = new ExactUnionPrefixAggregator();
        var highPrefix = BgpConstants.ToUInt128(IPAddress.Parse("8000::"));
        var secondHalf = BgpConstants.ToUInt128(IPAddress.Parse("c000::"));

        var routes = new[]
        {
            new Route { Prefix = highPrefix, PrefixLength = 2, IsIpv4 = false, NextHop = 1 },
            new Route { Prefix = secondHalf, PrefixLength = 2, IsIpv4 = false, NextHop = 1 }
        };

        var merged = aggregator.Aggregate(routes);

        var single = Assert.Single(merged);
        Assert.False(single.IsIpv4);
        Assert.Equal(highPrefix, single.Prefix);
        Assert.Equal((byte)1, single.PrefixLength);
    }

    [Fact]
    public void RouteTable_OwnershipTakeover_NotifiesPreviousIRouteOwner()
    {
        var table = new RouteTable();
        var first = new RecordingOwner();
        var second = new RecordingOwner();
        var route = new Route { Prefix = 0x0A000000u, PrefixLength = 8, IsIpv4 = true, NextHop = 0xC6336401u };

        table.AddOrUpdate(route, owner: first);
        table.AddOrUpdate(route, owner: second);

        var lost = Assert.Single(first.Lost);
        Assert.Equal(((UInt128)0x0A000000u, (byte)8, true), lost);
        Assert.True(table.IsOwnedBy(0x0A000000u, 8, true, second));
        Assert.False(table.IsOwnedBy(0x0A000000u, 8, true, first));
    }

    [Theory]
    [InlineData("ff02::1")]
    [InlineData("100::1")]
    [InlineData("fec0::1")]
    [InlineData("::ffff:0:192.0.2.1")]
    public void PrefixSourceUrlValidator_RejectsSpecialUseIpv6Literals(string ip)
    {
        Assert.True(PrefixSourceUrlValidator.IsBlockedAddress(IPAddress.Parse(ip)));
    }

    [Fact]
    public void PrefixListParser_RejectsIpv6ScopeIdAndParsesValidLines()
    {
        var text = """
            # comment
            10.0.0.0/8
            fe80::1%eth0/64
            2001:db8::/32
            """;

        var parsed = PrefixListParser.Parse(text);

        Assert.Equal(2, parsed.Count);
        Assert.Contains(parsed, p => p.IsIpv4 && p.Length == 8);
        Assert.Contains(parsed, p => !p.IsIpv4 && p.Length == 32);
    }

    [Theory]
    [InlineData("http://127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("fe80::1%1")]
    [InlineData("not-an-ip")]
    public void AppConfigValidate_RejectsInvalidApiListen(string apiListen)
    {
        var cfg = new AppConfig
        {
            ApiListen = apiListen,
            Bgp = new BgpConfig { Asn = 65001, RouterId = "198.51.100.1" }
        };

        var ex = Assert.Throws<InvalidOperationException>(() => cfg.Validate());
        Assert.Contains("ApiListen", ex.Message);
    }

    [Fact]
    public void AppConfigValidate_RejectsCorsOriginWithUserInfo()
    {
        var cfg = new AppConfig
        {
            CorsAllowedOrigins = ["https://user:pass@example.com"],
            Bgp = new BgpConfig { Asn = 65001, RouterId = "198.51.100.1" }
        };

        var ex = Assert.Throws<InvalidOperationException>(() => cfg.Validate());
        Assert.Contains("CorsAllowedOrigins", ex.Message);
    }

    [Theory]
    [InlineData("1.2")]
    [InlineData("167772161")]
    [InlineData("010.0.0.1")]
    public void BgpConfigValidate_RejectsNonCanonicalIpv4RouterId(string routerId)
    {
        var cfg = new BgpConfig { Asn = 65001, RouterId = routerId };

        var ex = Assert.Throws<InvalidOperationException>(() => cfg.Validate());
        Assert.Contains("RouterId", ex.Message);
    }

    [Fact]
    public void LogSanitizer_StripsControlCharsAndTruncates()
    {
        var dirty = "peer\r\nforged\tentry" + new string('a', 300);
        var clean = BGPLite.Contracts.LogSanitizer.SanitizeForLog(dirty);

        Assert.DoesNotContain('\r', clean);
        Assert.DoesNotContain('\n', clean);
        Assert.True(clean.Length <= 203);
    }

    [Fact]
    public void AppConfigValidate_RejectsNullHttpHeaderValue()
    {
        var cfg = new AppConfig
        {
            Bgp = new BgpConfig { Asn = 65001, RouterId = "198.51.100.1" },
            PrefixSources =
            [
                new PrefixSourceConfig
                {
                    Name = "feed",
                    Kind = "http",
                    Url = "https://example.com/list.txt",
                    Headers = new Dictionary<string, string> { ["X-Token"] = null! }
                }
            ]
        };

        var ex = Assert.Throws<InvalidOperationException>(() => cfg.Validate());
        Assert.Contains("Headers", ex.Message);
    }

    [Fact]
    public void PrefixCatalogLoader_DropsCatalogHeaders_WhenAllowHeadersIsFalse()
    {
        var loader = new PrefixCatalogLoader(null!, NullLogger<PrefixCatalogLoader>.Instance);
        var catalog = new PrefixCatalogConfig
        {
            Name = "test-cat",
            Url = "https://origin-a.example/catalog.json",
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret" }
        };
        var doc = new PrefixCatalogLoader.CatalogManifest
        {
            SchemaVersion = 1,
            Lists = [new PrefixCatalogLoader.CatalogEntry { Id = "svc", Name = "Svc", Path = "lists/svc.txt" }]
        };

        var sameOriginSources = loader.ProjectEntries(
            doc, catalog, new Uri("https://origin-a.example/catalog.json"), 65001, "test-cat", allowHeaders: true);
        var crossOriginSources = loader.ProjectEntries(
            doc, catalog, new Uri("https://origin-b.example/catalog.json"), 65001, "test-cat", allowHeaders: false);

        Assert.NotNull(Assert.Single(sameOriginSources).Headers);
        Assert.Null(Assert.Single(crossOriginSources).Headers);
    }
}
