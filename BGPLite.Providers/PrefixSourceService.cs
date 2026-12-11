using System.Collections.Concurrent;
using BGPLite.Configuration;
using BGPLite.Protocol;
using Microsoft.Extensions.Logging;

namespace BGPLite.Providers;

/// <summary>
/// Loads configured <see cref="PrefixSourceConfig"/> entries through the provider factory,
/// keeping results in an in-memory TTL cache. Per-source failures fall back to a stale cached
/// copy (if any) or a short-lived negative entry, never breaking startup. The source named by
/// <see cref="AppConfig.DefaultPrefixSource"/> is exposed as the RU/default set.
/// <para>Stores ETag/Last-Modified per source for conditional re-fetches (304 Not Modified).</para>
/// </summary>
public sealed class PrefixSourceService : IPrefixSourceService
{
    private readonly AppConfig _config;
    private readonly PrefixSourceProviderFactory _factory;
    private readonly ILogger<PrefixSourceService> _logger;
    private readonly TimeSpan _cacheTtl;
    private readonly TimeSpan _negativeTtl;
    private readonly TimeProvider _timeProvider;
    private readonly PrefixCatalogLoader? _catalogLoader;
    // Convergence: started whenever a load detects an actual content change, regardless of which
    // entry point triggered the load (connect-path GetAsync vs. auto-refresh RefreshAsync). Without this,
    // a connect-path load that silently updated the cache would mask the change from a subsequent
    // RefreshAsync (which would see already-new data and report unchanged) — leaving established peers
    // on stale routes. The callback is wired in Program.cs to ISessionManager.RefreshAllEstablishedAsync
    // and is handed to the thread pool, never awaited by the load — see StartPush.
    private readonly Func<string, Task>? _onSourceChanged;
    // Pushes handed to the thread pool and not finished yet. The count rises on the caller's flow
    // before the load returns, so a test can await zero before asserting on how many were started.
    private int _pendingPushes;
    internal int PendingPushes => Volatile.Read(ref _pendingPushes);
    // Fired on EVERY committed content change (including RefreshAsync, which never fires
    // _onSourceChanged). The RU projection's cache-layer consumer (PrefixService) subscribes to
    // invalidate its projection so the next rebuild re-projects from the committed content.
    public event Action<string>? ContentCommitted;
    // Static sources from appsettings.yml (always take precedence over catalog entries on ID clash).
    private readonly List<PrefixSourceConfig> _staticSources;
    // Atomic snapshot of static + catalog sources (replaced wholesale when a catalog updates).
    private SourceSnapshot _effectiveSources;
    // Per-catalog cached state (sources + ETag/LastModified) for stale-on-failure and 304 checks.
    private readonly Dictionary<string, CatalogState> _catalogStates = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _catalogGate = new(1, 1);
    private volatile bool _catalogsPrimed;
    // UTC ticks before which EnsureCatalogsPrimedAsync backs off after a partial/failed startup prime.
    private long _nextCatalogPrimeRetryTicks;

    // Name → (prefix list, cached at, is negative, ETag, LastModified). Negative entries use _negativeTtl.
    // ETag/LastModified enable conditional re-fetches (If-None-Match / If-Modified-Since → 304).
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new();
    // Name → gate serializing the cache-miss fetch path (prevents thundering-herd on cold/expired keys).
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public PrefixSourceService(
        AppConfig config,
        PrefixSourceProviderFactory factory,
        ILogger<PrefixSourceService> logger,
        TimeSpan? cacheTtl = null,
        TimeSpan? negativeTtl = null,
        TimeProvider? timeProvider = null,
        Func<string, Task>? onSourceChanged = null,
        PrefixCatalogLoader? catalogLoader = null)
    {
        // "PrefixSources:" (YAML null) is a documented-valid "no sources" config.
        var duplicate = (config.PrefixSources ?? [])
            .GroupBy(s => s.Name)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
            throw new InvalidOperationException(
                $"Duplicate prefix source name '{duplicate.Key}'. Each PrefixSources entry must have a unique Name.");

        _config = config;
        _factory = factory;
        _logger = logger;
        _cacheTtl = cacheTtl ?? TimeSpan.FromHours(1);
        _negativeTtl = negativeTtl ?? TimeSpan.FromSeconds(30);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onSourceChanged = onSourceChanged;
        _catalogLoader = catalogLoader;
        _staticSources = [.. (config.PrefixSources ?? [])];
        _effectiveSources = BuildSnapshot(_staticSources, []);
    }

