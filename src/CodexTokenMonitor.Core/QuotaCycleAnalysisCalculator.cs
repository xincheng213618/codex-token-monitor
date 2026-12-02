namespace CodexTokenMonitor;

/// <summary>
/// Attributes observed weekly-quota movement to the model usage recorded between
/// quota samples. Quota values can be interpolated between server snapshots, so
/// the result is an analytical estimate rather than an account billing record.
/// </summary>
internal static class QuotaCycleAnalysisCalculator
{
    internal const decimal DefaultBandSizePercent = 5m;
    private const decimal MinimumQuotaMovement = 0.0001m;

    public static QuotaCycleAnalysisResult Build(
        CodexQuotaCycle period,
        CancellationToken cancellationToken = default)
    {
        return Build(period, currentWeek: null, cancellationToken);
    }

    public static QuotaCycleAnalysisResult Build(
        CodexQuotaCycle period,
        CodexQuotaWindowEstimate? currentWeek,
        CancellationToken cancellationToken = default)
        => Build(period, currentWeek, DefaultBandSizePercent, cancellationToken);

    internal static QuotaCycleAnalysisResult Build(
        CodexQuotaCycle period,
        CodexQuotaWindowEstimate? currentWeek,
        decimal bandSizePercent,
        CancellationToken cancellationToken = default)
        => BuildCore(period, currentWeek, bandSizePercent, cacheOnly: false, cancellationToken);

    internal static QuotaCycleAnalysisResult BuildCached(
        CodexQuotaCycle period,
        CodexQuotaWindowEstimate? currentWeek,
        CancellationToken cancellationToken = default)
        => BuildCached(period, currentWeek, DefaultBandSizePercent, cancellationToken);

    internal static QuotaCycleAnalysisResult BuildCached(
        CodexQuotaCycle period,
        CodexQuotaWindowEstimate? currentWeek,
        decimal bandSizePercent,
        CancellationToken cancellationToken = default)
        => BuildCore(period, currentWeek, bandSizePercent, cacheOnly: true, cancellationToken);

    private static QuotaCycleAnalysisResult BuildCore(
        CodexQuotaCycle period,
        CodexQuotaWindowEstimate? currentWeek,
        decimal bandSizePercent,
        bool cacheOnly,
        CancellationToken cancellationToken)
    {
        if (bandSizePercent <= 0m || bandSizePercent > 100m)
            throw new ArgumentOutOfRangeException(nameof(bandSizePercent));
        var now = DateTimeOffset.UtcNow.ToOffset(CodexUsageReader.BeijingOffset);
        var useCurrentWindow = period.IsCurrent && currentWeek is not null &&
                               CodexQuotaCycleReader.IsSameQuotaReset(currentWeek.ResetAtLocal, period.ResetAt);
        var start = useCurrentWindow ? currentWeek!.WindowStartLocal : period.PeriodStart;
        var currentWindowEnd = useCurrentWindow ? currentWeek!.WindowEndLocal : now;
        var end = period.IsCurrent && currentWindowEnd < period.PeriodEnd
            ? currentWindowEnd
            : period.PeriodEnd;
        if (end <= start)
        {
            return QuotaCycleAnalysisResult.Empty(period, "周期时间范围无效") with
            {
                BandSizePercent = bandSizePercent
            };
        }

        var usageRows = (period.IsCurrent && !cacheOnly
                ? UsageBreakdownBuilder.ReadDetailRowsForRange(
                    start,
                    end,
                    (dayStart, dayEnd) => UsageSourceReaders.Codex.ReadDetailRows(
                        dayStart,
                        dayEnd,
                        includeLiveToday: true,
                        cancellationToken))
                : UsageSourceReaders.Codex.ReadCachedDetailRows(
                    start,
                    end,
                    cancellationToken))
            .Where(item => item.StartLocal >= start && item.StartLocal < end)
            .OrderBy(item => item.StartLocal)
            .ToList();
        if (usageRows.Count == 0)
        {
            return QuotaCycleAnalysisResult.Empty(period, "这个周期没有可用的逐条 Token 记录") with
            {
                BandSizePercent = bandSizePercent
            };
        }

        // A materialized usage timestamp may contain an old interpolated value.
        // Use real quota observations and let the band builder interpolate only
        // the percentage boundaries skipped by two consecutive observations.
        var snapshots = UsageSourceReaders.Codex.ReadQuotaCycleSnapshots(
            start, end, period.ResetAt, scanLogs: !cacheOnly, cancellationToken);
        var analyzedPeriod = period with { SnapshotCount = snapshots.Count };
        var samples = BuildSamples(start, usageRows, snapshots, cancellationToken);
        var analysis = BuildFromSamples(analyzedPeriod, samples, bandSizePercent, cancellationToken,
            keepPendingUsageSeparate: true);
        var calibrationAnalysis = BuildCalibrationFromSamples(analyzedPeriod, samples, cancellationToken);
        return analysis with
        {
            CalibrationAnalysis = calibrationAnalysis,
            AstraSampleRangeStart = start,
            AstraCapacitySamples = !cacheOnly && period.IsCurrent &&
                analysis.Models.Any(model => AstraRecentQuotaCalibration.IsAstra(model.ModelId))
                ? AstraQuotaCapacitySamples.Collect(usageRows, snapshots, cancellationToken)
                : [],
            // Forecast throughput uses original event times, not the accumulated
            // usage assigned to a later quota anchor by the cost analysis.
            UsageSamples = usageRows.Select(QuotaCycleUsageSample.From).ToArray()
        };
    }

