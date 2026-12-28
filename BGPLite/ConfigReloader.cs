using BGPLite.Api;
using BGPLite.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BGPLite;

/// <summary>
/// Hot-reloads the SOFT (non-session-disrupting) part of <c>appsettings.yml</c> while the BGP
/// service keeps running. Watches the config file for changes; ~500 ms after the last change
/// (debounced — editors fire several events per save, and a partial write would be read mid-flight)
/// it reloads + validates the YAML and tells <see cref="ManagementApi.ApplyConfig"/> to swap the
/// reloadable derived state (TrustedProxies / CORS / rate &amp; concurrency limiters). Fields baked
/// into established sessions (Bgp.Asn/RouterId/HoldTime, ApiPort, PrefixSources, RipeStat,
/// communities) are NOT applied and require a restart — the reloader only updates the soft fields.
/// ("Peers" is absent deliberately: AppConfig.Validate now REJECTS a non-empty Peers list, so a
/// reload carrying one fails validation above and never reaches ApplyConfig. It was never a
/// restart-required field — no code path ever read it.)
///
/// Resilience: a bad edit (malformed YAML, a config that fails Validate()) is caught and logged, and
/// the previous config stays in effect — the service is never crashed by a bad edit. This matches the
/// strict-YAML + Validate startup pipeline, re-run on every reload.
/// </summary>
public sealed class ConfigReloader : IHostedService, IDisposable
{
    private const int DebounceMs = 500;

    private readonly string _configPath;
    private readonly ManagementApi _managementApi;
    private readonly ILogger<ConfigReloader> _logger;
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private int _reloading; // 0 = idle, 1 = a reload is in progress (Interlocked)
    private int _stopped;    // 1 after StopAsync — a queued debounce callback must not start a reload
    private int _disposed;
    // Gate making {stop-latch, reload admission} atomic relative to each other, plus the drain task
    // StopAsync awaits so an admitted reload finishes before the host disposes ManagementApi.
    private readonly object _gate = new();
    private Task _reloadDrain = Task.CompletedTask;

    public ConfigReloader(string configPath, ManagementApi managementApi, ILogger<ConfigReloader> logger)
    {
        if (string.IsNullOrWhiteSpace(configPath))
            throw new ArgumentException("configPath must be set.", nameof(configPath));
        ArgumentNullException.ThrowIfNull(managementApi);
        ArgumentNullException.ThrowIfNull(logger);

        _configPath = configPath;
        _managementApi = managementApi;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(_configPath);
        var file = Path.GetFileName(_configPath);

        // FileSystemWatcher needs an existing directory; if it is missing (e.g. an unusual
        // deployment) hot-reload is simply disabled rather than crashing the host on start.
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            _logger.LogWarning(
                "Config hot-reload disabled: config directory '{Dir}' does not exist.", dir ?? "<empty>");
            return Task.CompletedTask;
        }

        _watcher = new FileSystemWatcher(dir)
        {
            Filter = file,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.CreationTime
        };
        // Most editors trigger Changed (LastWrite). Some do atomic save-as (write a temp file then
        // rename onto the target), so also react to Created/Renamed to catch those workflows.
        // Wire handlers BEFORE enabling events so no change between init and subscription is missed.
        _watcher.Changed += OnFileChanged;
        _watcher.Created += OnFileChanged;
        _watcher.Renamed += OnFileChanged;
        // An internal-buffer overflow (busy save storms) drops events SILENTLY — hot reload
        // would quietly stop working until the next successful save. Surface it; the operator can
        // then touch the file or restart.
        _watcher.Error += (_, e) => _logger.LogWarning(e.GetException(),
            "Config hot-reload watcher error (buffer overflow?) — change events may have been LOST; touch the config file to force a reload.");
        _watcher.EnableRaisingEvents = true;

        // One debounce timer, rearmed (never auto-recurring): fires exactly once, DebounceMs after
        // the last change event, so a burst collapses into a single reload.
        _debounceTimer = new Timer(_ => TriggerReload(), null, Timeout.Infinite, Timeout.Infinite);

