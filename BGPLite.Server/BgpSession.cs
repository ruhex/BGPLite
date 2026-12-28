using System.Collections.Concurrent;
using System.Net;
using BGPLite.Configuration;
using BGPLite.Contracts;
using BGPLite.Protocol;
using BGPLite.Protocol.Session;
using BGPLite.Protocol.Transport;
using BGPLite.Routing;
using Microsoft.Extensions.Logging;

namespace BGPLite.Server;

/// <summary>
/// BGPLite route-server session adapter over <see cref="BgpProtocolSession"/>. Owns exclusively
/// route-server application concerns — shared <see cref="RouteTable"/> ownership, per-peer
/// <c>MaxPrefix</c> ceilings, <see cref="IPeerStore"/> auto-registration, outbound route assembly
/// (<see cref="IRouteAssembler"/>), prefix aggregation (<see cref="IPrefixAggregator"/>), duplicate
/// prefix community merging, and coalesced route refresh debouncing — while delegating all BGP
/// framing, FSM transitions, timers, RFC 7606 error dispatch, and teardown latching to
/// <see cref="BgpProtocolSession"/>.
/// </summary>
public sealed class BgpSession : IBgpSessionHandler, IRouteOwner, IDisposable
{
    private readonly BgpProtocolSession _protocol;
    private readonly PeerConfig _peerConfig;
    private readonly string _peer;
    private readonly BgpConfig _bgpConfig;
    private readonly RouteTable _routeTable;
    private readonly IRouteFilter _routeFilter;
    private readonly BgpMetrics _metrics;
    private readonly ILogger<BgpSession> _logger;
    private readonly Func<string, uint, CancellationToken, Task>? _onPeerIdentified;
    private readonly IPeerStore? _peerStore;
    private readonly IPrefixAggregator _prefixAggregator;
    private readonly IRouteAssembler _routeAssembler;
    private readonly TimeProvider _timeProvider;
    private readonly UInt128? _nextHopIpv6;

    private readonly SemaphoreSlim _advertisedPrefixesLock = new(1, 1);
    private readonly ConcurrentDictionary<IpPrefix, byte> _installedPrefixes = new();
    private int _installedCount;
    private PeerConfig? _cachedFilterPeerConfig;

    private int _effectiveMaxPrefix;
    private bool _maxPrefixesWarned;
    private int _everInstalled;
    private volatile bool _v6SuppressedNoMpWarned;
    private volatile bool _v6SuppressedNoNextHopWarned;
    private int _disposed;

    // Refresh debounce: 0 = idle, 1 = a refresh cycle is executing; late requesters set
    // _refreshPending and the running cycle performs one coalesced extra lap for them.
    // _fullReadvertisePending (0/1, accessed via Interlocked.Exchange) distinguishes RFC 2918
    // ROUTE-REFRESH (must re-advertise all current routes) from normal source/config refreshes.
    private int _refreshRunning;
    private volatile bool _refreshPending;
    private int _fullReadvertisePending;
    // Set from RouteAssemblyResult.UsedDefaultSource on each outbound build so default-source
    // changes always reach peers currently serving RU/default fallback routes.
    private volatile bool _lastBuildUsedDefaultSource;
    private Action? _refreshExitWindowProbe;
    private Action? _dumpStopRequestedProbe;

    // Test seam: completes once the initial dump has released the refresh slot.
    private volatile bool _initialDumpSlotReleased;
    private TaskCompletionSource? _initialDumpCompletion;

    public BgpFsmState State => _protocol.State;
    public PeerConfig Peer => _peerConfig;

    /// <summary>The remote ASN negotiated from the peer's OPEN.</summary>
    public uint RemoteAsn => _protocol.RemoteAsn;

    /// <summary>Actual prefix count sent on the wire (post-aggregation, post-dedup). 0 = never sent.</summary>
    public int AdvertisedPrefixCount => _protocol.AdvertisedPrefixCount;

    public bool IsEstablished => _protocol.IsEstablished;

    internal Action? RefreshExitWindowProbe { get => _refreshExitWindowProbe; set => _refreshExitWindowProbe = value; }
    internal Action? InitialDumpStopRequestedProbe { get => _dumpStopRequestedProbe; set => _dumpStopRequestedProbe = value; }
    internal int KeepAliveLoopTicks => _protocol.KeepAliveLoopTicks;
    internal bool RefreshInProgress => Volatile.Read(ref _refreshRunning) == 1;
    internal TimeSpan StartupCapLookupBudget { get; set; } = TimeSpan.FromSeconds(5);