    // A displayed 0% -> 1% movement includes the rounded reset boundary. Usage
    // after the last increase has no measured denominator yet. Neither edge is
    // independent capacity evidence. Start at the first interior percentage,
    // stop at the last increase below 100%, and group from that starting point.
    internal static QuotaCycleAnalysisResult BuildCalibrationFromSamples(
        CodexQuotaCycle period,
        IReadOnlyList<QuotaCycleAnalysisSample> source,
        CancellationToken cancellationToken = default,
        IEnumerable<PricePreset>? priceCatalog = null)
    {
        var samples = source.Where(item => item.Usage is not null)
            .OrderBy(item => item.TimestampLocal).ToArray();
        var first = Array.FindIndex(samples, item => item.UsedPercent >= 1m && item.UsedPercent < 100m);
        if (first < 0)
            return QuotaCycleAnalysisResult.Empty(period, "尚无完整的内部额度区间，暂用历史校准");
        var accepted = samples[first].UsedPercent;
        var last = first;
        for (var i = first + 1; i < samples.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (samples[i].UsedPercent >= 100m) break;
            if (samples[i].UsedPercent > accepted + MinimumQuotaMovement)
            {
                accepted = samples[i].UsedPercent;
                last = i;
            }
        }
        if (last == first)
            return QuotaCycleAnalysisResult.Empty(period, "尚无完整的内部额度区间，暂用历史校准");
        var offset = samples[first].UsedPercent;
        var evidence = samples.Skip(first).Take(last - first + 1)
            .Select((item, i) => item with
            {
                UsedPercent = item.UsedPercent - offset,
                Usage = i == 0 ? new TokenUsageBucket { StartLocal = item.TimestampLocal } : item.Usage
            }).ToArray();
        var analysis = BuildFromSamples(period, evidence, DefaultBandSizePercent,
            cancellationToken, priceCatalog);
        return analysis with
        {
            Bands = analysis.Bands.Select(b => b with
            {
                UsedFromPercent = b.UsedFromPercent + offset,
                UsedToPercent = b.UsedToPercent + offset
            }).ToArray()
        };
    }

    private static IReadOnlyList<QuotaCycleAnalysisSample> BuildSamples(
        DateTimeOffset periodStart,
        IReadOnlyList<TokenUsageBucket> usageRows,
        IReadOnlyList<CodexQuotaSnapshot> snapshots,
        CancellationToken cancellationToken)
    {
        var samples = new List<QuotaCycleAnalysisSample>
        {
            // A quota cycle starts at 0% used. This anchor also makes the first
            // model record part of the same range counted by the outer 7d card.
            new(periodStart, 0m, new TokenUsageBucket { StartLocal = periodStart })
        };
        var pending = new TokenUsageBucket { StartLocal = periodStart };
        var usageIndex = 0;

        foreach (var snapshot in snapshots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (usageIndex < usageRows.Count && usageRows[usageIndex].StartLocal <= snapshot.SnapshotLocal)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pending.MergeFrom(usageRows[usageIndex++]);
            }

            samples.Add(new QuotaCycleAnalysisSample(snapshot.SnapshotLocal, snapshot.WeekUsedPercent!.Value, pending));
            pending = new TokenUsageBucket { StartLocal = snapshot.SnapshotLocal };
        }

