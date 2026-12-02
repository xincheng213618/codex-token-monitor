using Xunit;

namespace CodexTokenMonitor.Tests;

public sealed class AstraRecentQuotaCalibrationTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 21, 0, 0, TimeSpan.FromHours(8));
    private const string Astra = "gpt-6.2-astra";

    [Fact]
    public void CollectsClosedPureAstraMovementAndExcludesUsageAtTheOpeningCrossing()
    {
        using var settings = UseDefaultPrices();
        var usage = new[]
        {
            Usage(1, "gpt-6.2-sol"),
            Usage(2, "gpt-6.2-astra-2026-11-13"),
            Usage(3, Astra),
            Usage(4, "gpt-6.2-sol")
        };

        var result = Assert.Single(AstraQuotaCapacitySamples.Collect(usage, SingleClosedBand()));

        Assert.Equal(Start.AddMinutes(1), result.Start);
        Assert.Equal(Start.AddMinutes(3), result.End);
        Assert.Equal(1m, result.DropPercent);
        Assert.Equal(1.60m, result.EquivalentCost);
    }

    [Theory]
    [InlineData("gpt-6.2-sol", "default")]
    [InlineData("gpt-6-astra", "default")]
    [InlineData(null, "default")]
    [InlineData(Astra, "priority")]
    [InlineData(Astra, null)]
    public void RejectsAnIntervalWithOtherModelsOrUnconfirmedStandardSpeed(string? model, string? tier)
    {
        using var settings = UseDefaultPrices();
        var usage = new[] { Usage(2, Astra), Usage(3, model, tier) };

        Assert.Empty(AstraQuotaCapacitySamples.Collect(usage, SingleClosedBand()));
    }

    [Fact]
    public void RejectsAnIntervalThatCrossesAReset()
    {
        using var settings = UseDefaultPrices();
        var snapshots = SingleClosedBand();
        snapshots[^1] = snapshots[^1] with { WeekResetAtLocal = Start.AddDays(8) };

        Assert.Empty(AstraQuotaCapacitySamples.Collect(new[] { Usage(2, Astra) }, snapshots));
    }

    [Fact]
    public void RestartsAtAQuotaResetEvenWhenTheReportedResetTimeDoesNotChange()
    {
        using var settings = UseDefaultPrices();
        var snapshots = new[]
        {
            Snapshot(0, 10), Snapshot(1, 11), Snapshot(2, 0), Snapshot(3, 1), Snapshot(4, 2)
        };
        var usage = new[] { Usage(1, Astra), Usage(2, Astra), Usage(4, Astra) };

        var result = Assert.Single(AstraQuotaCapacitySamples.Collect(usage, snapshots));

        Assert.Equal(Start.AddMinutes(3), result.Start);
        Assert.Equal(Start.AddMinutes(4), result.End);
        Assert.Equal(0.80m, result.EquivalentCost);
    }

    [Fact]
    public void RejectsAnIntervalWithAStaleClosingCrossing()
    {
        using var settings = UseDefaultPrices();
        var snapshots = new[] { Snapshot(0, 0), Snapshot(1, 1), Snapshot(2, 1), Snapshot(7, 2) };

        Assert.Empty(AstraQuotaCapacitySamples.Collect(new[] { Usage(2, Astra) }, snapshots));
    }

    [Fact]
    public void RejectsAnIntervalThatSkipsAnIntermediateQuotaReading()
    {
        using var settings = UseDefaultPrices();
        var snapshots = new[] { Snapshot(0, 0), Snapshot(1, 1), Snapshot(2, 1), Snapshot(3, 3) };

        Assert.Empty(AstraQuotaCapacitySamples.Collect(new[] { Usage(2, Astra) }, snapshots));
    }

    [Fact]
    public void TwoConsistentSamplesProvideAnUnconfirmedExtrapolation()
    {
        var estimate = Assert.IsType<AstraRecentQuotaCapacity>(
            AstraRecentQuotaCalibration.Estimate(new[] { Sample(0, 7.664m), Sample(4, 7.770m) }));

        Assert.False(estimate.IsCalibrated);
        Assert.Equal(2, estimate.SampleCount);
        Assert.Equal(771.7m, estimate.FullQuotaCost);
        Assert.Equal(766.4m, estimate.MinimumFullQuotaCost);
        Assert.Equal(777m, estimate.MaximumFullQuotaCost);
        Assert.Equal(Start.AddMinutes(5), estimate.LatestSampleAt);
    }

    [Fact]
    public void FourConsistentRecentSamplesCalibrateWithoutTheOlderIncompatibleRate()
    {
        var estimate = Assert.IsType<AstraRecentQuotaCapacity>(
            AstraRecentQuotaCalibration.Estimate(new[]
            {
                Sample(4, 7.75m), Sample(0, 12.99m), Sample(2, 7.75m),
                Sample(8, 7.75m), Sample(6, 7.75m)
            }));

        Assert.True(estimate.IsCalibrated);
        Assert.Equal(4, estimate.SampleCount);
        Assert.Equal(775m, estimate.FullQuotaCost);
        Assert.Equal(Start.AddMinutes(9), estimate.LatestSampleAt);
    }

    [Fact]
    public void FourSamplesWithInconsistentRecentRatesDoNotCalibrate()
    {
        var estimate = Assert.IsType<AstraRecentQuotaCapacity>(
            AstraRecentQuotaCalibration.Estimate(new[]
            {
                Sample(0, 7.65m), Sample(2, 7.80m), Sample(4, 7.75m), Sample(6, 12.5m)
            }));

        Assert.False(estimate.IsCalibrated);
        Assert.Equal(Start.AddMinutes(7), estimate.LatestSampleAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecentEvidenceOnlyReplacesTheAstraCalibrationAfterConfirmation(bool confirmed)
    {
        var sol = new QuotaModelCapacityEstimate("gpt-6.2-sol", 10, 1042m, 1000m, 1100m,
            QuotaModelCapacitySource.CurrentPeriodBlended, Start);
        var astra = new QuotaModelCapacityEstimate(Astra, 2, 1273m, 994m, 1770m,
            QuotaModelCapacitySource.CurrentPeriodBlended, Start);
        var previous = new QuotaModelCapacityReport("Pro 20x", new[] { sol, astra });
        var recent = new AstraRecentQuotaCapacity(confirmed ? 4 : 2, 772m, 766m, 777m,
            Start.AddDays(1), confirmed);

        var report = AstraRecentQuotaCalibration.WithRecent(previous, recent, confirmed ? recent : null);

        Assert.Same(recent, report.AstraRecent);
        Assert.Collection(report.Estimates,
            item => Assert.Same(sol, item),
            item =>
            {
                Assert.Equal(Astra, item.ModelId);
                Assert.Equal(confirmed ? 772m : 1273m, item.AverageFullQuotaCost);
                Assert.Equal(confirmed ? QuotaModelCapacitySource.RecentAstraObserved : astra.Source, item.Source);
            });
    }

    private static IDisposable UseDefaultPrices() => MonitorCachePaths.PushLocalAppDataRoot(
        Path.Combine(Path.GetTempPath(), "AstraQuotaPrices-" + Guid.NewGuid().ToString("N")));

    private static CodexQuotaSnapshot[] SingleClosedBand() =>
        new[] { Snapshot(0, 0), Snapshot(1, 1), Snapshot(2, 1), Snapshot(3, 2) };

    private static CodexQuotaSnapshot Snapshot(int minute, decimal used) =>
        new(Start.AddMinutes(minute), "codex", null, null, null, used, Start.AddDays(7));

    private static TokenUsageBucket Usage(int minute, string? model, string? tier = "default")
    {
        var timestamp = Start.AddMinutes(minute);
        var usage = new TokenUsageBucket { StartLocal = timestamp };
        usage.Add(new TokenUsageEvent(timestamp, 100_000, 0, 0, 0, 100_000, ModelId: model, ServiceTier: tier));
        return usage;
    }

    private static AstraQuotaCapacitySample Sample(int minute, decimal cost) =>
        new(Start.AddMinutes(minute), Start.AddMinutes(minute + 1), 1m, cost);
}
