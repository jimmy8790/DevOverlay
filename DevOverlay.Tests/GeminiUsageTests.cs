using DevOverlay.Configuration;
using DevOverlay.Metrics;
using DevOverlay.Metrics.Windows;
using Xunit;

namespace DevOverlay.Tests;

public sealed class GeminiUsageTests
{
    private sealed class FakeClient(IReadOnlyList<GeminiQuotaBucket>? buckets, GeminiQuotaFailure failure = GeminiQuotaFailure.None) : IGeminiQuotaClient
    {
        public GeminiQuotaFailure LastFailure { get; } = failure;
        public Task<IReadOnlyList<GeminiQuotaBucket>?> QueryAsync(CancellationToken cancellationToken) => Task.FromResult(buckets);
    }

    private static OverlaySettings Enabled() => OverlaySettings.CreateForCurrentFeatures(false, false, false, false, DeviceSelection.Auto, DeviceSelection.Auto,
        DeviceSelection.SystemDrive, aiUsageEnabled: true, geminiUsageEnabled: true);

    [Fact]
    public void ParsesTheGeminiGroupOfAgyUsageJson()
    {
        const string json = """{"command":{"data":{"groups":[{"name":"Claude and GPT models","buckets":[{"window":"5h","remaining_fraction":1}]},{"name":"Gemini Models","buckets":[{"window":"weekly","remaining_fraction":0.9714},{"window":"5h","remaining_fraction":0.9212},{"remaining_fraction":0.1}]}]}}}""";
        var metrics = GeminiUsageMetricProvider.BuildMetricSnapshots(GeminiQuotaClient.Parse(json), DateTimeOffset.UtcNow);
        Assert.Equal(92, metrics.Single(m => m.Id == MetricId.GeminiPrimaryRateLimit).Value);
        Assert.Equal(97, metrics.Single(m => m.Id == MetricId.GeminiSecondaryRateLimit).Value);
        Assert.Null(GeminiQuotaClient.Parse("""{"command":{"data":{"groups":[]}}}"""));
        Assert.Null(GeminiQuotaClient.Parse("not json"));
    }

    [Fact]
    public async Task UnavailableIsNotZeroAndMissingCliIsReported()
    {
        var provider = new GeminiUsageMetricProvider(Enabled(), new FakeClient(null, GeminiQuotaFailure.NotFound));
        var metrics = await provider.CollectAsync(CancellationToken.None);
        Assert.Equal(GeminiUsageState.CliNotFound, provider.State);
        Assert.All(metrics, metric => Assert.False(metric.IsAvailable));
    }

    [Fact]
    public async Task FreshQuotaPublishesAndHttpFailureWithoutCacheIsQueryFailed()
    {
        var provider = new GeminiUsageMetricProvider(Enabled(), new FakeClient([new GeminiQuotaBucket("5h", 0.25)]));
        await provider.CollectAsync(CancellationToken.None);
        Assert.Equal(GeminiUsageState.Fresh, provider.State);
        var failing = new GeminiUsageMetricProvider(Enabled(), new FakeClient(null, GeminiQuotaFailure.Process));
        await failing.CollectAsync(CancellationToken.None);
        Assert.Equal(GeminiUsageState.QueryFailed, failing.State);
    }

    [Fact]
    public async Task EnablingAtRuntimePublishesWithoutWaitingForTheNextPoll()
    {
        var disabled = OverlaySettings.CreateForCurrentFeatures(false, false, false, false, DeviceSelection.Auto, DeviceSelection.Auto, DeviceSelection.SystemDrive);
        var provider = new GeminiUsageMetricProvider(disabled, new FakeClient([new GeminiQuotaBucket("5h", 0.92)]));
        var published = new TaskCompletionSource<IReadOnlyCollection<MetricSnapshot>>();
        provider.MetricsUpdated += metrics => published.TrySetResult(metrics);

        provider.Configure(Enabled());

        var metrics = await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(92, metrics.Single(m => m.Id == MetricId.GeminiPrimaryRateLimit).Value);
    }
}
