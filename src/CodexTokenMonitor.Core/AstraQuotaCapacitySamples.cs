namespace CodexTokenMonitor;

internal sealed record AstraQuotaCapacitySample(
    DateTimeOffset Start, DateTimeOffset End, decimal DropPercent, decimal EquivalentCost);

internal static class AstraQuotaCapacitySamples
{
    internal const string ModelId = "gpt-6.2-astra";
    private static readonly TimeSpan MaximumCrossingGap = TimeSpan.FromMinutes(2);

    // Callers supply time-ordered detail rows and raw quota snapshots so both
    // ends of each sample have observed crossings.
    internal static IReadOnlyList<AstraQuotaCapacitySample> Collect(
        IReadOnlyList<TokenUsageBucket> usage,
        IReadOnlyList<CodexQuotaSnapshot> snapshots,
        CancellationToken token = default)
    {
        var samples = new List<AstraQuotaCapacitySample>();
        CodexQuotaSnapshot? previous = null;
        DateTimeOffset? reset = null;
        DateTimeOffset? openingCrossing = null;
        decimal highest = 0m;
        var usageIndex = 0;

        foreach (var snapshot in snapshots)
        {
            token.ThrowIfCancellationRequested();
            if (snapshot.IsAnomaly || snapshot.WeekUsedPercent is not (>= 0m and <= 100m) ||
                snapshot.WeekResetAtLocal is not { } snapshotReset)
            {
                continue;
            }

            var used = snapshot.WeekUsedPercent.Value;
            if (previous is null || !CodexQuotaCycleReader.IsSameQuotaReset(reset, snapshotReset) ||
                CodexQuotaCycleReader.StartsNewQuotaCycle(previous, snapshot))
            {
                reset = snapshotReset;
                highest = used;
                openingCrossing = null;
            }
            else if (used > highest)
            {
                var gap = snapshot.SnapshotLocal - previous.SnapshotLocal;
                var isInteriorCrossing = used is >= 1m and < 100m && used == decimal.Truncate(used) &&
                    used == highest + 1m && previous.WeekUsedPercent == highest &&
                    gap > TimeSpan.Zero && gap <= MaximumCrossingGap;

                if (isInteriorCrossing && openingCrossing is { } start)
                {
                    var sample = ReadSample(usage, ref usageIndex, start, snapshot.SnapshotLocal, used - highest, token);
                    if (sample is not null)
                        samples.Add(sample);
                }

                openingCrossing = isInteriorCrossing ? snapshot.SnapshotLocal : null;
                highest = used;
            }

            previous = snapshot;
        }

        return samples;
    }

    private static AstraQuotaCapacitySample? ReadSample(
        IReadOnlyList<TokenUsageBucket> usage,
        ref int usageIndex,
        DateTimeOffset start,
        DateTimeOffset end,
        decimal drop,
        CancellationToken token)
    {
        TokenUsageBucket? total = new() { StartLocal = start };
        while (usageIndex < usage.Count && usage[usageIndex].StartLocal <= end)
        {
            token.ThrowIfCancellationRequested();
            var row = usage[usageIndex++];
            if (row.StartLocal <= start || total is null)
                continue;
            if (!IsAstraDetailRow(row))
            {
                total = null;
                continue;
            }

            total.MergeFrom(row);
        }

        if (total is null || total.Events <= 0 || total.TotalTokens <= 0)
            return null;

        var cost = CodexModelCost.Estimate(total);
        return cost.IsComplete && cost.FastEvents == 0 && cost.UltrafastEvents == 0 && cost.UnknownTierEvents == 0 &&
            cost.QuotaEquivalentCost > 0m && cost.QuotaEquivalentCost < decimal.MaxValue
            ? new AstraQuotaCapacitySample(start, end, drop, cost.QuotaEquivalentCost)
            : null;
    }

    private static bool IsAstraDetailRow(TokenUsageBucket row)
    {
        if (row.Events <= 0 || row.ModelUsage.Count != 1)
            return false;

        var (name, model) = row.ModelUsage.First();
        return (string.Equals(name, ModelId, StringComparison.OrdinalIgnoreCase) || CodexModelCost.ModelKey(name) == ModelId) &&
            model.Events == row.Events && model.TotalTokens == row.TotalTokens;
    }
}
