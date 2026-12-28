using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;
using System.Text;
using System.Threading.RateLimiting;
using System.Text.Json;
using System.Text.Json.Serialization;
using BGPLite.Api.Entities;
using BGPLite.Configuration;
using BGPLite.Protocol;
using BGPLite.Protocol.Transport;
using BGPLite.Providers;
using BGPLite.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using BGPLite.Contracts;

namespace BGPLite.Api;

public sealed class ManagementApi : IHostedService, IDisposable
{
    private readonly PeerStore _store;
    private readonly RouteTable _routeTable;
    // Hot-reloadable derived state: these four fields are swapped atomically by ApplyConfig
    // via Interlocked.Exchange while the listener keeps running. Reads on the request path capture
    // them into locals (Volatile.Read) so a reload mid-request cannot observe a half-swapped set.
    private AppConfig _config;
    private IReadOnlyList<IPNetwork> _trustedProxyNetworks;
    private ClientIpRateLimiter? _rateLimiter;
    private ConcurrencyLimiter? _concurrencyLimiter;
    // Limiters swapped out by ApplyConfig, disposed in StopAsync/Dispose after in-flight
    // requests have drained — a retired TokenBucketRateLimiter with AutoReplenishment roots a
    // replenish Timer that GC never collects, so "let GC handle it" leaked one timer per reload.
    private readonly List<IDisposable> _retiredLimiters = [];
    private IReadOnlyList<string>? _corsAllowedOrigins;
    // X-Real-IP is attacker-controllable behind a proxy that passes the header through
    // unmodified, so it is consulted only when the operator opts in via Api.TrustXRealIp.
    // 0/1 (not bool) so ApplyConfig can swap it with Interlocked.Exchange like the fields above.
    private int _trustXRealIp;
    // Fires once when a trusted proxy yields no usable forwarding header — all its clients
    // then share one identity (rate-limit bucket + /api/me data), which operators should see.
    private int _warnedProxyWithoutClientIp;
    // The body-size cap is read on every mutating request (ReadBodyAsync) — swapped
    // atomically so a reload applies to subsequent requests instead of requiring a restart.
    private long _maxRequestBodyBytes;
    private readonly BgpMetrics _metrics;
    // Required, not optional. Each of these was a silent feature switch: without
    // _sessionManager a peer edited in the UI was persisted but never pushed to its live session,
    // and without _prefixService the prefix views reported zero instead of failing.
    private readonly IPrefixService _prefixService;
    private readonly IPrefixSourceService _prefixSources;
    private readonly ISessionManager _sessionManager;
    // Serializes each complete DB → credential-resolution → kernel mutation, including rollback.
    // A single low-volume management gate avoids unbounded per-IP lock retention.
    private readonly SemaphoreSlim _md5MutationGate = new(1, 1);
    private readonly IPrefixExportService _prefixExport;
    private readonly ILogger<ManagementApi> _logger;
    private readonly int _port;
    private readonly string _listenAddress;  // bind address — loopback by default

    /// <summary>
    /// Default in-flight cap for accepted-but-not-yet-completed requests. The global
    /// concurrency limiter is opt-in; without this bound a connection burst spawns unbounded
    /// fire-and-forget tasks, each potentially doing DB work or RIPEstat fetches. Backpressure
    /// is applied in the accept loop: at capacity it waits for a slot instead of spawning.
    /// </summary>
    private const int DefaultInflightCap = 64;
    private readonly SemaphoreSlim _inflightCap = new(DefaultInflightCap);
    /// <summary>
    /// Wall-clock budget for the GET endpoints that can trigger external fetches
    /// (<c>/api/asn-lists</c>, <c>/api/peers/&#123;id&#125;/prefixes</c>). A cold RIPEstat fetch is
    /// minutes-scale per ASN (180s timeout × retries), so N such GETs used to monopolize the
    /// global in-flight cap and starve every other route for minutes. On expiry the handlers serve
    /// their PARTIAL result with a warning; shutdown still propagates. internal settable for tests.
    /// </summary>
    internal TimeSpan ExternalFetchBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Ceiling on waiting for ONE count of <c>GET /api/asn-lists</c> whose load is still outstanding
    /// (a cold source, a load the seeding or a session build is performing). Long enough for a load
    /// in flight to land, short enough that a hanging upstream cannot hold the response for the
    /// whole <see cref="ExternalFetchBudget"/>. Distinct from the budget on purpose: the budget
    /// bounds the request, this bounds each count inside it. internal settable for tests.
    /// </summary>
    internal TimeSpan PerCountWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a source whose count missed <see cref="PerCountWait"/> is reported as unavailable
    /// without another attempt. Without it every request would pay the slice again for as long as
    /// the upstream hangs. Bounded by the configured source names. internal settable for tests.
    /// </summary>
    internal TimeSpan PerCountRetryAfter { get; set; } = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, long> _countRetryAt = new();   // Environment.TickCount64 (ms)