    internal Task InitialDumpCompleted
    {
        get
        {
            if (Volatile.Read(ref _initialDumpCompletion) is null)
                Interlocked.CompareExchange(ref _initialDumpCompletion,
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null);
            var completion = Volatile.Read(ref _initialDumpCompletion)!.Task;
            return _initialDumpSlotReleased ? Task.CompletedTask : completion;
        }
    }

    public BgpSession(
        IBgpConnection connection,
        PeerConfig peerConfig,
        BgpConfig bgpConfig,
        RouteTable routeTable,
        IRouteFilter routeFilter,
        BgpMetrics metrics,
        ILogger<BgpSession> logger,
        Func<string, uint, CancellationToken, Task>? onPeerIdentified = null,
        IPeerStore? peerStore = null,
        IPrefixAggregator? prefixAggregator = null,
        IRouteAssembler? routeAssembler = null,
        TimeProvider? timeProvider = null)
    {
        _peerConfig = peerConfig;
        _peer = peerConfig.ToString();
        _bgpConfig = bgpConfig;
        _effectiveMaxPrefix = bgpConfig.MaxPrefixesPerPeer;
        _routeTable = routeTable;
        _routeFilter = routeFilter;
        _metrics = metrics;
        _logger = logger;
        _onPeerIdentified = onPeerIdentified;
        _peerStore = peerStore;
        _prefixAggregator = prefixAggregator ?? new ExactUnionPrefixAggregator();
        _routeAssembler = routeAssembler ?? new SharedTableRouteAssembler(_routeTable, _routeFilter, logger);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _nextHopIpv6 = BgpConfig.IsGlobalUnicastV6(bgpConfig.NextHopIpv6) && IPAddress.TryParse(bgpConfig.NextHopIpv6, out var v6)
            ? BgpConstants.ToUInt128(v6)
            : null;

        var options = new BgpSessionOptions
        {
            LocalAsn = bgpConfig.Asn,
            LocalRouterId = BgpConstants.IPAddressToUint(bgpConfig.GetRouterIdAddress()),
            HoldTimeSeconds = (ushort)bgpConfig.HoldTime,
            OpenTimeout = bgpConfig.OpenTimeoutSeconds > 0
                ? TimeSpan.FromSeconds(bgpConfig.OpenTimeoutSeconds)
                : TimeSpan.Zero,
            ExpectedRemoteAsn = peerConfig.RemoteAsn,
            Role = BgpSessionRole.External,
            Capabilities = BgpLocalCapabilities.Default,
            ValidationOptions = RouteServerErrorPolicy.ValidationOptions,
            ErrorPolicy = RouteServerErrorPolicy.Instance,
            Diagnostics = new LoggerBgpSessionDiagnostics(_peer, metrics, logger),
            TimeProvider = _timeProvider,
        };

        _protocol = new BgpProtocolSession(connection, options, handler: this);
    }

    /// <summary>Runs the passive session lifecycle and guarantees ownership cleanup and the selected teardown policy.</summary>
    public Task RunAsync(CancellationToken cancellationToken = default) =>
        _protocol.RunAsync(cancellationToken);

    /// <summary>Best-effort Cease NOTIFICATION for graceful shutdown or peer deletion (RFC 4271 §6.7).</summary>
    public Task NotifyCeaseAsync(CancellationToken ct = default) =>
        _protocol.NotifyCeaseAsync(ct);

    /// <summary>Marks this session for silent teardown (no NOTIFICATION) and cancels its loops.</summary>
    public void MarkSilentClose() =>
        _protocol.MarkSilentClose();

