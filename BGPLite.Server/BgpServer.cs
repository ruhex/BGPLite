using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using BGPLite.Configuration;
using BGPLite.Protocol;
using BGPLite.Protocol.Transport;
using BGPLite.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using BGPLite.Contracts;

namespace BGPLite.Server;

public sealed class BgpServer : IHostedService, ISessionManager, IDisposable
{
    private readonly AppConfig _config;
    private readonly RouteTable _routeTable;
    private readonly IRouteFilter _routeFilter;
    private readonly BgpMetrics _metrics;
    private readonly ILogger<BgpServer> _logger;
    // The accept loop needs none of the session's dependencies for itself — it only forwards
    // them, and every forwarded one was optional. The factory owns them and requires them.
    private readonly IBgpSessionFactory _sessionFactory;
    // Keyed by the accepted TCP connection (remote IP + remote source port), NOT by remote IP
    // alone: per RFC 4271 §8.2.1 there is one session per TCP connection, so several distinct peers
    // arriving from the same source IP (different ephemeral source ports) must coexist as separate
    // entries; keying by IP only made them clobber each other.
    private readonly ConcurrentDictionary<SessionKey, BgpSession> _sessions = new();
    private readonly ConcurrentDictionary<SessionKey, Task> _sessionTasks = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationTokenSource _acceptSocketCts;
    // Per-source-IP accept throttle: bounds inbound-connect floods from a single IP. Disabled
    // (always-allow) when Bgp.MaxAcceptsPerIpPerMinute <= 0.
    private readonly IpAcceptThrottle _acceptThrottle;
    private int _acceptingConnections = 1;
    // Dispose test-and-set latch (0 = live, 1 = disposed) — see Dispose.
    private int _disposed;
    private Socket? _listener;
    // Per-peer TCP-MD5 (RFC 2385) shared keys, keyed by the peer's source IP (TCP keys the
    // connection by address, not by (IP, ASN) — peers sharing one source IP share the key).
    private readonly ConcurrentDictionary<IPAddress, byte[]> _md5Keys = new();
    private readonly object _md5Sync = new();
    private int _md5ListenerReady;
    internal Func<Socket?, IPAddress, byte[]?, bool>? Md5ApplyProbe { get; set; }
    private Task? _acceptTask;
    private PeriodicTimer? _statusTimer;
    private Task? _statusTask;
    // Pause before retrying after a failed accept — see the catch in AcceptLoopAsync.
    private static readonly TimeSpan AcceptFailureBackoff = TimeSpan.FromMilliseconds(500);

    public BgpMetrics Metrics => _metrics;
    public RouteTable Routes => _routeTable;

    /// <summary>Test seam: the port <see cref="StartAsync"/> binds. Production stays on
    /// <c>BgpConstants.BgpPort</c>; tests bind an ephemeral high port (179 needs root and would
    /// collide with a real daemon).</summary>
    internal int ListenPort { get; set; } = BgpConstants.BgpPort;

    /// <summary>Test seam: invoked on the freshly accepted socket inside the accept window —
    /// between <c>AcceptAsync</c> returning and ownership transferring to the session — so tests
    /// can force a throw exactly where the socket-must-never-leak invariant lives. Null (never
    /// invoked) in production.</summary>
    internal Action<Socket>? AcceptWindowProbe { get; set; }
    internal Func<TimeSpan, CancellationToken, Task>? AcceptBackoffProbe { get; set; }

    public BgpServer(
        AppConfig config,
        RouteTable routeTable,
        IRouteFilter routeFilter,
        BgpMetrics metrics,
        IBgpSessionFactory sessionFactory,
        ILogger<BgpServer> logger)
    {
        _config = config;
        _routeTable = routeTable;
        _routeFilter = routeFilter;
        _metrics = metrics;
        _sessionFactory = sessionFactory;
        _logger = logger;
        _acceptSocketCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _acceptThrottle = new IpAcceptThrottle(config.Bgp.MaxAcceptsPerIpPerMinute);
    }

