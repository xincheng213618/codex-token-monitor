namespace CodexTokenMonitor;

internal static class QuotaTimelineSnapshots
{
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(10);

    // Keep anomaly markers for the breakdown. The reader separately excludes
    // marked samples before using them as interpolation anchors.
    public static IReadOnlyList<CodexQuotaSnapshot> FilterAndMark(
        IEnumerable<CodexQuotaSnapshot> snapshots,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var filtered = snapshots.Where(CodexUsageReader.IsGeneralCodexQuotaSnapshot).ToList();
        if (filtered.Any(IsDoubleZero))
        {
            var used = new QuotaTimelineSnapshotIndex(filtered.Where(HasUsage));
            filtered.RemoveAll(snapshot => IsDoubleZero(snapshot) &&
                used.AnyNearby(snapshot.SnapshotLocal, Tolerance, other =>
                    SameReset(snapshot.FiveHourResetAtLocal, other.FiveHourResetAtLocal) ||
                    SameReset(snapshot.WeekResetAtLocal, other.WeekResetAtLocal)));
        }

        return CodexQuotaCycleReader.MarkTransientResetOutliers(filtered, cancellationToken);
    }

    public static IReadOnlyList<CodexQuotaSnapshot> MergeForDisplay(
        IReadOnlyList<CodexQuotaSnapshot> snapshots,
        SelectedRange range,
        CodexQuotaEstimate? quota)
    {
        // Preserve flags established by the existing history before adding the
        // latest sample. Only deduplicate after marking the combined history.
        var filtered = FilterAndMark(snapshots);
        if (quota is null || quota.SnapshotLocal < range.Start || quota.SnapshotLocal >= range.End)
            return filtered;

        var merged = filtered.Append(new CodexQuotaSnapshot(
            quota.SnapshotLocal,
            quota.LimitId,
            quota.LimitName,
            quota.FiveHour?.UsedPercent,
            quota.FiveHour?.ResetAtLocal,
            quota.Week?.UsedPercent,
            quota.Week?.ResetAtLocal));

        return FilterAndMark(merged)
            .GroupBy(item => $"{item.SnapshotLocal:O}|{item.LimitId ?? ""}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.WeekUsedPercent ?? -1m).First())
            .OrderBy(item => item.SnapshotLocal)
            .ToList();
    }

    private static bool IsDoubleZero(CodexQuotaSnapshot snapshot) =>
        snapshot.FiveHourUsedPercent == 0m && snapshot.WeekUsedPercent == 0m;

    public static bool HasUsage(CodexQuotaSnapshot snapshot) =>
        snapshot.FiveHourUsedPercent > 0m || snapshot.WeekUsedPercent > 0m;

    public static bool SameReset(DateTimeOffset? first, DateTimeOffset? second) =>
        first is not null && second is not null && (first.Value - second.Value).Duration() <= Tolerance;
}