    /// <inheritdoc cref="IPrefixSourceService.GetAsync" />
    /// <remarks>
    /// Failures PROPAGATE — deliberately identical to <see cref="LoadDefaultAsync"/> and unlike
    /// the old "empty list if failed" behavior. An empty list is a legitimate result (the operator
    /// emptied the source) and must stay distinguishable from "the fetch failed": the outbound
    /// route build counts one attempt per source and suppresses the RU fallback only when EVERY
    /// attempt failed, so a swallowed failure here made that gate unreachable and a peer whose
    /// only source was down received the whole RU table it never subscribed to.
    /// <para>
    /// A fresh NEGATIVE entry is failure backoff rather than content (the negative entry is only
    /// ever written by the failure path inside <see cref="LoadCachedAsync"/>, and a repeat call
    /// inside the negative TTL returns it as a fresh empty list without throwing) — so it throws
    /// too, exactly as <see cref="LoadDefaultAsync"/> does.
    /// </para>
    /// </remarks>
    public IReadOnlyList<PrefixSourceConfig> GetAllSources() =>
        Volatile.Read(ref _effectiveSources).Ordered;

    public bool TryGetSource(string name, out PrefixSourceConfig? source) =>
        Volatile.Read(ref _effectiveSources).ByName.TryGetValue(name, out source);

    public Task<bool> RefreshCatalogsAsync(CancellationToken ct = default) =>
        RefreshCatalogsCoreAsync(onlyIfUnprimed: false, ct);

    public async Task EnsureCatalogsPrimedAsync(CancellationToken ct = default)
    {
        if (_catalogsPrimed || _catalogLoader is null || (_config.PrefixCatalogs?.Count ?? 0) == 0)
            return;
        var retryTicks = Volatile.Read(ref _nextCatalogPrimeRetryTicks);
        if (retryTicks > 0 && _timeProvider.GetUtcNow().UtcTicks < retryTicks)
            return;
        await RefreshCatalogsCoreAsync(onlyIfUnprimed: true, ct);
    }