        if (usageIndex < usageRows.Count)
        {
            for (; usageIndex < usageRows.Count; usageIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pending.MergeFrom(usageRows[usageIndex]);
            }

            samples.Add(new QuotaCycleAnalysisSample(
                usageRows[^1].StartLocal,
                samples[^1].UsedPercent,
                pending));
        }

        return samples;
    }

    // priceCatalog keeps the historical OpenAI-only test/preview channel;
    // priceGroup prices through the named settings group (non-OpenAI-only
    // presets), which is what non-Codex sources such as ZCode need.
    internal static QuotaCycleAnalysisResult BuildFromSamples(
        CodexQuotaCycle period,
        IReadOnlyList<QuotaCycleAnalysisSample> source,
        decimal bandSizePercent = DefaultBandSizePercent,
        CancellationToken cancellationToken = default,
        IEnumerable<PricePreset>? priceCatalog = null,
        string? priceGroup = null,
        bool keepPendingUsageSeparate = false)
    {
        if (bandSizePercent <= 0m || bandSizePercent > 100m)
        {
            throw new ArgumentOutOfRangeException(nameof(bandSizePercent));
        }

        var samples = source
            .Where(item => item.Usage is not null)
            .OrderBy(item => item.TimestampLocal)
            .ToList();
        var timeline = BuildTimeline(samples, DateTimeOffset.UtcNow, cancellationToken);
        var usageSamples = samples.Select(item => QuotaCycleUsageSample.From(item.Usage, item.TimestampLocal)).ToArray();
        if (samples.Count < 2)
        {
            return QuotaCycleAnalysisResult.Empty(period, "额度锚点不足，至少需要两个可对齐的时间点") with
            {
                Timeline = timeline, UsageSamples = usageSamples, BandSizePercent = bandSizePercent
            };
        }

        var catalog = priceCatalog?.ToList();
        var intervals = BuildIntervals(samples, cancellationToken, catalog, priceGroup,
            keepPendingUsageSeparate, out var outsideBands);
        var outsideTokens = outsideBands?.TotalTokens ?? 0L;
        var outsideCost = outsideBands is null ? 0m : EstimateCost(outsideBands, catalog, priceGroup).QuotaEquivalentCost;
        var outsideModels = new Dictionary<string, ModelAccumulator>(StringComparer.OrdinalIgnoreCase);
        if (outsideBands is not null)
        {
            foreach (var model in BuildModelSlices(outsideBands, catalog, priceGroup))
                GetModel(outsideModels, model.ModelId).Add(0m, model.Tokens, model.EquivalentCost, model.IsPriced);
        }

        var zeroPoint = timeline.FirstOrDefault(item => item.UsedPercent >= 100m);
        var outsideShares = outsideModels.Values.Select(item => item.Build(0m, outsideCost))
            .OrderByDescending(item => item.EquivalentCost).ThenByDescending(item => item.Tokens).ToArray();
        var postZero = zeroPoint is null ? null : new QuotaCyclePostZeroUsage(
            zeroPoint.TimestampLocal,
            samples[^1].TimestampLocal,
            outsideTokens,
            outsideCost,
            outsideShares);
        var pendingTokens = postZero is null ? outsideTokens : 0L;
        var pendingCost = postZero is null ? outsideCost : 0m;
        if (intervals.Count == 0)
        {
            return QuotaCycleAnalysisResult.Empty(period, "这个周期没有可归因的额度下降区间") with
            {
                Timeline = timeline, UsageSamples = usageSamples, BandSizePercent = bandSizePercent,
                PostZeroUsage = postZero,
                Tokens = outsideTokens, EquivalentCost = outsideCost,
                UnattributedTokens = postZero?.Tokens ?? 0L, UnattributedCost = postZero?.EquivalentCost ?? 0m,
                PendingTokens = pendingTokens, PendingCost = pendingCost,
                Models = outsideShares
            };
        }

        var builders = new SortedDictionary<int, BandBuilder>();
        foreach (var interval in intervals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddIntervalToBands(interval, bandSizePercent, builders);
        }

        var bands = builders.Values
            .Select(item => item.Build())
            .Where(item => item.QuotaDropPercent > 0m && item.EstimatedFullQuotaCost is not null)
            .OrderBy(item => item.UsedFromPercent)
            .ToList();
        if (bands.Count == 0)
        {
            return QuotaCycleAnalysisResult.Empty(period, "额度变化过小，暂时无法形成稳定分段") with
            {
                Timeline = timeline, UsageSamples = usageSamples, BandSizePercent = bandSizePercent
            };
        }

        var totalDrop = bands.Sum(item => item.QuotaDropPercent);
        var totalCost = bands.Sum(item => item.EquivalentCost);
        var totalTokens = bands.Aggregate(0L, (total, item) =>
            TokenCountMath.AddNonNegative(total, item.Tokens));
        var estimatedFullCost = QuotaMath.EstimateLimit(totalCost, totalDrop);
        var observedBands = bands.Where(item => !item.IsInterpolated).ToArray();
        var observedDrop = observedBands.Sum(item => item.QuotaDropPercent);
        var weightedMean = QuotaMath.EstimateLimit(observedBands.Sum(item => item.EquivalentCost), observedDrop) ?? 0m;
        var variance = observedBands.Length < 2 || weightedMean <= 0m
            ? 0m
            : observedBands.Sum(item =>
                item.QuotaDropPercent * Square((item.EstimatedFullQuotaCost ?? weightedMean) - weightedMean)) / observedDrop;
        var standardDeviation = DecimalSqrt(variance);
        var volatilityPercent = weightedMean <= 0m ? 0m : standardDeviation / weightedMean * 100m;

        var modelBuilders = new Dictionary<string, ModelAccumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (var band in bands)
        {
            foreach (var model in band.Models)
            {
                GetModel(modelBuilders, model.ModelId).Add(
                    model.QuotaDropPercent,
                    model.Tokens,
                    model.EquivalentCost,
                    model.IsPriced);
            }
        }

        foreach (var model in outsideShares)
            GetModel(modelBuilders, model.ModelId).Add(0m, model.Tokens, model.EquivalentCost, model.IsPriced);

        var models = modelBuilders.Values
            .Select(item => item.Build(totalDrop, totalCost + outsideCost))
            .OrderByDescending(item => item.QuotaDropPercent)
            .ThenByDescending(item => item.Tokens)
            .ToList();
        var min = bands.Min(item => item.EstimatedFullQuotaCost!.Value);
        var max = bands.Max(item => item.EstimatedFullQuotaCost!.Value);
        var dominant = models.FirstOrDefault()?.ModelId ?? "未识别";

        return new QuotaCycleAnalysisResult(
            period,
            bands,
            models,
            samples.Count,
            totalDrop,
            TokenCountMath.AddNonNegative(totalTokens, outsideTokens),
            totalCost + outsideCost,
            estimatedFullCost,
            min,
            max,
            volatilityPercent,
            dominant,
            "")
        {
            Timeline = timeline,
            UsageSamples = usageSamples,
            BandSizePercent = bandSizePercent,
            UnattributedTokens = postZero?.Tokens ?? 0L,
            UnattributedCost = postZero?.EquivalentCost ?? 0m,
            PendingTokens = pendingTokens,
            PendingCost = pendingCost,
            PostZeroUsage = postZero
        };
    }

    /// <summary>
    /// Projects time-ordered aligned samples without changing the cost intervals.
    /// The caller's anchor is authoritative: the live window can start before
    /// the detected period boundary. No start/end points are manufactured here.
    /// </summary>
    internal static IReadOnlyList<QuotaCycleTimelinePoint> BuildTimeline(
        IReadOnlyList<QuotaCycleAnalysisSample> orderedSamples,
        DateTimeOffset asOfLocal,
        CancellationToken cancellationToken = default)
    {
        var timeline = new List<QuotaCycleTimelinePoint>(orderedSamples.Count);
        decimal? acceptedUsed = null;
        foreach (var sample in orderedSamples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sample.TimestampLocal > asOfLocal)
            {
                break;
            }
            if (sample.Usage is null)
            {
                continue;
            }

            // Use exactly the same clamp and movement threshold as BuildIntervals.
            // Regressions and unchanged quota retain their real timestamps as a
            // plateau, including trailing samples that have no completed band.
            var currentUsed = ClampPercent(sample.UsedPercent);
            if (acceptedUsed is null || currentUsed > acceptedUsed.Value + MinimumQuotaMovement)
            {
                acceptedUsed = currentUsed;
            }

            var point = new QuotaCycleTimelinePoint(sample.TimestampLocal, acceptedUsed.Value);
            if (timeline.Count > 0 && timeline[^1].TimestampLocal == sample.TimestampLocal)
            {
                // Multiple observations at one instant have no elapsed duration.
                // Keep the last accepted monotonic value for that instant.
                timeline[^1] = point;
            }
            else
            {
                timeline.Add(point);
            }
        }
        return timeline.ToArray();
    }

    private static ModelCostEstimate EstimateCost(
        TokenUsageBucket usage,
        IReadOnlyList<PricePreset>? priceCatalog,
        string? priceGroup) =>
        priceGroup is null
            ? CodexModelCost.Estimate(usage, priceCatalog)
            : CodexModelCost.Estimate(usage, priceGroup);

    private static List<RawInterval> BuildIntervals(
        IReadOnlyList<QuotaCycleAnalysisSample> samples,
        CancellationToken cancellationToken,
        IReadOnlyList<PricePreset>? priceCatalog,
        string? priceGroup,
        bool keepPendingUsageSeparate,
        out TokenUsageBucket? outsideBands)
    {
        var result = new List<RawInterval>();
        var previousTime = samples[0].TimestampLocal;
        var previousUsed = ClampPercent(samples[0].UsedPercent);
        var pending = new TokenUsageBucket { StartLocal = previousTime };

        for (var index = 1; index < samples.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sample = samples[index];
            var currentUsed = ClampPercent(sample.UsedPercent);
            pending.MergeFrom(sample.Usage);

            // Small backwards movement is snapshot/interpolation noise. Keep the
            // accumulated usage for the next monotonic quota observation.
            if (currentUsed <= previousUsed + MinimumQuotaMovement)
            {
                continue;
            }

            var estimate = EstimateCost(pending, priceCatalog, priceGroup);
            var modelSlices = BuildModelSlices(pending, priceCatalog, priceGroup);
            result.Add(new RawInterval(
                previousTime,
                sample.TimestampLocal,
                previousUsed,
                currentUsed,
                pending.TotalTokens,
                estimate.QuotaEquivalentCost,
                modelSlices));

            previousTime = sample.TimestampLocal;
            previousUsed = currentUsed;
            pending = new TokenUsageBucket { StartLocal = sample.TimestampLocal };
        }

        outsideBands = null;
        if (pending.Events == 0 && pending.TotalTokens == 0)
            return result;

        // Usage after the final jump still counts toward the cycle total. Codex
        // keeps it out of the last completed band while awaiting another jump.
        if (keepPendingUsageSeparate || previousUsed >= 100m)
        {
            outsideBands = pending;
        }
        else if (result.Count > 0)
        {
            var trailingEstimate = EstimateCost(pending, priceCatalog, priceGroup);
            var last = result[^1];
            result[^1] = last with
            {
                EndLocal = samples[^1].TimestampLocal,
                Tokens = TokenCountMath.AddNonNegative(last.Tokens, pending.TotalTokens),
                EquivalentCost = last.EquivalentCost + trailingEstimate.QuotaEquivalentCost,
                Models = last.Models.Concat(BuildModelSlices(pending, priceCatalog, priceGroup)).ToList()
            };
        }

        return result;
    }

    private static IReadOnlyList<ModelSlice> BuildModelSlices(
        TokenUsageBucket usage,
        IReadOnlyList<PricePreset>? priceCatalog,
        string? priceGroup = null)
    {
        var result = new List<ModelSlice>();
        long identifiedTokens = 0;
        long identifiedEvents = 0;
        foreach (var (modelId, modelUsage) in usage.ModelUsage)
        {
            var wrapper = new TokenUsageBucket { StartLocal = usage.StartLocal };
            wrapper.MergeFrom(modelUsage);
            wrapper.ModelUsage[modelId] = modelUsage;
            var estimate = EstimateCost(wrapper, priceCatalog, priceGroup);
            result.Add(new ModelSlice(
                modelId,
                modelUsage.TotalTokens,
                modelUsage.Events,
                estimate.QuotaEquivalentCost,
                estimate.IsComplete));
            identifiedTokens = TokenCountMath.AddNonNegative(identifiedTokens, modelUsage.TotalTokens);
            identifiedEvents = TokenCountMath.AddNonNegative(identifiedEvents, modelUsage.Events);
        }

        var missingTokens = TokenCountMath.SubtractNonNegative(usage.TotalTokens, identifiedTokens);
        var missingEvents = TokenCountMath.SubtractNonNegative(usage.Events, identifiedEvents);
        if (missingTokens > 0 || missingEvents > 0 || result.Count == 0)
        {
            result.Add(new ModelSlice("未识别", missingTokens, missingEvents, 0m, false));
        }

        return result;
    }

    private static void AddIntervalToBands(
        RawInterval interval,
        decimal bandSizePercent,
        IDictionary<int, BandBuilder> builders)
    {
        var delta = interval.UsedToPercent - interval.UsedFromPercent;
        if (delta <= MinimumQuotaMovement)
        {
            return;
        }

        var cursor = interval.UsedFromPercent;
        while (cursor < interval.UsedToPercent - MinimumQuotaMovement)
        {
            var bandIndex = Math.Min(
                (int)Math.Floor(cursor / bandSizePercent),
                Math.Max(0, (int)Math.Ceiling(100m / bandSizePercent) - 1));
            var boundary = Math.Min(100m, (bandIndex + 1) * bandSizePercent);
            var overlapEnd = Math.Min(interval.UsedToPercent, boundary);
            var overlap = overlapEnd - cursor;
            if (overlap <= MinimumQuotaMovement)
            {
                cursor = Math.Min(interval.UsedToPercent, cursor + MinimumQuotaMovement);
                continue;
            }

            if (!builders.TryGetValue(bandIndex, out var builder))
            {
                builders[bandIndex] = builder = new BandBuilder(bandIndex);
            }

            builder.Add(interval, cursor, overlapEnd);
            cursor = overlapEnd;
        }
    }

    private static DateTimeOffset InterpolateTime(
        DateTimeOffset start,
        DateTimeOffset end,
        decimal ratio)
    {
        var ticks = (long)Math.Round((end - start).Ticks * (double)Math.Clamp(ratio, 0m, 1m));
        return start.AddTicks(ticks);
    }

    private static long Allocate(long value, decimal ratio)
    {
        if (value <= 0 || ratio <= 0m)
        {
            return 0;
        }

        var allocated = Math.Round(value * ratio, MidpointRounding.AwayFromZero);
        return allocated >= long.MaxValue ? long.MaxValue : (long)allocated;
    }

    // Round the cumulative count at each boundary so splitting an interval
    // cannot create or lose tokens when its count is not evenly divisible.
    private static long AllocatePortion(long tokens, decimal from, decimal to) =>
        Allocate(tokens, to) - Allocate(tokens, from);

    private static ModelAccumulator GetModel(
        IDictionary<string, ModelAccumulator> models,
        string modelId)
    {
        if (!models.TryGetValue(modelId, out var model))
        {
            models[modelId] = model = new ModelAccumulator(modelId);
        }

        return model;
    }

    private static decimal ClampPercent(decimal value) => Math.Clamp(value, 0m, 100m);

    private static decimal Square(decimal value) => value * value;

    private static decimal DecimalSqrt(decimal value)
    {
        if (value <= 0m)
        {
            return 0m;
        }

        return (decimal)Math.Sqrt((double)value);
    }

    private sealed record RawInterval(
        DateTimeOffset StartLocal,
        DateTimeOffset EndLocal,
        decimal UsedFromPercent,
        decimal UsedToPercent,
        long Tokens,
        decimal EquivalentCost,
        IReadOnlyList<ModelSlice> Models);

    private sealed record ModelSlice(
        string ModelId,
        long Tokens,
        long Events,
        decimal EquivalentCost,
        bool IsPriced);

    private sealed class BandBuilder(int bandIndex)
    {
        private readonly Dictionary<string, ModelAccumulator> models = new(StringComparer.OrdinalIgnoreCase);
        private decimal usedFrom = 100m;
        private decimal usedTo;
        private DateTimeOffset? start;
        private DateTimeOffset? end;
        private long tokens;
        private decimal equivalentCost;
        private bool isInterpolated;

        public void Add(RawInterval interval, decimal intervalUsedFrom, decimal intervalUsedTo)
        {
            var delta = interval.UsedToPercent - interval.UsedFromPercent;
            var quotaDrop = intervalUsedTo - intervalUsedFrom;
            var intervalRatio = quotaDrop / delta;
            var startRatio = (intervalUsedFrom - interval.UsedFromPercent) / delta;
            var endRatio = (intervalUsedTo - interval.UsedFromPercent) / delta;
            var intervalStart = InterpolateTime(interval.StartLocal, interval.EndLocal, startRatio);
            var intervalEnd = InterpolateTime(interval.StartLocal, interval.EndLocal, endRatio);
            usedFrom = Math.Min(usedFrom, intervalUsedFrom);
            usedTo = Math.Max(usedTo, intervalUsedTo);
            start = start is null || intervalStart < start ? intervalStart : start;
            end = end is null || intervalEnd > end ? intervalEnd : end;
            tokens = TokenCountMath.AddNonNegative(tokens, AllocatePortion(interval.Tokens, startRatio, endRatio));
            equivalentCost += interval.EquivalentCost * intervalRatio;
            isInterpolated |= intervalUsedFrom > interval.UsedFromPercent || intervalUsedTo < interval.UsedToPercent;

            var useCostWeight = interval.Models.All(item => item.IsPriced) &&
                                interval.Models.Sum(item => item.EquivalentCost) > 0m;
            var weightTotal = useCostWeight
                ? interval.Models.Sum(item => item.EquivalentCost)
                : interval.Models.Sum(item => (decimal)Math.Max(0, item.Tokens));
            foreach (var model in interval.Models)
            {
                var weight = useCostWeight ? model.EquivalentCost : Math.Max(0, model.Tokens);
                var attributedDrop = weightTotal > 0m ? quotaDrop * weight / weightTotal : 0m;
                GetModel(models, model.ModelId).Add(
                    attributedDrop,
                    AllocatePortion(model.Tokens, startRatio, endRatio),
                    model.EquivalentCost * intervalRatio,
                    model.IsPriced);
            }
        }

        public QuotaCycleAnalysisBand Build()
        {
            var drop = Math.Max(0m, usedTo - usedFrom);
            var modelRows = models.Values
                .Select(item => item.Build(drop, equivalentCost))
                .OrderByDescending(item => item.QuotaDropPercent)
                .ThenByDescending(item => item.Tokens)
                .ToList();
            return new QuotaCycleAnalysisBand(
                bandIndex,
                usedFrom,
                usedTo,
                start ?? default,
                end ?? start ?? default,
                drop,
                tokens,
                equivalentCost,
                QuotaMath.EstimateLimit(equivalentCost, drop),
                modelRows.FirstOrDefault()?.ModelId ?? "未识别",
                modelRows) { IsInterpolated = isInterpolated };
        }
    }

    private sealed class ModelAccumulator(string modelId)
    {
        private decimal quotaDrop;
        private long tokens;
        private decimal cost;
        private bool isPriced = true;

        public void Add(decimal drop, long tokenCount, decimal equivalentCost, bool priced)
        {
            quotaDrop += Math.Max(0m, drop);
            tokens = TokenCountMath.AddNonNegative(tokens, tokenCount);
            cost += Math.Max(0m, equivalentCost);
            isPriced &= priced;
        }

        public QuotaCycleModelShare Build(decimal totalDrop, decimal totalCost) => new(
            modelId,
            quotaDrop,
            totalDrop > 0m ? quotaDrop / totalDrop * 100m : 0m,
            tokens,
            cost,
            totalCost > 0m ? cost / totalCost * 100m : 0m,
            isPriced);
    }
}