    /// <summary>Binds the listener, arms persisted MD5 keys before Listen, and starts the accept and status loops.</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Prefer the dual-mode IPv6 listener — it accepts both IPv6 peers and IPv4 peers (the
        // kernel surfaces the latter as IPv4-mapped addresses, normalized in AcceptLoopAsync).
        // DualMode must be set before Bind. On hosts with IPv6 disabled we fall back to an IPv4
        // listener instead of refusing to start: serving IPv4-only beats not serving at all, and
        // the capability difference is announced loudly.
        var useDualMode = Socket.OSSupportsIPv6;
        if (useDualMode)
        {
            _listener = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            _listener.DualMode = true;
            _listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Bind(new IPEndPoint(IPAddress.IPv6Any, ListenPort));
        }
        else
        {
            _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Bind(new IPEndPoint(IPAddress.Any, ListenPort));
            _logger.LogWarning("IPv6 is not available on this host — serving IPv4 peers only");
        }
        // Apply every pre-start key after Bind but before Listen, so no unauthenticated SYN can
        // enter the accept queue. The ready flag is deliberately false until every key succeeded.
        lock (_md5Sync)
        {
            foreach (var (peer, key) in _md5Keys)
                if (!ApplyMd5(_listener, peer, key))
                    throw new InvalidOperationException(
                        $"TCP-MD5 could not arm the persisted key for peer {peer}; startup aborted.");
            Volatile.Write(ref _md5ListenerReady, 1);
        }

        // After a restart every peer reconnects at once; a backlog of 16 dropped SYNs and pushed
        // peers into their own retry backoff, stretching reconvergence for no benefit. A few
        // hundred pending accepts costs nothing on a route-server host.
        _listener.Listen(512);

        _logger.LogInformation("BGP server listening on {Address}:{Port}", useDualMode ? "[::]" : "0.0.0.0", ListenPort);
        _logger.LogInformation("Local ASN={Asn}, RouterId={RouterId}", _config.Bgp.Asn, _config.Bgp.RouterId);

        _acceptTask = AcceptLoopAsync(_cts.Token);

        _statusTimer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        _statusTask = LogStatusLoopAsync(_cts.Token);

