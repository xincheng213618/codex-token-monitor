namespace CodexTokenMonitor;

internal static class HistoricalUsageBatchWarmer
{
    public static void WarmDays(
        string cacheFolder,
        IEnumerable<DateTimeOffset> daysLocal,
        Func<DateTimeOffset, DateTimeOffset, CancellationToken, UsageEventScanResult> scan,
        CancellationToken cancellationToken = default,
        Action<DateTimeOffset>? dayCompleted = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var today = BeijingClock.StartOfDay(DateTimeOffset.UtcNow);
        var days = daysLocal.Select(BeijingClock.StartOfDay)
            .Where(day => day < today)
            .Distinct()
            .OrderByDescending(day => day)
            .ToList();
        if (days.Count == 0)
        {
            return;
        }

        var cache = UsageCacheStore.Load(cacheFolder);
        var incomplete = UsageCacheStore.GetIncompleteDays(
            cacheFolder, days[^1], days[0], cancellationToken).ToHashSet();
        var pending = days.Where(incomplete.Contains).ToList();
        foreach (var day in days.Where(day => !incomplete.Contains(day)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            dayCompleted?.Invoke(day);
        }
        if (pending.Count == 0)
        {
            return;
        }

        // Parse each source file once for the requested history. Group before
        // merging: event identities are deduplicated within each cached day.
        var scanned = scan(pending[^1], pending[0].AddDays(1), cancellationToken);
        var eventsByDay = scanned.Events.ToLookup(item => BeijingClock.StartOfDay(item.Timestamp));
        foreach (var day in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var date = DateOnly.FromDateTime(day.DateTime);
            cache.MergeScannedDay(day, eventsByDay[day], scanned.IsComplete,
                day.AddDays(1).AddTicks(-1), cancellationToken, propagateErrors: true);

            if (scanned.IsComplete && cache.TryGetRecord(date, out var record) &&
                record.IsComplete && record.IsValid && record.Events == record.DetailEventCount)
            {
                dayCompleted?.Invoke(day);
            }
        }
    }
}