internal sealed record QuotaCycleAnalysisSample(
    DateTimeOffset TimestampLocal,
    decimal UsedPercent,
    TokenUsageBucket Usage);

internal sealed record QuotaCycleTimelinePoint(
    DateTimeOffset TimestampLocal,
    decimal UsedPercent);

internal sealed record QuotaCyclePostZeroUsage(
    DateTimeOffset StartLocal,
    DateTimeOffset EndLocal,
    long Tokens,
    decimal EquivalentCost,
    IReadOnlyList<QuotaCycleModelShare> Models)
{
    // Presentation-only stage after the percentage bands. Zero observed movement
    // cannot form a capacity estimate or enter calibration.
    public QuotaCycleAnalysisBand ToDisplayBand(decimal bandSizePercent) => new(
        (int)Math.Ceiling(100m / bandSizePercent), 100m, 100m, StartLocal, EndLocal,
        0m, Tokens, EquivalentCost, null, Models.FirstOrDefault()?.ModelId ?? "未识别", Models);
}

internal sealed record QuotaCycleAnalysisResult(
    CodexQuotaCycle Period,
    IReadOnlyList<QuotaCycleAnalysisBand> Bands,
    IReadOnlyList<QuotaCycleModelShare> Models,
    int AlignedSampleCount,
    decimal ObservedQuotaDropPercent,
    long Tokens,
    decimal EquivalentCost,
    decimal? EstimatedFullQuotaCost,
    decimal MinimumBandEstimate,
    decimal MaximumBandEstimate,
    decimal VolatilityPercent,
    string DominantModel,
    string EmptyReason)
{
    public IReadOnlyList<QuotaCycleTimelinePoint> Timeline { get; init; } = Array.Empty<QuotaCycleTimelinePoint>();
    public IReadOnlyList<QuotaCycleUsageSample> UsageSamples { get; init; } = Array.Empty<QuotaCycleUsageSample>();
    public decimal BandSizePercent { get; init; } = QuotaCycleAnalysisCalculator.DefaultBandSizePercent;
    public QuotaCycleAnalysisResult? CalibrationAnalysis { get; init; }
    public DateTimeOffset? AstraSampleRangeStart { get; init; }
    public IReadOnlyList<AstraQuotaCapacitySample> AstraCapacitySamples { get; init; } = [];
    public long UnattributedTokens { get; init; }
    public decimal UnattributedCost { get; init; }
    public long PendingTokens { get; init; }
    public decimal PendingCost { get; init; }
    public QuotaCyclePostZeroUsage? PostZeroUsage { get; init; }
    public string CostDominantModel => Models.MaxBy(item => item.EquivalentCost)?.ModelId ?? DominantModel;

    public bool HasData => Bands.Count > 0;
    public IEnumerable<QuotaCycleAnalysisBand> ObservedBands =>
        Bands.Where(item => !item.IsInterpolated && item.EstimatedFullQuotaCost is not null);
    public bool IsVolatilityMeasured => ObservedBands.Skip(1).Any() && ObservedBands.Any(item => item.EquivalentCost > 0m);

    public static QuotaCycleAnalysisResult Empty(CodexQuotaCycle period, string reason) => new(
        period,
        Array.Empty<QuotaCycleAnalysisBand>(),
        Array.Empty<QuotaCycleModelShare>(),
        0,
        0m,
        0,
        0m,
        null,
        0m,
        0m,
        0m,
        "未识别",
        reason);
}

internal sealed record QuotaCycleAnalysisBand(
    int BandIndex,
    decimal UsedFromPercent,
    decimal UsedToPercent,
    DateTimeOffset StartLocal,
    DateTimeOffset EndLocal,
    decimal QuotaDropPercent,
    long Tokens,
    decimal EquivalentCost,
    decimal? EstimatedFullQuotaCost,
    string DominantModel,
    IReadOnlyList<QuotaCycleModelShare> Models)
{
    public bool IsInterpolated { get; init; }
    public decimal RemainingFromPercent => 100m - UsedFromPercent;
    public decimal RemainingToPercent => 100m - UsedToPercent;
    public string CostDominantModel => Models.MaxBy(item => item.EquivalentCost)?.ModelId ?? DominantModel;
}

internal sealed record QuotaCycleModelShare(
    string ModelId,
    decimal QuotaDropPercent,
    decimal QuotaSharePercent,
    long Tokens,
    decimal EquivalentCost,
    decimal CostSharePercent,
    bool IsPriced);