    private async Task<bool> RefreshCatalogsCoreAsync(bool onlyIfUnprimed, CancellationToken ct)
    {
        var catalogs = _config.PrefixCatalogs ?? [];
        if (catalogs.Count == 0 || _catalogLoader is null)
            return false;

        List<string>? changedOrRemovedNames = null;
        bool anyUpdated;

        await _catalogGate.WaitAsync(ct);
        try
        {
            if (onlyIfUnprimed)
            {
                if (_catalogsPrimed)
                    return false;
                var retryTicks = Volatile.Read(ref _nextCatalogPrimeRetryTicks);
                if (retryTicks > 0 && _timeProvider.GetUtcNow().UtcTicks < retryTicks)
                    return false;
            }

            // Stage per-catalog updates until the full pass finishes without cancellation so
            // a mid-pass cancel never commits catalog A's validators without publishing its snapshot.
            var staged = new Dictionary<string, CatalogState>(StringComparer.Ordinal);
            anyUpdated = false;
            foreach (var catalog in catalogs)
            {
                _catalogStates.TryGetValue(catalog.Name, out var prev);
                try
                {
                    var loaded = await _catalogLoader.LoadAsync(
                        catalog,
                        _config.Bgp.Asn,
                        prev?.ETag,
                        prev?.LastModified,
                        ct);

                    if (loaded.NotModified)
                    {
                        if (prev is not null)
                            staged[catalog.Name] = prev with
                            {
                                ETag = loaded.ETag ?? prev.ETag,
                                LastModified = loaded.LastModified ?? prev.LastModified,
                            };
                        continue;
                    }

                    if (prev is null || !SameCatalogSources(prev.Sources, loaded.Sources))
                        anyUpdated = true;

                    staged[catalog.Name] = new CatalogState(loaded.Sources, loaded.ETag, loaded.LastModified);
                    _logger.LogInformation("Prefix catalog '{Name}': loaded {Count} source(s).",
                        LogSanitizer.SanitizeForLog(catalog.Name), loaded.Sources.Count);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Prefix catalog '{Name}' fetch failed — keeping {Count} previously loaded source(s).",
                        LogSanitizer.SanitizeForLog(catalog.Name), prev?.Sources.Count ?? 0);
                }
            }

            foreach (var (name, state) in staged)
                _catalogStates[name] = state;

            if (anyUpdated)
            {
                var prevSnapshot = Volatile.Read(ref _effectiveSources);
                var mergedCatalogSources = new List<PrefixSourceConfig>();
                foreach (var catalog in catalogs)
                    if (_catalogStates.TryGetValue(catalog.Name, out var state))
                        mergedCatalogSources.AddRange(state.Sources);

                var newSnapshot = BuildSnapshot(_staticSources, mergedCatalogSources);
                changedOrRemovedNames = CollectChangedSourceNames(prevSnapshot, newSnapshot);

                // Evict cached prefix lists and validators for sources that were removed, newly
                // added, or whose fetch identity (URL/Kind/Path/Headers) changed so a subsequent
                // load cannot serve stale prefixes or send old ETag/Last-Modified to a new URL.
                foreach (var name in changedOrRemovedNames)
                {
                    var hadPrev = prevSnapshot.ByName.TryGetValue(name, out var oldSrc);
                    var hasNew = newSnapshot.ByName.TryGetValue(name, out var newSrc);
                    if (!hadPrev || !hasNew || !SameFetchIdentity(oldSrc!, newSrc!))
                        _cache.TryRemove(name, out _);
                }

                Volatile.Write(ref _effectiveSources, newSnapshot);
            }

            var allLoaded = catalogs.All(c => _catalogStates.ContainsKey(c.Name));
            var wasPrimed = _catalogsPrimed;
            _catalogsPrimed = allLoaded;
            if (allLoaded)
            {
                Volatile.Write(ref _nextCatalogPrimeRetryTicks, 0);
                if (!wasPrimed
                    && !string.IsNullOrWhiteSpace(_config.DefaultPrefixSource)
                    && !TryGetSource(_config.DefaultPrefixSource, out _))
                {
                    _logger.LogError(
                        "DefaultPrefixSource '{Name}' did not resolve from any static PrefixSources or configured PrefixCatalogs — unconfigured peers will receive zero default prefixes.",
                        LogSanitizer.SanitizeForLog(_config.DefaultPrefixSource));
                }
            }
            else
            {
                Volatile.Write(ref _nextCatalogPrimeRetryTicks, _timeProvider.GetUtcNow().UtcTicks + _negativeTtl.Ticks);
            }
        }
        finally
        {
            _catalogGate.Release();
        }

        // Notify cache-layer projections (such as PrefixService's RU cache) AFTER releasing _catalogGate.
        if (changedOrRemovedNames is { Count: > 0 })
        {
            foreach (var name in changedOrRemovedNames)
            {
                try { ContentCommitted?.Invoke(name); }
                catch (Exception ex) { _logger.LogWarning(ex, "ContentCommitted handler failed for '{Name}'.", name); }
            }
        }

