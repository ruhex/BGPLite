using System.Net;
using System.Text;
using BGPLite.Configuration;
using BGPLite.Contracts;
using BGPLite.Protocol;
using BGPLite.Providers;
using BGPLite.Routing;
using BGPLite.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace BGPLite.Tests;

/// <summary>
/// Regression tests for incremental BGP UPDATE diffing, RFC 2918 full re-advertisement,
/// source-targeted peer refresh filtering, AutoRefresh default-on behavior, and
/// <see cref="IPrefixSourceService.TryGetLastModified"/> metadata tracking.
/// </summary>
public sealed class IncrementalRefreshTests
{
    private static async Task<(BgpSession Session, Task Run, ScriptedConnection Conn)> EstablishAsync(
        RouteTable routeTable,
        IPeerStore? peerStore = null,
        uint remoteAsn = 65002)
    {
        var conn = new ScriptedConnection();
        var session = new BgpSession(
            conn,
            new PeerConfig { Address = "127.0.0.1" },
            new BgpConfig { Asn = 65001, RouterId = "127.0.0.1", HoldTime = 0, KeepAlive = 0 },
            routeTable,
            AllowAllFilter.Instance,
            new BgpMetrics(),
            NullLogger<BgpSession>.Instance,
            peerStore: peerStore);

        var run = session.RunAsync();
        conn.EnqueueMessage(new BgpOpenMessage
        {
            Version = BgpConstants.BgpVersion,
            Asn = (ushort)remoteAsn,
            HoldTime = 0,
            RouterId = 0x0A000002,
            Capabilities =
            [
                BgpCapabilityInfo.FourOctetAsn(remoteAsn),
                BgpCapabilityInfo.RouteRefresh()
            ]
        });
        conn.EnqueueMessage(BgpKeepaliveMessage.Instance);

        for (var i = 0; i < 300 && !session.IsEstablished; i++)
            await Task.Delay(10);
        Assert.True(session.IsEstablished, "session must reach Established");
        await session.InitialDumpCompleted.WaitAsync(TimeSpan.FromSeconds(5));
        return (session, run, conn);
    }

    private static List<BgpUpdateMessage> Updates(ScriptedConnection conn, int skip = 0) =>
        conn.Sent.Skip(skip)
            .Select(f => BgpMessageReader.ReadMessage(f))
            .OfType<BgpUpdateMessage>()
            .ToList();

    [Fact]
    public async Task RefreshRoutesAsync_EmitsZeroUpdatesWhenUnchanged_AndMinimalDiffOnChanges()
    {
        var pKeep = new IpPrefix(0x0A010000, 16);
        var pDrop = new IpPrefix(0x0A020000, 16);
        var pAdd = new IpPrefix(0x0A030000, 16);

        var table = new RouteTable();
        table.AddOrUpdate(new Route { Prefix = pKeep.Address, PrefixLength = pKeep.Length, NextHop = 1 });
        table.AddOrUpdate(new Route { Prefix = pDrop.Address, PrefixLength = pDrop.Length, NextHop = 1 });

        var (session, run, conn) = await EstablishAsync(table);
        try
        {
            Assert.Equal(2, session.AdvertisedPrefixCount);
            var afterInitial = conn.Sent.Count;

            // Unchanged table -> zero UPDATE frames on the wire.
            await session.RefreshRoutesAsync();
            Assert.Equal(afterInitial, conn.Sent.Count);

            // Drop pDrop and add pAdd while keeping pKeep untouched.
            table.Remove(pDrop.Address, pDrop.Length);
            table.AddOrUpdate(new Route { Prefix = pAdd.Address, PrefixLength = pAdd.Length, NextHop = 1 });
            await session.RefreshRoutesAsync();

            var diffUpdates = Updates(conn, afterInitial);
            Assert.Equal(2, session.AdvertisedPrefixCount);
            Assert.Contains(diffUpdates, u => u.WithdrawnRoutes.SequenceEqual([pDrop]));
            Assert.Contains(diffUpdates, u => u.Nlri.SequenceEqual([pAdd]));
            // Unchanged prefix must neither be withdrawn nor re-announced.
            Assert.DoesNotContain(diffUpdates, u => u.WithdrawnRoutes.Contains(pKeep) || u.Nlri.Contains(pKeep));

            // RFC 2918 ROUTE-REFRESH from peer MUST still re-advertise all current routes.
            var beforeRfc2918 = conn.Sent.Count;
            conn.EnqueueMessage(new BgpRouteRefreshMessage { Afi = BgpConstants.Afi.IPv4, Safi = BgpConstants.Safi.Unicast });
            var deadline = Environment.TickCount64 + 5000;
            while (Updates(conn, beforeRfc2918).Sum(u => u.Nlri.Count) < 2 && Environment.TickCount64 < deadline)
                await Task.Delay(10);

            var rfcUpdates = Updates(conn, beforeRfc2918);
            Assert.Contains(rfcUpdates, u => u.Nlri.Contains(pKeep));
            Assert.Contains(rfcUpdates, u => u.Nlri.Contains(pAdd));
            Assert.DoesNotContain(rfcUpdates, u => u.WithdrawnRoutes.Count > 0);
        }
        finally
        {
            session.Dispose();
            try { await run.WaitAsync(TimeSpan.FromSeconds(2)); } catch (TimeoutException) { }
        }
    }