    /// <summary>
    /// Determines whether this session's outbound routes depend on any source in
    /// <paramref name="changedSources"/> so fleet refreshes only touch affected peers.
    /// Returns <c>true</c> conservatively when no peer store is configured or lookup fails.
    /// </summary>
    internal async Task<bool> IsAffectedBySourcesAsync(
        IReadOnlySet<string> changedSources,
        string? defaultPrefixSource,
        IReadOnlySet<string>? legacyCountryListNames = null,
        CancellationToken ct = default)
    {
        if (changedSources.Count == 0 || _peerStore is null)
            return true;

        var defaultChanged = string.IsNullOrWhiteSpace(defaultPrefixSource)
            ? changedSources.Contains("ru")
            : changedSources.Contains(defaultPrefixSource);

        // If the peer's last route build actually consumed the RU/default source (including
        // zero-prefix fallback for custom-ASN-only, user-source-only, or empty subscriptions),
        // any change to the default source must refresh it.
        if (defaultChanged && _lastBuildUsedDefaultSource)
            return true;

        try
        {
            var view = await _peerStore.LoadPeerRoutingViewAsync(_peerConfig.Address, RemoteAsn, ct);
            var isUnconfiguredOrDefaultOnly = view is null
                || (view.Subscriptions.Count == 0
                    && view.CustomPrefixes.Count == 0
                    && view.CustomAsns.Count == 0
                    && view.UserSources.Count == 0);

            if (isUnconfiguredOrDefaultOnly)
                return defaultChanged;

            foreach (var sub in view!.Subscriptions)
            {
                if (changedSources.Contains(sub))
                    return true;
                // Legacy country-only RipeStat.AsnLists entries (e.g. Name="russia", Country="RU", Asns=[])
                // resolve via GetRuPrefixesAsync() which is backed by DefaultPrefixSource.
                if (defaultChanged && legacyCountryListNames is not null && legacyCountryListNames.Contains(sub))
                    return true;
            }

            // Custom-ASN-only or user-source-only peers (no subscriptions or custom prefixes) can
            // resolve legitimately to zero prefixes and fall back to RU/default routes.
            if (defaultChanged
                && view.Subscriptions.Count == 0
                && view.CustomPrefixes.Count == 0
                && (view.CustomAsns.Count > 0 || view.UserSources.Count > 0))
            {
                return true;
            }

            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not inspect subscriptions for {Peer} during targeted refresh — refreshing conservatively",
                _peer);
            return true;
        }
    }

    /// <summary>Schedules a coalesced incremental route refresh, with at most one active and one pending cycle per session.</summary>
    public Task RefreshRoutesAsync(CancellationToken ct = default) =>
        RefreshRoutesCoreAsync(ct, forceFullReadvertise: false);

    private async Task RefreshRoutesCoreAsync(CancellationToken ct, bool forceFullReadvertise)
    {
        if (ct == default)
        {
            if (!_protocol.TryGetSessionToken(out var sessionToken))
                return;
            ct = sessionToken;
        }

        if (!IsEstablished) return;

        if (forceFullReadvertise)
            Interlocked.Exchange(ref _fullReadvertisePending, 1);

        // Dekker flag-then-CAS / Exchange-then-recheck closes the debounce exit-window race.
        _refreshPending = true;
        if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0)
            return;

        while (true)
        {
            try
            {
                do
                {
                    _refreshPending = false;
                    await RefreshCycleAsync(ct);
                } while (_refreshPending && !ct.IsCancellationRequested);
            }
            finally
            {
                _refreshExitWindowProbe?.Invoke();
                Interlocked.Exchange(ref _refreshRunning, 0);
            }

            if (!_refreshPending || ct.IsCancellationRequested)
                return;
            if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0)
                return;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        _protocol.Dispose();
        _advertisedPrefixesLock.Dispose();
    }

    #region IBgpSessionHandler

    void IBgpSessionHandler.OnBeforeEstablished(BgpSessionContext context)
    {
        // Hold the refresh slot BEFORE IsEstablished flips to true so an API/fleet refresh cannot
        // start concurrently with the initial advertisement build.
        Interlocked.Exchange(ref _refreshRunning, 1);
    }

    async Task IBgpSessionHandler.OnEstablishedAsync(BgpSessionContext context, CancellationToken cancellationToken)
    {
        if (_onPeerIdentified is not null)
        {
            try { await _onPeerIdentified(_peerConfig.Address, context.Negotiation.RemoteAsn, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not record peer identity/history for {Peer} — session continues", _peer);
            }
        }
    }

    Task IBgpSessionHandler.StartInitialAdvertisementAsync(BgpSessionContext context, CancellationToken sessionCancellationToken) =>
        SendInitialRoutesAsync(sessionCancellationToken);

    Task IBgpSessionHandler.OnBeforeReadLoopStartAsync(BgpSessionContext context, CancellationToken cancellationToken) =>
        RefreshPerPeerCapAtStartupAsync(context.Negotiation.NegotiatedHoldTime, cancellationToken);

    ValueTask<InboundUpdateAction> IBgpSessionHandler.OnUpdateReceivedAsync(
        BgpSessionContext context, BgpInboundUpdate update, CancellationToken cancellationToken)
    {
        foreach (var w in update.ClassicWithdrawn)
            WithdrawIfOwned(w, "Route withdrawn");

        if (update.Attributes is { } attrs)
        {
            var filterPeerConfig = GetFilterPeerConfig();

            foreach (var nlri in update.ClassicNlri)
            {
                if (TryInstallAnnouncement(nlri, attrs.NextHop, isIpv4: true, attrs, filterPeerConfig) is { } reset)
                    return ValueTask.FromResult(reset);
            }

            if (update.MpReachV4 is { } reach4)
            {
                foreach (var nlri in reach4.Prefixes)
                {
                    if (TryInstallAnnouncement(nlri, reach4.NextHop, isIpv4: true, attrs, filterPeerConfig) is { } reset)
                        return ValueTask.FromResult(reset);
                }
            }

            if (update.MpReachV6 is { } reach6)
            {
                foreach (var nlri in reach6.Prefixes)
                {
                    if (TryInstallAnnouncement(nlri, reach6.NextHop, isIpv4: false, attrs, filterPeerConfig) is { } reset)
                        return ValueTask.FromResult(reset);
                }
            }
        }

        if (update.ExcludedPrefixes is { Count: > 0 } excluded)
        {
            foreach (var prefix in excluded)
                WithdrawIfOwned(prefix, "Route implicitly withdrawn (excluded next hop)");
        }

        if (update.MpUnreachV6 is { Count: > 0 } v6Withdrawn)
        {
            foreach (var prefix in v6Withdrawn)
                WithdrawIfOwned(prefix, "Route withdrawn (MP_UNREACH)");
        }

        if (update.MpUnreachV4 is { Count: > 0 } v4Withdrawn)
        {
            foreach (var prefix in v4Withdrawn)
                WithdrawIfOwned(prefix, "Route withdrawn (MP_UNREACH IPv4)");
        }

        _metrics.SetRouteCount(_routeTable.Count);
        return ValueTask.FromResult(InboundUpdateAction.Continue);
    }

    ValueTask IBgpSessionHandler.OnTreatAsWithdrawAsync(
        BgpSessionContext context,
        IReadOnlyList<IpPrefix> treatAsWithdrawnPrefixes,
        IReadOnlyList<IpPrefix> explicitWithdrawals,
        BgpNotificationException error,
        CancellationToken cancellationToken)
    {
        foreach (var p in explicitWithdrawals)
            WithdrawIfOwned(p, "Route withdrawn");
        foreach (var p in treatAsWithdrawnPrefixes)
            WithdrawIfOwned(p, "Route withdrawn (treat-as-withdraw)");

        _metrics.SetRouteCount(_routeTable.Count);
        return ValueTask.CompletedTask;
    }

    ValueTask IBgpSessionHandler.OnAfiSafiDisabledAsync(
        BgpSessionContext context, ushort afi, byte safi, CancellationToken cancellationToken)
    {
        if (afi == BgpConstants.Afi.IPv6 && safi == BgpConstants.Safi.Unicast)
        {
            var flushed = _routeTable.RemoveAllOwnedBy(this, isIpv4: false);
            foreach (var key in _installedPrefixes.Keys)
                if (!key.IsIpv4 && _installedPrefixes.TryRemove(key, out _))
                    Interlocked.Decrement(ref _installedCount);

            if (flushed > 0)
            {
                _logger.LogInformation(
                    "Withdrew {Count} IPv6 route(s) learned from {Peer} — MP IPv6/Unicast disabled for this session",
                    flushed, _peer);
                _metrics.SetRouteCount(_routeTable.Count);
            }
        }

        return ValueTask.CompletedTask;
    }

    ValueTask IBgpSessionHandler.OnRouteRefreshRequestedAsync(
        BgpSessionContext context, ushort afi, byte safi, CancellationToken cancellationToken)
    {
        // RFC 2918 ROUTE-REFRESH requires a full re-advertisement of all current routes; run OFF
        // the read loop so KEEPALIVEs keep flowing.
        _ = Task.Run(() => RefreshInBackgroundAsync(cancellationToken, forceFullReadvertise: true), CancellationToken.None);
        return ValueTask.CompletedTask;
    }

    void IBgpSessionHandler.OnBeforeTerminalNotification() =>
        _dumpStopRequestedProbe?.Invoke();

    Task IBgpSessionHandler.OnClosedAsync(BgpSessionContext context, BgpTeardownSummary summary)
    {
        // Fast O(1) skip for receive-only peers (99% of route-server sessions); for any peer that
        // ever installed a route, owner-wide cleanup guarantees zero orphaned routes even under
        // concurrent ownership transitions.
        var flushed = 0;
        if (Volatile.Read(ref _everInstalled) != 0)
        {
            _installedPrefixes.Clear();
            Volatile.Write(ref _installedCount, 0);
            flushed = _routeTable.RemoveAllOwnedBy(this);
        }
        if (flushed > 0)
        {
            _logger.LogInformation("Removed {Count} route(s) learned from {Peer} on session close", flushed, _peer);
            _metrics.SetRouteCount(_routeTable.Count);
        }

        return Task.CompletedTask;
    }

    #endregion

    #region Inbound Route Ownership & Cap

    private InboundUpdateAction? TryInstallAnnouncement(
        IpPrefix nlri,
        UInt128 nextHop,
        bool isIpv4,
        UpdateCodec.RouteAttributes attrs,
        PeerConfig filterPeerConfig)
    {
        var route = new Route
        {
            Prefix = nlri.Address,
            PrefixLength = nlri.Length,
            NextHop = nextHop,
            IsIpv4 = isIpv4,
            AsPath = attrs.AsPath,
            Communities = attrs.Communities,
            LargeCommunities = attrs.LargeCommunities
        };

        // RFC 4271 §9.1.2 AS loop detection (route-level exclusion; implicit withdrawal of any
        // previously learned route for the same prefix from this peer per RFC 4271 §3.2/§9).
        if (attrs.AsPath.AsSpan().Contains(_bgpConfig.Asn))
        {
            WithdrawIfOwned(nlri, "Route implicitly withdrawn (AS loop)");
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Excluded looping route {Prefix} from {Peer}: local AS {Asn} in AS_PATH",
                    nlri, _peer, _bgpConfig.Asn);
            return null;
        }

        if (!_routeFilter.AcceptIncoming(route, filterPeerConfig))
        {
            WithdrawIfOwned(nlri, "Route implicitly withdrawn (rejected by incoming filter)");
            return null;
        }

        var cap = Volatile.Read(ref _effectiveMaxPrefix);
        if (cap > 0 && !_installedPrefixes.ContainsKey(nlri) && Volatile.Read(ref _installedCount) >= cap)
        {
            // Confirm live dictionary count before resetting in case a concurrent OnOwnershipLost
            // callback removed an entry just before decrementing _installedCount.
            var liveCount = _installedPrefixes.Count;
            if (liveCount >= cap)
                return InboundUpdateAction.Reset(
                    BgpConstants.Error.Cease,
                    BgpConstants.SubError.CeaseMaxPrefixes,
                    $"Peer {_peer} exceeded the per-peer prefix limit ({cap}); session reset per RFC 4486");
        }

        Volatile.Write(ref _everInstalled, 1);
        if (_installedPrefixes.TryAdd(nlri, 0))
            Interlocked.Increment(ref _installedCount);
        _routeTable.AddOrUpdate(route, owner: this);
        if (_routeTable.IsOwnedBy(nlri.Address, nlri.Length, nlri.IsIpv4, this) && _installedPrefixes.TryAdd(nlri, 0))
            Interlocked.Increment(ref _installedCount);

        var currentCount = Volatile.Read(ref _installedCount);
        if (cap > 0 && !_maxPrefixesWarned && currentCount >= MaxPrefixWarningThreshold(cap))
        {
            _maxPrefixesWarned = true;
            _logger.LogWarning("Peer {Peer} at {Count}/{Cap} of the per-peer prefix limit", _peer, currentCount, cap);
        }

        if (isIpv4 && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Route added: {Prefix} via {NextHop}", nlri, BgpConstants.UintToIPAddress((uint)nextHop));

        return null;
    }

    void IRouteOwner.OnOwnershipLost((UInt128 Prefix, byte Length, bool IsIpv4) key)
    {
        if (_routeTable.IsOwnedBy(key.Prefix, key.Length, key.IsIpv4, this))
            return;
        if (_installedPrefixes.TryRemove(new IpPrefix(key.Prefix, key.Length, key.IsIpv4), out _))
            Interlocked.Decrement(ref _installedCount);
    }

    /// <summary>75% of the per-peer prefix cap, overflow-safe.</summary>
    internal static int MaxPrefixWarningThreshold(int cap) =>
        (int)((long)cap * 3 / 4);

    private void WithdrawIfOwned(IpPrefix prefix, string reason)
    {
        if (!_routeTable.RemoveOwnedBy(prefix.Address, prefix.Length, prefix.IsIpv4, owner: this))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Ignoring withdrawal of {Prefix} from {Peer}: not owned by this session", prefix, _peer);
            return;
        }

        if (_installedPrefixes.TryRemove(prefix, out _))
            Interlocked.Decrement(ref _installedCount);
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("{Reason}: {Prefix}", reason, prefix);
    }

    #endregion

    #region Outbound Route Assembly & Refresh

    private async Task SendInitialRoutesAsync(CancellationToken ct)
    {
        var lockAcquired = false;
        try
        {
            try
            {
                await _advertisedPrefixesLock.WaitAsync(ct);
                lockAcquired = true;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                await SendAllRoutesAsync();
                if (_bgpConfig.GracefulRestart && !ct.IsCancellationRequested)
                    await SendEndOfRibAsync();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (IOException) { throw; }
            catch (Exception ex)
            {
                // Recoverable build failure (e.g. transient SQLITE_BUSY during reconnect storm):
                // log and keep the Established session alive, matching RefreshCycleAsync.
                _logger.LogError(ex, "Initial route advertisement failed for {Peer} — session stays up", _peer);
            }
        }
        finally
        {
            if (lockAcquired)
            {
                try { _advertisedPrefixesLock.Release(); }
                catch (ObjectDisposedException) { /* expected when Dispose races with initial dump cleanup */ }
                catch (SemaphoreFullException ex)
                {
                    _logger.LogWarning(ex, "Outbound route lock already released during initial dump cleanup for {Peer}", _peer);
                }
            }

            Interlocked.Exchange(ref _refreshRunning, 0);
            _initialDumpSlotReleased = true;
            Volatile.Read(ref _initialDumpCompletion)?.TrySetResult();
        }

        if (_refreshPending && !ct.IsCancellationRequested)
            _ = Task.Run(() => RefreshInBackgroundAsync(ct, forceFullReadvertise: false), CancellationToken.None);
    }

    private async Task RefreshInBackgroundAsync(CancellationToken ct, bool forceFullReadvertise = false)
    {
        try
        {
            await RefreshRoutesCoreAsync(ct, forceFullReadvertise);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Background refresh faulted for {Peer}", _peer);
        }
    }

    private async Task RefreshCycleAsync(CancellationToken ct)
    {
        try
        {
            await _advertisedPrefixesLock.WaitAsync(ct);
        }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) { return; }

        var fullReadvertise = Interlocked.Exchange(ref _fullReadvertisePending, 0) != 0;
        var reconciled = false;
        try
        {
            _logger.LogInformation("Refreshing routes for {Peer}", _peer);
            var routes = await ResolveOutboundRoutesAsync();
            if (routes is null)
            {
                if (fullReadvertise)
                    Interlocked.Exchange(ref _fullReadvertisePending, 1);
                return;
            }
            await ReconcileResolvedRoutesAsync(routes, fullReadvertise);
            reconciled = true;
        }
        catch (OperationCanceledException) { }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Route refresh to {Peer} failed on the wire — tearing down the session", _peer);
            _protocol.FaultSession();
        }
        catch (Exception ex)
        {
            // Preserve an unsatisfied RFC 2918 ROUTE-REFRESH across a recoverable build failure
            // (e.g. SQLITE_BUSY) so the next successful refresh still performs the full re-advertisement.
            if (fullReadvertise && !reconciled)
                Interlocked.Exchange(ref _fullReadvertisePending, 1);
            _logger.LogError(ex, "Failed to refresh routes for {Peer}", _peer);
        }
        finally
        {
            try { _advertisedPrefixesLock.Release(); }
            catch (ObjectDisposedException) { /* expected when Dispose races with refresh cleanup */ }
            catch (SemaphoreFullException ex)
            {
                _logger.LogWarning(ex, "Outbound route lock already released during refresh cleanup for {Peer}", _peer);
            }
        }
    }

    private async Task ReconcileResolvedRoutesAsync(List<Route> routes, bool forceReadvertiseAll)
    {
        var nextHop = BgpConstants.IPAddressToUint(_bgpConfig.GetRouterIdAddress());
        var outbound = PrepareOutboundRoutes(routes);
        var result = await _protocol.ReconcileAnnouncementsAsync(
            nextHop, NextHopIpv6, outbound, forceReadvertiseAll, _metrics.UpdateSent);

        if (result.Withdrawn.PrefixesWithdrawn > 0)
            _logger.LogInformation("Withdrawn {Count} routes from {Peer}", result.Withdrawn.PrefixesWithdrawn, _peer);

        LogSendOutcome(result.Announced);
    }

    private async Task SendAllRoutesAsync()
    {
        var routes = await ResolveOutboundRoutesAsync();
        if (routes is null)
            return;
        await SendResolvedRoutesAsync(routes);
    }

    private async Task RefreshPerPeerCapAsync(CancellationToken lookupToken, CancellationToken sessionToken)
    {
        if (_peerStore is null) return;
        try
        {
            var overrideCap = await _peerStore.GetPeerMaxPrefixAsync(_peerConfig.Address, RemoteAsn, lookupToken);
            Volatile.Write(ref _effectiveMaxPrefix, overrideCap ?? _bgpConfig.MaxPrefixesPerPeer);
        }
        catch (OperationCanceledException) when (sessionToken.IsCancellationRequested || !_protocol.TryGetSessionToken(out var t) || t.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not resolve the per-peer MaxPrefix override for {Peer} — enforcing the last known cap {Cap}",
                _peer, Volatile.Read(ref _effectiveMaxPrefix));
        }
    }

    private async Task RefreshPerPeerCapAtStartupAsync(ushort negotiatedHoldTime, CancellationToken cancellationToken)
    {
        var budget = StartupCapLookupBudget;
        if (negotiatedHoldTime != 0)
        {
            var halfHold = TimeSpan.FromSeconds(negotiatedHoldTime) / 2;
            if (halfHold < budget) budget = halfHold;
        }

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bound.CancelAfter(budget);
        var lookup = RefreshPerPeerCapAsync(bound.Token, cancellationToken);
        try
        {
            await lookup.WaitAsync(budget);
        }
        catch (TimeoutException)
        {
            bound.Cancel();
            _ = ObserveAsync(lookup);
        }

        static async Task ObserveAsync(Task task)
        {
            try { await task; }
            catch (OperationCanceledException) { }
        }
    }

    private async Task<List<Route>?> ResolveOutboundRoutesAsync()
    {
        if (!_protocol.TryGetSessionToken(out var sessionToken))
            return null;

        await RefreshPerPeerCapAsync(sessionToken, sessionToken);

        var assembly = await _routeAssembler.BuildOutboundRouteResultAsync(
            _peerConfig.Address, RemoteAsn, GetFilterPeerConfig(), _peer, sessionToken);
        _lastBuildUsedDefaultSource = assembly.UsedDefaultSource;
        return assembly.Routes;
    }

    private async Task SendResolvedRoutesAsync(List<Route> routes)
    {
        if (routes.Count == 0)
            return;
        var nextHop = BgpConstants.IPAddressToUint(_bgpConfig.GetRouterIdAddress());
        await SendRoutesAsync(nextHop, routes);
    }

    private UInt128? NextHopIpv6 => _nextHopIpv6;

    private BgpOutboundRoute[] PrepareOutboundRoutes(List<Route> routes)
    {
        if (routes.Count == 0)
            return [];

        var aggregated = _prefixAggregator.Aggregate(routes);
        var deduped = MergeDuplicatePrefixes(aggregated);
        if (_logger.IsEnabled(LogLevel.Information) && (aggregated.Count != routes.Count || deduped.Count != aggregated.Count))
            _logger.LogInformation("Aggregated {Before} -> {Agg} -> {After} prefixes for {Peer}",
                routes.Count, aggregated.Count, deduped.Count, _peer);

        var outbound = new BgpOutboundRoute[deduped.Count];
        for (var i = 0; i < deduped.Count; i++)
        {
            var r = deduped[i];
            outbound[i] = new BgpOutboundRoute(
                new IpPrefix(r.Prefix, r.PrefixLength, r.IsIpv4),
                r.Communities,
                r.LargeCommunities);
        }
        return outbound;
    }

    private async Task SendRoutesAsync(uint nextHop, List<Route> routes)
    {
        var outbound = PrepareOutboundRoutes(routes);
        var result = await _protocol.SendAnnouncementsAsync(nextHop, NextHopIpv6, outbound, _metrics.UpdateSent);
        LogSendOutcome(result);
    }

    private void LogSendOutcome(OutboundSendResult result)
    {
        if (result.SuppressedV6Count > 0)
        {
            if (result.V6SuppressionReason == Ipv6SuppressionReason.NotNegotiated && !_v6SuppressedNoMpWarned)
            {
                _v6SuppressedNoMpWarned = true;
                _logger.LogWarning(
                    "Suppressing {Count} IPv6 routes to {Peer}: the peer did not negotiate MP IPv6/Unicast — advertising them as classic IPv4 NLRI would corrupt the peer's table (logged once per session)",
                    result.SuppressedV6Count, _peer);
            }
            else if (result.V6SuppressionReason == Ipv6SuppressionReason.MissingNextHop && !_v6SuppressedNoNextHopWarned)
            {
                _v6SuppressedNoNextHopWarned = true;
                _logger.LogWarning(
                    "Suppressing {Count} IPv6 routes to {Peer}: Bgp.NextHopIpv6 is not configured — set it to a global IPv6 address to advertise IPv6 routes (logged once per session)",
                    result.SuppressedV6Count, _peer);
            }
        }

        foreach (var drop in result.OversizeDrops)
        {
            _logger.LogError(
                "Composed UPDATE to {Peer} is {Size} bytes — over the {Max}-byte BGP maximum and unsplittable (attributes are constant per community group); dropping this group of {Count} prefix(es)",
                _peer, drop.FrameSize, BgpConstants.MaxMessageSize, drop.PrefixCount);
        }

        if (result.PrefixesSent > 0)
            _logger.LogInformation("UpdateSent {Count} routes to {Peer}", result.PrefixesSent, _peer);
    }

    private async Task SendEndOfRibAsync()
    {
        var count = await _protocol.SendEndOfRibAsync(_metrics.UpdateSent);
        if (count > 0)
            _logger.LogDebug("End-of-RIB sent to {Peer}", _peer);
        if (count > 1)
            _logger.LogDebug("End-of-RIB (IPv6/Unicast) sent to {Peer}", _peer);
    }

    private static List<Route> MergeDuplicatePrefixes(IReadOnlyList<Route> routes)
    {
        if (routes.Count <= 1) return routes as List<Route> ?? routes.ToList();

        var merged = new Dictionary<(UInt128 Prefix, byte Length, bool IsIpv4), Route>(routes.Count);
        foreach (var route in routes)
        {
            var key = (route.Prefix, route.PrefixLength, route.IsIpv4);
            if (merged.TryGetValue(key, out var existing))
            {
                var comms = existing.Communities.Concat(route.Communities).Distinct().OrderBy(c => c).ToArray();
                var large = existing.LargeCommunities.Concat(route.LargeCommunities).Distinct().ToArray();
                if (large.Length > 1)
                {
                    Array.Sort(large, static (a, b) =>
                    {
                        var cmp = a.Global.CompareTo(b.Global);
                        if (cmp != 0) return cmp;
                        cmp = a.Local1.CompareTo(b.Local1);
                        return cmp != 0 ? cmp : a.Local2.CompareTo(b.Local2);
                    });
                }
                merged[key] = new Route
                {
                    Prefix = existing.Prefix,
                    IsIpv4 = existing.IsIpv4,
                    PrefixLength = existing.PrefixLength,
                    NextHop = existing.NextHop,
                    AsPath = existing.AsPath,
                    Communities = comms,
                    LargeCommunities = large
                };
            }
            else
            {
                merged[key] = route;
            }
        }
        return [.. merged.Values];
    }

    private PeerConfig GetFilterPeerConfig()
    {
        var remoteAsn = RemoteAsn;
        var cached = _cachedFilterPeerConfig;
        if (cached is not null && cached.RemoteAsn == remoteAsn)
            return cached;

        cached = new PeerConfig
        {
            Address = _peerConfig.Address,
            RemoteAsn = remoteAsn,
            Description = _peerConfig.Description,
            Port = _peerConfig.Port
        };
        _cachedFilterPeerConfig = cached;
        return cached;
    }

    #endregion
}
