namespace CodexTokenMonitor;

internal sealed record AstraRecentQuotaCapacity(
    int SampleCount,
    decimal FullQuotaCost,
    decimal MinimumFullQuotaCost,
    decimal MaximumFullQuotaCost,
    DateTimeOffset LatestSampleAt,
    bool IsCalibrated)
{
    public bool IsCarriedForward { get; init; }
}

/// <summary>Promotes recent single-model evidence independently of the shared quota regression.</summary>
internal sealed class AstraRecentQuotaCalibration
{
    internal const string ModelId = AstraQuotaCapacitySamples.ModelId;
    private const int MinimumCalibrationSamples = 4;
    private const int MaximumSamples = 8;
    private const decimal MaximumRateRatio = 1.20m;
    private static readonly TimeSpan Lookback = TimeSpan.FromDays(7);
    private static readonly TimeSpan HistoryRefreshInterval = TimeSpan.FromMinutes(5);
    private DateTimeOffset? historyEnd;
    private DateTimeOffset historyReadAt;
    private IReadOnlyList<AstraQuotaCapacitySample> historicalSamples = [];

    internal static AstraRecentQuotaCapacity? Estimate(IEnumerable<AstraQuotaCapacitySample> samples)
    {
        var count = 0;
        var minimum = decimal.MaxValue;
        var maximum = 0m;
        var cost = 0m;
        var latest = default(DateTimeOffset);
        var earliest = DateTimeOffset.MaxValue;
        foreach (var sample in samples.Where(sample => sample.Start < sample.End &&
                     sample.DropPercent == 1m && sample.EquivalentCost is > 0m and <= 1000m)
                     .OrderByDescending(sample => sample.End))
        {
            if (sample.End > earliest) continue;
            var rate = sample.EquivalentCost * 100m;
            var nextMinimum = Math.Min(minimum, rate);
            var nextMaximum = Math.Max(maximum, rate);
            // Only the newest coherent run describes the current rate. Earlier
            // samples on the other side of a change cannot outvote it.
            if (nextMaximum / MaximumRateRatio > nextMinimum) break;
            if (count == 0) latest = sample.End;
            earliest = sample.Start;
            minimum = nextMinimum;
            maximum = nextMaximum;
            cost += sample.EquivalentCost;
            if (++count == MaximumSamples) break;
        }

        return count == 0 ? null : new(count, cost / count * 100m, minimum, maximum,
            latest, count >= MinimumCalibrationSamples);
    }

