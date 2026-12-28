using BGPLite.Protocol.Transport;
using System.Net;
using System.Net.Sockets;
using BGPLite.Contracts;
using BGPLite.Configuration;
using BGPLite.Providers;
using BGPLite.Protocol;
using BGPLite.Routing;
using BGPLite.Server;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BGPLite.Tests;

/// <summary>
/// RefreshRoutesAsync must (a) treat a default CancellationToken as the session token —
/// default(CancellationToken) is CancellationToken.None, NOT _cts.Token —
/// so token-less callers (management API, onSourceChanged) get their refresh cancelled at teardown;
/// and (b) coalesce stacked refresh triggers into one in-flight cycle plus at most one pending lap,
/// instead of N sequential full withdraw+re-announce dumps.
/// </summary>
public class RefreshDebounceTests
{
    private sealed class GatedCountingStore : IPeerStore
    {
        public volatile bool Armed;
        public int LoadCalls;
        // The contract is async, so the gate awaits instead of parking a pool thread.
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> CreatePeerAsync(string ip, uint asn, string? description, CancellationToken ct = default) => Task.FromResult("peer");
        public Task UpsertPeerAsync(string ip, uint asn, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateSessionStatusAsync(string ip, uint asn, bool active, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int?> GetPeerMaxPrefixAsync(string ip, uint asn, CancellationToken ct = default) => Task.FromResult<int?>(null);

        public async Task<PeerRoutingView?> LoadPeerRoutingViewAsync(string ip, uint asn, CancellationToken ct = default)
        {
            Interlocked.Increment(ref LoadCalls);
            if (Armed)
                await Release.Task; // hold the refresh cycle mid-flight
            return new PeerRoutingView("peer", [], [], [], []);
        }
    }

    /// <summary>
    /// Drives OPEN negotiation, then waits for Established and for the initial dump to release the
    /// refresh slot — so a probe issued afterwards runs its own cycle inline instead of being
    /// deferred to a lap after the dump.
    /// </summary>
    private static async Task<Task> EstablishAsync(BgpSession session, Socket client, BgpConfig cfg)
    {
        var runTask = Task.Run(() => session.RunAsync(CancellationToken.None));
        var open = new BgpOpenMessage
        {
            Version = BgpConstants.BgpVersion,
            Asn = 65002,
            HoldTime = 0,
            RouterId = 0x0A000002,
            Capabilities = [BgpCapabilityInfo.FourOctetAsn(65002)]
        };
        var openBuf = new byte[BgpMessageWriter.GetBufferSize(open)];
        var openLen = BgpMessageWriter.WriteMessage(open, openBuf);
        client.Send(openBuf, 0, openLen, SocketFlags.None);

        using var hsCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var header = new byte[BgpConstants.MessageHeaderSize];
        await ReadExactAsync(client, header, hsCts.Token); // session OPEN
        Assert.Equal(BgpMessageType.Open, (BgpMessageType)header[18]);
        var replyLen = BgpMessageReader.GetMessageLength(header);
        if (openLen > BgpConstants.MessageHeaderSize)
            await ReadExactAsync(client, new byte[replyLen - BgpConstants.MessageHeaderSize], hsCts.Token);
        await ReadExactAsync(client, header, hsCts.Token); // session KEEPALIVE
        Assert.Equal(BgpMessageType.Keepalive, (BgpMessageType)header[18]);

        var ka = new byte[BgpMessageWriter.GetBufferSize(BgpKeepaliveMessage.Instance)];
        BgpMessageWriter.WriteMessage(BgpKeepaliveMessage.Instance, ka);
        client.Send(ka, 0, ka.Length, SocketFlags.None);

        using var estCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!session.IsEstablished && !estCts.IsCancellationRequested)
            await Task.Delay(20, estCts.Token);
        Assert.True(session.IsEstablished);
        await session.InitialDumpCompleted.WaitAsync(TimeSpan.FromSeconds(5));
        return runTask;
    }

    private static async Task ReadExactAsync(Socket s, byte[] buf, CancellationToken ct)
    {
        var total = 0;
        while (total < buf.Length)
        {
            var n = await s.ReceiveAsync(buf.AsMemory(total), ct);
            if (n == 0) throw new IOException("closed");
            total += n;
        }
    }

    private static (Socket server, Socket client) ConnectedPair()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        return (listener.Accept(), client);
    }

