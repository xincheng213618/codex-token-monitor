using Xunit;

namespace CodexTokenMonitor.Tests;

public sealed class QuotaTimelineSnapshotsTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(8));
    private static readonly SelectedRange Day = new(Start, Start.AddDays(1), "", "", RangeMode.Day);
    private static readonly CodexQuotaSnapshot Zero =
        new(Start, "codex", null, 0m, Start.AddHours(5), 0m, Start.AddDays(7));

    [Fact]
    public void EitherKnownResetCanShadowADoubleZeroAtTheInclusiveTenMinuteBoundary()
    {
        var fiveHour = Zero with
        {
            SnapshotLocal = Start.AddMinutes(-10).ToUniversalTime(),
            FiveHourUsedPercent = 1m,
            FiveHourResetAtLocal = Start.AddHours(5).AddMinutes(10),
            WeekResetAtLocal = null
        };
        var week = Zero with
        {
            SnapshotLocal = Start.AddMinutes(10),
            WeekUsedPercent = 1m,
            WeekResetAtLocal = Start.AddDays(7).AddMinutes(-10),
            FiveHourResetAtLocal = null
        };

        Assert.Equal(fiveHour, Assert.Single(QuotaTimelineSnapshots.FilterAndMark([Zero, fiveHour])));
        Assert.Equal(week, Assert.Single(QuotaTimelineSnapshots.FilterAndMark([Zero, week])));
        Assert.Contains(Zero, QuotaTimelineSnapshots.FilterAndMark([Zero, week with
            { SnapshotLocal = week.SnapshotLocal.AddTicks(1) }]));
        Assert.Contains(Zero, QuotaTimelineSnapshots.FilterAndMark([Zero, fiveHour with
            { FiveHourResetAtLocal = fiveHour.FiveHourResetAtLocal!.Value.AddTicks(1) }]));
    }

    [Fact]
    public void UnknownResetsPartialReadingsAndSeparateLimitsDoNotShadowEachOther()
    {
        var unknown = Zero with { FiveHourResetAtLocal = null, WeekResetAtLocal = null };
        var partial = Zero with { WeekUsedPercent = null };
        var used = Zero with { WeekUsedPercent = 30m };
        var spark = used with { LimitName = "Spark" };

        Assert.Contains(unknown, QuotaTimelineSnapshots.FilterAndMark([unknown, used]));
        Assert.Contains(partial, QuotaTimelineSnapshots.FilterAndMark([partial, used]));
        Assert.Equal(Zero, Assert.Single(QuotaTimelineSnapshots.FilterAndMark([spark, Zero])));
    }

    [Fact]
    public void NearbySearchHandlesBothDateTimeOffsetExtremes()
    {
        foreach (var anchor in new[] { DateTimeOffset.MinValue, DateTimeOffset.MaxValue })
        {
            var zero = Zero with { SnapshotLocal = anchor };
            var used = zero with { WeekUsedPercent = 1m };
            Assert.Equal(used, Assert.Single(QuotaTimelineSnapshots.FilterAndMark([zero, used])));
        }
    }

    [Fact]
    public void DisplayOnlyDeduplicatesWhenMergingInsideTheHalfOpenRange()
    {
        var first = Zero with { WeekUsedPercent = 10m };
        var second = first with { LimitId = "CODEX", WeekUsedPercent = 20m };
        CodexQuotaSnapshot[] history = [first, second];

        Assert.Equal(history, QuotaTimelineSnapshots.MergeForDisplay(history, Day, null));
        Assert.Equal(history, QuotaTimelineSnapshots.MergeForDisplay(history, Day, Estimate(Day.End, 30m)));
        Assert.Equal(history, QuotaTimelineSnapshots.MergeForDisplay(history, Day, Estimate(Start.AddTicks(-1), 30m)));
        Assert.Equal(second, Assert.Single(QuotaTimelineSnapshots.MergeForDisplay(history, Day, Estimate(Start, 15m))));
        var latest = Assert.Single(QuotaTimelineSnapshots.MergeForDisplay(history, Day, Estimate(Start, 30m)));
        Assert.Equal(30m, latest.WeekUsedPercent);
    }

    [Fact]
    public void DisplayKeepsMarkedSamplesInOrderAndFiltersAgainAfterAddingTheLiveReading()
    {
        var marked = Zero with { SnapshotLocal = Start.AddHours(1), WeekUsedPercent = 50m, IsAnomaly = true };
        var live = Estimate(Start.AddMinutes(2), 5m);
        var result = QuotaTimelineSnapshots.MergeForDisplay([marked, Zero], Day, live);

        Assert.Collection(result,
            sample => Assert.Equal(live.SnapshotLocal, sample.SnapshotLocal),
            sample => Assert.Equal(marked, sample));
    }

    private static CodexQuotaEstimate Estimate(DateTimeOffset at, decimal used) =>
        new(at, "codex", null, null, new CodexQuotaWindowEstimate(
            "week", used, 7 * 24 * 60, Start, Start.AddDays(7), Start.AddDays(7), new(), 0m, null, null));
}