        return Task.CompletedTask;
    }

    /// <summary>Stops accepts, applies the configured graceful-close policy, and releases sessions and background loops.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("BGP server shutting down");

        // Stop accepting new connections before we snapshot/mark the current sessions.
        // Otherwise a connection that sneaks in between the GR mark loop and _cts.Cancel()
        // can miss SilentClose and later emit a protocol-incorrect Cease.
        Volatile.Write(ref _acceptingConnections, 0);
        Volatile.Write(ref _md5ListenerReady, 0);

        // On macOS, interrupt and join the managed accept BEFORE closing its listener. Other
        // platforms retain the native close-to-interrupt behavior.
        if (OperatingSystem.IsMacOS())
        {
            _acceptSocketCts.Cancel();
            if (_acceptTask is not null)
            {
                try { await _acceptTask.WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { /* host grace elapsed — proceed to force teardown */ }
                catch { }
            }
        }

        if (_listener is not null)
        {
            _listener.Close();
        }

        // The host's shutdown token bounds how long each step blocks — a stuck peer (TCP receive
        // window full → WriteAsync blocks on the send buffer) must not pin StopAsync past the host's
        // grace. WaitAsync propagates the cancellation as OperationCanceledException; on
        // cancel we abandon the pending step and move on to force-disposing the sessions below.
        if (!OperatingSystem.IsMacOS() && _acceptTask is not null)
        {
            try { await _acceptTask.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { /* host grace elapsed — proceed to force teardown */ }
            catch { }
        }

        // Shutdown teardown, gated on the GracefulRestart config. With GR disabled every established
        // session gets a Cease (RFC 4271 §6.7) — peers tear down cleanly instead of waiting on the
        // hold timer. With GR enabled the TCP connection is dropped without a NOTIFICATION: the GR
        // capability is not advertised (D6), so no peer retains our routes across the restart either
        // way (RFC 4724 §5) — this is a teardown style, not route retention. Must run BEFORE
        // _cts.Cancel() tears the sessions down: the sessions' RunAsync finally-blocks would
        // otherwise see no teardown reason (None) and emit a best-effort Cease.
        // MarkSilentClose latches SilentClose and cancels each session's own CTS so the read/keepalive
        // loops stop promptly, then _cts.Cancel() handles the accept loop and anything still pending.
        if (_config.Bgp.GracefulRestart)
        {
            foreach (var session in _sessions.Values)
                session.MarkSilentClose();
        }
        else
        {
            var ceases = _sessions.Values
                .Where(s => s.IsEstablished)
                .Select(s => s.NotifyCeaseAsync(cancellationToken))
                .ToArray();
            if (ceases.Length > 0)
            {
                try { await Task.WhenAll(ceases).WaitAsync(cancellationToken); }
                catch (OperationCanceledException) { /* host grace elapsed — proceed to force teardown */ }
                catch { }
            }
        }

        _cts.Cancel();

        // Drain running session tasks boundedly before disposing sessions so RunAsync finally blocks
        // (OnClosedAsync, RemoveSessionIfOwner) do not race synchronous session disposal.
        var runningTasks = _sessionTasks.Values.ToArray();
        if (runningTasks.Length > 0)
        {
            try { await Task.WhenAll(runningTasks).WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { /* host grace elapsed — proceed to force teardown */ }
            catch { }
        }

        // Always dispose the sessions even if a Cease or drain step was cancelled above — the socket
        // close is the ultimate signal to the peer and releases FDs/timers/tasks so the process can exit.
        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }
        _sessions.Clear();
        _sessionTasks.Clear();

        _statusTimer?.Dispose();
        if (_statusTask is not null)
        {
            try { await _statusTask.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { /* host grace elapsed */ }
            catch { }
        }
    }

    /// <inheritdoc cref="ISessionManager.SetPeerMd5Key" />
    public void SetPeerMd5Key(string peerIp, string? password)
    {
        // Opt-in per peer — a password enables RFC 2385 enforcement for the peer's source IP;
        // clearing it returns the peer to plain TCP. A password on a platform WITHOUT TCP-MD5
        // is a configuration error, not a runtime degradation: fail loud instead of storing a
        // key nobody will ever verify (the control plane's tcpMd5 flag must mean "armed").
        if (!IPAddress.TryParse(peerIp, out var address))
        {
            _logger.LogWarning("TCP-MD5: ignoring unparseable peer IP '{PeerIp}'", peerIp);
            return;
        }

        // A key update is one synchronous dictionary + kernel transaction. The same lock also
        // covers startup application before Listen, so a competing mutation cannot interleave.
        lock (_md5Sync)
        {
            if (string.IsNullOrEmpty(password))
            {
                if (!_md5Keys.ContainsKey(address))
                    return;
                if (!ApplyMd5(_listener, address, key: null))
                    throw new InvalidOperationException(
                        $"TCP-MD5 could not clear the key for peer {peerIp}; the previous key remains configured.");
                if (_md5Keys.TryRemove(address, out var removedKey))
                    CryptographicOperations.ZeroMemory(removedKey);
                return;
            }

            if (!TcpMd5.IsValidPassword(password))
            {
                _logger.LogWarning("TCP-MD5: rejecting a password with an invalid length (must be 1..{Max} UTF-8 bytes)", TcpMd5.PasswordMaxBytes);
                return;
            }

            if (!TcpMd5.IsSupported)
                throw new PlatformNotSupportedException(
                    $"TCP-MD5 (RFC 2385) cannot be armed on this platform — it is Linux-only. " +
                    $"Remove Md5Password for peer {peerIp} or run the server on Linux.");

            var key = TcpMd5.KeyBytes(password);
            if (!ApplyMd5(_listener, address, key))
            {
                CryptographicOperations.ZeroMemory(key);
                throw new InvalidOperationException(
                    $"TCP-MD5 (RFC 2385) could not be armed for peer {peerIp} — the kernel refused the key. " +
                    $"Remove Md5Password for that peer or run on a kernel with TCP-MD5 support.");
            }
            if (_md5Keys.TryGetValue(address, out var previousKey))
                CryptographicOperations.ZeroMemory(previousKey);
            _md5Keys[address] = key;
        }
    }

    /// <inheritdoc cref="ISessionManager.IsPeerMd5Armed" />
    public bool IsPeerMd5Armed(string peerIp, string? password)
    {
        if (Volatile.Read(ref _md5ListenerReady) == 0 || string.IsNullOrEmpty(password)
            || !IPAddress.TryParse(peerIp, out var address))
            return false;
        var candidate = TcpMd5.KeyBytes(password);
        try
        {
            lock (_md5Sync)
            {
                return _md5Keys.TryGetValue(address, out var armed)
                    && CryptographicOperations.FixedTimeEquals(armed, candidate);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(candidate);
        }
    }

    /// <summary>
    /// Arms or clears the kernel TCP-MD5 key for one peer on <paramref name="socket"/>.
    /// Returns false when the kernel refused the operation so callers can preserve the previous
    /// state. Clearing an already absent key (ENOENT) succeeds without changing kernel state.
    /// </summary>
    private bool ApplyMd5(Socket? socket, IPAddress peer, byte[]? key)
    {
        try
        {
            if (Md5ApplyProbe is { } probe)
                return probe(socket, peer, key);
            // Before StartAsync this records the desired key only; IsPeerMd5Armed stays false until
            // StartAsync applies every key successfully before Listen.
            if (socket is null)
                return true;
            var wire = Md5WireAddress(socket.AddressFamily, peer);
            if (key is null)
                TcpMd5.Clear(socket, wire);
            else
                TcpMd5.Apply(socket, wire, key);
            return true;
        }
        catch (SocketException ex) when (key is null && ex.ErrorCode == 2)
        {
            // Linux reports ENOENT when the key is already absent: clearing is idempotent.
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "TCP-MD5: could not {Verb} the key for {Peer} on this platform — the previous key state remains unchanged (kernel TCP-MD5 unavailable; RFC 2385 arming is Linux-only)",
                key is null ? "clear" : "set", peer);
            return false;
        }
    }

    /// <summary>
    /// Normalizes the remote address of an accepted connection for identity/lookup use — the
    /// session key, the PeerStore string address, the accept throttle and the MD5 key table all
    /// key on the plain form. A dual-mode listener surfaces IPv4 peers as IPv4-mapped IPv6
    /// (<c>::ffff:a.b.c.d</c>); configured peers are plain IPv4, so the mapped form would break
    /// every lookup. internal static for unit tests.
    /// </summary>
    internal static IPAddress NormalizeAcceptedAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>
    /// The address form a TCP-MD5 key must be stored under on <paramref name="socketFamily"/>.
    /// The kernel resolves the key through the socket's own parse path, which demands the
    /// SOCKET's family in the sockaddr: on Linux an IPv6 socket's
    /// <c>tcp_v6_parse_md5_keys</c> rejects an AF_INET entry (EINVAL) but accepts the
    /// IPv4-mapped form (<c>ipv6_addr_v4mapped</c>, prefixlen 32) — so an IPv4 peer maps to
    /// <c>::ffff:a.b.c.d</c> on a v6 (dual-mode) socket. A v4 socket and real v6 peers pass
    /// through unchanged. Pure; internal static for unit tests.
    /// </summary>
    internal static IPAddress Md5WireAddress(AddressFamily socketFamily, IPAddress peer) =>
        socketFamily == AddressFamily.InterNetworkV6 && peer.AddressFamily == AddressFamily.InterNetwork
            ? peer.MapToIPv6()
            : peer;

    /// <summary>Accepts connections with bounded listener retries, per-source throttling, and explicit socket ownership transfer.</summary>
    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket? socket;
            try
            {
                socket = await AcceptSocketAsync(cancellationToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _acceptingConnections) == 0)
                    break;
                _logger.LogError(ex, "Error accepting connection");
                // Listener/resource failures such as EMFILE need a bounded retry rate.
                try
                {
                    if (AcceptBackoffProbe is { } backoff)
                        await backoff(AcceptFailureBackoff, cancellationToken);
                    else
                        await Task.Delay(AcceptFailureBackoff, cancellationToken);
                }
                catch (OperationCanceledException) { break; }
                continue;
            }

            // Until the session takes ownership, EVERY exit from this block must dispose the FD.
            var sessionOwnsSocket = false;
            try
            {
                AcceptWindowProbe?.Invoke(socket);
                var remoteEndpoint = (IPEndPoint)socket.RemoteEndPoint!;
                // Normalize BEFORE anything keys on the address (session key, PeerStore, throttle
                // and MD5 table all key on the plain IPv4 form); the raw address stays the MD5
                // wire form — see Md5WireAddress for why it must NOT be normalized there.
                var address = NormalizeAcceptedAddress(remoteEndpoint.Address);
                // Session identity = the accepted TCP connection (remote IP + remote source port),
                // so peers sharing a source IP on different source ports get distinct slots and
                // coexist (RFC 4271 §8.2.1). peerAddress stays the IP-only form for the PeerStore,
                // which is still keyed by IP.
                var key = new SessionKey(address, remoteEndpoint.Port);
                var peerAddress = address.ToString();

                // Per-source-IP accept throttle: if this IP has already exceeded
                // MaxAcceptsPerIpPerMinute within the rolling 60s window, close the just-accepted
                // socket immediately WITHOUT spawning a session — no FD/task/session pinned. The
                // loop continues rather than breaks: this is a per-IP limit, not a server-wide
                // stop. Disabled when the limit is 0.
                if (!_acceptThrottle.TryAccept(peerAddress))
                {
                    _logger.LogWarning(
                        "Accept throttle: closing connection from {Peer} (over {Limit} accepts/min)",
                        peerAddress, _config.Bgp.MaxAcceptsPerIpPerMinute);
                    // No owner: the finally at the end of this block disposes the socket
                    // before the loop moves on.
                    continue;
                }

                _logger.LogInformation("Incoming connection from {Peer} ({Key})", peerAddress, key);

                // The transport seam: SocketBgpConnection owns the socket and enforces the
                // per-send budget, so BgpSession never touches the Socket directly.
                var peerConfig = new PeerConfig { Address = peerAddress, Port = remoteEndpoint.Port };

                // The accepted socket inherits the listener's TCP-MD5 key on Linux; re-apply
                // for the known peer so enforcement does not depend on inheritance semantics.
                // The lookup keys on the normalized address (the table is keyed by the configured
                // form); ApplyMd5 re-maps to the socket's wire form itself.
                lock (_md5Sync)
                {
                    if (_md5Keys.TryGetValue(address, out var md5Key))
                        ApplyMd5(socket, remoteEndpoint.Address, md5Key);
                }

                var session = _sessionFactory.Create(new SocketBgpConnection(socket), peerConfig);
                // Ownership transfers HERE: from this point the socket's disposal path is
                // session.Dispose() (shutdown, the pre-registration checks below and
                // RunSessionAsync's finally all go through it), so the accept-window finally
                // must not touch the socket again.
                sessionOwnsSocket = true;

                if (Volatile.Read(ref _acceptingConnections) == 0)
                {
                    session.Dispose();
                    break;
                }

                // Register under the connection key. Two distinct peers from the same source IP
                // have distinct (IP, port) keys, so they coexist instead of replacing each other.
                // A key collision now only happens for a genuine duplicate of the SAME connection —
                // e.g. the OS reusing a source port on reconnect while the old entry has not been
                // cleaned up — which is exactly the "silently close the stale one and swap" case the
                // CAS below handles. No max-active cap is enforced at accept, so the simple swap is
                // safe.
                //
                // Replacement policy: the old session must actually stop, not just be told to Cease.
                // MarkSilentClose latches SilentClose (so the old RunAsync finally emits no
                // NOTIFICATION — RFC 4724 §4 / §8.1) AND cancels the old CTS so the loops unwind
                // promptly. No Cease is sent on replacement: a Cease to the old socket is noise
                // to a peer that reconnects at once. The peer sees a TCP close instead.
                //
                // TryUpdate is an atomic CAS, so two concurrent accept threads for the same key
                // cannot both install their session; a lost race retries from the top.
                var sessionRegistered = _sessions.TryAdd(key, session);
                if (!sessionRegistered)
                {
                    while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _acceptingConnections) != 0)
                    {
                        if (_sessions.TryGetValue(key, out var existing))
                        {
                            if (_sessions.TryUpdate(key, session, existing))
                            {
                                _logger.LogInformation("Replacing existing session for {Key}", key);
                                existing.MarkSilentClose();
                                sessionRegistered = true;
                                break;
                            }
                        }
                        else
                        {
                            if (_sessions.TryAdd(key, session))
                            {
                                sessionRegistered = true;
                                break;
                            }
                        }
                    }

                    if (!sessionRegistered)
                    {
                        session.Dispose();
                        break;
                    }
                }

                if (sessionRegistered)
                {
                    var runTask = RunSessionAsync(key, session, cancellationToken);
                    _sessionTasks[key] = runTask;
                    _ = runTask.ContinueWith(
                        static (t, state) =>
                        {
                            var (tasks, k) = ((ConcurrentDictionary<SessionKey, Task>, SessionKey))state!;
                            ((ICollection<KeyValuePair<SessionKey, Task>>)tasks).Remove(new KeyValuePair<SessionKey, Task>(k, t));
                        },
                        (_sessionTasks, key),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _acceptingConnections) == 0)
                    break;
                // A bad accepted socket/factory result is isolated to this connection. Unlike a
                // listener/resource failure, it must not delay the next unrelated accept.
                _logger.LogWarning(ex, "Error handling accepted connection; closing only this socket");
            }
            finally
            {
                // The accept-window safety net: any throw (or break/continue) between AcceptAsync
                // and the ownership transfer above lands here, so the FD is released instead of
                // waiting for the finalizer. Socket.Dispose is idempotent, but the flag keeps a
                // session-owned socket on its own disposal path.
                if (socket is not null && !sessionOwnsSocket)
                    socket.Dispose();
            }
        }
    }

    /// <summary>Uses native async accept normally and a cancellation-aware managed accept loop on macOS.</summary>
    private async Task<Socket> AcceptSocketAsync(CancellationToken cancellationToken)
    {
        // Darwin's async socket engine can materialize a zero-length RST endpoint on its callback
        // thread. Polling and accepting on a managed task contains that failure and lets StopAsync
        // interrupt the operation before closing the listener.
        if (OperatingSystem.IsMacOS())
            return await Task.Run(AcceptSocketOnMac, _acceptSocketCts.Token);
        return await _listener!.AcceptAsync(cancellationToken);
    }

    /// <summary>Polls for a readable listener and accepts on a managed thread with cooperative shutdown cancellation.</summary>
    private Socket AcceptSocketOnMac()
    {
        while (true)
        {
            _acceptSocketCts.Token.ThrowIfCancellationRequested();
            if (_listener!.Poll(100_000, SelectMode.SelectRead))
                return _listener.Accept();
        }
    }

    /// <summary>Runs one session and removes only its own registration before deterministic disposal.</summary>
    private async Task RunSessionAsync(SessionKey key, BgpSession session, CancellationToken cancellationToken)
    {
        try
        {
            await session.RunAsync(cancellationToken);
        }
        finally
        {
            // Atomically remove our registration ONLY if we are still the current session for this
            // connection key. The previous TryGetValue + TryRemove was not atomic: a racing re-accept
            // could install a newer session between those two calls, and our TryRemove would then
            // erase the newer session from the dictionary. ConcurrentDictionary has no public
            // TryRemove(key, expectedValue), but its explicit ICollection<KeyValuePair<TKey,TValue>>
            // implementation removes the pair only when both key AND value match — an atomic
            // compare-and-remove. So a newer session installed after our exit is left untouched.
            RemoveSessionIfOwner(key, session);
            session.Dispose();
        }
    }

    /// <summary>Reports whether a matching live session for the peer identity is currently Established.</summary>
    public bool IsPeerEstablished(string peerIp, uint asn) =>
        IPAddress.TryParse(peerIp, out var ip)
        && _sessions.Any(kvp =>
            kvp.Key.Address.Equals(ip)
            && kvp.Value.IsEstablished
            && kvp.Value.RemoteAsn == asn);

    /// <summary>
    /// Atomically removes <paramref name="session"/> from <see cref="_sessions"/> only if it is
    /// still the registered session for <paramref name="key"/> — compare-and-remove via the
    /// explicit <see cref="ICollection{T}"/>.Remove, which removes the pair only when both key
    /// and value match.
    /// </summary>
    private void RemoveSessionIfOwner(SessionKey key, BgpSession session)
    {
        var removed = ((ICollection<KeyValuePair<SessionKey, BgpSession>>)_sessions)
            .Remove(new KeyValuePair<SessionKey, BgpSession>(key, session));
        if (removed)
            _logger.LogDebug("Removed session for {Key} (we owned it)", key);
        else
            _logger.LogDebug("Did not remove session for {Key} (replaced by a newer session)", key);
    }

    private async Task LogStatusLoopAsync(CancellationToken cancellationToken)
    {
        while (await _statusTimer!.WaitForNextTickAsync(cancellationToken))
        {
            var peers = string.Join(", ", _sessions.Keys);
            _logger.LogInformation("Active sessions: {Count} [{Peers}]", _sessions.Count, peers);
        }
    }

    public async Task RefreshPeerAsync(string peerIp, uint asn)
    {
        // Filter by BOTH IP and ASN so a refresh for one peer on a shared IP (NAT/VPN) does not
        // refresh sibling sessions with a different ASN.
        if (!IPAddress.TryParse(peerIp, out var ip))
        {
            _logger.LogWarning("RefreshPeer: invalid IP {Ip}", peerIp);
            return;
        }

        var sessions = _sessions
            .Where(kvp => kvp.Key.Address.Equals(ip) && kvp.Value.RemoteAsn == asn)
            .Select(kvp => kvp.Value)
            .ToList();

        if (sessions.Count == 0)
        {
            _logger.LogWarning("RefreshPeer: no session for {Ip} AS{Asn} (active: [{Peers}])",
                peerIp, asn, string.Join(", ", _sessions.Keys));
            return;
        }

        var established = sessions.Where(s => s.IsEstablished).ToList();
        if (established.Count == 0)
        {
            _logger.LogWarning("RefreshPeer: session(s) for {Ip} not established (states=[{States}])",
                peerIp, string.Join(", ", sessions.Select(s => s.State)));
            return;
        }

        foreach (var session in established)
            await session.RefreshRoutesAsync();
    }

    public async Task TerminatePeerAsync(string peerIp, uint asn, CancellationToken ct = default)
    {
        // Same (ip, asn) matching as RefreshPeerAsync: a NAT/shared-IP sibling session with
        // a different ASN must survive a peer deletion.
        if (!IPAddress.TryParse(peerIp, out var ip))
        {
            _logger.LogWarning("TerminatePeer: invalid IP {Ip}", peerIp);
            return;
        }

        var sessions = _sessions
            .Where(kvp => kvp.Key.Address.Equals(ip) && kvp.Value.RemoteAsn == asn)
            .Select(kvp => kvp.Value)
            .ToList();

        if (sessions.Count == 0)
            return;

        _logger.LogInformation("Terminating {Count} session(s) for {Ip} AS{Asn} (peer deleted)",
            sessions.Count, peerIp, asn);
        await TerminateSessionsAsync(sessions, ct);
    }

    /// <inheritdoc cref="ISessionManager.TerminatePeerByIpAsync" />
    public async Task TerminatePeerByIpAsync(string peerIp, CancellationToken ct = default)
    {
        if (!IPAddress.TryParse(peerIp, out var ip))
        {
            _logger.LogWarning("TerminatePeerByIp: invalid IP {Ip}", peerIp);
            return;
        }

        var sessions = _sessions
            .Where(kvp => kvp.Key.Address.Equals(ip))
            .Select(kvp => kvp.Value)
            .ToList();

        if (sessions.Count == 0)
            return;

        _logger.LogInformation("Terminating {Count} session(s) from {Ip} (IP-only match — the deleted peer row carries no ASN)",
            sessions.Count, peerIp);
        await TerminateSessionsAsync(sessions, ct);
    }

    /// <summary>
    /// The teardown core, split out so tests can drive real sessions without a live BgpServer
    /// (sessions enter <see cref="_sessions"/> only through the accept loop, which binds port 179).
    /// Established sessions get exactly one Cease (Administrative Reset) — NotifyCeaseAsync
    /// CAS-latches the teardown reason, so the session's own finally-block cannot double-send —
    /// and then every session is disposed. The dictionary is left alone: RunSessionAsync's
    /// compare-and-remove unwinds each entry, exactly like session replacement. Unlike StopAsync,
    /// the Cease is sent even when Graceful Restart is enabled: a deleted peer is a permanent
    /// removal, not a restart we will return from, so the Cease states that explicitly (D16).
    /// </summary>
    internal static async Task TerminateSessionsAsync(IReadOnlyList<BgpSession> sessions, CancellationToken ct)
    {
        foreach (var session in sessions.Where(s => s.IsEstablished))
            await session.NotifyCeaseAsync(ct);   // best-effort: swallows send/IO failures internally

        foreach (var session in sessions)
            session.Dispose();
    }

    public List<string> GetActivePeerIps() =>
        _sessions.Where(kvp => kvp.Value.IsEstablished)
                 .Select(kvp => kvp.Key.Address.ToString())
                 .Distinct()
                 .ToList();

    /// <summary>
    /// Returns the actual advertised prefix count (post-aggregation, post-dedup) for the given
    /// peer (Ip, Asn), or 0 if no session is established.
    /// </summary>
    public int GetAdvertisedPrefixCount(string peerIp, uint asn)
    {
        if (!IPAddress.TryParse(peerIp, out var ip)) return 0;
        return _sessions
            .Where(kvp => kvp.Key.Address.Equals(ip) && kvp.Value.RemoteAsn == asn && kvp.Value.IsEstablished)
            .Select(kvp => kvp.Value.AdvertisedPrefixCount)
            .FirstOrDefault();
    }

    /// <summary>Refreshes ALL established sessions concurrently — used by the auto-refresh timer
    /// and the onSourceChanged convergence callback. Sessions refresh in parallel so a single slow
    /// peer (TCP receive window full → WriteAsync blocks) can't stall the rest.</summary>
    public async Task RefreshAllEstablishedAsync()
    {
        var established = _sessions.Values.Where(s => s.IsEstablished).ToList();
        if (established.Count == 0) return;

        _logger.LogInformation("Auto-refresh: refreshing {Count} established sessions", established.Count);
        var failures = 0;
        // Parallel: each session refreshes independently. Per-session try/catch keeps one failure
        // from faulting the aggregate — collected here for the summary log.
        var tasks = established.Select(async session =>
        {
            try { await session.RefreshRoutesAsync(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref failures);
                _logger.LogWarning(ex, "Auto-refresh: failed to refresh session {Peer}", session.Peer);
            }
        }).ToArray();
        await Task.WhenAll(tasks);
        if (failures > 0)
            _logger.LogWarning("Auto-refresh: {Failed}/{Total} sessions failed to refresh", failures, established.Count);
    }

    /// <summary>
    /// Refreshes only those established sessions whose configured subscriptions (or default/RU
    /// fallback) intersect <paramref name="changedSources"/>. Falls back to
    /// <see cref="RefreshAllEstablishedAsync"/> when the source set is empty or includes a
    /// catalog-wide structural change.
    /// </summary>
    public async Task RefreshPeersUsingSourcesAsync(IReadOnlyCollection<string> changedSources)
    {
        if (changedSources is null || changedSources.Count == 0 || changedSources.Contains("__catalog__"))
        {
            await RefreshAllEstablishedAsync();
            return;
        }

        var established = _sessions.Values.Where(s => s.IsEstablished).ToList();
        if (established.Count == 0) return;

        var changedSet = new HashSet<string>(changedSources, StringComparer.Ordinal);
        var defaultSource = _config.DefaultPrefixSource;
        var legacyCountryLists = (_config.RipeStat?.AsnLists ?? [])
            .Where(l => l.Asns.Count == 0 && l.Country is not null)
            .Select(l => l.Name)
            .ToHashSet(StringComparer.Ordinal);
        var affected = 0;
        var failures = 0;

        var tasks = established.Select(async session =>
        {
            try
            {
                if (!await session.IsAffectedBySourcesAsync(changedSet, defaultSource, legacyCountryLists))
                    return;
                Interlocked.Increment(ref affected);
                await session.RefreshRoutesAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref failures);
                _logger.LogWarning(ex, "Auto-refresh: failed to refresh session {Peer}", session.Peer);
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        if (affected > 0)
            _logger.LogInformation(
                "Auto-refresh: refreshed {Affected}/{Total} established session(s) for changed source(s) [{Sources}]",
                affected, established.Count, string.Join(", ", changedSet));
        if (failures > 0)
            _logger.LogWarning("Auto-refresh: {Failed}/{Total} sessions failed to refresh", failures, affected);
    }

    /// <summary>
    /// Idempotent — a second call is a no-op, not a double-release. The composition root registers
    /// this one instance under three descriptors (the <c>BgpServer</c> singleton, the hosted
    /// service, and <c>ISessionManager</c>), and <c>ServiceProviderEngineScope.CaptureDisposable</c>
    /// does not de-duplicate, so MS.DI captures it once per descriptor and disposes it that many
    /// times. <c>StopAsync</c> cancels but never disposes <c>_cts</c>, so the first call always
    /// succeeded and the second threw <see cref="ObjectDisposedException"/> out of
    /// <c>_cts.Cancel()</c>. The provider walks its disposables in reverse with no per-item
    /// try/catch, so that throw skipped every disposable captured earlier — in this composition the
    /// logging stack (the console logger provider, the <c>LoggerFactory</c>, the options monitors)
    /// and the HTTP plumbing (the meter factory and the Polly resilience registries) — and escaped
    /// <c>host.RunAsync()</c>. Every clean shutdown (SIGTERM in Docker, Ctrl-C locally) therefore
    /// ended in a stack trace and a non-zero exit instead of a clean stop, losing the buffered
    /// shutdown logs with it. Same guard, same reason as <c>ManagementApi.Dispose</c> (#141) and
    /// <c>BgpSession.Dispose</c>.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        Volatile.Write(ref _acceptingConnections, 0);
        Volatile.Write(ref _md5ListenerReady, 0);
        _acceptSocketCts.Cancel();
        _listener?.Close();
        _cts.Cancel();
        _acceptSocketCts.Dispose();
        _cts.Dispose();  // StopAsync's graceful path doesn't reach here — dispose explicitly
        _statusTimer?.Dispose();  // the abort path never runs StopAsync — don't leak the timer to GC
        foreach (var session in _sessions.Values)
            session.Dispose();
        lock (_md5Sync)
        {
            foreach (var key in _md5Keys.Values)
                CryptographicOperations.ZeroMemory(key);
            _md5Keys.Clear();
        }
    }
}