    [Fact]
    public async Task IsAffectedBySourcesAsync_MatchesOnlySubscribedOrDefaultFallbackPeers()
    {
        var store = new StubPeerStore(new Dictionary<(string, uint), PeerRoutingView?>
        {
            [("127.0.0.1", 65010)] = new PeerRoutingView("p1", ["cloudflare"], [], [], []),
            [("127.0.0.1", 65020)] = new PeerRoutingView("p2", ["aws"], [], [], []),
            [("127.0.0.1", 65030)] = new PeerRoutingView("p3", [], ["192.0.2.0/24"], [], []),
            [("127.0.0.1", 65040)] = null, // unconfigured -> uses DefaultPrefixSource ("ru")
        });

        var table = new RouteTable();
        var (sCloudflare, r1, _) = await EstablishAsync(table, store, remoteAsn: 65010);
        var (sAws, r2, _) = await EstablishAsync(table, store, remoteAsn: 65020);
        var (sCustomOnly, r3, _) = await EstablishAsync(table, store, remoteAsn: 65030);
        var (sDefault, r4, _) = await EstablishAsync(table, store, remoteAsn: 65040);

        try
        {
            var cfChanged = new HashSet<string>(["cloudflare"], StringComparer.Ordinal);
            Assert.True(await sCloudflare.IsAffectedBySourcesAsync(cfChanged, "ru"));
            Assert.False(await sAws.IsAffectedBySourcesAsync(cfChanged, "ru"));
            Assert.False(await sCustomOnly.IsAffectedBySourcesAsync(cfChanged, "ru"));
            Assert.False(await sDefault.IsAffectedBySourcesAsync(cfChanged, "ru"));

            var ruChanged = new HashSet<string>(["ru"], StringComparer.Ordinal);
            Assert.False(await sCloudflare.IsAffectedBySourcesAsync(ruChanged, "ru"));
            Assert.False(await sAws.IsAffectedBySourcesAsync(ruChanged, "ru"));
            Assert.False(await sCustomOnly.IsAffectedBySourcesAsync(ruChanged, "ru"));
            Assert.True(await sDefault.IsAffectedBySourcesAsync(ruChanged, "ru"));
        }
        finally
        {
            sCloudflare.Dispose();
            sAws.Dispose();
            sCustomOnly.Dispose();
            sDefault.Dispose();
            try { await Task.WhenAll(r1, r2, r3, r4).WaitAsync(TimeSpan.FromSeconds(2)); } catch (TimeoutException) { }
        }
    }

    [Fact]
    public async Task PrefixSourceService_TryGetLastModified_PrefersLastModifiedAndFallsBackToLastChangedAt()
    {
        var serverLm = new DateTimeOffset(2026, 12, 10, 8, 30, 0, TimeSpan.Zero);
        var sendLastModified = true;
        var body = "198.51.100.0/24\n";

        var handler = new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/plain")
            };
            if (sendLastModified)
                resp.Content.Headers.LastModified = serverLm;
            return resp;
        });

        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
        var httpFactory = new SingleClientFactory(new HttpClient(handler));
        var providerFactory = new PrefixSourceProviderFactory([new HttpPrefixProvider(httpFactory, NullLogger<HttpPrefixProvider>.Instance)]);

        var config = new AppConfig
        {
            Bgp = new BgpConfig { Asn = 65001, RouterId = "127.0.0.1", KeepAlive = 60, HoldTime = 180 },
            PrefixSources =
            [
                new PrefixSourceConfig { Kind = "http", Name = "with-lm", Url = "https://example.com/a.txt" },
                new PrefixSourceConfig { Kind = "http", Name = "no-lm", Url = "https://example.com/b.txt" },
            ]
        };

        var service = new PrefixSourceService(
            config,
            providerFactory,
            NullLogger<PrefixSourceService>.Instance,
            timeProvider: time);

        Assert.False(service.TryGetLastModified("with-lm", out _));

        // 1. Source with HTTP Last-Modified header returns exact upstream Last-Modified.
        await service.GetAsync("with-lm");
        Assert.True(service.TryGetLastModified("with-lm", out var lm1));
        Assert.Equal(serverLm, lm1);

        // 2. Source without HTTP Last-Modified falls back to LastChangedAt, preserves it when unchanged,
        //    and advances it when prefixes actually change.
        sendLastModified = false;
        await service.GetAsync("no-lm");
        Assert.True(service.TryGetLastModified("no-lm", out var lm2));
        Assert.Equal(time.GetUtcNow(), lm2);

        time.Advance(TimeSpan.FromMinutes(15));
        await service.RefreshAsync("no-lm"); // same body -> unchanged
        Assert.True(service.TryGetLastModified("no-lm", out var lm2Unchanged));
        Assert.Equal(lm2, lm2Unchanged);

        body = "198.51.100.0/24\n203.0.113.0/24\n";
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await service.RefreshAsync("no-lm")); // body changed
        Assert.True(service.TryGetLastModified("no-lm", out var lm2Changed));
        Assert.Equal(time.GetUtcNow(), lm2Changed);
    }

    [Fact]
    public void AutoRefreshConfig_EnabledDefaultsToTrue()
    {
        var cfg = new AutoRefreshConfig();
        Assert.True(cfg.Enabled);
    }

    private sealed class StubPeerStore(Dictionary<(string Ip, uint Asn), PeerRoutingView?> views) : IPeerStore
    {
        public Task<string> CreatePeerAsync(string ip, uint asn, string? description, CancellationToken ct = default) => Task.FromResult("id");
        public Task UpsertPeerAsync(string ip, uint asn, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateSessionStatusAsync(string ip, uint asn, bool active, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int?> GetPeerMaxPrefixAsync(string ip, uint asn, CancellationToken ct = default) => Task.FromResult<int?>(null);
        public Task<PeerRoutingView?> LoadPeerRoutingViewAsync(string ip, uint asn, CancellationToken ct = default) =>
            Task.FromResult(views.GetValueOrDefault((ip, asn)));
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

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
