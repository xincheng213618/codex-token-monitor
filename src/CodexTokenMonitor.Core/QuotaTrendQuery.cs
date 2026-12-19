namespace CodexTokenMonitor;

/// <summary>
/// A header chart only needs observed percentages. Keep it independent of
/// token log scans, model pricing, and writes to the calibration store.
/// </summary>
internal sealed record QuotaTrendQuery(UsageSource Source, CodexQuotaCycle Period, string? Scope = null)
{
    public bool CoversSamePeriod(QuotaTrendQuery other) =>
        Source == other.Source && Scope == other.Scope &&
        Period.PeriodStart == other.Period.PeriodStart && Period.ResetAt == other.Period.ResetAt &&
        Period.IsCurrent == other.Period.IsCurrent && (Period.IsCurrent || Period.PeriodEnd == other.Period.PeriodEnd);

    public QuotaCycleAnalysisResult Read(DateTimeOffset now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = Period.PeriodStart;
        var end = Period.IsCurrent || Period.PeriodEnd > now ? now : Period.PeriodEnd;
        if (end > Period.ResetAt) end = Period.ResetAt;
        if (end <= start) return QuotaCycleAnalysisResult.Empty(Period, "本周期暂无额度记录");

        // The daily token plot may contain interpolated quota values. Read the
        // same actual observations as cycle analysis, even on the day tab.
        using var account = Source == UsageSource.Gemini ? GeminiQuotaStorage.UseAccount(Scope) : null;
        var snapshots = Source switch
        {
            UsageSource.Codex => UsageSourceReaders.Codex.ReadQuotaCycleSnapshots(
                start, end.AddTicks(1), Period.ResetAt, scanLogs: false, token),
            UsageSource.ZCode when Scope is not null =>
                ZCodeQuotaAnalysisSource.ReadHistory(start, end, token)
                    .Where(point => point.LimitId == Scope &&
                        CodexQuotaCycleReader.IsSameQuotaReset(point.WeekResetAtLocal, Period.ResetAt)).ToArray(),
            UsageSource.Gemini => new GeminiQuotaAnalysisSource().ReadSnapshots(start, end, token),
            _ => throw new InvalidOperationException("该来源没有周期额度记录。")
        };
        // A hard drop may start a new Codex cycle even with the same advertised
        // reset. Never carry the old peak into the new cycle's monotonic series.
        if (Source == UsageSource.Codex && Period.IsCurrent)
        {
            for (var i = snapshots.Count - 1; i > 0; i--)
            {
                if (!CodexQuotaCycleReader.StartsNewQuotaCycle(snapshots[i - 1], snapshots[i])) continue;
                start = snapshots[i].SnapshotLocal;
                break;
            }
        }
        var observations = snapshots
            .Where(item => item.SnapshotLocal >= start && item.SnapshotLocal <= end &&
                item.WeekUsedPercent is >= 0 and <= 100 && !item.IsAnomaly)
            .OrderBy(item => item.SnapshotLocal)
            .Select(item => new QuotaCycleTimelinePoint(item.SnapshotLocal, item.WeekUsedPercent!.Value));
        var points = QuotaCycleAnalysisCalculator.BuildObservationTimeline(observations, now, token);
        return QuotaCycleAnalysisResult.Empty(Period, "本周期暂无额度记录") with { Timeline = points };
    }
}