    /// <summary>
    /// Single creation point for the external-fetch budget: a wall-clock deadline
    /// (<see cref="ExternalFetchBudget"/>) linked to shutdown, so one cold upstream fetch
    /// (the minutes-scale timeout×retries chain above) cannot pin a request and its in-flight
    /// slot. The degradation contract lives with it: budget expiry surfaces as an
    /// OperationCanceledException while <c>_shutdownCts</c> is NOT cancelled (catch filters read
    /// <c>when (!_shutdownCts.IsCancellationRequested)</c>), and a shutdown OCE always propagates.
    /// Each endpoint then degrades to whatever its response shape allows — a stable 503 for
    /// peer-prefix export (never a partial route filter) or an explicit partial-count result for
    /// asn-lists. Hand-rolling a second linked source is exactly how this budget kept
    /// regressing endpoint-by-endpoint; a source-scan test pins the one call site.
    /// </summary>
    private CancellationTokenSource CreateExternalFetchBudget()
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        budget.CancelAfter(ExternalFetchBudget);
        return budget;
    }

    // Bounds for peer-supplied custom sources — generous ceilings that only reject abuse
    // (repeated POSTs growing the DB without limit; megabyte-scale names/URLs in logs and rows).
    internal const int MaxSourceNameLength = 200;
    internal const int MaxSourceUrlLength = 2048;
    internal const int MaxSourcesPerPeer = 64;
    // Same purpose for a peer's custom AS numbers: each one is a RIPEstat lookup in every route
    // build, through the shared per-ASN cache and circuit breaker.
    internal const int MaxCustomAsnsPerPeer = 256;
    // In-flight tracking is a COUNT plus an idle Task (completed whenever the count is 0),
    // not a List<Task> — the earlier design appended every handler and never removed it, so each
    // completed request leaked its Task (and its exception, if faulted) for the process lifetime
    // and the drain snapshot grew without bound. StopAsync drains by awaiting the idle task.
    private readonly object _inflightSync = new();
    private int _inflightCount;
    private TaskCompletionSource? _inflightActive;
    private Task _inflightIdle = Task.CompletedTask;

    /// <summary>Currently in-flight request handlers — bounded by the cap, zero when idle.</summary>
    internal int InflightRequestCount { get { lock (_inflightSync) return _inflightCount; } }
    private HttpListener? _listener;
    private Task? _listenTask;
    private readonly CancellationTokenSource _cts = new();
    // Cancelled at the top of StopAsync so in-flight handlers stop provider work (RIPEstat
    // fetches) instead of pinning the drain — the host stops services in reverse registration
    // order, and BgpServer.StopAsync (the Cease + socket teardown) waits behind this drain.
    // Deliberately never disposed: handlers abandoned by the bounded drain may still hold its
    // token, and a disposed source's Token getter would throw ODE at them.
    private readonly CancellationTokenSource _shutdownCts = new();

    public ManagementApi(
        PeerStore store,
        RouteTable routeTable,
        AppConfig config,
        BgpMetrics metrics,
        ILogger<ManagementApi> logger,
        IPrefixService prefixService,
        IPrefixSourceService prefixSources,
        ISessionManager sessionManager,
        IPrefixExportService prefixExport)
    {
        _store = store;
        _routeTable = routeTable;
        _config = config;
        _metrics = metrics;
        _prefixService = prefixService;
        _prefixSources = prefixSources;
        _sessionManager = sessionManager;
        _prefixExport = prefixExport;
        _logger = logger;
        _port = config.ApiPort;
        // Secure-by-default — bind to loopback unless the operator explicitly sets ApiListen.
        // The previous "http://+:port" exposed the unauthenticated control plane on every interface.
        _listenAddress = string.IsNullOrWhiteSpace(config.ApiListen) ? "127.0.0.1" : config.ApiListen!;
        _trustedProxyNetworks = ParseTrustedProxies(config.TrustedProxies);
        // Opt-in: no rate limiting unless an ApiRateLimit section is configured, so the live
        // service's behavior is unchanged until the operator enables it.
        _rateLimiter = config.ApiRateLimit is { Enabled: true } cfg ? CreateRateLimiter(cfg) : null;
        // Opt-in: no global concurrency cap unless MaxConcurrentRequests > 0, so the live
        // service's behavior is unchanged until the operator sets a limit. Independent of the per-IP
        // rate: a burst passing the per-client token check still cannot run more than this many at once.
        _concurrencyLimiter = config.ApiRateLimit is { Enabled: true, MaxConcurrentRequests: > 0 } limitCfg
            ? CreateConcurrencyLimiter(limitCfg) : null;
        _corsAllowedOrigins = config.CorsAllowedOrigins;
        _trustXRealIp = config.TrustXRealIp ? 1 : 0;
        _maxRequestBodyBytes = config.MaxRequestBodyBytes;
    }

    /// <summary>
    /// Hot-reloads the SOFT (non-session-disrupting) part of the configuration: the
    /// trusted-proxy CIDR list (client-IP resolution), the CORS origin allowlist (<c>_corsAllowedOrigins</c>),
    /// and the API rate / concurrency limiters. Each derived field is rebuilt from
    /// <paramref name="newConfig"/> and swapped atomically with <see cref="Interlocked.Exchange"/> so
    /// in-flight requests keep observing the previous state while subsequent requests pick up the new
    /// one. The OLD rate / concurrency limiters are disposed after the swap (they hold timers). All
    /// other fields (Bgp, ApiPort, PrefixSources, RipeStat, communities) are intentionally NOT
    /// applied here — they are baked into established sessions / the listener and require a restart;
    /// ("Peers" is absent deliberately: AppConfig.Validate now rejects a non-empty Peers list, so it
    /// never reaches this method.)
    /// the caller logs those as "requires restart". This method never throws: the caller
    /// (<c>ConfigReloader</c>) validates first, and the rebuild steps here only reuse already-validated
    /// parsing helpers.
    /// </summary>
    internal void ApplyConfig(AppConfig newConfig)
    {
        var trusted = ParseTrustedProxies(newConfig.TrustedProxies);
        var rateLimiter = newConfig.ApiRateLimit is { Enabled: true } cfg ? CreateRateLimiter(cfg) : null;
        var concurrencyLimiter = newConfig.ApiRateLimit is { Enabled: true, MaxConcurrentRequests: > 0 } limitCfg
            ? CreateConcurrencyLimiter(limitCfg) : null;

        // Swap every reloadable field atomically. A request that has already captured the old
        // references into locals finishes against them; the next request reads the new ones.
        // NOTE: _config itself is NOT swapped — request-path code that must observe
        // reloads reads the derived fields swapped below; the remaining _config readers (RipeStat
        // lists, CustomPrefixCommunity) are restart-required (MaxRequestBodyBytes is swapped above).
        var oldRateLimiter = Interlocked.Exchange(ref _rateLimiter, rateLimiter);
        var oldConcurrencyLimiter = Interlocked.Exchange(ref _concurrencyLimiter, concurrencyLimiter);
        Interlocked.Exchange(ref _trustedProxyNetworks, trusted);
        Interlocked.Exchange(ref _corsAllowedOrigins, newConfig.CorsAllowedOrigins);
        Interlocked.Exchange(ref _trustXRealIp, newConfig.TrustXRealIp ? 1 : 0);
        Interlocked.Exchange(ref _maxRequestBodyBytes, newConfig.MaxRequestBodyBytes);

        // Old limiters cannot be disposed here — a concurrent HandleAsync may still be mid-acquire
        // on them. Park them for StopAsync/Dispose, which run after the in-flight drain.
        lock (_retiredLimiters)
        {
            if (oldRateLimiter is not null) _retiredLimiters.Add(oldRateLimiter);
            if (oldConcurrencyLimiter is not null) _retiredLimiters.Add(oldConcurrencyLimiter);
        }

        _logger.LogInformation(
            "Soft config reloaded: trustedProxies={TrustedProxyCount}, corsOrigins={CorsOriginCount}, rateLimit={RateLimitEnabled}, concurrencyLimit={ConcurrencyEnabled}, trustXRealIp={TrustXRealIp}, maxRequestBodyBytes={MaxRequestBodyBytes}",
            trusted.Count,
            newConfig.CorsAllowedOrigins?.Count ?? 0,
            rateLimiter is not null,
            concurrencyLimiter is not null,
            newConfig.TrustXRealIp,
            newConfig.MaxRequestBodyBytes);
    }

    /// <summary>
    /// Instance-level client-IP resolution that uses the CURRENT live trusted-proxy list, for
    /// tests that need to observe the effect of <see cref="ApplyConfig"/> without an HttpListener.
    /// Mirrors <see cref="GetClientIp"/>'s forwarding-header logic.
    /// </summary>
    internal string ResolveClientIpLive(IPAddress? remote, string? xForwardedFor, string? xRealIp) =>
        ResolveClientIp(
            remote,
            xForwardedFor,
            xRealIp,
            Volatile.Read(ref _trustedProxyNetworks),
            Volatile.Read(ref _trustXRealIp) != 0);

    /// <summary>
    /// Resolves the CORS origin against the CURRENT live <c>_corsAllowedOrigins</c>, for tests
    /// that need to observe the effect of reloading <c>CorsAllowedOrigins</c> without an HttpListener. Mirrors
    /// <see cref="AddCorsHeaders"/>'s resolution.
    /// </summary>
    internal string? ResolveCorsOriginLive(string? requestOrigin) =>
        ResolveCorsOrigin(requestOrigin, Volatile.Read(ref _corsAllowedOrigins));

    /// <summary>Whether a per-client rate limiter is currently active — exposed for hot-reload tests.</summary>
    internal bool IsRateLimitingEnabled => Volatile.Read(ref _rateLimiter) is not null;

    /// <summary>Live body-size cap (<see cref="AppConfig.MaxRequestBodyBytes"/>) — exposed for hot-reload tests.</summary>
    internal long MaxRequestBodyBytesLive => Volatile.Read(ref _maxRequestBodyBytes);

    /// <summary>Whether a global concurrency limiter is currently active — exposed for hot-reload tests.</summary>
    internal bool IsConcurrencyLimitEnabled => Volatile.Read(ref _concurrencyLimiter) is not null;

    /// <summary>Binds the configured management listener, logs exposure warnings, and starts the request loop.</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _listener = new HttpListener();
        // HttpListener prefix normalization:
        // - "0.0.0.0" must be mapped to "+" — HttpListener on Linux does NOT accept 0.0.0.0
        //   (throws HttpListenerException "The request is not supported"), only the "+" wildcard.
        // - IPv6 literals (e.g. "::1") must be bracketed: http://[::1]:5001/
        // - IPv4 ("127.0.0.1") and hostnames ("localhost") go through as-is.
        string host;
        if (_listenAddress is "0.0.0.0" or "::")
            host = "+";
        else if (_listenAddress.Contains(':'))
            host = $"[{_listenAddress}]";
        else
            host = _listenAddress;
        _listener.Prefixes.Add($"http://{host}:{_port}/");
        _listener.Start();

        _logger.LogInformation("Management API listening on http://{Address}:{Port}/", _listenAddress, _port);
        // Warn if the operator explicitly exposed the API without a trusted-proxy gate.
        // Both IPv4 and IPv6 loopback are recognized as secure.
        if (_listenAddress is not "127.0.0.1" and not "localhost" and not "::1")
        {
            _logger.LogWarning(
                "Management API is bound to {Address} (non-loopback) — ensure an authenticated reverse " +
                "proxy (Caddy/nginx with TLS + auth) is in front, or the unauthenticated control plane " +
                "is reachable from the network", _listenAddress);
        }
        // State the hard proxy requirement at startup — a trusted proxy that neither appends
        // X-Forwarded-For nor overwrites X-Real-IP lets clients forge their identity.
        if (_trustedProxyNetworks.Count > 0)
        {
            _logger.LogWarning(
                "TrustedProxies configured — the proxy MUST append X-Forwarded-For (real client on the " +
                "right-most non-trusted hop); X-Real-IP is ignored unless Api.TrustXRealIp is true and " +
                "the proxy overwrites it. A pass-through proxy lets clients spoof their IP");
        }
        _listenTask = ListenAsync(_cts.Token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Resolves the ONE TCP-MD5 key a source IP's surviving peer rows must share (TCP keys
    /// by address, not by (IP, ASN)). Deterministic ordinal pick among the rows, with the same
    /// warning the startup bootstrap emits when siblings declare DIFFERENT keys; null when no
    /// surviving row carries a key.
    /// </summary>
    internal static string? ResolveSharedIpKey(
        string ip, IReadOnlyList<(string Ip, string Md5Password)> rows, ILogger logger)
    {
        if (rows.Count == 0) return null;
        var creds = rows.OrderBy(c => c.Md5Password, StringComparer.Ordinal).ToList();
        if (creds.Select(c => c.Md5Password).Distinct().Count() > 1)
            logger.LogWarning(
                "TCP-MD5: {Count} peer rows on source IP {Ip} configure DIFFERENT keys — TCP-MD5 keys by IP, so one key applies to all of them (peers: {Peers})",
                creds.Count, ip, string.Join(", ", creds.Select(c => c.Ip)));
        return creds[0].Md5Password;
    }

    internal Func<string, Task>? Md5MutationGateProbe { get; set; }
    internal Func<string, Task>? Md5RearmProbe { get; set; }

    /// <summary>
    /// Re-arms the per-IP TCP-MD5 key from the SURVIVING peer rows under the caller's mutation gate:
    /// deleting or clearing one row falls back to a sibling key, and setting a key leaves whole-IP
    /// state consistent with the store.
    /// </summary>
    internal async Task RearmPeerIpMd5KeyAsync(string ip)
    {
        var remaining = await _store.GetPeerMd5CredentialsForIpAsync(ip);
        if (Md5RearmProbe is not null)
            await Md5RearmProbe(ip);
        _sessionManager.SetPeerMd5Key(ip, ResolveSharedIpKey(ip, remaining, _logger));
    }

    /// <summary>
    /// The <c>tcpMd5</c> indicator for one peer row: true only when a password is stored AND the
    /// kernel actually armed it for that source IP. Derived from the session manager rather than
    /// from the stored password alone — a row whose arming failed (unsupported platform, kernel
    /// without CONFIG_TCP_MD5SIG, setsockopt EINVAL) is NOT protected, and reporting it as
    /// protected told the operator the session was authenticated while any host reaching port 179
    /// from that address could complete the handshake unsigned.
    /// </summary>
    private bool IsMd5Armed(string ip, string? storedPassword) =>
        TcpMd5.IsSupported && !string.IsNullOrEmpty(storedPassword) && _sessionManager.IsPeerMd5Armed(ip, storedPassword);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Cancel in-flight handlers FIRST: they observe this token on provider calls, so a cold-cache
        // RIPEstat fetch unwinds instead of pinning the drain. Services stop in reverse registration
        // order, so BgpServer's Cease teardown waits behind this method — an unbounded drain got the
        // process SIGKILLed in Docker (10 s stop grace) and peers saw a TCP RST instead of a Cease.
        _shutdownCts.Cancel();
        _cts.Cancel();
        _listener?.Stop();
        if (_listenTask is not null)
        {
            try { await _listenTask; } catch { }
        }

        // Drain in-flight handlers, but bounded: 10 s after cancellation is enough for a response
        // write or an orderly OCE unwind, and short of the host's 30 s shutdown grace. The drain
        // awaits the in-flight idle task — it completes when the last handler's finally
        // runs, so no per-request bookkeeping outlives the request.
        Task idle;
        lock (_inflightSync) idle = _inflightIdle;
        if (!idle.IsCompleted)
        {
            try { await Task.WhenAny(idle, Task.Delay(TimeSpan.FromSeconds(10), cancellationToken)); }
            catch { /* host grace elapsed — proceed */ }
        }

        // In-flight requests have drained (boundedly) — limiters retired by ApplyConfig can go.
        DisposeRetiredLimiters();
    }

    /// <summary>
    /// Dispose limiters retired by <see cref="ApplyConfig"/>. Safe after the in-flight drain
    /// in StopAsync; Dispose calls it as best-effort teardown — a request still mid-acquire on a
    /// retired limiter there (direct Dispose without StopAsync, embedded use) surfaces as an
    /// ObjectDisposedException in its fault log. Idempotent.
    /// </summary>
    private void DisposeRetiredLimiters()
    {
        lock (_retiredLimiters)
        {
            foreach (var limiter in _retiredLimiters)
                try { limiter.Dispose(); } catch { /* best-effort teardown */ }
            _retiredLimiters.Clear();
        }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext? ctx = null;
            try
            {
                ctx = await _listener!.GetContextAsync();
                if (ct.IsCancellationRequested) break;
                // Acquire an in-flight slot before spawning so the default posture is
                // bounded even when the operator has not enabled the global concurrency limiter.
                await _inflightCap.WaitAsync(ct);
                // Register BEFORE spawning: the handler's finally decrements, and a handler that
                // completes before this thread runs would otherwise drive the count negative.
                lock (_inflightSync)
                {
                    _inflightCount++;
                    if (_inflightCount == 1)
                    {
                        _inflightActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _inflightIdle = _inflightActive.Task;
                    }
                }
                var accepted = ctx;
                ctx = null; // ownership transferred to the handler task
                _ = HandleWithInflightReleaseAsync(accepted);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (HttpListenerException) when (ct.IsCancellationRequested) { break; }
            // StopAsync closes the listener while this loop may be parked in GetContextAsync: the
            // disposed listener is the accept loop's normal end, not a fault.
            catch (ObjectDisposedException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Management API error");
            }
            finally
            {
                // An accepted context that never reached its handler task (shutdown cancelled
                // the permit acquisition, or the ct-check raced the accept) must not leak an
                // open response.
                try { ctx?.Response.Close(); } catch { /* best-effort on shutdown */ }
            }
        }
    }

    /// <summary>
    /// Wraps <see cref="HandleAsync"/> so the <see cref="_inflightCap"/> slot acquired by the
    /// accept loop is released on every exit path (HandleAsync has early returns before its own
    /// try/finally). Faults are logged here rather than escaping into an unobserved task.
    /// </summary>
    private async Task HandleWithInflightReleaseAsync(HttpListenerContext ctx)
    {
        try
        {
            await HandleAsync(ctx);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            // Shutdown cancelled an in-flight provider fetch — a normal unwind, not a
            // fault. The response is closed by the listener teardown; the drain observes this task.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Management API request handling faulted");
        }
        finally
        {
            // Fault paths that never reach WriteResponse (429/503 early returns, a throwing
            // WriteResponse, the shutdown unwind above) must not leave the response to the
            // finalizer — Close is idempotent after a successful write.
            try { ctx.Response.Close(); } catch { /* best-effort teardown */ }
            // Tolerate teardown racing the StopAsync drain (e.g. direct Dispose without StopAsync).
            try { _inflightCap.Release(); }
            catch (ObjectDisposedException) { /* cap already disposed */ }
            // A handler leaving the in-flight set completes the idle task when it was the
            // last one — that is what StopAsync's bounded drain awaits.
            lock (_inflightSync)
            {
                _inflightCount--;
                if (_inflightCount == 0)
                {
                    _inflightActive?.TrySetResult();
                    _inflightActive = null;
                    _inflightIdle = Task.CompletedTask;
                }
            }
        }
    }

    #region Router

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        // Capture the current reloadable limiters into locals: a hot reload can swap the
        // fields mid-request, so each request observes a single consistent limiter instance rather
        // than checking one instance and acquiring against a newer/different one.
        var rateLimiter = Volatile.Read(ref _rateLimiter);
        var concurrencyLimiter = Volatile.Read(ref _concurrencyLimiter);

        AddCorsHeaders(ctx);

        // Rate-limit FIRST — the OPTIONS short-circuit used to return before this
        // check, so an unlimited cheap-preflight flood was bounded only by the 64 in-flight
        // slots. Preflights now consume the client's bucket like any other request.
        // Per-client-IP rate limit — 429 once the resolved client's token bucket is drained.
        if (rateLimiter is not null)
        {
            var clientIp = GetClientIp(ctx);
            using var lease = await rateLimiter.AcquireAsync(clientIp);
            if (!lease.IsAcquired)
            {
                _logger.LogWarning("API rate limit exceeded for {Ip}", clientIp);
                await WriteResponse(ctx, ApiResponse.Error("Too many requests", 429));
                return;
            }
        }

        if (ctx.Request.HttpMethod == "OPTIONS")
        {
            ctx.Response.StatusCode = 204;
            ctx.Response.Close();
            return;
        }

        // Defence in depth for any unsafe method that reaches the API without a preflight:
        // Sec-Fetch-Site is set by the browser itself and needs no allowlist, so a cross-site
        // request is refused even if a client skips preflighting. Same-origin requests send
        // "same-origin" and are unaffected; non-browser clients send nothing.
        //
        // This lives here, not in ReadBodyAsync, so it also covers the two DELETE routes, which
        // read no body and so would otherwise bypass it. DELETE is a non-simple method and is
        // normally preflighted, but the allowlist is operator-configured: an allowlisted origin
        // must not become a licence to delete peers cross-origin. Keep the JSON media-type check
        // in ReadBodyAsync — that one is about parsing, not about who may call.
        if (ctx.Request.HttpMethod is "POST" or "PUT" or "PATCH" or "DELETE"
            && string.Equals(ctx.Request.Headers["Sec-Fetch-Site"], "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            // Sanitized like every other user-supplied value that reaches a log line here
            // (cs/log-forging): the method is attacker-controlled even if the real verb set is small.
            _logger.LogWarning("Refused cross-site {Method} request", SanitizeForLog(ctx.Request.HttpMethod));
            await WriteResponse(ctx, ApiResponse.Error("Cross-site requests are not accepted.", 403));
            return;
        }

        var path = ctx.Request.Url!.AbsolutePath;
        var method = ctx.Request.HttpMethod;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Global concurrency cap: hold the lease for the whole request so total in-flight work
        // (RIPEstat fetches / DB ops) is bounded regardless of source. QueueLimit = 0 means acquisition
        // is immediate — either granted or denied with 503 Server busy when at capacity.
        RateLimitLease? concurrencyLease = null;
        if (concurrencyLimiter is not null)
        {
            concurrencyLease = await concurrencyLimiter.AcquireAsync();
            if (!concurrencyLease.IsAcquired)
            {
                concurrencyLease.Dispose();
                _logger.LogWarning("API concurrency limit reached, request rejected");
                await WriteResponse(ctx, ApiResponse.Error("Server busy", 503));
                return;
            }
        }

        try
        {
            var response = await RouteAsync(method, segments, ctx);
            await WriteResponse(ctx, response);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Log the full exception detail server-side (sanitized), then map to a stable client
            // response. Raw exception text (EF Core / SQLite / JSON internals — table names,
            // constraint text, file paths) must NOT reach the client: it is reconnaissance surface
            // for an attacker and is misleading (JsonException surfacing as 500 instead of 400, a
            // unique-constraint race as 500 instead of 409).
            // Cancellation (client disconnect / shutdown) is NOT an error — let it propagate so the
            // host's cancellation handling unwinds cleanly instead of surfacing as a 500.
            _logger.LogError(ex, "API error {Method} {Path}: {Message}",
                SanitizeForLog(method), SanitizeForLog(path), SanitizeForLog(ex.Message));
            var (message, status) = MapExceptionToResponse(ex);
            await WriteResponse(ctx, ApiResponse.Error(message, status));
        }
        finally
        {
            // Release the slot back to the global pool — also covers the success path so the
            // lease is held exactly for the request duration.
            concurrencyLease?.Dispose();
        }
    }

    /// <summary>
    /// Maps an unhandled exception to a stable, non-revealing client response:
    /// <list type="bullet">
    /// <item><c>JsonException</c> → 400 (malformed JSON body is the client's fault, not a server error).</item>
    /// <item>EF Core unique-constraint violation → 409 (peer already exists — a concurrent duplicate
    /// CreatePeer/UpsertPeer race, not a 500).</item>
    /// <item>Everything else → 500 with a generic message (full detail stays in the server log).</item>
    /// </list>
    /// Extracted as a pure function so the mapping is unit-testable without a live listener.
    /// </summary>
    internal static (string Message, int Status) MapExceptionToResponse(Exception ex)
    {
        // Malformed JSON body — the client's fault.
        if (ex is JsonException)
            return ("Malformed JSON body", 400);

        // EF Core constraint violation. Classify by the SQLite
        // EXTENDED code — 787 (SQLITE_CONSTRAINT_FOREIGNKEY) is the concurrent-DELETE case (the
        // resource is GONE, not duplicated), 2067 (SQLITE_CONSTRAINT_UNIQUE) is a genuine conflict,
        // and everything else — NOT NULL (1299), CHECK (275), other constraint classes, or a
        // non-SQLite DbUpdateException — is a server-side data/schema problem that must not be
        // mislabeled "already exists" to the client (previously the whole remaining bucket was 409).
        if (ex is Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            if (ex.InnerException is Microsoft.Data.Sqlite.SqliteException sqlite)
            {
                return sqlite.SqliteExtendedErrorCode switch
                {
                    787 => ("The peer was removed while the change was being applied", 404),
                    2067 => ("The resource already exists or conflicts with the current state", 409),
                    _ => ("Internal server error", 500),
                };
            }
            return ("Internal server error", 500);
        }

        // Anything else: generic message, full detail logged server-side.
        return ("Internal server error", 500);
    }

    private async Task<ApiResponse> RouteAsync(string method, string[] segments, HttpListenerContext ctx)
    {
        // /api/server
        if (IsGet(method, segments, "api", "server"))
            return HandleGetServer();

        // /api/me
        if (IsGet(method, segments, "api", "me"))
            return await HandleGetMe(ctx);

        // /api/peers
        if (IsPost(method, segments, "api", "peers"))
            return await HandleCreatePeer(ctx);

        // /api/peers/{id}
        if (segments.Length == 3 && segments[0] == "api" && segments[1] == "peers" && method == "GET")
            return await HandleGetPeer(segments[2]);
        if (segments.Length == 3 && segments[0] == "api" && segments[1] == "peers" && method == "PUT")
            return await HandleUpdatePeer(segments[2], ctx);
        if (segments.Length == 3 && segments[0] == "api" && segments[1] == "peers" && method == "DELETE")
            return await HandleDeletePeer(segments[2]);

        // /api/peers/{id}/prefixes
        if (segments.Length == 4 && segments[0] == "api" && segments[1] == "peers" && segments[3] == "prefixes" && method == "GET")
            return await HandleExportPrefixes(segments[2], ctx);

        // /api/peers/{id}/sources — GET (list), POST (add)
        if (segments.Length == 4 && segments[0] == "api" && segments[1] == "peers" && segments[3] == "sources")
        {
            if (method == "GET")
                return await HandleGetSources(segments[2]);
            if (method == "POST")
                return await HandleAddSource(segments[2], ctx);
        }

        // /api/peers/{id}/sources/{sourceId} — DELETE / PATCH
        if (segments.Length == 5 && segments[0] == "api" && segments[1] == "peers" && segments[3] == "sources")
        {
            if (method == "DELETE")
                return await HandleDeleteSource(segments[2], segments[4]);
            if (method == "PATCH")
                return await HandlePatchSource(segments[2], segments[4], ctx);
        }

        // /api/asn-lists
        if (IsGet(method, segments, "api", "asn-lists"))
            return await HandleGetAsnListsAsync();

        // /api/community-scheme
        if (IsGet(method, segments, "api", "community-scheme"))
            return HandleGetCommunityScheme();

        // /api/sessions
        if (IsGet(method, segments, "api", "sessions"))
            return HandleGetSessions();

        // /api/routes
        if (IsGet(method, segments, "api", "routes"))
            return HandleGetRoutes();

        // /api/as/{asn}/prefixes
        if (segments.Length == 4 && segments[0] == "api" && segments[1] == "as" && segments[3] == "prefixes" && method == "GET")
            return await HandleGetAsnPrefixes(segments[2], ctx);

        return ApiResponse.Error("Not found", 404);
    }

    private static bool IsGet(string method, string[] segments, string s0, string s1)
        => method == "GET" && segments.Length == 2 && segments[0] == s0 && segments[1] == s1;

    private static bool IsPost(string method, string[] segments, string s0, string s1)
        => method == "POST" && segments.Length == 2 && segments[0] == s0 && segments[1] == s1;

    #endregion

    #region Request body reader

    /// <summary>
    /// Reads the request body with a hard size cap: rejects bodies larger than
    /// <see cref="AppConfig.MaxRequestBodyBytes"/> with <c>413 Payload Too Large</c> BEFORE
    /// deserialization. <c>HttpListener</c> has no default body limit, so without this a single
    /// client could stream gigabytes into the process. The cap also covers chunked-transfer bodies
    /// (no Content-Length) via the read-loop's running byte count.
    /// <para>
    /// HttpListener also exposes no client-disconnect token, so a slow-drip body (a byte
    /// every few seconds) otherwise parks the handler — and its in-flight slot — forever; 64 such
    /// connections starve the whole API. Each read is therefore bounded by
    /// <paramref name="readTimeout"/>; a breach surfaces as <c>408 Request Timeout</c>. The
    /// abandoned read parks on the (dead) socket holding this call's buffer — bounded by the
    /// in-flight cap (64 × 8 KB), never reused, collected with the socket.
    /// </para>
    /// </summary>
    private async Task<(string? Body, ApiResponse? Error)> ReadBodyAsync(HttpListenerContext ctx)
    {
        var maxBytes = Volatile.Read(ref _maxRequestBodyBytes);

        // CSRF: the body is deserialized regardless of its declared media type, so a
        // CORS-"simple" request can mutate state cross-origin. Per the Fetch standard,
        // Content-Type values application/x-www-form-urlencoded, multipart/form-data and
        // text/plain are safelisted — a cross-origin POST carrying one of them is sent with NO
        // preflight, and the absence of Access-Control-Allow-Origin on the response does not undo
        // the state change that already happened. Requiring application/json makes every mutating
        // request preflighted, which the browser blocks unless the origin is allowlisted — the same
        // allowlist that already gates response reads, and AddCorsHeaders runs before the OPTIONS
        // short-circuit, so a legitimately configured cross-origin UI keeps working.
        // This is the POST gap specifically: PUT/PATCH/DELETE are non-simple methods and are
        // already preflighted by the browser.
        if (!IsJsonContentType(ctx.Request.ContentType))
            return (null, ApiResponse.Error(
                "Mutating requests require Content-Type: application/json.", 415));

        // Fast path: Content-Length present and already over the cap → reject without reading.
        if (ctx.Request.ContentLength64 > maxBytes)
            return (null, ApiResponse.Error(
                $"Request body too large ({ctx.Request.ContentLength64} bytes, max {maxBytes}).", 413));

        return await ReadBoundedBodyAsync(ctx.Request.InputStream, maxBytes, BodyReadTimeout);
    }

    /// <summary>
    /// True for a JSON media type: <c>application/json</c> or any <c>+json</c> structured suffix.
    /// Parameters (<c>; charset=utf-8</c>) and casing are ignored.
    /// </summary>
    internal static bool IsJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;

        var semicolon = contentType.IndexOf(';');
        var mediaType = (semicolon >= 0 ? contentType[..semicolon] : contentType).Trim();

        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
               || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Per-read deadline for request bodies — the time dimension of the size cap.</summary>
    private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Pure body reader with a hard byte cap — extracted for unit testing. Returns
    /// <c>(null, 413-error)</c> when the stream yields more than <paramref name="maxBytes"/> bytes,
    /// <c>(null, 408-error)</c> when the body misses <paramref name="readTimeout"/> — an
    /// ABSOLUTE deadline for the whole body, not a per-read window: a per-read WaitAsync restarts
    /// on every byte, and a client trickling one byte per window held its slot indefinitely.
    /// Otherwise the full body decoded as UTF-8. Covers sized and chunked bodies.
    /// </summary>
    internal static async Task<(string? Body, ApiResponse? Error)> ReadBoundedBodyAsync(
        Stream input, long maxBytes, TimeSpan? readTimeout = null)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var startTimestamp = readTimeout.HasValue ? Stopwatch.GetTimestamp() : 0L;
        while (true)
        {
            int read;
            var readTask = input.ReadAsync(buffer, 0, buffer.Length);
            try
            {
                if (readTimeout is { } timeout)
                {
                    var remaining = timeout - Stopwatch.GetElapsedTime(startTimestamp);
                    if (remaining <= TimeSpan.Zero)
                        throw new TimeoutException();
                    read = await readTask.WaitAsync(remaining);
                }
                else
                {
                    read = await readTask;
                }
            }
            catch (TimeoutException)
            {
                return (null, ApiResponse.Error("Request body read timed out.", 408));
            }
            if (read <= 0)
                break;

            ms.Write(buffer, 0, read);
            if (ms.Length > maxBytes)
                return (null, ApiResponse.Error(
                    $"Request body too large (over {maxBytes} bytes).", 413));
        }

        return (Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), null);
    }

    #endregion

    #region GET /api/server

    private ApiResponse HandleGetServer()
    {
        var bgp = _config.Bgp;
        return ApiResponse.Ok(new
        {
            asn = bgp.Asn,
            routerId = bgp.RouterId,
            bgpPort = BgpConstants.BgpPort,
            apiPort = _port,
            holdTime = bgp.HoldTime,
            keepalive = bgp.KeepAlive,
            setup = BuildCiscoSetup(bgp.Asn),
            bird = BuildBirdSetup(bgp.RouterId, bgp.Asn, bgp.HoldTime),
            mikrotik = BuildMikrotikSetup(bgp.RouterId, bgp.Asn, bgp.HoldTime),
            // IPv6 address-family variants: the peer side needs them to exchange
            // IPv6 routes. <SERVER_V6> placeholders resolve to Bgp.NextHopIpv6 when configured.
            setup6 = BuildCiscoSetupV6(bgp.Asn),
            bird6 = BuildBirdSetupV6(bgp.NextHopIpv6, bgp.Asn, bgp.HoldTime),
            mikrotik6 = BuildMikrotikSetupV6(bgp.NextHopIpv6, bgp.Asn, bgp.HoldTime)
        });
    }

    /// <summary>
    /// Cisco IOS peering snippet. Pure (no instance state) so it is directly unit-testable.
    /// </summary>
    internal static string[] BuildCiscoSetup(uint asn) =>
    [
        $"router bgp {asn}",
        $" neighbor <YOUR_IP> remote-as {asn}",
        $" neighbor <YOUR_IP> ebgp-multihop 2",
        $" neighbor <YOUR_IP> update-source <YOUR_INTERFACE>",
        $" neighbor <YOUR_IP> soft-reconfiguration inbound",
        $"!",
        $"address-family ipv4 unicast",
        $" neighbor <YOUR_IP> activate",
        $" neighbor <YOUR_IP> route-map BGPLite-IN in",
        $" neighbor <YOUR_IP> route-map BGPLite-OUT out",
        $"exit-address-family"
    ];

    /// <summary>
    /// BIRD peering snippet. Pure so it is directly unit-testable.
    /// </summary>
    internal static string[] BuildBirdSetup(string routerId, uint asn, int holdTime) =>
    [
        $"# ---------- FILTER ----------",
        $"filter bgplite_in {{",
        $"  gw = <YOUR_GATEWAY>;",
        $"  accept;",
        $"}}",
        $"",
        $"# ---------- eBGP ----------",
        $"protocol bgp bgplite {{",
        $"  local as <YOUR_ASN>;",
        $"  neighbor {routerId} as {asn};",
        $"  source address <YOUR_IP>;",
        $"  multihop;",
        $"  hold time {holdTime};",
        $"  ipv4 {{",
        $"    import filter bgplite_in;",
        $"    export none;",
        $"    graceful restart on;",
        $"  }};",
        $"}}"
    ];

    /// <summary>
    /// MikroTik RouterOS v7 peering snippet. Pure so it is directly unit-testable.
    /// <para>
    /// multihop=yes is mandatory for the common case where the client is NOT directly connected to
    /// the server (behind NAT / via upstream transit): with the default multihop=no, RouterOS v7
    /// drops the inbound TCP to port 179 before sending OPEN, so the session never establishes and
    /// no prefixes are advertised. Cisco (ebgp-multihop 2) and BIRD (multihop) already set this.
    /// </para>
    /// </summary>
    internal static string[] BuildMikrotikSetup(string routerId, uint asn, int holdTime) =>
    [
        $"# Apply all lines as-is — full paths => one paste. v7 ties a connection to a BGP instance; output.filter-chain=discard announces nothing back.",
        $"/routing/bgp/instance/add name=bgplite as=<YOUR_ASN> router-id=<YOUR_ROUTER_ID>",
        $"/routing/filter/rule/add chain=discard rule=\"reject;\"",
        $"/routing/filter/rule/add chain=bgplite-in rule=\"set gw <YOUR_GW>; accept;\"",
        $"/routing/bgp/connection/add name=bgplite instance=bgplite afi=ip remote.address={routerId}/32 remote.as={asn} local.role=ebgp multihop=yes hold-time={holdTime}s output.filter-chain=discard input.filter=bgplite-in"
    ];

    /// <summary>
    /// Cisco IOS peering snippet for the IPv6 address family: mirrors
    /// <see cref="BuildCiscoSetup"/> with <c>address-family ipv6 unicast</c>. Pure.
    /// </summary>
    internal static string[] BuildCiscoSetupV6(uint asn) =>
    [
        $"router bgp {asn}",
        $" neighbor <YOUR_IPv6> remote-as {asn}",
        $" neighbor <YOUR_IPv6> ebgp-multihop 2",
        $" neighbor <YOUR_IPv6> update-source <YOUR_INTERFACE>",
        $" neighbor <YOUR_IPv6> soft-reconfiguration inbound",
        $"!",
        $"address-family ipv6 unicast",
        $" neighbor <YOUR_IPv6> activate",
        $" neighbor <YOUR_IPv6> route-map BGPLite-V6-IN in",
        $" neighbor <YOUR_IPv6> route-map BGPLite-V6-OUT out",
        $"exit-address-family"
    ];

    /// <summary>
    /// BIRD peering snippet for the IPv6 address family: an <c>ipv6</c> channel
    /// BGPLite announces through when <c>Bgp.NextHopIpv6</c> is configured. Pure.
    /// </summary>
    internal static string[] BuildBirdSetupV6(string? serverV6, uint asn, int holdTime) =>
    [
        $"# ---------- eBGP IPv6 ----------",
        $"protocol bgp bgplite6 {{",
        $"  local as <YOUR_ASN>;",
        $"  neighbor {serverV6 ?? "<SERVER_V6>"} as {asn};",
        $"  source address <YOUR_IPv6>;",
        $"  multihop;",
        $"  hold time {holdTime};",
        $"  ipv6 {{",
        $"    import filter bgplite_in;",
        $"    export none;",
        $"    graceful restart on;",
        $"  }};",
        $"}}"
    ];

    /// <summary>
    /// MikroTik RouterOS v7 peering snippet for the IPv6 address family: a second
    /// connection with <c>afi=ip6</c>. Pure.
    /// </summary>
    internal static string[] BuildMikrotikSetupV6(string? serverV6, uint asn, int holdTime) =>
    [
        $"# IPv6 transport — apply after the instance/filter lines from the IPv4 snippet.",
        $"/routing/bgp/connection/add name=bgplite6 instance=bgplite afi=ip6 remote.address={serverV6 ?? "<SERVER_V6>"}/128 remote.as={asn} local.role=ebgp multihop=yes hold-time={holdTime}s output.filter-chain=discard input.filter=bgplite-in"
    ];

    #endregion

    #region GET /api/me

    private async Task<ApiResponse> HandleGetMe(HttpListenerContext ctx)
    {
        var clientIp = GetClientIp(ctx);

        // /api/me always returns a `peers` array. When several peers share one source IP
        // (NAT/VPN), each is a distinct record (composite (Ip, Asn) key).
        //
        // - ?asn=64512 → resolve that specific peer via GetPeer(ip, asn). Malformed → 400.
        // - No ?asn= → return ALL peers at this IP.
        // - Always `peers: [...]` (array), even for a single peer.

        var asnQuery = ctx.Request.QueryString["asn"];
        List<PeerInfo> peerInfos;
        if (asnQuery is not null)
        {
            if (!uint.TryParse(asnQuery, out var asn))
                return ApiResponse.Error($"Invalid 'asn' query parameter: '{asnQuery}'. Must be a non-negative integer.", 400);
            var single = await _store.GetPeerAsync(clientIp, asn);
            peerInfos = single is null ? [] : [single];
        }
        else
        {
            peerInfos = await _store.GetPeersByIpAsync(clientIp);
        }

        var details = (await Task.WhenAll(peerInfos.Select(p => BuildPeerDetail(p.Id))))
            .Where(d => d is not null).ToList()!;
        return ApiResponse.Ok(new { ip = clientIp, peers = details });
    }

    /// <summary>Maps the live Established lookup to the public active/inactive peer status.</summary>
    private string PeerStatus(string ip, uint? asn) =>
        asn.HasValue && _sessionManager.IsPeerEstablished(ip, asn.Value) ? "active" : "inactive";

    /// <summary>Builds the peer-detail anonymous object for /api/me. Returns null if the peer vanished.</summary>
    private async Task<object?> BuildPeerDetail(string peerId)
    {
        // Single DbContext roundtrip via PeerStore.GetPeerDetail (was 5 separate DbContexts:
        // GetDbPeerById + GetSubscriptions + GetCustomPrefixes + GetCustomAsns + GetCommunities).
        var peer = await _store.GetPeerDetailAsync(peerId);
        if (peer is null) return null;

        // Actual advertised count from the live session (post-aggregation, post-dedup).
        var advertisedCount = peer.Asn.HasValue
            ? _sessionManager.GetAdvertisedPrefixCount(peer.Ip, peer.Asn.Value)
            : 0;

        return new
        {
            id = peer.Id,
            ip = peer.Ip,
            asn = peer.Asn,
            description = peer.Description,
            status = PeerStatus(peer.Ip, peer.Asn),
            createdAt = peer.CreatedAt,
            maxPrefix = peer.MaxPrefix,
            tcpMd5 = IsMd5Armed(peer.Ip, peer.Md5Password),
            lastSessionAt = peer.LastSessionAt,
            lists = peer.Subscriptions,
            customPrefixes = peer.CustomPrefixes,
            customAsns = peer.CustomAsns,
            communities = peer.Communities.Select(c => CommunityCodec.Format((uint)c)),
            allRoutes = peer.Communities.Count == 0,
            // The actual number of prefixes on the wire (after aggregation + duplicate NLRI
            // merge). 0 = session not established or no routes sent yet.
            advertisedPrefixCount = advertisedCount
        };
    }

    #endregion

    #region /api/peers

    /// <summary>
    /// <c>POST /api/peers</c> — creates a peer from the request body. Every field is validated and
    /// the address canonicalized BEFORE the store is touched, so a rejected request leaves no
    /// row behind and an accepted one is stored in the form <c>BgpServer</c> keys sessions by.
    /// </summary>
    private async Task<ApiResponse> HandleCreatePeer(HttpListenerContext ctx)
    {
        var (body, bodyError) = await ReadBodyAsync(ctx);
        if (bodyError is not null) return bodyError;
        var data = JsonSerializer.Deserialize<CreatePeerRequest>(body!, _jsonOpts);

        if (data is null)
            return ApiResponse.Error("Invalid request body", 400);

        // Validate everything BEFORE the store is touched. The peer row and its collections
        // commit together, so a rejection here leaves nothing behind at all.
        var normalizedIp = NormalizePeerIp(data.Ip);
        if (normalizedIp is null)
            return ApiResponse.Error($"Invalid peer IP: {SanitizeForLog(data.Ip ?? "(missing)")}", 400);
        if (!IsConfigurablePeerAsn(data.Asn))
            return ApiResponse.Error($"Invalid peer AS number: {data.Asn}", 400);
        if (ValidatePeerFields(data.Description, data.CustomAsns) is { } createError)
            return createError;

        var asnLists = data.AsnLists ?? [];
        var customPrefixes = new List<(string Prefix, byte Length)>();
        if (FindDuplicateError(asnLists, "lists", value => value) is { } duplicateLists)
            return duplicateLists;
        if (FindDuplicateError(data.CustomAsns, "customAsns", value => value.ToString()) is { } duplicateAsns)
            return duplicateAsns;

        // Reject unknown subscription names at the boundary — a stored typo silently
        // served zero prefixes from that list forever, with no signal on either side.
        if ((_config.PrefixCatalogs?.Count ?? 0) > 0)
        {
            using var primeBudget = CreateExternalFetchBudget();
            await EnsureCatalogsPrimedWithinBudgetAsync(primeBudget.Token);
        }
        var unknownLists = FindUnknownSubscriptionNames(asnLists, _config, _prefixSources);
        if (unknownLists.Count > 0)
            return ApiResponse.Error(
                $"Unknown list name(s): {SanitizeForLog(string.Join(", ", unknownLists))}. " +
                "See /api/asn-lists for the configured names.", 400);

        _logger.LogInformation("CreatePeer deserialized: AsnLists={Lists}, CustomPrefixes={Prefixes}, CustomAsns={Asns}",
            SanitizeForLog(string.Join(",", asnLists)), SanitizeForLog(string.Join(",", data.CustomPrefixes ?? [])),
            SanitizeForLog(string.Join(",", data.CustomAsns ?? [])));

        // The per-peer prefix ceiling — an optional override of Bgp.MaxPrefixesPerPeer;
        // 0 means "unlimited for this peer". Reject negatives at the boundary.
        if (data.MaxPrefix is < 0)
            return ApiResponse.Error("Invalid MaxPrefix: must be 0 (unlimited) or a positive prefix count.", 400);

        // Optional per-peer TCP-MD5 (RFC 2385) — a password enables kernel-level signature
        // enforcement for this peer's source IP. The password is never logged or echoed.
        if (!string.IsNullOrEmpty(data.Md5Password) && !TcpMd5.IsValidPassword(data.Md5Password))
            return ApiResponse.Error($"Invalid Md5Password: must be 1..{TcpMd5.PasswordMaxBytes} UTF-8 bytes (empty means plain TCP).", 400);

        // Server-side validation is authoritative: accepting a password this host can never arm
        // would make every response report tcpMd5=true for a feature that never engages.
        if (!string.IsNullOrEmpty(data.Md5Password) && !TcpMd5.IsSupported)
            return ApiResponse.Error("TCP-MD5 (RFC 2385) is supported on Linux only — this host cannot arm an md5Password; remove it or run the server on Linux.", 400);

        if (data.CustomPrefixes is not null)
        {
            foreach (var cidr in data.CustomPrefixes)
            {
                var parsed = ParseCustomPrefix(cidr);
                if (parsed is null)
                    return ApiResponse.Error($"Invalid CIDR: {cidr}", 400);
                customPrefixes.Add(parsed.Value);
            }
        }
        if (FindDuplicateError(customPrefixes, "customPrefixes", value => $"{value.Prefix}/{value.Length}") is { } duplicatePrefixes)
            return duplicatePrefixes;

        // One transaction for the whole create. The previous CreatePeer + three Set* calls
        // each committed separately, so a duplicate CIDR returned 500 over an already-committed
        // peer row. The API now rejects UI duplicates; store-level dedup remains defense in depth.
        // The upsert returns (Id, Status, CreatedAt) from its RETURNING clause — no
        // follow-up GetDbPeerById roundtrip for fields the caller already knows.
        var gateMd5 = !string.IsNullOrEmpty(data.Md5Password);
        if (gateMd5)
            await _md5MutationGate.WaitAsync();
        SavedPeer saved;
        try
        {
            var existingPeer = string.IsNullOrEmpty(data.Md5Password)
                ? null
                : await _store.GetPeerAsync(normalizedIp, data.Asn);
            var previousMd5Password = existingPeer is null
                ? null
                : (await _store.GetDbPeerByIdAsync(existingPeer.Id))?.Md5Password;
            saved = await _store.SavePeerConfigurationAsync(
                normalizedIp, data.Asn, data.Description, asnLists, customPrefixes, data.CustomAsns ?? [], data.MaxPrefix,
                md5Password: string.IsNullOrEmpty(data.Md5Password) ? null : data.Md5Password);
            if (gateMd5)
            {
                // Resolve through the SAME shared-IP re-arm the delete/PATCH/bootstrap paths use.
                // If the kernel refuses the selected key, restore the password state from before this
                // request so startup cannot retry an unarmable key, and make the partial commit explicit.
                try { await RearmPeerIpMd5KeyAsync(normalizedIp); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "TCP-MD5 arming failed after saving peer {Ip}; attempting a conditional password rollback", normalizedIp);
                    var restored = await _store.RestorePeerMd5PasswordIfCurrentAsync(
                        saved.Id, data.Md5Password, existingPeer is null ? null : previousMd5Password);
                    var error = !restored
                        ? ApiResponse.Error(
                            "The peer changes were saved, but TCP-MD5 could not be armed; a newer concurrent password change was left intact.", 500)
                        : ApiResponse.Error(existingPeer is null
                            ? "The peer was created, but TCP-MD5 could not be armed; its stored password was removed."
                            : "The peer configuration was saved, but TCP-MD5 could not be armed; the previous stored password was restored.", 500);
                    SchedulePeerRefresh(normalizedIp, data.Asn);
                    return error;
                }
            }
        }
        finally
        {
            if (gateMd5)
                _md5MutationGate.Release();
        }

        _logger.LogInformation("Created peer {Ip} AS{Asn} ({Id}): {Subs} lists, {Prefixes} custom prefixes, {Asns} custom AS",
            normalizedIp, data.Asn, saved.Id, asnLists.Count, customPrefixes.Count, data.CustomAsns?.Count ?? 0);

        SchedulePeerRefresh(normalizedIp, data.Asn);

        // On upsert without md5Password, preserve/reflect the stored password's armed state.
        var effectiveMd5Password = !string.IsNullOrEmpty(data.Md5Password)
            ? data.Md5Password
            : (await _store.GetDbPeerByIdAsync(saved.Id))?.Md5Password;

        return ApiResponse.Ok(new
        {
            id = saved.Id,
            ip = normalizedIp,
            asn = data.Asn,
            description = data.Description,
            status = PeerStatus(normalizedIp, data.Asn),
            createdAt = saved.CreatedAt,
            maxPrefix = saved.MaxPrefix,
            tcpMd5 = IsMd5Armed(normalizedIp, effectiveMd5Password),
            lists = asnLists,
            customPrefixes = data.CustomPrefixes ?? [],
            customAsns = data.CustomAsns ?? []
        });
    }

    /// <summary>Returns the current peer detail with live status and MD5 state, or 404 after deletion.</summary>
    private async Task<ApiResponse> HandleGetPeer(string peerId)
    {
        // Single DbContext roundtrip via PeerStore.GetPeerDetail (was 6 separate DbContexts).
        var peer = await _store.GetPeerDetailAsync(peerId);
        if (peer is null)
            return ApiResponse.Error("Peer not found", 404);

        return ApiResponse.Ok(new
        {
            id = peer.Id,
            ip = peer.Ip,
            asn = peer.Asn,
            description = peer.Description,
            status = PeerStatus(peer.Ip, peer.Asn),
            createdAt = peer.CreatedAt,
            maxPrefix = peer.MaxPrefix,
            tcpMd5 = IsMd5Armed(peer.Ip, peer.Md5Password),
            lastSessionAt = peer.LastSessionAt,
            lists = peer.Subscriptions,
            customPrefixes = peer.CustomPrefixes,
            customAsns = peer.CustomAsns,
            customSources = peer.CustomSources.Select(s => new { id = s.Id, name = s.Name, url = s.Url, community = s.Community, active = s.Active }),
            communities = peer.Communities.Select(c => CommunityCodec.Format((uint)c)),
            allRoutes = peer.Communities.Count == 0
        });
    }

    /// <summary>
    /// <c>PATCH /api/peers/{id}</c> — updates the supplied fields of an existing peer; an omitted
    /// collection means "leave it alone", an empty one means "clear it". Validation runs before the
    /// store is touched, matching <see cref="HandleCreatePeer"/>.
    /// </summary>
    private async Task<ApiResponse> HandleUpdatePeer(string peerId, HttpListenerContext ctx)
    {
        var peer = await _store.GetDbPeerByIdAsync(peerId);
        if (peer is null)
            return ApiResponse.Error("Peer not found", 404);

        var (body, bodyError) = await ReadBodyAsync(ctx);
        if (bodyError is not null) return bodyError;
        var data = JsonSerializer.Deserialize<UpdatePeerRequest>(body!, _jsonOpts);

        if (data is null)
            return ApiResponse.Error("Invalid request body", 400);

        // Validate ALL custom prefixes BEFORE any mutation so a bad prefix rejects the whole
        // request with a 400 without partial mutation. parsedPrefixes stays null when the
        // field is omitted so existing prefixes are preserved (partial-update semantics: omitting a
        // field must not wipe it — same as Description/Lists above and CustomAsns below).
        List<(string Prefix, byte Length)>? parsedPrefixes = null;
        if (data.CustomPrefixes is not null)
        {
            parsedPrefixes = [];
            foreach (var cidr in data.CustomPrefixes)
            {
                var parsed = ParseCustomPrefix(cidr);
                if (parsed is null)
                    return ApiResponse.Error($"Invalid CIDR: {cidr}", 400);
                parsedPrefixes.Add(parsed.Value);
            }
        }
        if (FindDuplicateError(parsedPrefixes, "customPrefixes", value => $"{value.Prefix}/{value.Length}") is { } duplicatePrefixes)
            return duplicatePrefixes;

        _logger.LogInformation("UpdatePeer {Id}: CustomPrefixes={Count}, CustomAsns={AsnCount}",
            SanitizeForLog(peerId), parsedPrefixes?.Count ?? 0, data.CustomAsns?.Count ?? 0);

        // The address and the peer's own ASN are not updatable through this endpoint, so only
        // the shared fields need checking — but they need it before anything is written.
        if (ValidatePeerFields(data.Description, data.CustomAsns) is { } updateError)
            return updateError;
        if (FindDuplicateError(data.CustomAsns, "customAsns", value => value.ToString()) is { } duplicateAsns)
            return duplicateAsns;

        // One transaction for the whole update, same reasoning as the create path. A null
        // argument means "leave this alone" — the PATCH semantics this endpoint already had, now
        // expressed once in the store instead of as four conditional calls that each committed.
        // Same boundary check on update — but only for names actually being SET
        // (a null Lists field means "leave the subscriptions alone" and has nothing to validate).
        if (data.Lists is not null)
        {
            if (FindDuplicateError(data.Lists, "lists", value => value) is { } duplicateLists)
                return duplicateLists;
            if ((_config.PrefixCatalogs?.Count ?? 0) > 0)
            {
                using var primeBudget = CreateExternalFetchBudget();
                await EnsureCatalogsPrimedWithinBudgetAsync(primeBudget.Token);
            }
            var unknown = FindUnknownSubscriptionNames(data.Lists, _config, _prefixSources);
            if (unknown.Count > 0)
                return ApiResponse.Error(
                    $"Unknown list name(s): {SanitizeForLog(string.Join(", ", unknown))}. " +
                    "See /api/asn-lists for the configured names.", 400);
        }

        // PATCH semantics — MaxPrefix omitted means "leave it alone"; an explicit value
        // (including 0 = unlimited for this peer) is set. Reject negatives at the boundary.
        if (data.MaxPrefix is < 0)
            return ApiResponse.Error("Invalid MaxPrefix: must be 0 (unlimited) or a positive prefix count.", 400);

        // Md5Password PATCH — omitted leaves it, "" clears (plain TCP), a value sets it.
        if (data.Md5Password is not null && !TcpMd5.IsValidPassword(data.Md5Password) && data.Md5Password.Length > 0)
            return ApiResponse.Error($"Invalid Md5Password: must be 1..{TcpMd5.PasswordMaxBytes} UTF-8 bytes, or an empty string to disable.", 400);

        // Setting a password this host can never arm is rejected (clearing stays allowed
        // everywhere — an unsupported host must still be able to drop a legacy key).
        if (!string.IsNullOrEmpty(data.Md5Password) && !TcpMd5.IsSupported)
            return ApiResponse.Error("TCP-MD5 (RFC 2385) is supported on Linux only — this host cannot arm an md5Password; remove it or run the server on Linux.", 400);

        var gateMd5 = data.Md5Password is not null;
        if (gateMd5)
        {
            if (Md5MutationGateProbe is not null)
                await Md5MutationGateProbe(peer.Ip);
            await _md5MutationGate.WaitAsync();
        }
        try
        {
            var previousMd5Password = gateMd5
                ? (await _store.GetDbPeerByIdAsync(peerId))?.Md5Password
                : null;
            await _store.UpdatePeerConfigurationAsync(peerId, data.Description, data.Lists, parsedPrefixes, data.CustomAsns, data.MaxPrefix,
                md5Password: data.Md5Password);
            // A concurrent DELETE between the top-of-handler GET and this UPDATE left the
            // ExecuteUpdates touching 0 rows while the handler still logged "Updated peer", answered
            // 200 and fired a refresh — the follow-up GET then 404ed. Re-check the row and answer 404
            // directly (the write itself is harmless: transaction-scoped, 0 rows affected).
            var surviving = await _store.GetDbPeerByIdAsync(peerId);
            if (surviving is null)
                return ApiResponse.Error("Peer not found", 404);
            if (gateMd5)
            {
                // Re-arm from ALL surviving rows for this IP. On failure restore the previous stored
                // password and make the partial commit explicit instead of returning a bare 500.
                try { await RearmPeerIpMd5KeyAsync(surviving.Ip); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "TCP-MD5 re-arming failed after updating peer {Id}; attempting a conditional password rollback",
                        SanitizeForLog(peerId));
                    var restored = await _store.RestorePeerMd5PasswordIfCurrentAsync(peerId,
                        string.IsNullOrEmpty(data.Md5Password) ? null : data.Md5Password, previousMd5Password);
                    RequestPeerRefresh(peerId, peer);
                    return ApiResponse.Error(restored
                        ? "The peer changes were saved, but TCP-MD5 re-arming failed; the previous stored password was restored."
                        : "The peer changes were saved, but TCP-MD5 re-arming failed; a newer concurrent password change was left intact.", 500);
                }
            }
        }
        finally
        {
            if (gateMd5)
                _md5MutationGate.Release();
        }

        _logger.LogInformation("Updated peer {Id}", SanitizeForLog(peerId));

        RequestPeerRefresh(peerId, peer);

        return await HandleGetPeer(peerId);
    }

    /// <summary>
    /// Fire-and-forget per-peer refresh after a config change. A NULL-Asn row (legacy Ip-only era)
    /// cannot match any live session by (Ip, Asn) — no session ever has RemoteAsn 0 (AS 0 OPENs are
    /// rejected) — so the refresh is skipped with a warning instead of the confusing
    /// "no session for {Ip} AS0" the old <c>asn ?? 0</c> produced.
    /// </summary>
    private void RequestPeerRefresh(string peerId, Peer peer)
    {
        if (peer.Asn.HasValue)
        {
            SchedulePeerRefresh(peer.Ip, peer.Asn.Value);
        }
        else
        {
            _logger.LogWarning(
                "Peer row {Id} at {Ip} has NULL Asn — refresh skipped (no (Ip, Asn) session match is possible)",
                SanitizeForLog(peerId), peer.Ip);
        }
    }

    private void SchedulePeerRefresh(string ip, uint asn)
    {
        _ = Task.Run(async () =>
        {
            try { await _sessionManager.RefreshPeerAsync(ip, asn); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Background peer refresh failed for {Ip} AS{Asn}", ip, asn);
            }
        });
    }

    /// <summary>Terminates sessions, deletes the peer, and serializes shared-IP MD5 rearming with other mutations.</summary>
    internal async Task<ApiResponse> HandleDeletePeer(string peerId)
    {
        var peer = await _store.GetDbPeerByIdAsync(peerId);
        if (peer is null)
            return ApiResponse.Error("Peer not found", 404);

        // Terminate the peer's live session(s) BEFORE the row is deleted. Terminating first
        // stops the advertisement immediately; RouteAssembler's unknown-peer branch refuses to
        // auto-register once the session token is cancelled (Dispose runs before the row goes
        // away), so a refresh that straddles the teardown cannot resurrect the deleted peer. The
        // 10 s bound keeps a slow peer (full TCP receive window — the Cease send can block on the
        // send-timeout backstop) from pinning the DELETE request; the session is disposed even
        // when the Cease send is cancelled.
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (peer.Asn.HasValue)
        {
            await _sessionManager.TerminatePeerAsync(peer.Ip, peer.Asn.Value, bound.Token);
        }
        else
        {
            // A NULL-Asn row (legacy Ip-only era) cannot be matched by (Ip, Asn) — no live
            // session ever has RemoteAsn 0 (AS 0 OPENs are rejected) — so the old
            // `asn ?? 0` teardown was a SILENT no-op and the session kept advertising a deleted
            // peer. Terminate by IP instead, and say so in the log.
            _logger.LogWarning(
                "Deleting peer row {Id} at {Ip} with NULL Asn — terminating ALL its sessions by IP",
                SanitizeForLog(peerId), peer.Ip);
            await _sessionManager.TerminatePeerByIpAsync(peer.Ip, bound.Token);
        }

        await _md5MutationGate.WaitAsync();
        try
        {
            await _store.DeletePeerAsync(peerId);

            // Re-arm the IP's TCP-MD5 key from the SURVIVING rows — deleting one sibling
            // must not disarm TCP-MD5 for the other peers sharing the source IP. No key left on the
            // IP resolves to null (disarm).
            try { await RearmPeerIpMd5KeyAsync(peer.Ip); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Peer {Id} was deleted, but TCP-MD5 re-arming failed for {Ip}",
                    SanitizeForLog(peerId), peer.Ip);
                return ApiResponse.Error(
                    "The peer was deleted, but TCP-MD5 state for its shared source IP could not be updated.", 500);
            }
        }
        finally
        {
            _md5MutationGate.Release();
        }
        _logger.LogInformation("Deleted peer {Id} ({Ip})", SanitizeForLog(peerId), peer.Ip);
        return ApiResponse.Ok(new { id = peerId, deleted = true });
    }

    #endregion

    #region /api/peers/{id}/sources

    private async Task<ApiResponse> HandleGetSources(string peerId)
    {
        if (await _store.GetDbPeerByIdAsync(peerId) is null)
            return ApiResponse.Error("Peer not found", 404);

        var sources = await _store.GetCustomSourcesAsync(peerId);
        return ApiResponse.Ok(sources.Select(s => new { id = s.Id, name = s.Name, url = s.Url, community = s.Community, active = s.Active }));
    }

    private async Task<ApiResponse> HandleAddSource(string peerId, HttpListenerContext ctx)
    {
        var peer = await _store.GetDbPeerByIdAsync(peerId);
        if (peer is null)
            return ApiResponse.Error("Peer not found", 404);

        var (body, bodyError) = await ReadBodyAsync(ctx);
        if (bodyError is not null) return bodyError;
        var data = JsonSerializer.Deserialize<AddSourceRequest>(body!, _jsonOpts);

        if (data is null || string.IsNullOrWhiteSpace(data.Name) || string.IsNullOrWhiteSpace(data.Url))
            return ApiResponse.Error("Name and Url are required", 400);

        // Bound the peer-supplied fields and the per-peer source count. The 1 MiB body cap
        // bounds ONE request; nothing bounded repeated posts, and the DB rows outlive the request.
        // Generous limits: a longer name/URL is never legitimate, and a peer needs far fewer
        // sources than the user-source cache's 1024-URL entry cap.
        if (data.Name.Length > MaxSourceNameLength || data.Url.Length > MaxSourceUrlLength)
            return ApiResponse.Error(
                $"Name must be at most {MaxSourceNameLength} characters and Url at most {MaxSourceUrlLength}.", 400);
        if ((await _store.GetCustomSourcesAsync(peerId)).Count >= MaxSourcesPerPeer)
            return ApiResponse.Error($"Peer already has the maximum of {MaxSourcesPerPeer} custom sources.", 400);

        // The community is peer-supplied and reaches the wire through
        // CommunityCodec at send time — validate the SAME contract at the API boundary (the same
        // posture as every other peer-supplied field). The codec rejects out-of-range halves instead
        // of masking them, so this check catches what previously became a silently-wrong tag.
        if (!IsValidCommunity(data.Community))
            return ApiResponse.Error(
                $"Invalid community '{SanitizeForLog(data.Community)}': expected 'ASN:VALUE' with each part 0-65535.", 400);

        // Full SSRF validation at save time (defence-in-depth on top of the fetch-time
        // ConnectCallback). Reject a URL that is malformed, uses a non-http(s) scheme, resolves to
        // a private/loopback/link-local address, or uses a non-80/443 port — before persisting it,
        // so the caller gets a clear 400 instead of a silently-saved source that fails forever at
        // fetch time. The fetch-time ConnectCallback MUST stay regardless: it is the authoritative
        // layer covering every fetch path and survives any future change to the HTTP handler.
        //
        // The validator's raw error text (blocked-IP address, DNS exception message) is logged here
        // but NOT returned to the client — that would leak internal DNS/address details and bypass
        // the non-revealing-error policy. The client sees a stable generic message; the
        // operator sees the cause in the server log.
        //
        // The DNS resolution step is bounded by a 5s timeout so a hanging resolver cannot pin the
        // handler indefinitely — the fetch path is already bounded by Polly, this closes the
        // save-path gap. HttpListener does NOT expose a client-disconnect CancellationToken
        // (unlike ASP.NET Core's RequestAborted), so the timeout is purely time-bounded.
        using var validationCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        bool isValid;
        try
        {
            // The validator's reason string embeds the URL and DNS internals —
            // discarded; the log names the source and the response carries a fixed classification.
            (isValid, _) = await PrefixSourceUrlValidator.ValidateUrlAsync(data.Url, ct: validationCts.Token);
        }
        catch (OperationCanceledException) when (validationCts.IsCancellationRequested)
        {
            // DNS-resolution timeout (5s). Source URLs may carry query-string tokens —
            // the log names the source, never the URL.
            _logger.LogWarning("Save-time URL validation timed out for source '{Name}'", SanitizeForLog(data.Name));
            return ApiResponse.Error("URL validation timed out (DNS resolution took too long)", 400);
        }
        if (!isValid)
        {
            // Neither the URL nor the validator's message (which embeds it) belongs in
            // the log. The validator's message ALSO embeds resolved
            // addresses and raw DNS exception text (CWE-209) — classify for the response instead of
            // echoing server-side resolution internals back to the caller.
            _logger.LogWarning("Save-time URL validation rejected source '{Name}' for peer {PeerId}",
                SanitizeForLog(data.Name), SanitizeForLog(peerId));
            return ApiResponse.Error(
                "Invalid URL: the scheme must be http/https on port 80/443 and the host must resolve to a reachable public address", 400);
        }

        var source = await _store.AddCustomSourceAsync(peerId, data.Name, data.Url, data.Community);

        // Trigger refresh so the peer receives the new source's prefixes immediately —
        // same pattern as CreatePeer/UpdatePeer. Pass ASN so shared-IP peers aren't refreshed.
        RequestPeerRefresh(peerId, peer);

        // Log the source Name, not the URL (query-string tokens are secrets).
        _logger.LogInformation("Added source '{Name}' to peer {PeerId}",
            SanitizeForLog(data.Name), SanitizeForLog(peerId));
        return ApiResponse.Ok(new { id = source.Id, name = source.Name, url = source.Url, community = source.Community, active = source.Active });
    }

    private async Task<ApiResponse> HandleDeleteSource(string peerId, string sourceId)
    {
        var peer = await _store.GetDbPeerByIdAsync(peerId);
        if (peer is null)
            return ApiResponse.Error("Peer not found", 404);

        if (!await _store.DeleteCustomSourceAsync(peerId, sourceId))
            return ApiResponse.Error($"Source '{sourceId}' not found", 404);

        // Trigger refresh so the source's prefixes are withdrawn immediately (ASN-scoped refresh).
        RequestPeerRefresh(peerId, peer);

        _logger.LogInformation("Deleted source {SourceId} from peer {PeerId}", SanitizeForLog(sourceId), SanitizeForLog(peerId));
        return ApiResponse.Ok(new { id = sourceId, deleted = true });
    }

    /// <summary>Validates and applies a user-source activation change, then schedules the owning peer's refresh.</summary>
    private async Task<ApiResponse> HandlePatchSource(string peerId, string sourceId, HttpListenerContext ctx)
    {
        var peer = await _store.GetDbPeerByIdAsync(peerId);
        if (peer is null)
            return ApiResponse.Error("Peer not found", 404);

        var (body, bodyError) = await ReadBodyAsync(ctx);
        if (bodyError is not null) return bodyError;
        var data = JsonSerializer.Deserialize<PatchSourceRequest>(body!, _jsonOpts);

        if (data is null || data.Active is null)
            return ApiResponse.Error("PATCH body must contain { \"active\": true/false }", 400);

        if (!await _store.SetSourceActiveAsync(peerId, sourceId, data.Active.Value))
            return ApiResponse.Error($"Source '{sourceId}' not found", 404);

        // Trigger refresh so toggling active/inactive takes effect immediately (ASN-scoped refresh).
        RequestPeerRefresh(peerId, peer);

        _logger.LogInformation("Source {SourceId} active={Active}", SanitizeForLog(sourceId), data.Active.Value);
        return ApiResponse.Ok(new { id = sourceId, active = data.Active.Value });
    }

    #endregion

    #region /api/peers/{id}/prefixes

    /// <summary>Exports the canonical peer projection as JSON or text, returning 503 instead of a partial route filter.</summary>
    private async Task<ApiResponse> HandleExportPrefixes(string peerId, HttpListenerContext ctx)
    {
        var peer = await _store.GetDbPeerByIdAsync(peerId);
        if (peer is null)
            return ApiResponse.Error("Peer not found", 404);
        if (peer.Asn is not uint asn)
            return ApiResponse.Error("Prefix export requires a peer with an identified ASN.", 409);

        using var budget = CreateExternalFetchBudget();
        PrefixExportResult export;
        try
        {
            export = await _prefixExport.ExportAsync(peer.Ip, asn, budget.Token);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("GET /api/peers/{Id}/prefixes exceeded the {Seconds:0}s external-fetch budget",
                SanitizeForLog(peerId), ExternalFetchBudget.TotalSeconds);
            return ApiResponse.Error("Prefix export exceeded its fetch budget; no partial list was returned.", 503);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GET /api/peers/{Id}/prefixes failed", SanitizeForLog(peerId));
            return ApiResponse.Error("Prefix export failed; no partial list was returned.", 503);
        }
        if (!export.Complete)
            return ApiResponse.Error("Prefix export is incomplete because a configured source failed; no partial list was returned.", 503);

        if ((ctx.Request.QueryString["format"] ?? "txt") == "json")
            return ApiResponse.Ok(export.Prefixes);

        ctx.Response.ContentType = "text/plain";
        return ApiResponse.Ok(string.Join("\n", export.Prefixes));
    }

    #endregion

    #region GET /api/asn-lists

    /// <summary>Returns ASN-list counts with explicit total/partial failure markers under the external-fetch budget.</summary>
    private async Task<ApiResponse> HandleGetAsnListsAsync()
    {
        // Bound the whole handler — see ExternalFetchBudget. Shutdown still propagates;
        // a count that cannot be fetched degrades to an explicit marker on its entry instead of
        // pinning the request for minutes.
        using var budget = CreateExternalFetchBudget();
        var ct = budget.Token;
        var lists = _config.RipeStat?.AsnLists ?? [];
        var result = new List<object>();

        foreach (var l in lists)
        {
            var prefixCount = 0;
            var attempted = 0;
            var failed = 0;
            if (l.Asns.Count > 0)
            {
                foreach (var asn in l.Asns)
                {
                    attempted++;
                    var count = await CountWithinSliceAsync(ct, $"AS{asn}", token => _prefixService.GetPrefixCountAsync(asn, token));
                    if (count is null) failed++;
                    else prefixCount += count.Value;
                }
            }
            else if (l.Country is not null)
            {
                attempted = 1;
                var count = await CountWithinSliceAsync(ct, "RU", async token => (await _prefixService.GetRuPrefixesAsync(token)).Count);
                if (count is null) failed = 1;
                else prefixCount = count.Value;
            }

            var allFailed = attempted > 0 && failed == attempted;
            var partial = failed > 0 && !allFailed;
            result.Add(new
            {
                id = l.Name,
                l.Name,
                l.Description,
                l.Country,
                Community = l.Community,
                // Never null: a client that formats the count should not have to special-case its
                // type. An unavailable count is 0 — countError is what tells it from an empty list.
                prefixCount,
                partial,
                countError = allFailed
                    ? "All configured sources failed; prefix count is unavailable."
                    : partial ? "Some sources failed; the count includes only successful sources." : null,
                type = l.Country is not null ? "country" : "asn"
            });
        }

        // Append the configured PrefixSources (static + dynamically loaded PrefixCatalogs) alongside
        // the legacy RipeStat ASN-lists, reusing the same response shape. "Kind" is intentionally not
        // exposed. One entry per source whatever its load state: the list is configuration, only the
        // count needs a load, and a slow or hanging source must neither shrink the list nor hold the
        // response for the whole budget.
        var seen = lists.Select(l => l.Name).ToHashSet();
        await EnsureCatalogsPrimedWithinBudgetAsync(ct);
        var effectiveSources = _prefixSources.GetAllSources();
        if (effectiveSources.Count == 0)
            effectiveSources = _config.PrefixSources ?? [];
        foreach (var source in effectiveSources)
        {
            if (!seen.Add(source.Name)) continue; // skip names already present (e.g. shared "ru")

            // A cached copy answers at once — no network and no TTL reload on the request path;
            // loads and reloads belong to the seeding, session builds and the auto-refresh timer.
            // A source never loaded gets the same short wait as the lists above, once per
            // PerCountRetryAfter: a hanging upstream must not tax every request with the slice.
            var cached = _prefixSources.TryGetCached(source.Name, out var prefixes);
            int? count;
            if (cached)
                count = prefixes!.Count;
            else if (_countRetryAt.TryGetValue(source.Name, out var retryAt) && Environment.TickCount64 < retryAt)
                count = null;
            else
            {
                count = await CountWithinSliceAsync(ct, $"source '{SanitizeForLog(source.Name)}'",
                    async token => (await _prefixSources.GetAsync(source.Name, token)).Count);
                if (count is null)
                    _countRetryAt[source.Name] = Environment.TickCount64 + (long)PerCountRetryAfter.TotalMilliseconds;
            }

            var hasUpdatedAt = _prefixSources.TryGetLastModified(source.Name, out var updatedAt);

            result.Add(new
            {
                id = source.Name,
                Name = source.Name,
                displayName = source.DisplayName ?? source.Name,
                Description = source.Description,
                Country = source.Country,
                Community = source.Community,
                deprecatedCommunities = source.DeprecatedCommunities,
                prefixCount = count ?? 0,
                countError = count is null ? "Prefix count is unavailable: the source is not loaded yet." : null,
                updatedAt = hasUpdatedAt ? updatedAt.UtcDateTime.ToString("O") : null,
                type = source.Type ?? (source.Kind == "asn" ? "asn" : "list")
            });
        }

        if (ct.IsCancellationRequested && !_shutdownCts.IsCancellationRequested)
            _logger.LogWarning(
                "GET /api/asn-lists exceeded the {Seconds:0}s external-fetch budget — serving partial prefix counts",
                ExternalFetchBudget.TotalSeconds);

        return ApiResponse.Ok(result);
    }

    /// <summary>
    /// Primes configured <c>PrefixCatalogs</c> off any lock within the caller's request budget.
    /// Budget exhaustion degrades to the currently loaded snapshot so API handlers still return a
    /// partial response (or validate against available sources); server shutdown still propagates.
    /// </summary>
    private async Task EnsureCatalogsPrimedWithinBudgetAsync(CancellationToken ct)
    {
        if ((_config.PrefixCatalogs?.Count ?? 0) == 0)
            return;
        try
        {
            await _prefixSources.EnsureCatalogsPrimedAsync(ct);
        }
        catch (OperationCanceledException) when (!_shutdownCts.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Catalog priming exceeded the {Seconds:0}s external-fetch budget — continuing with currently loaded sources.",
                ExternalFetchBudget.TotalSeconds);
        }
    }

    /// <summary>
    /// One count fetch under the request budget with the <see cref="PerCountWait"/> ceiling. An
    /// attempt that overruns its slice, or fails, ends as "unavailable" (<c>null</c>) instead of
    /// holding the response; shutdown still propagates. The slice token is the fetch's caller
    /// token, so an overrunning load is abandoned by its caller rather than left running, and no
    /// negative-cache entry is written for it. Linked to the budget token only — that token is
    /// already linked to shutdown, and <c>ExternalFetchBudgetTests</c> pins the single place the
    /// budget deadline is armed.
    /// </summary>
    private async Task<int?> CountWithinSliceAsync(CancellationToken ct, string what, Func<CancellationToken, Task<int>> fetch)
    {
        using var slice = CancellationTokenSource.CreateLinkedTokenSource(ct);
        slice.CancelAfter(PerCountWait);
        try
        {
            return await fetch(slice.Token);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return null;   // the slice or the budget fired — reported as unavailable by the caller
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get prefix count for {What}", what);
            return null;
        }
    }

    #endregion

    #region GET /api/community-scheme

    // Static community scheme for the per-peer custom categories, so the UI can show the community
    // a peer's custom prefixes / custom-AS prefixes will carry before they are advertised.
    // Config overrides win; otherwise the hardcoded defaults "<Asn>:100" / "<Asn>:200".
    private ApiResponse HandleGetCommunityScheme()
    {
        var asn = _config.Bgp.Asn;
        return ApiResponse.Ok(new
        {
            asn,
            customPrefixes = _config.CustomPrefixCommunity ?? $"{asn}:100",
            customAsns = _config.CustomAsnCommunity ?? $"{asn}:200"
        });
    }

    #endregion

    #region GET /api/sessions

    private ApiResponse HandleGetSessions()
    {
        return ApiResponse.Ok(new
        {
            active = _metrics.ActiveSessions
        });
    }

    #endregion

    #region GET /api/routes

    // The peer-owned rows are live, but the unowned seed rows are a STARTUP snapshot —
    // auto-refresh pushes updated source content to peers per-session; the seed rows themselves
    // are only rebuilt on restart. Operators reading this endpoint should treat seed counts
    // accordingly.
    private ApiResponse HandleGetRoutes()
    {
        var total = 0;
        var defaultCount = 0;
        var counts = new Dictionary<uint, int>();

        foreach (var route in _routeTable.Enumerate())
        {
            total++;
            var comms = route.Communities;
            if (comms.Count == 0)
            {
                defaultCount++;
            }
            else
            {
                for (var i = 0; i < comms.Count; i++)
                {
                    var c = comms[i];
                    counts[c] = counts.TryGetValue(c, out var existing) ? existing + 1 : 1;
                }
            }
        }

        var byCommunity = new Dictionary<string, int>(counts.Count + (defaultCount > 0 ? 1 : 0), StringComparer.Ordinal);
        if (defaultCount > 0)
            byCommunity["default"] = defaultCount;
        foreach (var (community, count) in counts)
            byCommunity[CommunityCodec.Format(community)] = count;

        return ApiResponse.Ok(new { total, byCommunity });
    }

    #endregion

    #region GET /api/as/{asn}/prefixes

    private async Task<ApiResponse> HandleGetAsnPrefixes(string asnStr, HttpListenerContext ctx)
    {
        if (!uint.TryParse(asnStr, out var asn))
            return ApiResponse.Error("Invalid ASN", 400);

        var countOnly = ctx.Request.QueryString["count"] == "true";

        if (countOnly)
        {
            // Same wall-clock budget as /api/asn-lists — a cold RIPEstat fetch is
            // minutes-scale and must not pin the request (and its in-flight slot) for the full
            // timeout×retries chain. Unlike those endpoints, a count cannot
            // degrade to a partial list, so budget expiry answers a stable 503; shutdown still
            // propagates.
            using var budget = CreateExternalFetchBudget();
            try
            {
                var count = await _prefixService.GetPrefixCountAsync(asn, budget.Token);
                return ApiResponse.Ok(new { asn, prefixCount = count });
            }
            catch (OperationCanceledException) when (!_shutdownCts.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "GET /api/as/{Asn}/prefixes exceeded the {Seconds:0}s external-fetch budget",
                    asn, ExternalFetchBudget.TotalSeconds);
                return ApiResponse.Error("The upstream prefix source did not respond in time", 503);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The shapes an upstream outage produces are a degraded dependency: a Warning and
                // a generic 503, so RIPEstat / provider internals do not reach the client.
                // Anything else is a server fault: an Error and the generic non-revealing mapping.
                // Cancellation (client disconnect / shutdown) is NOT an error — it propagates.
                if (ex is HttpRequestException or IOException or System.Net.Sockets.SocketException
                    or TimeoutException or InvalidOperationException or JsonException)
                {
                    _logger.LogWarning(ex, "GetAsnPrefixes failed for AS{Asn}", asn);
                    return ApiResponse.Error("The upstream prefix source failed", 503);
                }
                _logger.LogError(ex, "GetAsnPrefixes failed for AS{Asn}", asn);
                var (message, status) = MapExceptionToResponse(ex);
                return ApiResponse.Error(message, status);
            }
        }

        return ApiResponse.Ok(new { asn, message = "Use ?count=true for prefix count" });
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Strips CR/LF and other control characters (and truncates) from a user-controlled string so it
    /// cannot forge log lines when rendered by a log sink (CodeQL cs/log-forging). Structured logging
    /// (<c>{...}</c> placeholders) is the primary mitigation; this is defense-in-depth on the value.
    /// </summary>
    internal static string SanitizeForLog(string? value, int maxLength = 200) =>
        Contracts.LogSanitizer.SanitizeForLog(value, maxLength);

    /// <summary>Returns a descriptive 400 with both indexes for the first duplicate key, or null when all values are distinct.</summary>
    private static ApiResponse? FindDuplicateError<T>(
        IReadOnlyList<T>? values, string field, Func<T, string> keySelector)
    {
        if (values is null) return null;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < values.Count; i++)
        {
            var key = keySelector(values[i]) ?? string.Empty;
            if (seen.TryGetValue(key, out var first))
                return ApiResponse.Error(
                    $"{field} contains duplicate '{SanitizeForLog(key)}' at indexes {first} and {i}.", 400);
            seen[key] = i;
        }
        return null;
    }

    /// <summary>
    /// Parses a single user-supplied custom prefix CIDR ("<prefix>/<length>") into a validated
    /// (prefix, mask length) tuple, delegating to the canonical <see cref="PrefixCidr"/> parser.
    /// Host bits are masked to the network address (so <c>10.0.0.5/24</c> normalizes to
    /// <c>10.0.0.0/24</c> and dedups against the same network submitted via a file source); <c>/0</c>
    /// (the default route) is rejected — a route server must not originate a default from the API.
    /// Returns null on any failure so callers can reject the whole request with a 400 before touching
    /// the store (no partial mutation). Extracted as a pure helper for unit tests.
    /// </summary>
    internal static (string Prefix, byte Length)? ParseCustomPrefix(string? cidr)
    {
        if (!PrefixCidr.TryParse(cidr, out var prefix, out var length))
            return null;

        // Return the masked network address in dotted-quad form (matches how it is stored in the DB
        // and re-parsed by the BGP send path, so the round-trip is byte-identical).
        return (BgpConstants.UintToIPAddress(prefix).ToString(), length);
    }

    /// <summary>
    /// Validates a peer address and returns its canonical form, or <c>null</c> for unusable input.
    /// IPv4 must already use the canonical dotted quad shared with <see cref="PrefixCidr"/> — the
    /// inet_aton forms accepted by <see cref="IPAddress.TryParse"/> are rejected, never rewritten
    /// into a different target host. Valid IPv6 is accepted; mapped IPv6 normalizes to plain IPv4.
    /// Unspecified, loopback, multicast, and broadcast identities are rejected.
    /// </summary>
    internal static string? NormalizePeerIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return null;
        if (!IPAddress.TryParse(ip, out var address)) return null;
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            && !PrefixCidr.IsCanonicalIpv4(ip))
            return null;
        // Validate the embedded dotted quad too, then normalize mapped IPv6 to the listener's key.
        if (address.IsIPv4MappedToIPv6)
        {
            var lastColon = ip.LastIndexOf(':');
            if (lastColon < 0 || !PrefixCidr.IsCanonicalIpv4(ip.AsSpan(lastColon + 1)))
                return null;
            address = address.MapToIPv4();
        }
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && address.ScopeId != 0)
            return null;
        if (IsNonPeerAddress(address))
            return null;
        return address.ToString();
    }

    /// <summary>
    /// The unspecified, loopback, multicast, reserved (240/4) and (IPv4) broadcast addresses —
    /// unusable as a peer identity. internal static for unit tests.
    /// </summary>
    internal static bool IsNonPeerAddress(IPAddress address)
    {
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            address.TryWriteBytes(b, out _);
            return b[0] == 0                                                 // 0.0.0.0/8 — unspecified / current-network
                || b[0] == 127                                               // 127/8 — loopback
                || (b[0] & 0xE0) == 0xE0;                                    // 224/4 multicast + 240/4 reserved (incl. broadcast)
        }
        return IPAddress.IPv6Any.Equals(address)
            || IPAddress.IPv6Loopback.Equals(address)
            || address.IsIPv6Multicast;
    }

    /// <summary>
    /// Whether an AS number may be configured for a peer. Rejects exactly four values:
    /// <list type="bullet">
    /// <item><c>0</c> — RFC 7607 §2 requires an OPEN carrying peer AS 0 to be rejected with Bad Peer
    /// AS, which BGPLite does. Accepting it here produces a peer that is stored, shown in
    /// the UI, and can never establish a session.</item>
    /// <item><c>23456</c> — AS_TRANS is the RFC 6793 placeholder a 4-octet speaker puts in My AS; its
    /// real AS arrives in the capability, so no peer ever *is* AS_TRANS.</item>
    /// <item><c>65535</c> and <c>4294967295</c> — the Last ASNs reserved by RFC 7300.</item>
    /// </list>
    /// <para>
    /// The private ranges are deliberately NOT rejected. 64512–65534 (RFC 6996) and 4200000000–
    /// 4294967294 are exactly what a user of a route server peers with; excluding "4200000000+"
    /// would lock out real peers — that is the private 32-bit range. RFC 7300
    /// reserves only the two endpoints above.
    /// </para>
    /// </summary>
    internal static bool IsConfigurablePeerAsn(uint asn) =>
        asn is not (0 or BgpConstants.AsPath.AsTrans or 65535 or uint.MaxValue);

    /// <summary>Maximum stored length of a peer description — bounds what a client can persist per peer.</summary>
    internal const int MaxDescriptionLength = 512;

    /// <summary>
    /// Validates the peer fields shared by create and update, returning the error response to send or
    /// <c>null</c> when everything checks out. Runs BEFORE anything is persisted, so a rejected
    /// request leaves no trace.
    /// </summary>
    private static ApiResponse? ValidatePeerFields(string? description, IReadOnlyList<uint>? customAsns)
    {
        if (description is { Length: > MaxDescriptionLength })
            return ApiResponse.Error($"Description exceeds {MaxDescriptionLength} characters", 400);

        // Counted on the list as sent: duplicates are rejected separately, and the cap has to
        // hold before anything is persisted.
        if (customAsns is { Count: > MaxCustomAsnsPerPeer })
            return ApiResponse.Error($"A peer can have at most {MaxCustomAsnsPerPeer} custom AS numbers", 400);

        if (customAsns is not null)
        {
            foreach (var asn in customAsns)
            {
                // Custom ASNs are handed to RIPEstat to resolve the prefixes that AS originates, so
                // an unusable value becomes a lookup that can never return anything.
                if (!IsConfigurablePeerAsn(asn))
                    return ApiResponse.Error($"Invalid custom AS number: {asn}", 400);
            }
        }

        return null;
    }

    /// <summary>
    /// Subscription names must match something actually configured — an unknown
    /// name (typo, removed list) was stored and silently served zero prefixes forever. Returns
    /// the unknown names, or an empty list when every name resolves against the configured
    /// <c>RipeStat.AsnLists</c> or <c>PrefixSources</c>.
    /// </summary>
    internal static IReadOnlyList<string> FindUnknownSubscriptionNames(
        IEnumerable<string> names, AppConfig config, IPrefixSourceService? prefixSources = null)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        if (config.RipeStat?.AsnLists is { } lists)
            foreach (var l in lists)
                known.Add(l.Name);
        foreach (var source in config.PrefixSources ?? []) // YAML null = no sources
            known.Add(source.Name);
        if (prefixSources is not null)
            foreach (var source in prefixSources.GetAllSources())
                known.Add(source.Name);
        return names.Where(n => !known.Contains(n)).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Whether a peer-supplied community string satisfies the wire contract: a
    /// well-formed <c>ASN:VALUE</c> with both halves 0-65535 (RFC 1997 encoding; the same rule
    /// <see cref="CommunityCodec.Parse"/> enforces). Null/whitespace means "no community"
    /// and is valid.
    /// </summary>
    internal static bool IsValidCommunity(string? community)
    {
        if (string.IsNullOrWhiteSpace(community)) return true;
        try { CommunityCodec.Parse(community); return true; }
        catch (FormatException) { return false; }
    }

    private string GetClientIp(HttpListenerContext ctx)
    {
        var remote = ctx.Request.RemoteEndPoint?.Address;
        var resolved = ResolveClientIp(
            remote,
            ctx.Request.Headers["X-Forwarded-For"],
            ctx.Request.Headers["X-Real-IP"],
            Volatile.Read(ref _trustedProxyNetworks),
            Volatile.Read(ref _trustXRealIp) != 0);
        WarnWhenProxyHidesClientIp(remote, resolved);
        return resolved;
    }

    /// <summary>
    /// A trusted proxy whose request carries no usable <c>X-Forwarded-For</c> hop (and no
    /// opted-in <c>X-Real-IP</c>) collapses all its traffic into one client identity — the proxy
    /// address: every client behind it shares a rate-limit bucket and <c>/api/me</c> data. Logs a
    /// warning once so a misconfigured proxy is visible without spamming every request.
    /// </summary>
    private void WarnWhenProxyHidesClientIp(IPAddress? remote, string resolved)
    {
        if (remote is null) return;
        var normalized = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
        var trusted = Volatile.Read(ref _trustedProxyNetworks);
        if (trusted.Count == 0 || !trusted.Any(n => n.Contains(normalized))) return;
        if (!string.Equals(resolved, normalized.ToString(), StringComparison.Ordinal)) return;
        if (Interlocked.Exchange(ref _warnedProxyWithoutClientIp, 1) != 0) return;
        _logger.LogWarning(
            "Trusted-proxy request from {Remote} carries no usable X-Forwarded-For / X-Real-IP — all its " +
            "clients share one rate-limit bucket and /api/me identity. Configure the proxy to append " +
            "X-Forwarded-For (or to overwrite X-Real-IP and set Api.TrustXRealIp: true).",
            normalized.ToString());
    }

    /// <summary>
    /// Builds the per-client-IP token-bucket rate limiter for the management API. Each distinct
    /// resolved client IP (see <see cref="GetClientIp"/>) gets its own token bucket; a request is
    /// rejected with 429 once the resolved client's token bucket is drained. Tunable via <see cref="ApiRateLimitConfig"/>; the
    /// limiter is only created when the operator opts in (ApiRateLimit section present + Enabled).
    /// Extracted as a pure factory for unit tests. The registry evicts idle IP partitions —
    /// <see cref="PartitionedRateLimiter"/> kept every IP ever seen (and its replenishment timer)
    /// for the process lifetime.
    /// </summary>
    internal static ClientIpRateLimiter CreateRateLimiter(ApiRateLimitConfig cfg)
    {
        return new ClientIpRateLimiter(cfg);
    }

    /// <summary>
    /// Builds the GLOBAL concurrency limiter for the management API. A single non-partitioned
    /// <see cref="ConcurrencyLimiter"/> with <see cref="ConcurrencyLimiterOptions.PermitLimit"/> =
    /// <see cref="ApiRateLimitConfig.MaxConcurrentRequests"/> and
    /// <see cref="ConcurrencyLimiterOptions.QueueLimit"/> = 0, so at most PermitLimit requests run at
    /// once across ALL clients; the next is denied immediately (503) rather than queued. Only created
    /// when the operator opts in (MaxConcurrentRequests &gt; 0 and ApiRateLimit enabled). Extracted as a
    /// pure factory for unit tests.
    /// </summary>
    internal static ConcurrencyLimiter CreateConcurrencyLimiter(ApiRateLimitConfig cfg)
    {
        var options = new ConcurrencyLimiterOptions
        {
            PermitLimit = Math.Max(1, cfg.MaxConcurrentRequests),
            QueueLimit = 0,         // deny immediately (503) when at capacity — never queue
        };
        return new ConcurrencyLimiter(options);
    }

    /// <summary>
    /// Resolves the real client IP from the connection's remote endpoint and forwarding headers.
    /// Forwarding headers are honored ONLY when the immediate peer (<paramref name="remote"/>) is a
    /// configured trusted proxy — a direct client cannot inject <c>X-Forwarded-For</c> /
    /// <c>X-Real-IP</c>. <c>X-Forwarded-For</c> is walked right-to-left and the first hop that is not
    /// itself a trusted proxy is returned, defeating injection through the proxy. <c>X-Real-IP</c> is
    /// consulted only when <paramref name="trustXRealIp"/> is set — unlike XFF its value cannot
    /// be verified against the trusted-hop chain. Extracted as a pure function so the security logic
    /// is unit-testable without an HttpListener.
    /// </summary>
    internal static string ResolveClientIp(IPAddress? remote, string? xForwardedFor, string? xRealIp, IReadOnlyList<IPNetwork> trustedProxies, bool trustXRealIp)
    {
        if (remote is null) return "unknown";

        // HttpListener on a dual-stack (http://+) listener reports IPv4 peers as IPv4-mapped IPv6
        // (::ffff:x.x.x.x); normalize so IPv4 trusted-proxy CIDRs match and the returned string is clean.
        IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
        remote = Normalize(remote);

        bool IsTrusted(IPAddress ip) => trustedProxies.Count > 0 && trustedProxies.Any(n => n.Contains(ip));

        // Direct (non-proxy) client: never trust client-supplied forwarding headers.
        if (!IsTrusted(remote))
            return remote.ToString();

        // Trusted proxy: recover the original client from X-Forwarded-For, walking right-to-left past
        // trusted hops (the proxy appends the real client on the right; attacker-controlled entries
        // land on the left and are skipped).
        if (!string.IsNullOrWhiteSpace(xForwardedFor))
        {
            foreach (var raw in xForwardedFor.Split(',').Reverse())
            {
                var hop = raw.Trim();
                if (hop.Length == 0) continue;
                if (!IPAddress.TryParse(hop, out var ip))
                    break; // stop walking left on unparseable hop so spoofed left entries are never reached
                var normalized = Normalize(ip);
                if (!IsTrusted(normalized)) return normalized.ToString();
            }
        }

        // X-Real-IP is consulted only on operator opt-in: unlike XFF it cannot be verified against
        // the trusted-hop chain — a proxy that passes it through instead of overwriting it makes it
        // attacker-controlled. Validate + normalize (no garbage, e.g. newlines for log forging);
        // fall back to the proxy address if it isn't a parseable IP.
        if (trustXRealIp && !string.IsNullOrWhiteSpace(xRealIp) && IPAddress.TryParse(xRealIp.Trim(), out var realAddr))
            return Normalize(realAddr).ToString();

        return remote.ToString();
    }

    /// <summary>Parses configured TrustedProxies CIDRs (or bare IPs → /32 or /128) into IPNetworks.
    /// Unparseable entries are logged and skipped (that CIDR simply won't be trusted).</summary>
    private IReadOnlyList<IPNetwork> ParseTrustedProxies(List<string>? cidrs)
    {
        var nets = new List<IPNetwork>();
        if (cidrs is null || cidrs.Count == 0) return nets;

        foreach (var entry in cidrs)
        {
            var s = entry.Trim();
            if (s.Length == 0) continue;

            if (IPNetwork.TryParse(s, out var net)) { nets.Add(net); continue; }

            if (IPAddress.TryParse(s, out var ip))
            {
                nets.Add(new IPNetwork(ip, ip.GetAddressBytes().Length * 8)); // /32 (IPv4) or /128 (IPv6)
                continue;
            }

            _logger.LogWarning("Ignoring unparseable TrustedProxies entry '{Entry}'.", s);
        }
        return nets;
    }

    private async Task WriteResponse(HttpListenerContext ctx, ApiResponse response)
    {
        ctx.Response.StatusCode = response.StatusCode;
        // A handler may pin a content type (the txt prefix export sets text/plain);
        // defaulting unconditionally made every such response double-serialized — JSON content
        // type, JSON-quoted body with escaped newlines. Only JSON responses get the serializer.
        if (string.IsNullOrEmpty(ctx.Response.ContentType))
            ctx.Response.ContentType = "application/json";
        if (response.Body is string raw && !string.Equals(ctx.Response.ContentType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            // A plain-string body with a pinned non-JSON content type is written verbatim.
            await using var writer = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 16384, leaveOpen: true);
            await writer.WriteAsync(raw);
            await writer.FlushAsync();
        }
        else
        {
            // Stream UTF-8 JSON directly to the response body without an intermediate UTF-16 string.
            await JsonSerializer.SerializeAsync(ctx.Response.OutputStream, response.Body, _jsonOpts);
        }
        ctx.Response.Close();
    }

    /// <summary>
    /// Resolves the CORS <c>Access-Control-Allow-Origin</c> value for a request. Returns the
    /// request's own <paramref name="requestOrigin"/> when it is non-empty AND exactly matches an
    /// entry in <paramref name="allowed"/> (case-insensitive) — never <c>"*"</c> and never a
    /// non-allowlisted origin, so an untrusted client cannot trick the API into reflecting an
    /// arbitrary origin. Returns <c>null</c> for an absent/empty origin or an empty/absent
    /// allowlist, which <see cref="AddCorsHeaders"/> maps to "no CORS headers emitted" (CORS
    /// disabled — the secure default). Extracted as a pure function for unit tests.
    /// </summary>
    internal static string? ResolveCorsOrigin(string? requestOrigin, IReadOnlyList<string>? allowed)
    {
        if (string.IsNullOrEmpty(requestOrigin)) return null;
        if (allowed is null || allowed.Count == 0) return null;
        foreach (var entry in allowed)
        {
            if (string.Equals(entry, requestOrigin, StringComparison.OrdinalIgnoreCase))
                return requestOrigin;
        }
        return null;
    }

    private void AddCorsHeaders(HttpListenerContext ctx)
    {
        // Gate CORS on an explicit origin allowlist. ResolveCorsOrigin returns the request's
        // own Origin only when allowlisted, else null. Null => emit NO Access-Control-Allow-Origin
        // (CORS disabled — secure default); matched => reflect the origin with Vary: Origin so caches
        // key by origin. Allow-Methods/Allow-Headers are emitted only alongside a real ACAO.
        // The allowlist is read off the live field so a hot reload of CorsAllowedOrigins
        // takes effect on the next request without a restart.
        var origin = ResolveCorsOrigin(ctx.Request.Headers["Origin"], Volatile.Read(ref _corsAllowedOrigins));
        if (origin is null) return;
        ctx.Response.Headers.Add("Access-Control-Allow-Origin", origin);
        ctx.Response.Headers.Add("Vary", "Origin");
        ctx.Response.Headers.Add("Access-Control-Allow-Methods", "GET, POST, PUT, PATCH, DELETE, OPTIONS");
        ctx.Response.Headers.Add("Access-Control-Allow-Headers", "Content-Type");
    }

    #endregion

    private int _disposed;

    /// <summary>Cancels request work and releases listeners, limiters, and mutation gates exactly once.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        // Direct Dispose (embedded use, tests) skips StopAsync — cancel the shutdown
        // token here too so in-flight provider work observes shutdown. Still never disposed:
        // abandoned handlers may hold its token (a disposed source's Token getter throws ODE).
        _shutdownCts.Cancel();
        _cts.Cancel();
        _cts.Dispose();
        DisposeRetiredLimiters();
        // At shutdown no requests are in-flight, so disposing the current limiters is safe
        // (unlike ApplyConfig mid-flight, where old ones are parked for later disposal).
        Volatile.Read(ref _rateLimiter)?.Dispose();
        Volatile.Read(ref _concurrencyLimiter)?.Dispose();
        _inflightCap.Dispose();
        _md5MutationGate.Dispose();
        _listener?.Close();
    }

    private record CreatePeerRequest(string Ip, uint Asn, string? Description, [property: JsonPropertyName("lists")] List<string>? AsnLists, List<string>? CustomPrefixes, List<uint>? CustomAsns, int? MaxPrefix, string? Md5Password);
    private record UpdatePeerRequest(string? Description, [property: JsonPropertyName("lists")] List<string>? Lists, List<string>? CustomPrefixes, List<uint>? CustomAsns, int? MaxPrefix, string? Md5Password);
    private record AddSourceRequest(string Name, string Url, string? Community);
    private record PatchSourceRequest([property: JsonPropertyName("active")] bool? Active);

    internal record ApiResponse(object? Body, int StatusCode = 200)
    {
        public static ApiResponse Ok(object data) => new(data);
        public static ApiResponse Error(string message, int code) => new(new { error = message }, code);
    }

    private static readonly JsonSerializerOptions _jsonOpts = new() { PropertyNameCaseInsensitive = true };
}
