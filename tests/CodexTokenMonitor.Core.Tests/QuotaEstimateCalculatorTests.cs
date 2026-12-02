using Xunit;

namespace CodexTokenMonitor.Tests;

public sealed class QuotaEstimateCalculatorTests : IDisposable
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private static readonly DateTimeOffset WindowStart = new(2026, 9, 10, 8, 0, 0, Beijing);
    private static readonly DateTimeOffset WindowEnd = WindowStart.AddHours(3);

    private readonly IDisposable cacheScope;
    private readonly string root;

    public QuotaEstimateCalculatorTests()
    {
        root = Path.Combine(Path.GetTempPath(), $"QuotaEstimateTests-{Guid.NewGuid():N}");
        cacheScope = MonitorCachePaths.PushLocalAppDataRoot(root);
        UsageCacheStore.Delete("CodexTokenMonitor");
    }

    public void Dispose()
    {
        cacheScope.Dispose();
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of the temporary tree.
        }
    }

    private static CodexQuotaEstimate Estimate(decimal weekUsedPercent)
    {
        var week = new CodexQuotaWindowEstimate(
            "1周", weekUsedPercent, 10080, WindowStart, WindowEnd,
            WindowStart.AddDays(7), new TokenUsageSummary(), 0m, null, null);
        return new CodexQuotaEstimate(WindowEnd, "codex", LimitName: null, FiveHour: null, Week: week);
    }

    [Fact]
    public void BuildLoadResult_KeepsKnownPeriodsAndReportsTheirCount()
    {
        // HasCurrentPeriod only keeps caller-provided periods when one claims
        // the current window identity; otherwise the store is re-queried.
        var periods = new[]
        {
            new CodexQuotaCycle(WindowStart, WindowStart.AddDays(7), WindowStart.AddDays(7), 3, 21m, IsCurrent: true)
        };

        var result = QuotaEstimateCalculator.BuildLoadResult(Estimate(80m), WindowEnd, periods);

        Assert.Equal(1, result.PeriodCount);
        var period = Assert.Single(result.Periods);
        Assert.Equal(WindowStart, period.PeriodStart);
        Assert.True(period.IsCurrent);
    }
}