    public QuotaModelCapacityReport Apply(
        QuotaCycleAnalysisResult analysis, QuotaModelCapacityReport report, CancellationToken token)
    {
        if (!analysis.Period.IsCurrent || report.PlanName == "未设置套餐" ||
            !analysis.Models.Any(model => IsAstra(model.ModelId) && model.IsPriced && model.Tokens > 0))
            return report;

        // The supplemental lookup is independent of the existing Sol results.
        using var diagnostics = CacheOperationDiagnostics.Begin();
        try
        {
            var asOf = analysis.Period.PeriodEnd;
            var cutoff = asOf - Lookback;
            var plans = SubscriptionPlanStore.Summarize(cutoff, asOf).Records;
            var accepted = AstraRecentQuotaCapacityStore.Load(report.PlanName, asOf);
            if (accepted is not null && accepted.LatestSampleAt < cutoff)
                accepted = accepted with { IsCarriedForward = true };
            var history = ReadHistory(analysis.AstraSampleRangeStart ?? analysis.Period.PeriodStart, asOf, token);
            var candidates = history.Concat(analysis.AstraCapacitySamples)
                .Where(sample => sample.Start >= cutoff && sample.End <= asOf &&
                    MatchesPlan(sample, report.PlanName, plans));
            var recent = Estimate(ExcludeImportedUsage(candidates, token));
            if (diagnostics.Warnings.Count > 0) return WithRecent(report, accepted, accepted);

            if (recent is { IsCalibrated: true } &&
                (accepted is null || recent.LatestSampleAt > accepted.LatestSampleAt))
            {
                token.ThrowIfCancellationRequested();
                AstraRecentQuotaCapacityStore.Save(report.PlanName, recent);
                accepted = recent;
            }
            if (accepted is not null && (recent is null || recent.LatestSampleAt <= accepted.LatestSampleAt))
                recent = accepted;

            return WithRecent(report, recent, accepted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or FormatException)
        {
            CacheOperationDiagnostics.Report(MonitorSettingsDatabase.Path, nameof(AstraRecentQuotaCalibration), ex);
            return report;
        }
    }

    internal static QuotaModelCapacityReport WithRecent(
        QuotaModelCapacityReport report, AstraRecentQuotaCapacity? recent, AstraRecentQuotaCapacity? accepted)
    {
        if (accepted is null) return report with { AstraRecent = recent };

        // Keep the normal joint regression and its saved history as-is. The
        // promoted Astra observation applies only to that model's capacity.
        var estimate = new QuotaModelCapacityEstimate(ModelId, accepted.SampleCount, accepted.FullQuotaCost,
            accepted.MinimumFullQuotaCost, accepted.MaximumFullQuotaCost, QuotaModelCapacitySource.RecentAstraObserved,
            accepted.LatestSampleAt);
        var estimates = report.Estimates.Select(item => IsAstra(item.ModelId) ? estimate : item).ToList();
        if (!estimates.Contains(estimate)) estimates.Add(estimate);
        return report with { Estimates = estimates, AstraRecent = recent };
    }

    private IReadOnlyList<AstraQuotaCapacitySample> ReadHistory(
        DateTimeOffset end, DateTimeOffset asOf, CancellationToken token)
    {
        if (end <= asOf - Lookback) return [];
        if (historyEnd == end && DateTimeOffset.UtcNow - historyReadAt < HistoryRefreshInterval)
            return historicalSamples;

        using var diagnostics = CacheOperationDiagnostics.Begin(propagateToParent: true);
        var start = end - Lookback;
        var reader = UsageSourceReaders.Codex;
        var usage = reader.ReadCachedDetailRows(start, end, token);
        var snapshots = reader.ReadObservedWeeklyQuotaSnapshots(start, end, token);
        var samples = AstraQuotaCapacitySamples.Collect(usage, snapshots, token);
        if (diagnostics.Warnings.Count == 0)
        {
            historyEnd = end;
            historyReadAt = DateTimeOffset.UtcNow;
            historicalSamples = samples;
        }
        return samples;
    }

    private static IReadOnlyList<AstraQuotaCapacitySample> ExcludeImportedUsage(
        IEnumerable<AstraQuotaCapacitySample> candidates, CancellationToken token)
    {
        var imports = new Dictionary<DateOnly, IReadOnlyList<TokenUsageEvent>>();
        var result = new List<AstraQuotaCapacitySample>();
        foreach (var sample in candidates)
        {
            token.ThrowIfCancellationRequested();
            var firstDay = DateOnly.FromDateTime(sample.Start.ToOffset(CodexUsageReader.BeijingOffset).DateTime);
            var lastDay = DateOnly.FromDateTime(sample.End.ToOffset(CodexUsageReader.BeijingOffset).DateTime);
            var imported = false;
            for (var day = firstDay; day <= lastDay && !imported; day = day.AddDays(1))
            {
                if (!imports.TryGetValue(day, out var events))
                    imports[day] = events = UsageCacheStore.Load("CodexTokenMonitor").GetImportedDetailEvents(day, token);
                imported = events.Any(usage => usage.Timestamp > sample.Start && usage.Timestamp <= sample.End);
            }
            if (!imported) result.Add(sample);
        }
        return result;
    }

    private static bool MatchesPlan(AstraQuotaCapacitySample sample, string name,
        IReadOnlyList<SubscriptionPlanRecord> plans) =>
        plans.Any(plan => plan.StartLocal <= sample.Start && plan.EndLocal > sample.End &&
            string.Equals(name, plan.PlanName, StringComparison.OrdinalIgnoreCase)) &&
        !plans.Any(plan => plan.StartLocal <= sample.End && plan.EndLocal > sample.Start &&
            !string.Equals(name, plan.PlanName, StringComparison.OrdinalIgnoreCase));

    internal static bool IsAstra(string modelId) => CodexModelCost.ModelKey(modelId) == ModelId;
}