        return anyUpdated;
    }

    public async Task<IReadOnlyList<IpPrefix>> GetAsync(string name, CancellationToken ct = default)
    {
        if (!TryGetSource(name, out var source))
        {
            await EnsureCatalogsPrimedAsync(ct);
            if (!TryGetSource(name, out source))
            {
                if ((_config.PrefixCatalogs?.Count ?? 0) > 0 && !_catalogsPrimed)
                    throw new InvalidOperationException(
                        $"Prefix source '{name}' is unavailable because one or more configured prefix catalogs failed to load.");
                _logger.LogWarning("Prefix source '{Name}' not found in configuration.", name);
                return [];
            }
        }

        var prefixes = (await LoadCachedAsync(source!, ct)).Prefixes;

        if (prefixes.Count == 0 && _cache.TryGetValue(name, out var entry) &&
            entry.Negative && _timeProvider.GetUtcNow().UtcDateTime - entry.CachedAt < _negativeTtl)
        {
            throw new InvalidOperationException(
                $"Prefix source '{name}' is in failure backoff — the last load failed within the last {_negativeTtl.TotalSeconds:0}s.");
        }

        return prefixes;
    }

    /// <inheritdoc cref="IPrefixSourceService.LoadDefaultAsync" />
    /// <remarks>
    /// Deliberately different from <see cref="GetAsync"/> in two ways: the
    /// <c>onSourceChanged</c> callback is NOT fired (the caller owns the push, off its own locks),
    /// and failures PROPAGATE instead of collapsing to <c>[]</c> — the RU caller
    /// (<c>PrefixService.GetRuPrefixesAsync</c>) has stale-on-failure handling that a swallowed
    /// exception would defeat (a failed cold load must not be cached as a positive empty set).
    /// </remarks>
    public async Task<(IReadOnlyList<IpPrefix> Prefixes, bool Changed)> LoadDefaultAsync(CancellationToken ct = default)
    {
        var defaultName = _config.DefaultPrefixSource;
        if (string.IsNullOrWhiteSpace(defaultName))
            return ([], false);

        if (!TryGetSource(defaultName, out var source))
        {
            await EnsureCatalogsPrimedAsync(ct);
            if (!TryGetSource(defaultName, out source))
            {
                if ((_config.PrefixCatalogs?.Count ?? 0) > 0 && !_catalogsPrimed)
                    throw new InvalidOperationException(
                        $"Default prefix source '{defaultName}' is unavailable because one or more configured prefix catalogs failed to load.");
                _logger.LogWarning("DefaultPrefixSource '{Name}' does not match any configured source.", defaultName);
                return ([], false);
            }
        }

        var (prefixes, changed) = await LoadCachedAsync(source!, ct, triggerCallback: false);

        // An empty result served from a fresh NEGATIVE entry is failure backoff, not
        // content. The negative entry is only ever written by the failure path above, so a
        // negative hit means "the last real load failed" — surface it as a failure so the RU
        // caller stale-serves (or throws) instead of positively caching an empty set for the full
        // RU TTL. A legitimately empty source writes a NON-negative entry and passes through.
        if (prefixes.Count == 0 && _cache.TryGetValue(source!.Name, out var entry) &&
            entry.Negative && _timeProvider.GetUtcNow().UtcDateTime - entry.CachedAt < _negativeTtl)
        {
            throw new InvalidOperationException(
                $"Default prefix source '{defaultName}' is in failure backoff — the last load failed within the last {_negativeTtl.TotalSeconds:0}s.");
        }

        return (prefixes, changed);
    }

    public async Task<IReadOnlyList<(PrefixSourceConfig Source, IReadOnlyList<IpPrefix> Prefixes)>> LoadAllAsync(CancellationToken ct = default)
    {
        await EnsureCatalogsPrimedAsync(ct);
        var result = new List<(PrefixSourceConfig Source, IReadOnlyList<IpPrefix> Prefixes)>();
        foreach (var source in GetAllSources())
        {
            IReadOnlyList<IpPrefix> prefixes;
            try { prefixes = (await LoadCachedAsync(source, ct)).Prefixes; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }  // only CALLER cancellation propagates — a foreign-token OCE (the fetch budget firing on a live ct) must stay a per-source failure below
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load prefix source '{Name}' ({Kind}).", source.Name, source.Kind);
                prefixes = [];
            }
            result.Add((source, prefixes));
        }
        return result;
    }

    public async Task WarmUpAsync(CancellationToken ct = default)
    {
        foreach (var (source, prefixes) in await LoadAllAsync(ct))
            _logger.LogInformation("WarmUp: source '{Name}' — {Count} prefixes", source.Name, prefixes.Count);
    }

    /// <summary>
    /// Force-refresh a single source, bypassing the TTL. Returns whether the content actually
    /// changed. Used by the auto-refresh timer, which polls each source on its own interval (jittered
    /// between sources) — so the timer owns timing AND the peer push (LoopAsync aggregates all changed
    /// sources into ONE RefreshAllEstablishedAsync call), this method owns only the atomic load+compare.
    /// Therefore it does NOT fire the onSourceChanged callback — that would cause a double push (once
    /// per changed source here, once aggregated in LoopAsync). The connect-path (GetAsync) DOES fire
    /// the callback, because it is not part of the auto-refresh aggregation.
    /// </summary>
    public async Task<bool> RefreshAsync(string sourceName, CancellationToken ct = default)
    {
        if (!TryGetSource(sourceName, out var source))
        {
            _logger.LogWarning("Auto-refresh: source '{Name}' not found in configuration.", sourceName);
            return false;
        }
        try
        {
            var (_, changed) = await LoadCachedAsync(source!, ct, forceRefresh: true, triggerCallback: false);
            return changed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }  // only CALLER cancellation propagates — a foreign-token OCE (the fetch budget firing on a live ct) must stay a per-source failure below
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-refresh: failed to reload source '{Name}'.", source!.Name);
            return false;
        }
    }

    /// <summary>
    /// Whether the source supports conditional requests (ETag/Last-Modified). The auto-refresh
    /// timer uses this to pick the poll interval: conditional sources poll at <c>IntervalSeconds</c>
    /// (304s are cheap), non-conditional at the longer <c>NoEtagIntervalSeconds</c>.
    /// </summary>
    public bool SourceSupportsConditional(string sourceName)
    {
        if (!TryGetSource(sourceName, out var source))
            return true; // conservative: treat unknown as conditional (short interval)
        try { return _factory.Get(source!.Kind).SupportsConditionalRequests; }
        catch { return true; } // unknown Kind — conservative default
    }

    /// <inheritdoc />
    public bool TryGetCached(string name, out IReadOnlyList<IpPrefix>? prefixes)
    {
        if (TryGetSource(name, out var currentSource)
            && _cache.TryGetValue(name, out var entry)
            && !entry.Negative
            && string.Equals(entry.SourceKey, GetSourceCacheKey(currentSource!), StringComparison.Ordinal))
        {
            prefixes = entry.List;
            return true;
        }
        prefixes = null;
        return false;
    }

    /// <inheritdoc />
    public bool TryGetLastModified(string name, out DateTimeOffset lastModified)
    {
        if (TryGetSource(name, out var currentSource)
            && _cache.TryGetValue(name, out var entry)
            && !entry.Negative
            && string.Equals(entry.SourceKey, GetSourceCacheKey(currentSource!), StringComparison.Ordinal))
        {
            lastModified = entry.LastModified
                ?? entry.LastChangedAt
                ?? new DateTimeOffset(entry.CachedAt, TimeSpan.Zero);
            return true;
        }
        lastModified = default;
        return false;
    }

    /// <summary>
    /// Loads <paramref name="source"/> through the cache, returning the prefix list plus whether the
    /// content actually changed on this load. <paramref name="forceRefresh"/> bypasses the TTL
    /// (used by the auto-refresh timer). <c>Changed</c> is computed INSIDE the per-source gate —
    /// atomically with the cache write — so a concurrent <c>GetAsync</c> cannot insert a newer list
    /// between the before/after snapshots (the prior TOCTOU that masked real changes). When a change
    /// is detected (by any entry point), the push is started AFTER releasing the gate, so the callback
    /// (peer refresh) can't deadlock on the per-source lock — and the load does not wait for it.
    /// </summary>
    private async Task<(IReadOnlyList<IpPrefix> Prefixes, bool Changed)> LoadCachedAsync(
        PrefixSourceConfig source, CancellationToken ct, bool forceRefresh = false, bool triggerCallback = true)
    {
        var sourceKey = GetSourceCacheKey(source);
        if (!forceRefresh && TryGetFresh(source.Name, sourceKey, out var fresh))
            return (fresh, Changed: false);

        var gate = _locks.GetOrAdd(source.Name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        bool changed;
        IReadOnlyList<IpPrefix> loaded;
        try
        {
            if (!forceRefresh && TryGetFresh(source.Name, sourceKey, out var rechecked))
                return (rechecked, Changed: false);

            // Read stale validators for the conditional request — only when the cached entry belongs
            // to the same source fetch identity (prevents sending URL A's ETag to URL B after a catalog update).
            string? etag = null;
            DateTimeOffset? lastModified = null;
            CacheEntry? stale = null;
            if (_cache.TryGetValue(source.Name, out var cached)
                && !cached.Negative
                && string.Equals(cached.SourceKey, sourceKey, StringComparison.Ordinal))
            {
                stale = cached;
                etag = stale.ETag;
                lastModified = stale.LastModified;
            }

            SourceLoadResult result;
            try
            {
                var provider = _factory.Get(source.Kind);
                result = await provider.LoadAsync(source, etag, lastModified, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }  // only CALLER cancellation propagates — a foreign-token OCE (the fetch budget firing on a live ct) must stay a per-source failure below
            catch
            {
                if (_cache.TryGetValue(source.Name, out var staleCopy)
                    && !staleCopy.Negative
                    && string.Equals(staleCopy.SourceKey, sourceKey, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Source '{Name}' load failed; serving cached copy ({Count} prefixes).",
                        source.Name, staleCopy.List.Count);
                    // Serving stale: no content change relative to what's already cached.
                    return (staleCopy.List, Changed: false);
                }
                _cache[source.Name] = new CacheEntry([], _timeProvider.GetUtcNow().UtcDateTime, true, SourceKey: sourceKey);
                throw;
            }

            // 304 Not Modified — keep existing data, just refresh the timestamp + validators.
            if (result.NotModified)
            {
                if (_cache.TryGetValue(source.Name, out var existing)
                    && !existing.Negative
                    && string.Equals(existing.SourceKey, sourceKey, StringComparison.Ordinal))
                {
                    _cache[source.Name] = existing with
                    {
                        CachedAt = _timeProvider.GetUtcNow().UtcDateTime,
                        ETag = result.ETag ?? existing.ETag,
                        LastModified = result.LastModified ?? existing.LastModified
                    };
                    return (existing.List, Changed: false);
                }
                // No prior data (first load got 304?) — treat as empty, no change.
                _cache[source.Name] = new CacheEntry([], _timeProvider.GetUtcNow().UtcDateTime, false,
                    result.ETag, result.LastModified, sourceKey);
                return ([], Changed: false);
            }

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            // Compute Changed atomically with the cache write: compare the freshly loaded list with the
            // list that was in the cache before this load (captured above as `stale`, re-read here to
            // be safe under the gate — only this task holds the gate, so `stale` is still authoritative).
            // Order-INDEPENDENT comparison: RIPEstat (and some HTTP sources) may return the same prefix
            // set in a different order between requests — a SequenceEqual there would report a phantom
            // change and trigger an unnecessary BGP re-announcement (the design is content-based,
            // not positional; see SamePrefixes and AsnPrefixProvider).
            var previousList = (stale is not null && !stale.Negative) ? stale.List : null;
            changed = previousList is null || !SamePrefixes(previousList, result.Prefixes);
            var lastChangedAt = changed || stale?.LastChangedAt is null
                ? new DateTimeOffset(now, TimeSpan.Zero)
                : stale.LastChangedAt;
            _cache[source.Name] = new CacheEntry(
                result.Prefixes, now, false, result.ETag, result.LastModified, sourceKey, lastChangedAt);
            loaded = result.Prefixes;
        }
        finally
        {
            gate.Release();
        }

        // Convergence: fire the change callback AFTER releasing the gate, so a connect-path load
        // (GetAsync) that updates the cache also notifies established peers — not just the auto-refresh
        // path. Without this, established peers stay on stale routes until the source changes AGAIN.
        // Skipped from RefreshAsync (triggerCallback=false): the auto-refresh timer aggregates all
        // changed sources into ONE peer push in LoopAsync, so firing the callback here would double-push.
        // ContentCommitted fires on BOTH paths (it is the cache-invalidation signal,
        // not the push) — otherwise a RefreshAsync-committed change left the RU projection stale for
        // its full TTL. Fired before _onSourceChanged so the projection is already invalidated when
        // the push-triggered rebuilds start reading it.
        if (changed)
        {
            try { ContentCommitted?.Invoke(source.Name); }
            catch (Exception ex) { _logger.LogWarning(ex, "ContentCommitted handler failed for '{Name}'.", source.Name); }

            if (triggerCallback && _onSourceChanged is not null)
                StartPush(source.Name);
        }

        return (loaded, changed);
    }

    /// <summary>
    /// Hands the convergence push to the thread pool and returns at once. The push refreshes every
    /// established session and can take minutes on a cold fleet; a load that waits for it holds
    /// its caller that long — an API request past its budget, a session's route build past its
    /// hold time — although the load itself is done. Nothing of it runs on the caller's flow:
    /// on a warm cache a session's whole refresh cycle completes without a real await, so a push
    /// started inline would make the caller carry every idle session's refresh. A failure is
    /// logged, never surfaced from the load nor left unobserved.
    /// </summary>
    private void StartPush(string sourceName)
    {
        var push = _onSourceChanged;
        if (push is null) return;
        Interlocked.Increment(ref _pendingPushes);
        _ = Task.Run(async () =>
        {
            try { await push(sourceName); }
            catch (Exception ex) { _logger.LogWarning(ex, "OnSourceChanged callback failed for '{Name}'.", sourceName); }
            finally { Interlocked.Decrement(ref _pendingPushes); }
        });
    }

    /// <summary>
    /// Order-independent prefix-list equality: two lists represent the same route set if they
    /// contain the same (Prefix, Length) tuples regardless of order. RIPEstat and some HTTP sources
    /// do not guarantee a stable ordering across requests — a positional SequenceEqual there would
    /// report a phantom change and trigger an unnecessary BGP re-announcement. Sorting both lists
    /// (O(n log n)) keeps duplicates significant (a repeated prefix stays a difference) and avoids
    /// the HashSet allocation path on the common unchanged case via the fast count/SequenceEqual
    /// shortcut when the source already returned a sorted list.
    /// </summary>
    private static bool SamePrefixes(IReadOnlyList<IpPrefix> a, IReadOnlyList<IpPrefix> b)
    {
        if (a.Count != b.Count) return false;
        // Fast path: if both happen to be in the same order (common — file sources, cached HTTP),
        // SequenceEqual is O(n) with no allocation.
        if (a.SequenceEqual(b)) return true;
        // Slow path: order differs — compare as sorted sequences. IpPrefix's own comparison is
        // family-first (IsIpv4, then address, then length), so an IPv4 key can never equal an
        // IPv6 one even when the numeric address and length agree.
        var sa = a.OrderBy(x => x).ToArray();
        var sb = b.OrderBy(x => x).ToArray();
        return sa.SequenceEqual(sb);
    }

    private bool TryGetFresh(string name, string sourceKey, out IReadOnlyList<IpPrefix> list)
    {
        list = null!;
        if (!_cache.TryGetValue(name, out var entry)) return false;
        if (!string.Equals(entry.SourceKey, sourceKey, StringComparison.Ordinal)) return false;

        var ttl = entry.Negative ? _negativeTtl : _cacheTtl;
        if (_timeProvider.GetUtcNow().UtcDateTime - entry.CachedAt < ttl)
        {
            list = entry.List;
            return true;
        }
        return false;
    }

    private static string GetSourceCacheKey(PrefixSourceConfig source) =>
        $"{source.Kind}|{source.Url ?? source.Path ?? ""}";

    private static bool SameFetchIdentity(PrefixSourceConfig a, PrefixSourceConfig b)
    {
        if (!string.Equals(a.Kind, b.Kind, StringComparison.Ordinal)
            || !string.Equals(a.Url, b.Url, StringComparison.Ordinal)
            || !string.Equals(a.Path, b.Path, StringComparison.Ordinal))
            return false;

        var ah = a.Headers;
        var bh = b.Headers;
        var aCount = ah?.Count ?? 0;
        var bCount = bh?.Count ?? 0;
        if (aCount != bCount) return false;
        if (aCount > 0)
        {
            foreach (var (k, v) in ah!)
                if (!bh!.TryGetValue(k, out var bv) || !string.Equals(v, bv, StringComparison.Ordinal))
                    return false;
        }
        return true;
    }

    private static bool SameSourceDefinition(PrefixSourceConfig x, PrefixSourceConfig y)
    {
        if (!string.Equals(x.Name, y.Name, StringComparison.Ordinal)
            || !string.Equals(x.DisplayName, y.DisplayName, StringComparison.Ordinal)
            || !string.Equals(x.Description, y.Description, StringComparison.Ordinal)
            || !string.Equals(x.Type, y.Type, StringComparison.Ordinal)
            || !string.Equals(x.Country, y.Country, StringComparison.Ordinal)
            || !string.Equals(x.Community, y.Community, StringComparison.Ordinal)
            || !SameFetchIdentity(x, y))
            return false;
        var dx = x.DeprecatedCommunities ?? [];
        var dy = y.DeprecatedCommunities ?? [];
        return dx.SequenceEqual(dy, StringComparer.Ordinal);
    }

    private static List<string> CollectChangedSourceNames(SourceSnapshot prev, SourceSnapshot next)
    {
        var changed = new List<string>();
        foreach (var (name, oldSrc) in prev.ByName)
        {
            if (!next.ByName.TryGetValue(name, out var newSrc) || !SameSourceDefinition(oldSrc, newSrc))
                changed.Add(name);
        }
        foreach (var name in next.ByName.Keys)
        {
            if (!prev.ByName.ContainsKey(name))
                changed.Add(name);
        }
        return changed;
    }

    private static SourceSnapshot BuildSnapshot(
        IReadOnlyList<PrefixSourceConfig> staticSources,
        IReadOnlyList<PrefixSourceConfig> catalogSources)
    {
        var ordered = new List<PrefixSourceConfig>(staticSources.Count + catalogSources.Count);
        var byName = new Dictionary<string, PrefixSourceConfig>(StringComparer.Ordinal);
        foreach (var s in staticSources)
        {
            if (byName.TryAdd(s.Name, s))
                ordered.Add(s);
        }
        foreach (var s in catalogSources)
        {
            // Explicit static PrefixSources always take precedence over catalog entries.
            if (byName.TryAdd(s.Name, s))
                ordered.Add(s);
        }
        return new SourceSnapshot(ordered, byName);
    }

    private static bool SameCatalogSources(IReadOnlyList<PrefixSourceConfig> a, IReadOnlyList<PrefixSourceConfig> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!SameSourceDefinition(a[i], b[i]))
                return false;
        }
        return true;
    }

    private sealed record SourceSnapshot(
        IReadOnlyList<PrefixSourceConfig> Ordered,
        Dictionary<string, PrefixSourceConfig> ByName);

    private sealed record CatalogState(
        IReadOnlyList<PrefixSourceConfig> Sources,
        string? ETag,
        DateTimeOffset? LastModified);

    /// <summary>Cache entry with ETag/Last-Modified, fetch-identity key, and last content-change timestamp.</summary>
    private sealed record CacheEntry(
        IReadOnlyList<IpPrefix> List,
        DateTime CachedAt,
        bool Negative,
        string? ETag = null,
        DateTimeOffset? LastModified = null,
        string? SourceKey = null,
        DateTimeOffset? LastChangedAt = null);
}
