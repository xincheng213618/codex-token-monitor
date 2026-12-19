using Xunit;

namespace CodexTokenMonitor.Tests;

public sealed class QuotaTrendQueryTests : IDisposable
{
    private const string Folder = "CodexTokenMonitor";
    private static readonly DateTimeOffset Last = new(2026, 8, 19, 10, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateTimeOffset Reset = Last.AddHours(3);
    private static readonly CodexQuotaCycle Period = new(Last.AddHours(-1), Last.AddMinutes(-20), Reset, 1, 70m, true);
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("QuotaTrendQuery-");
    private readonly IDisposable cacheScope;
    private readonly IDisposable logScope;

    public QuotaTrendQueryTests()
    {
        cacheScope = MonitorCachePaths.PushLocalAppDataRoot(root.FullName);
        logScope = UsageLogPaths.PushRoot(Path.Combine(root.FullName, "logs"));
    }

    [Fact]
    public void HardResetDiscardsTheOldPeakEvenWhenTheResetTimestampHasNotChanged()
    {
        Seed(Snapshot(-60, 80), Snapshot(-45, 0), Snapshot(-30, 3), Snapshot(0, 5));
        var analysis = new QuotaTrendQuery(UsageSource.Codex, Period).Read(Last, CancellationToken.None);

        Assert.Equal(new decimal[] { 0, 3, 5 }, analysis.Timeline.Select(point => point.UsedPercent));
        Assert.Equal(95m, QuotaForecastCalculator.ForecastObserved(analysis, Last).CurrentRemainingPercent);
    }

    [Fact]
    public void CurrentCycleUsesOnlyRealObservationsThroughNowEvenWhenPeriodEndLags()
    {
        var cache = Seed(Snapshot(-61, 60), Snapshot(-60, 70),
            Snapshot(-25, 91) with { WeekResetAtLocal = Reset.AddDays(1) },
            Snapshot(0, 80), Snapshot(1, 89));
        var interpolated = Snapshot(-30, 75);
        cache.PutTimelineSnapshots([interpolated], new Dictionary<DateTimeOffset, (DateTimeOffset?, DateTimeOffset?)>
        {
            [interpolated.SnapshotLocal] = (Period.PeriodStart, Last)
        });

        var analysis = new QuotaTrendQuery(UsageSource.Codex, Period).Read(Last, CancellationToken.None);

        Assert.Equal(new[] { new QuotaCycleTimelinePoint(Period.PeriodStart, 70m),
            new QuotaCycleTimelinePoint(Last, 80m) }, analysis.Timeline);
        Assert.Empty(analysis.UsageSamples);
        Assert.Equal(interpolated, Assert.Single(cache.GetTimelineSnapshots(Period.PeriodStart, Last)));
        Assert.False(File.Exists(Path.Combine(root.FullName, Folder, "monitor-settings.sqlite3")));
    }

    [Theory]
    [InlineData(80, false, 0)]
    [InlineData(75, true, 10)]
    public void ObservedForecastUsesLastReadingAndCycleResetWithoutTokenOrPriceData(
        int lastUsed, bool enough, int leftAtReset)
    {
        Seed(Snapshot(-60, 70), Snapshot(0, lastUsed));
        var now = Last.AddMinutes(5);
        var analysis = new QuotaTrendQuery(UsageSource.Codex, Period).Read(now, CancellationToken.None);

        var forecast = QuotaForecastCalculator.ForecastObserved(analysis, now);

        Assert.Equal(QuotaForecastStatus.Ready, forecast.Status);
        Assert.Equal(Reset, forecast.TargetResetLocal);
        Assert.Equal(enough, forecast.Current.EnoughUntilReset);
        Assert.Equal((decimal)leftAtReset, forecast.Current.RemainingAtResetPercent);
        if (!enough) Assert.Equal(Last.AddHours(2), forecast.Current.RunoutAtLocal);
        Assert.Null(forecast.TokensPerHour);
        Assert.Empty(forecast.Models);
    }

    [Theory]
    [InlineData(true, 20, (int)QuotaForecastStatus.StaleSamples)]
    [InlineData(false, 5, (int)QuotaForecastStatus.HistoricalPeriod)]
    public void StaleOrHistoricalTrendKeepsObservationsWithoutProjecting(bool current, int ageMinutes, int status)
    {
        var period = Period with { PeriodEnd = Last, IsCurrent = current };
        var now = Last.AddMinutes(ageMinutes);
        if (current) Seed(Snapshot(-60, 70), Snapshot(0, 80));
        else Seed(Snapshot(-60, 70), Snapshot(0, 80), Snapshot(2, 99));
        var analysis = new QuotaTrendQuery(UsageSource.Codex, period).Read(now, CancellationToken.None);

        var forecast = QuotaForecastCalculator.ForecastObserved(analysis, now);

        Assert.Equal(2, analysis.Timeline.Count);
        Assert.Equal(Last, forecast.LastSampleLocal);
        Assert.Equal((QuotaForecastStatus)status, forecast.Status);
        Assert.Null(forecast.Current.RunoutAtLocal);
        Assert.Null(forecast.Current.EnoughUntilReset);
        Assert.Null(forecast.Current.RemainingAtResetPercent);
    }

    private static CodexQuotaSnapshot Snapshot(int minutes, decimal used) =>
        new(Last.AddMinutes(minutes), "codex", "Codex", null, null, used, Reset);

    private static QuotaSnapshotCacheStore Seed(params CodexQuotaSnapshot[] snapshots)
    {
        var cache = QuotaSnapshotCacheStore.Load(Folder);
        cache.Put(DateOnly.FromDateTime(Last.Date), snapshots, false, snapshots[^1].SnapshotLocal, propagateErrors: true);
        return cache;
    }

    public void Dispose()
    {
        UsageCacheStore.Delete(Folder);
        logScope.Dispose();
        cacheScope.Dispose();
        var folder = Path.Combine(root.FullName, Folder);
        if (Directory.Exists(folder)) Directory.Delete(folder);
        root.Delete();
    }
}