    private sealed class EmptyPrefixService : IPrefixService
    {
        public Task<IReadOnlyList<(UInt128 Prefix, byte Length, bool IsIpv4)>> GetPrefixesAsync(uint asn, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<(UInt128 Prefix, byte Length, bool IsIpv4)>>([]);
        public Task<List<(UInt128 Prefix, byte Length, bool IsIpv4, uint Asn)>> GetPrefixesForAsns(IEnumerable<uint> asns, CancellationToken ct = default) => Task.FromResult(new List<(UInt128, byte, bool, uint)>());
        public Task<int> GetPrefixCountAsync(uint asn, CancellationToken ct = default) => Task.FromResult(0);
        public Task<List<(UInt128 Prefix, byte Length, bool IsIpv4, uint Asn)>> GetRuPrefixesAsync(CancellationToken ct = default) => Task.FromResult(new List<(UInt128, byte, bool, uint)>());
        public Task<IReadOnlyList<(UInt128 Prefix, byte Length, bool IsIpv4)>> GetSourcePrefixesAsync(string name, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<(UInt128 Prefix, byte Length, bool IsIpv4)>>([]);
        public Task<IReadOnlyList<(UInt128 Prefix, byte Length, bool IsIpv4)>> GetUserSourcePrefixesAsync(string name, string url, string? community, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<(UInt128 Prefix, byte Length, bool IsIpv4)>>([]);
        public Task WarmUpAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NopLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel l, EventId e, TState s, Exception? x, Func<TState, Exception?, string> f) { }
    }

    private static async Task<(BgpSession session, GatedCountingStore store, Socket client, Socket server)> NewEstablishedSessionAsync()
    {
        var (server, client) = ConnectedPair();
        var store = new GatedCountingStore();
        var cfg = new BgpConfig { Asn = 65001, RouterId = "198.51.100.1", HoldTime = 0, KeepAlive = 0 };
        var session = new BgpSession(
            new SocketBgpConnection(server),
            new PeerConfig { Address = "127.0.0.1" },
            cfg,
            new RouteTable(),
            AllowAllFilter.Instance,
            new BgpMetrics(),
            new NopLogger<BgpSession>(),
            peerStore: store,
            // The assembler is injected, so the test supplies the same store it asserts on.
            routeAssembler: new RouteAssembler(
                new EmptyPrefixService(), store, NullCommunityResolver.Instance,
                AllowAllFilter.Instance, new AppConfig(), cfg,
                NullLogger<RouteAssembler>.Instance));
        _ = await EstablishAsync(session, client, cfg);
        return (session, store, client, server);
    }

    [Fact]
    public async Task ConcurrentRefreshes_CoalesceIntoOneCyclePlusOneLap()
    {
        var (session, store, client, server) = await NewEstablishedSessionAsync();
        using var clientSock = client;
        using var serverSock = server;
        using var sessionH = session;

        // EstablishAsync returns only once the initial dump has released the refresh slot, so
        // this probe always runs its own cycle inline: by the time it completes nothing else is
        // in flight and `baseline` is stable. Established alone proves neither — under runner
        // load the dump was still running here, its Load landed INSIDE the armed gate below and
        // masqueraded as the refresh cycle's (the "4 callers returned" condition was satisfied
        // with the winner parked on the dump's lock; the final total came out 3).
        var probe = session.RefreshRoutesAsync();
        await WaitForAsync(
            () => Volatile.Read(ref store.LoadCalls) >= 2,
            () => $"loads after the dump and the probe={Volatile.Read(ref store.LoadCalls)} (want 2)");
        await probe.WaitAsync(TimeSpan.FromSeconds(10));

        var baseline = store.LoadCalls; // initial dump AND probe drained — nothing else calls Load
        store.Armed = true;

        try
        {
            // Off the test thread: until the gated Load the refresh chain has no incomplete await
            // (locks free, loopback writes complete synchronously), so calling it here would
            // self-deadlock inside the gate before anyone could release it.
            //
            // LongRunning rather than Task.Run. The caller that wins the CAS parks its thread
            // inside the gated Load, and the thread pool then grows by roughly one thread per 500 ms
            // — so on a contended 2-core CI runner the remaining callers did not all reach the CAS
            // within the 500 ms wall-clock wait. Each straggler arrived after the gate had been
            // released and _refreshRunning reset, won its own CAS, and ran a FULL cycle: the observed
            // failures were 3 and 4 loads against an expected 1-2. A dedicated thread per caller
            // removes the dependency on pool growth entirely.
            var tasks = Enumerable.Range(0, 5)
                .Select(_ => Task.Factory.StartNew(
                    () => session.RefreshRoutesAsync(),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())
                .ToArray();

            // Wait for the state the assertions are about instead of guessing how long it takes.
            // Both halves are facts the test can observe rather than hope for:
            //   - LoadCalls == baseline + 1: the CAS winner is inside the gated Load, mid-cycle;
            //   - four tasks completed: the other four lost the CAS, set _refreshPending and
            //     returned — which is precisely "they have been coalesced", the thing the old
            //     Task.Delay was standing in for.
            await WaitForAsync(
                () => Volatile.Read(ref store.LoadCalls) == baseline + 1 && CompletedCount(tasks) == 4,
                () => $"loads={Volatile.Read(ref store.LoadCalls) - baseline} (want 1), " +
                      $"callers returned={CompletedCount(tasks)} (want 4)");

            Assert.Equal(baseline + 1, Volatile.Read(ref store.LoadCalls)); // exactly ONE in-flight cycle

            store.Armed = false;
            store.Release.TrySetResult();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

            var total = Volatile.Read(ref store.LoadCalls) - baseline;
            Assert.InRange(total, 1, 2); // one in-flight + at most one coalesced lap — never 5
        }
        finally
        {
            store.Armed = false;
            store.Release.TrySetResult(); // never leak a blocked pool thread on an assertion failure
        }
    }

    private static int CompletedCount(Task[] tasks)
    {
        var completed = 0;
        foreach (var task in tasks)
            if (task.IsCompleted) completed++;
        return completed;
    }

    [Fact]
    public async Task TriggerLandingInExitWindow_SchedulesPendingLap_NotLost()
    {
        // The coalesce test gates losers INSIDE the in-flight cycle; this one pins the exit
        // window itself — after the runner's final _refreshPending read, before the
        // _refreshRunning release. A trigger landing there must still get its lap: without it
        // the caller returns success, the flag is never read again, and the peer keeps a stale
        // advertisement until the next unrelated trigger.
        var (session, store, client, server) = await NewEstablishedSessionAsync();
        using var clientSock = client;
        using var serverSock = server;
        using var sessionH = session;

        // Drain the initial dump AND the probe's cycle (same reasoning as the coalesce test) —
        // baseline must be stable before the exit window is armed.
        var probe = session.RefreshRoutesAsync();
        await WaitForAsync(
            () => Volatile.Read(ref store.LoadCalls) >= 2,
            () => $"loads after the dump and the probe={Volatile.Read(ref store.LoadCalls)} (want 2)");
        await probe.WaitAsync(TimeSpan.FromSeconds(10));
        var baseline = store.LoadCalls;

        using var reachedWindow = new SemaphoreSlim(0);
        using var resumeRunner = new SemaphoreSlim(0);
        var parked = 0;
        session.RefreshExitWindowProbe = () =>
        {
            // Only the first pass parks: the pending lap the fix schedules passes through the
            // same finally on its way out and must run to completion.
            if (Interlocked.CompareExchange(ref parked, 1, 0) == 0)
            {
                reachedWindow.Release();
                resumeRunner.Wait(TimeSpan.FromSeconds(10)); // LongRunning thread — blocking is fine
            }
        };

        try
        {
            // LongRunning: the runner parks its own thread inside the seam (same rationale as
            // the coalesce test's per-caller threads — no dependency on pool growth).
            var runner = Task.Factory.StartNew(
                () => session.RefreshRoutesAsync(),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

            await reachedWindow.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(baseline + 1, Volatile.Read(ref store.LoadCalls)); // cycle done, release pending

            // The trigger lands inside the window: the CAS still sees the slot taken, so this
            // caller sets _refreshPending and returns believing a lap is scheduled for it.
            await session.RefreshRoutesAsync().WaitAsync(TimeSpan.FromSeconds(10));

            resumeRunner.Release();
            await runner.WaitAsync(TimeSpan.FromSeconds(10));

            // One cycle for the runner + one for the window trigger. A lost wakeup stops at
            // baseline + 1: the flag was set after the runner's final read and nobody re-reads it.
            Assert.Equal(baseline + 2, Volatile.Read(ref store.LoadCalls));
        }
        finally
        {
            session.RefreshExitWindowProbe = null;
            resumeRunner.Release(); // never leave the parked thread blocked on an assertion failure
        }
    }

    /// <summary>
    /// Polls until <paramref name="condition"/> holds, failing with what was actually observed once
    /// the deadline passes. A generous deadline is safe here precisely because it is never waited
    /// out on a healthy run — unlike a fixed delay, which is waited out every time and is still too
    /// short on the one run that matters.
    /// </summary>
    private static async Task WaitForAsync(Func<bool> condition, Func<string> observed,
        int timeoutMilliseconds = 30_000)
    {
        var deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                Assert.Fail($"timed out after {timeoutMilliseconds} ms waiting for the refresh " +
                            $"debounce to settle — {observed()}");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task DefaultToken_IsSessionToken_DisposedSessionCancelsRefresh()
    {
        var (session, store, client, server) = await NewEstablishedSessionAsync();
        using var clientSock = client;
        using var serverSock = server;

        var baseline = Volatile.Read(ref store.LoadCalls);
        session.Dispose(); // cancels the session _cts

        // Token-less call: this observes the cancelled session token
        // and no-ops instead of running a full cycle against a disposed session.
        await session.RefreshRoutesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(baseline, Volatile.Read(ref store.LoadCalls));
    }
}
