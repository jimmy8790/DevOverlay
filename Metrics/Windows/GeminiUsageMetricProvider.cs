using DevOverlay.Configuration;

namespace DevOverlay.Metrics.Windows;

public enum GeminiUsageState { Disabled, CliNotFound, Querying, Fresh, Cached, QueryFailed }

/// <summary>Remaining Antigravity (Gemini models) quota from `agy usage`: the 5-hour and weekly windows.</summary>
public sealed class GeminiUsageMetricProvider : IMetricProvider
{
    // shortcut: last good result is memory-only, so a restart while offline shows N/A; persist it like Claude's quota store if that matters.
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(30);
    private readonly IGeminiQuotaClient _client;
    private readonly SemaphoreSlim _queryGate = new(1, 1);
    private bool _enabled;
    private readonly bool _constructed;
    private IReadOnlyList<GeminiQuotaBucket>? _cached;
    private DateTimeOffset _cachedAt;

    public GeminiUsageMetricProvider(OverlaySettings settings) : this(settings, null) { }
    internal GeminiUsageMetricProvider(OverlaySettings settings, IGeminiQuotaClient? client)
    {
        _client = client ?? new GeminiQuotaClient();
        Configure(settings);
        _constructed = true;
    }

    public string Name => "Gemini (Antigravity) usage";
    public TimeSpan RefreshInterval => TimeSpan.FromMinutes(5);
    public bool UsesFixedRefreshInterval => true;
    public GeminiUsageState State { get; private set; }
    public string Detail { get; private set; } = "Gemini usage is disabled.";
    public event Action<GeminiUsageState, string>? StateChanged;
    /// <summary>Raised outside the polling loop (settings toggled on, Recheck) so the HUD does not wait for the next 5-minute tick.</summary>
    public event Action<IReadOnlyCollection<MetricSnapshot>>? MetricsUpdated;

    public void Configure(OverlaySettings settings)
    {
        var wasEnabled = _enabled;
        _enabled = settings.EnabledGroups.Contains(MetricCategory.AiUsage) && settings.EnabledMetrics.Contains(MetricId.GeminiPrimaryRateLimit);
        if (!_enabled) SetState(GeminiUsageState.Disabled, "Gemini usage is disabled.");
        else if (_constructed && !wasEnabled) _ = RecheckAsync();
    }

    public async Task RecheckAsync(CancellationToken cancellationToken = default)
    {
        if (!_enabled) { SetState(GeminiUsageState.Disabled, "Gemini usage is disabled."); return; }
        await _queryGate.WaitAsync(cancellationToken);
        try
        {
            SetState(GeminiUsageState.Querying, "Refreshing Antigravity quota.");
            var buckets = await _client.QueryAsync(cancellationToken);
            var now = DateTimeOffset.UtcNow;
            if (buckets is { Count: > 0 })
            {
                (_cached, _cachedAt) = (buckets, now);
                SetState(GeminiUsageState.Fresh, "Antigravity quota refreshed.");
            }
            else if (_client.LastFailure == GeminiQuotaFailure.NotFound)
                SetState(GeminiUsageState.CliNotFound, "Antigravity CLI (agy) was not found. Install it or use T3 Code's bundled copy.");
            else if (UsableCache(now) is not null)
                SetState(GeminiUsageState.Cached, "Gemini quota refresh failed; showing the last valid quota.");
            else
                SetState(GeminiUsageState.QueryFailed, _client.LastFailure == GeminiQuotaFailure.Parse
                    ? "`agy usage` output could not be parsed." : "`agy usage` failed. Run `agy` once and sign in, then Recheck.");
        }
        finally { _queryGate.Release(); }
        MetricsUpdated?.Invoke(BuildMetricSnapshots(UsableCache(DateTimeOffset.UtcNow), DateTimeOffset.UtcNow));
    }

    public async Task<IReadOnlyCollection<MetricSnapshot>> CollectAsync(CancellationToken cancellationToken)
    {
        if (_enabled) await RecheckAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        return BuildMetricSnapshots(_enabled ? UsableCache(now) : null, now);
    }

    internal static IReadOnlyCollection<MetricSnapshot> BuildMetricSnapshots(IReadOnlyList<GeminiQuotaBucket>? buckets, DateTimeOffset now) =>
    [
        Snapshot(MetricId.GeminiPrimaryRateLimit, "GM 5H", Remaining(buckets, "5h"), now),
        Snapshot(MetricId.GeminiSecondaryRateLimit, "7D", Remaining(buckets, "weekly"), now)
    ];

    private IReadOnlyList<GeminiQuotaBucket>? UsableCache(DateTimeOffset now) => _cached is not null && now - _cachedAt <= CacheLifetime ? _cached : null;

    private static int? Remaining(IReadOnlyList<GeminiQuotaBucket>? buckets, string window) =>
        buckets?.FirstOrDefault(bucket => bucket.Window == window) is { } found ? (int)Math.Floor(found.RemainingFraction * 100) : null;

    private static MetricSnapshot Snapshot(MetricId id, string name, int? value, DateTimeOffset timestamp) => value is { } available
        ? new MetricSnapshot(id, MetricCategory.AiUsage, name, available, "%", true, timestamp)
        : MetricSnapshot.Unavailable(id, MetricCategory.AiUsage, name, "%");

    private void SetState(GeminiUsageState state, string detail)
    {
        if (State == state && Detail == detail) return;
        State = state;
        Detail = detail;
        StateChanged?.Invoke(state, detail);
    }
}