        _logger.LogInformation("Config hot-reload enabled: watching '{Path}'.", _configPath);
        return Task.CompletedTask;
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        // Rearm the debounce window. Timer.Change is thread-safe; rapid bursts keep pushing the fire
        // time out so only the final event triggers a reload.
        try
        {
            _debounceTimer?.Change(DebounceMs, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // StopAsync ran between the event firing and the rearm — ignore, shutting down.
        }
    }

    private void TriggerReload()
    {
        // At most one reload at a time: a slow reload (large YAML) should not overlap with a second
        // one triggered by another save during the first. ApplyConfig is itself thread-safe, but the
        // guard keeps the log output and the load+validate sequence coherent.
        lock (_gate)
        {
            if (Volatile.Read(ref _stopped) != 0)
                return;
            if (Interlocked.CompareExchange(ref _reloading, 1, 0) != 0)
            {
                // A save landed while a reload is still running: the one-shot debounce fired, we
                // lost the CAS, and without re-arming the timer that save would never be applied
                // until the NEXT save. Push the fire time past the in-flight reload.
                try { _debounceTimer?.Change(DebounceMs, Timeout.Infinite); }
                catch (ObjectDisposedException) { /* StopAsync raced us — shutting down */ }
                return;
            }

            // Off the timer thread, and observable: StopAsync awaits _reloadDrain so an admitted
            // reload finishes before the host tears ManagementApi down. Reload never throws by
            // contract; the continuation only keeps a hypothetical fault from going unobserved.
            _reloadDrain = Task.Run(() =>
            {
                try { Reload(); }
                finally { Volatile.Write(ref _reloading, 0); }
            });
        }
    }

    /// <summary>
    /// Loads, validates, and applies the config from disk. Extracted from the FileSystemWatcher path
    /// so the logic is directly unit-testable (a test points the reloader at a temp file and calls
    /// this). Never throws: any error (parse failure, validation failure, apply failure) is logged
    /// and the previous config stays in effect — the service must not be disrupted by a bad edit.
    /// </summary>
    internal void Reload()
    {
        try
        {
            _logger.LogInformation("Reloading config from '{Path}'...", _configPath);

            var newConfig = ConfigLoader.Load(_configPath);
            newConfig.Validate();

            _managementApi.ApplyConfig(newConfig);

            // Soft fields (TrustedProxies / CORS / rate & concurrency limits) are now live. Everything
            // else (Bgp.*, ApiPort, PrefixSources, RipeStat, communities) is baked into the
            // running sessions / listener and needs a restart — state that explicitly so the operator
            // is not surprised that editing e.g. HoldTime did nothing.
            _logger.LogInformation(
                "Config reloaded from '{Path}' (soft fields applied). " +
                "BGP/ApiPort/PrefixSources/communities changes require a restart.",
                _configPath);
        }
        catch (Exception ex)
        {
            // Strict-YAML + Validate run above; any failure here leaves the previous
            // config fully in effect. Do NOT rethrow — crashing here would tear the service down,
            // defeating the whole point of hot-reload.
            _logger.LogError(ex, "Config reload failed, keeping previous config: {Message}", ex.Message);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Set the stop latch BEFORE disarming the timer: a debounce callback already queued can
        // still run TriggerReload, which would re-arm and start a reload during shutdown. The latch
        // makes both the entry and the re-arm branch no-ops.
        Task drain;
        lock (_gate)
        {
            Volatile.Write(ref _stopped, 1);
            drain = _reloadDrain;
        }
        _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        if (_watcher is not null)
            _watcher.EnableRaisingEvents = false;
        // An already-admitted reload may still be applying config — let it finish (bounded by the
        // host token) so ApplyConfig cannot race ManagementApi.Dispose.
        try { await drain.WaitAsync(cancellationToken); }
        catch { /* host grace elapsed or the reload faulted — previous config stays */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        if (_watcher is not null)
        {
            _watcher.Changed -= OnFileChanged;
            _watcher.Created -= OnFileChanged;
            _watcher.Renamed -= OnFileChanged;
            _watcher.Dispose();
        }
        _debounceTimer?.Dispose();
    }
}
