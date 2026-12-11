using BGPLite.Configuration;
using BGPLite.Protocol;

namespace BGPLite.Providers;

/// <summary>
/// Orchestrates configured <see cref="PrefixSourceConfig"/> entries: loads them through the
/// provider factory, caches results in memory with a TTL, and resolves the designated default
/// source used as the RU/fallback prefix set for unconfigured peers.
/// </summary>
public interface IPrefixSourceService
{
    /// <summary>All configured sources with their cached prefix lists.</summary>
    Task<IReadOnlyList<(PrefixSourceConfig Source, IReadOnlyList<IpPrefix> Prefixes)>> LoadAllAsync(CancellationToken ct = default);

    /// <summary>One source by name (cache-through).</summary>
    /// <remarks>
    /// Empty list when the name matches no configured source. Load failures PROPAGATE — a failure
    /// is not reported as an empty list, so the outbound build can tell "the operator emptied this
    /// source" from "the fetch failed" and suppress the RU fallback on a total failure. Same
    /// contract as <see cref="LoadDefaultAsync"/>; a stale copy is still served when one exists.
    /// </remarks>
    Task<IReadOnlyList<IpPrefix>> GetAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Lock-free convergence load of the source named by <c>AppConfig.DefaultPrefixSource</c> —
    /// returns the prefix list plus whether the content actually changed, and NEVER fires the
    /// <c>onSourceChanged</c> convergence callback. Callers that invoke it while holding a lock
    /// (the RU gate in <c>PrefixService.GetRuPrefixesAsync</c>) must own the push themselves and
    /// fire it only AFTER releasing the lock: an inline callback that re-enters the RU path from
    /// another session's build deadlocked on the caller-held gate (the gate holder awaited the
    /// push, the push awaited the gate).
    /// <para>
    /// Failures PROPAGATE rather than collapsing to <c>[]</c> — including a fresh negative
    /// (failure-backoff) cache entry, which throws instead of returning an empty list. The RU
    /// caller's stale-on-failure handling needs the real failure; a swallowed one would cache an
    /// empty set positively for the full RU TTL, dropping every unconfigured peer's routes off a
    /// single transient outage.
    /// </para>
    /// </summary>
    Task<(IReadOnlyList<IpPrefix> Prefixes, bool Changed)> LoadDefaultAsync(CancellationToken ct = default);

    /// <summary>Prime the in-memory cache for all sources.</summary>
    Task WarmUpAsync(CancellationToken ct = default);

    /// <summary>
    /// Force-refresh a single source (bypass TTL), returning whether the content actually
    /// changed. Used by the auto-refresh timer, which polls each source on its own jittered interval.
    /// </summary>
    Task<bool> RefreshAsync(string sourceName, CancellationToken ct = default);

    /// <summary>
    /// Whether the source supports conditional requests (ETag/Last-Modified). Drives the poll
    /// interval selection in the auto-refresh timer.
    /// </summary>
    bool SourceSupportsConditional(string sourceName);

    /// <summary>
    /// Non-blocking cache read for callers that must answer at once (the management API): the
    /// list loaded for <paramref name="name"/> — fresh or stale — or <c>false</c> when the source
    /// has never loaded. Never waits on a load in progress and never touches the network.
    /// </summary>
    bool TryGetCached(string name, out IReadOnlyList<IpPrefix>? prefixes);

    /// <summary>
    /// Non-blocking read of the last-known update timestamp for <paramref name="name"/>: prefers
    /// the upstream HTTP <c>Last-Modified</c> (or local file mtime) when present, falling back to
    /// the UTC timestamp when cached content last changed. Returns <c>false</c> when never loaded.
    /// </summary>
    bool TryGetLastModified(string name, out DateTimeOffset lastModified)
    {
        lastModified = default;
        return false;
    }

    /// <summary>
    /// Returns the effective ordered list of all configured prefix sources (static
    /// <c>PrefixSources</c> merged with entries imported from <c>PrefixCatalogs</c>).
    /// </summary>
    IReadOnlyList<PrefixSourceConfig> GetAllSources() => [];

    /// <summary>Looks up an effective <see cref="PrefixSourceConfig"/> by name (static or catalog).</summary>
    bool TryGetSource(string name, out PrefixSourceConfig? source)
    {
        source = null;
        return false;
    }

    /// <summary>
    /// Refreshes all configured <c>PrefixCatalogs</c> using conditional HTTP requests (ETag/304).
    /// Returns <c>true</c> if the effective source catalog changed (added, removed, or modified entries).
    /// Failures are absorbed per-catalog (stale-on-failure).
    /// </summary>
    Task<bool> RefreshCatalogsAsync(CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>
    /// Ensures all configured <c>PrefixCatalogs</c> have been loaded at least once, using a short
    /// negative backoff when a prior startup fetch failed so callers do not hammer a down upstream.
    /// Returns immediately once all configured catalogs are primed.
    /// </summary>
    Task EnsureCatalogsPrimedAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Fired AFTER a source's freshly loaded content is committed to the cache and the load
    /// detected an actual change — on EVERY change-detecting entry point, including
    /// <see cref="RefreshAsync"/> (which deliberately never fires the <c>onSourceChanged</c>
    /// BGP-push callback). Cache-layer consumers that project a source's list into their own
    /// longer-TTL cache (the RU projection in <c>PrefixService</c>) subscribe to invalidate
    /// their projection, so a fleet rebuild always re-projects from the committed content.
    /// Fired off the per-source gate; handlers must be cheap and non-blocking.
    /// </summary>
    event Action<string>? ContentCommitted;
}
