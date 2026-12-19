namespace CodexTokenMonitor;

/// <summary>
/// Shared daily cache and range queries for sources that scan logs into usage
/// events. Each reader owns its file discovery, parsing and scan completeness.
/// </summary>
internal abstract class DailyUsageEventReader(UsageSource source, string cacheFolder) : IUsageSourceReader
{
    public UsageSource Source => source;
    public string Title => UsageSourceRegistry.For(Source).Title;
    public bool SupportsQuota => UsageSourceRegistry.For(Source).SupportsQuota;

    protected abstract UsageEventScanResult ScanEvents(DateTimeOffset start, DateTimeOffset end,
        CancellationToken cancellationToken, Action<int, int>? fileProgress = null);

    public virtual bool ClearCache() => UsageCacheStore.Delete(cacheFolder);

    public virtual bool RefreshCachedDay(DateOnly date, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var deleted = UsageCacheStore.DeleteDay(cacheFolder, date);
        var start = new DateTimeOffset(date.Year, date.Month, date.Day, 0, 0, 0, CodexUsageReader.BeijingOffset);
        var now = BeijingClock.Now;
        var end = start.AddDays(1);
        _ = ReadDetailRows(start, end < now ? end : now, true, cancellationToken);
        return deleted;
    }

    public IReadOnlyList<DateTimeOffset> GetIncompleteHistoricalDays(DateTimeOffset startInclusive,
        DateTimeOffset endInclusive, CancellationToken cancellationToken = default) =>
        UsageCacheStore.GetIncompleteDays(cacheFolder, startInclusive, endInclusive, cancellationToken);

    public TokenUsageSummary ReadCachedRange(DateTimeOffset startLocal, DateTimeOffset endLocal,
        CancellationToken cancellationToken = default) =>
        UsageCacheStore.Load(cacheFolder).ReadRange(startLocal, endLocal, cancellationToken);

    public IReadOnlyList<TokenUsageBucket> ReadCachedDetailRows(DateTimeOffset startLocal, DateTimeOffset endLocal,
        CancellationToken cancellationToken = default) =>
        UsageCacheStore.Load(cacheFolder).ReadDetailRows(startLocal, endLocal, cancellationToken);

    public TokenUsageSummary ReadRange(DateTimeOffset startLocal, DateTimeOffset endLocal, bool includeLiveToday,
        CancellationToken cancellationToken = default)
    {
        var rows = ReadDetailRows(startLocal, endLocal, includeLiveToday, cancellationToken);
        var summary = UsageSummaryBuilder.FromRows(startLocal, endLocal, rows);
        foreach (var day in rows.GroupBy(row => BeijingClock.StartOfDay(row.StartLocal)))
        {
            var bucket = new TokenUsageBucket { StartLocal = day.Key };
            foreach (var row in day) bucket.MergeFrom(row);
            summary.DailyBuckets.Add(bucket);
        }
        return summary;
    }

    public DailyUsageSnapshot ReadDay(DateTimeOffset startLocal, DateTimeOffset endLocal, bool includeLiveToday,
        CancellationToken cancellationToken = default)
    {
        var rows = includeLiveToday
            ? ReadDetailRows(startLocal, endLocal, true, cancellationToken)
            : ReadCachedDetailRows(startLocal, endLocal, cancellationToken);
        return new(UsageSummaryBuilder.FromRows(startLocal, endLocal, rows), rows);
    }

    public IReadOnlyList<TokenUsageBucket> ReadDetailRows(DateTimeOffset startLocal, DateTimeOffset endLocal,
        bool includeLiveToday, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (startLocal >= endLocal) return Array.Empty<TokenUsageBucket>();
        startLocal = startLocal.ToOffset(CodexUsageReader.BeijingOffset);
        endLocal = endLocal.ToOffset(CodexUsageReader.BeijingOffset);
        var today = BeijingClock.StartOfDay(DateTimeOffset.UtcNow);
        var cache = UsageCacheStore.Load(cacheFolder);
        var pending = new List<DateTimeOffset>();
        var events = new List<TokenUsageEvent>();
        for (var day = BeijingClock.StartOfDay(startLocal); day < endLocal; day = day.AddDays(1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var date = DateOnly.FromDateTime(day.Date);
            if (day >= today)
            {
                if (includeLiveToday) pending.Add(day);
                else events.AddRange(cache.GetDetailEvents(date, cancellationToken));
                continue;
            }

            if (cache.TryGetRecord(date, out var record) && record.IsComplete && record.IsValid &&
                record.Events == record.DetailEventCount)
            {
                var cached = cache.GetDetailEvents(date, cancellationToken);
                if (record.Events == cached.Count)
                {
                    events.AddRange(cached);
                    continue;
                }
            }
            pending.Add(day);
        }

        if (pending.Count > 0)
        {
            // Scan once per range, including the start of a live day. Writers
            // can flush records timestamped before the last refresh.
            var scanEnd = pending[^1] < today ? pending[^1].AddDays(1) : endLocal;
            var scan = ScanEvents(pending[0], scanEnd, cancellationToken);
            var byDay = scan.Events.ToLookup(item => BeijingClock.StartOfDay(item.Timestamp));
            foreach (var day in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dayEnd = day.AddDays(1);
                var through = (dayEnd < scanEnd ? dayEnd : scanEnd).AddTicks(-1);
                events.AddRange(cache.MergeScannedDay(day, byDay[day],
                    day < today && scan.IsComplete, through, cancellationToken));
            }
        }
        return ToRows(events.Where(item => item.Timestamp >= startLocal && item.Timestamp < endLocal));
    }

    public IReadOnlyList<TokenUsageBucket> ReadTransientDetailRows(DateTimeOffset startLocal,
        DateTimeOffset endLocal, CancellationToken cancellationToken = default) =>
        ToRows(ScanEvents(startLocal, endLocal, cancellationToken).Events);

    public void WarmHistoricalDay(DateTimeOffset dayStart, CancellationToken cancellationToken = default) =>
        WarmHistoricalDays(new[] { dayStart }, cancellationToken);

    public void WarmHistoricalDays(IEnumerable<DateTimeOffset> daysLocal,
        CancellationToken cancellationToken = default, Action<DateTimeOffset>? dayCompleted = null,
        Action<int, int>? fileProgress = null) =>
        HistoricalUsageBatchWarmer.WarmDays(cacheFolder, daysLocal,
            (start, end, token) => ScanEvents(start, end, token, fileProgress), cancellationToken, dayCompleted);

    protected static IReadOnlyList<TokenUsageBucket> ToRows(IEnumerable<TokenUsageEvent> events) =>
        UsageEventMerger.Merge(events).Select(item =>
        {
            var bucket = new TokenUsageBucket { StartLocal = item.Timestamp };
            bucket.Add(item);
            return bucket;
        }).ToList();
}
