namespace CodexTokenMonitor;

internal enum QuotaModelCapacitySource
{
    CurrentPeriodApproved,
    CurrentPeriodBlended,
    PreviousPeriodApproved,
    CurrentPeriodInferred,
    RecentAstraObserved
}

internal sealed record QuotaModelCapacityEstimate(
    string ModelId,
    int BandCount,
    decimal AverageFullQuotaCost,
    decimal MinimumFullQuotaCost,
    decimal MaximumFullQuotaCost,
    QuotaModelCapacitySource Source,
    DateTimeOffset CalibrationPeriodStart,
    int MixedBandCount = 0,
    int HistoricalPeriodCount = 0,
    int CurrentBandCount = 0)
{
    public DateTimeOffset? CalibrationPeriodEnd { get; init; }
}

internal sealed record QuotaModelCapacityReport(
    string PlanName,
    IReadOnlyList<QuotaModelCapacityEstimate> Estimates)
{
    public AstraRecentQuotaCapacity? AstraRecent { get; init; }
}

internal static class QuotaModelCapacityEstimator
{
    internal const decimal PureModelSharePercent = 99m;
    private const decimal MinimumBandDropPercent = 2m;
    // A residual smaller than half a displayed percentage point is below the
    // resolution of the quota readout and cannot establish a new model baseline.
    internal const decimal MinimumResidualDropPercent = 0.5m;

    public static IReadOnlyList<QuotaModelCapacityEstimate> EstimatePureModels(
        QuotaCycleAnalysisResult result)
    {
        var visibleModels = result.Models
            .Where(item => Math.Round(item.QuotaSharePercent, 1, MidpointRounding.AwayFromZero) > 0m)
            .Select(item => CodexModelCost.ModelKey(item.ModelId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var samples = new Dictionary<string, List<decimal>>(StringComparer.OrdinalIgnoreCase);
        foreach (var band in result.ObservedBands)
        {
            if (band.QuotaDropPercent < MinimumBandDropPercent ||
                band.EstimatedFullQuotaCost is not { } estimate || estimate <= 0m)
            {
                continue;
            }

            var dominant = band.Models.FirstOrDefault();
            if (dominant is null ||
                Math.Round(dominant.QuotaSharePercent, 0, MidpointRounding.AwayFromZero) < PureModelSharePercent)
            {
                continue;
            }

            var modelId = CodexModelCost.ModelKey(dominant.ModelId);
            if (result.Models.Count > 0 && !visibleModels.Contains(modelId))
            {
                continue;
            }
            if (!samples.TryGetValue(modelId, out var values))
            {
                samples[modelId] = values = new List<decimal>();
            }
            values.Add(estimate);
        }

        return samples
            .Select(item => BuildEstimate(
                item.Key,
                item.Value,
                QuotaModelCapacitySource.CurrentPeriodApproved,
                result.Period.PeriodStart))
            .OrderByDescending(item => item.BandCount)
            .ThenBy(item => item.ModelId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<QuotaModelCapacityEstimate> InferMixedModels(
        QuotaCycleAnalysisResult result,
        IReadOnlyCollection<QuotaModelCapacityEstimate> approvedEstimates)
    {
        var approved = approvedEstimates
            .Where(item => item.Source != QuotaModelCapacitySource.CurrentPeriodInferred &&
                           item.AverageFullQuotaCost > 0m)
            .GroupBy(item => CodexModelCost.ModelKey(item.ModelId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var samples = new Dictionary<string, List<InferredCapacitySample>>(StringComparer.OrdinalIgnoreCase);

        foreach (var band in result.ObservedBands)
        {
            if (band.QuotaDropPercent < MinimumBandDropPercent ||
                band.Models.Any(item => !item.IsPriced && item.QuotaSharePercent > 0m))
            {
                continue;
            }

            var modelCosts = band.Models
                .Where(item => item.IsPriced && item.EquivalentCost > 0m)
                .GroupBy(item => CodexModelCost.ModelKey(item.ModelId), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Sum(item => item.EquivalentCost), StringComparer.OrdinalIgnoreCase);
            var unknownModels = modelCosts.Keys.Where(model => !approved.ContainsKey(model)).ToList();
            if (unknownModels.Count != 1)
            {
                continue;
            }

            var knownDrop = modelCosts
                .Where(item => approved.TryGetValue(item.Key, out _))
                .Sum(item => item.Value / approved[item.Key].AverageFullQuotaCost * 100m);
            var residualDrop = band.QuotaDropPercent - knownDrop;
            if (residualDrop <= MinimumResidualDropPercent)
            {
                continue;
            }

            var unknownModel = unknownModels[0];
            var estimate = modelCosts[unknownModel] / residualDrop * 100m;
            if (estimate <= 0m || estimate > 100_000m)
            {
                continue;
            }

            var knownCosts = modelCosts.Where(item => approved.ContainsKey(item.Key)).ToList();
            var maximumKnownDrop = knownCosts.Sum(item => item.Value /
                Math.Max(0.000001m, approved[item.Key].MinimumFullQuotaCost) * 100m);
            var minimumKnownDrop = knownCosts.Sum(item => item.Value /
                Math.Max(0.000001m, approved[item.Key].MaximumFullQuotaCost) * 100m);
            var minimumResidual = band.QuotaDropPercent - MinimumResidualDropPercent - maximumKnownDrop;
            var maximumResidual = band.QuotaDropPercent + MinimumResidualDropPercent - minimumKnownDrop;
            // Propagate the known models' ranges and quota rounding. A single
            // mixed band must not be displayed as an exact, measured capacity.
            if (minimumResidual <= 0m || maximumResidual <= 0m) continue;

            if (!samples.TryGetValue(unknownModel, out var values))
            {
                samples[unknownModel] = values = new List<InferredCapacitySample>();
            }
            values.Add(new InferredCapacitySample(estimate,
                modelCosts[unknownModel] / maximumResidual * 100m,
                modelCosts[unknownModel] / minimumResidual * 100m));
        }

        return samples
            .Select(item => new QuotaModelCapacityEstimate(
                item.Key,
                item.Value.Count,
                item.Value.Average(value => value.Capacity),
                item.Value.Min(value => value.Minimum),
                item.Value.Max(value => value.Maximum),
                QuotaModelCapacitySource.CurrentPeriodInferred,
                result.Period.PeriodStart))
            .OrderByDescending(item => item.BandCount)
            .ThenBy(item => item.ModelId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<QuotaModelCapacityEstimate> BlendMixedModels(
        QuotaCycleAnalysisResult result,
        IReadOnlyCollection<QuotaModelCapacityEstimate> baselineEstimates,
        IReadOnlyCollection<string> targetModels)
    {
        var baselines = baselineEstimates
            .Where(item => item.AverageFullQuotaCost > 0m)
            .GroupBy(item => CodexModelCost.ModelKey(item.ModelId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var targets = targetModels
            .Select(CodexModelCost.ModelKey)
            .Where(baselines.ContainsKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visibleModels = result.Models
            .Where(item => Math.Round(item.QuotaSharePercent, 1, MidpointRounding.AwayFromZero) > 0m)
            .Select(item => CodexModelCost.ModelKey(item.ModelId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var contributions = targets.ToDictionary(
            model => model,
            _ => new List<MixedContribution>(),
            StringComparer.OrdinalIgnoreCase);

        foreach (var band in result.ObservedBands)
        {
            if (band.QuotaDropPercent < MinimumBandDropPercent ||
                band.EstimatedFullQuotaCost is not { } observedCapacity || observedCapacity <= 0m ||
                band.Models.FirstOrDefault() is not { } dominant ||
                Math.Round(dominant.QuotaSharePercent, 0, MidpointRounding.AwayFromZero) >= PureModelSharePercent)
            {
                continue;
            }

            var modelCosts = band.Models
                .Where(item => item.IsPriced && item.EquivalentCost > 0m)
                .Select(item => new
                {
                    ModelId = CodexModelCost.ModelKey(item.ModelId),
                    item.EquivalentCost
                })
                .Where(item => visibleModels.Count == 0 || visibleModels.Contains(item.ModelId))
                .GroupBy(item => item.ModelId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Sum(item => item.EquivalentCost), StringComparer.OrdinalIgnoreCase);
            if (modelCosts.Count < 2 || modelCosts.Keys.Any(model => !baselines.ContainsKey(model)))
            {
                continue;
            }

            var totalCost = modelCosts.Values.Sum();
            var inverseCapacity = modelCosts.Sum(item =>
                item.Value / totalCost / baselines[item.Key].AverageFullQuotaCost);
            if (totalCost <= 0m || inverseCapacity <= 0m)
            {
                continue;
            }

            var predictedCapacity = 1m / inverseCapacity;
            var correction = observedCapacity / predictedCapacity;
            if (correction < 0.5m || correction > 2m)
            {
                continue;
            }

            foreach (var item in modelCosts.Where(item => targets.Contains(item.Key)))
            {
                contributions[item.Key].Add(new MixedContribution(
                    baselines[item.Key].AverageFullQuotaCost * correction,
                    item.Value / totalCost));
            }
        }

        return contributions
            .Where(item => item.Value.Count > 0)
            .Select(item =>
            {
                var baseline = baselines[item.Key];
                var mixedWeight = item.Value.Sum(value => value.Weight);
                var totalWeight = baseline.BandCount + mixedWeight;
                var average = totalWeight <= 0m
                    ? baseline.AverageFullQuotaCost
                    : (baseline.AverageFullQuotaCost * baseline.BandCount +
                       item.Value.Sum(value => value.Capacity * value.Weight)) / totalWeight;
                return new QuotaModelCapacityEstimate(
                    item.Key,
                    baseline.BandCount + item.Value.Count,
                    average,
                    Math.Min(baseline.MinimumFullQuotaCost, item.Value.Min(value => value.Capacity)),
                    Math.Max(baseline.MaximumFullQuotaCost, item.Value.Max(value => value.Capacity)),
                    QuotaModelCapacitySource.CurrentPeriodBlended,
                    result.Period.PeriodStart,
                    item.Value.Count);
            })
            .OrderByDescending(item => item.BandCount)
            .ThenBy(item => item.ModelId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static decimal? FitFullQuotaCost(
        QuotaCycleAnalysisBand band,
        IReadOnlyCollection<QuotaModelCapacityEstimate> estimates) => FitFullQuotaCost(band.Models, estimates);

    public static decimal? FitFullQuotaCost(
        IReadOnlyList<QuotaCycleModelShare> models,
        IReadOnlyCollection<QuotaModelCapacityEstimate> estimates)
    {
        if (models.Any(item => !item.IsPriced && (item.Tokens > 0 || item.QuotaSharePercent > 0m)))
        {
            return null;
        }

        var capacities = estimates
            .Where(item => item.AverageFullQuotaCost > 0m)
            .GroupBy(item => CodexModelCost.ModelKey(item.ModelId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().AverageFullQuotaCost, StringComparer.OrdinalIgnoreCase);
        var modelCosts = models
            .Where(item => item.IsPriced && item.EquivalentCost > 0m)
            .GroupBy(item => CodexModelCost.ModelKey(item.ModelId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.EquivalentCost), StringComparer.OrdinalIgnoreCase);
        if (modelCosts.Count == 0 || modelCosts.Keys.Any(model => !capacities.ContainsKey(model)))
        {
            return null;
        }

        var totalCost = modelCosts.Values.Sum();
        if (totalCost <= 0m)
        {
            return null;
        }

        var inverseCapacity = modelCosts.Sum(item => item.Value / totalCost / capacities[item.Key]);
        return inverseCapacity > 0m ? 1m / inverseCapacity : null;
    }

    private static QuotaModelCapacityEstimate BuildEstimate(
        string modelId,
        IReadOnlyCollection<decimal> samples,
        QuotaModelCapacitySource source,
        DateTimeOffset periodStart) => new(
        modelId,
        samples.Count,
        samples.Average(),
        samples.Min(),
        samples.Max(),
        source,
        periodStart);

    private sealed record MixedContribution(decimal Capacity, decimal Weight);
    private sealed record InferredCapacitySample(decimal Capacity, decimal Minimum, decimal Maximum);
}

internal static class QuotaModelCapacityCalibrationService
{
    public static QuotaModelCapacityReport Build(
        CodexQuotaCycle period,
        QuotaCycleAnalysisResult result,
        CodexQuotaCycle? previousPeriod,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var diagnostics = CacheOperationDiagnostics.Begin(propagateToParent: true);
        var planName = ResolvePlanName(period);
        if (diagnostics.Warnings.Count > 0)
            return new QuotaModelCapacityReport(planName, Array.Empty<QuotaModelCapacityEstimate>());
        cancellationToken.ThrowIfCancellationRequested();
        var saved = ReadSaved(period, result);
        if (diagnostics.Warnings.Count > 0)
            return new QuotaModelCapacityReport(planName, Array.Empty<QuotaModelCapacityEstimate>());
        var evidence = result.CalibrationAnalysis ?? result;
        var pureEstimates = QuotaModelCapacityEstimator.EstimatePureModels(evidence);
        QuotaModelCapacityCalibrationStore.Upsert(planName, period, pureEstimates);

        var currentModels = result.Models
            .Where(item => item.IsPriced && item.EquivalentCost > 0m &&
                           Math.Round(item.QuotaSharePercent, 1, MidpointRounding.AwayFromZero) > 0m)
            .Select(item => CodexModelCost.ModelKey(item.ModelId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var currentApproved = pureEstimates
            .Where(item => currentModels.Contains(item.ModelId, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(item => item.ModelId, StringComparer.OrdinalIgnoreCase);

        var historicalRows = LoadHistoricalEvidence(
            planName,
            period.PeriodStart,
            currentModels, cancellationToken);
        var historicalPriors = RobustQuotaModelCapacityEstimator.BuildHistoricalPriors(
                historicalRows,
                period.PeriodStart)
            .ToDictionary(item => item.ModelId, StringComparer.OrdinalIgnoreCase);
        var missingModels = currentModels
            .Where(model => !currentApproved.ContainsKey(model) && !historicalPriors.ContainsKey(model))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (missingModels.Count > 0 && previousPeriod is not null &&
            previousPeriod.PeriodStart < period.PeriodStart &&
            string.Equals(ResolvePlanName(previousPeriod), planName, StringComparison.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previousResult = QuotaCycleAnalysisCalculator.Build(previousPeriod, cancellationToken);
            if (diagnostics.Warnings.Count > 0)
            {
                // Partial cache reads are not evidence for replacing saved
                // calibration or blending it into this period's estimate.
                return new QuotaModelCapacityReport(planName, Array.Empty<QuotaModelCapacityEstimate>());
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Rebuild the predecessor with the same carry-forward and mixed-band
            // rules. This promotes a previously inferred model (for example Sol)
            // into a saved baseline that the new period can continue adjusting.
            _ = Build(previousPeriod, previousResult, previousPeriod: null, cancellationToken);
            historicalRows = LoadHistoricalEvidence(
                planName,
                period.PeriodStart,
                currentModels, cancellationToken);
            historicalPriors = RobustQuotaModelCapacityEstimator.BuildHistoricalPriors(
                    historicalRows,
                    period.PeriodStart)
                .ToDictionary(item => item.ModelId, StringComparer.OrdinalIgnoreCase);
        }

        if (diagnostics.Warnings.Count > 0)
            return new QuotaModelCapacityReport(planName, Array.Empty<QuotaModelCapacityEstimate>());

        var approved = currentModels
            .Select(model => historicalPriors.GetValueOrDefault(model) ?? currentApproved.GetValueOrDefault(model))
            .Where(item => item is not null)
            .Cast<QuotaModelCapacityEstimate>()
            .ToList();
        var inferred = QuotaModelCapacityEstimator.InferMixedModels(evidence, approved)
            .ToDictionary(item => item.ModelId, StringComparer.OrdinalIgnoreCase);
        var baselines = approved
            .Concat(inferred.Values)
            .ToList();
        // A cycle consisting of mixed bands can still identify capacities when
        // its model proportions vary. It does not require an older pure band.
        var mixedBaselines = currentModels.Any(model => baselines.All(item => item.ModelId != model))
            ? RobustQuotaModelCapacityEstimator.EstimateMixedBaselines(evidence, cancellationToken)
            : Array.Empty<QuotaModelCapacityEstimate>();
        baselines.AddRange(mixedBaselines.Where(item =>
            baselines.All(existing => !string.Equals(existing.ModelId, item.ModelId, StringComparison.OrdinalIgnoreCase))));
        var regressed = RobustQuotaModelCapacityEstimator.RegressCurrentPeriod(
                evidence,
                baselines,
                cancellationToken)
            .ToDictionary(item => item.ModelId, StringComparer.OrdinalIgnoreCase);
        // Retain the previous scalar blend as a compatibility fallback for a
        // singular or otherwise unusable regression input.
        if (regressed.Count == 0)
        {
            regressed = QuotaModelCapacityEstimator.BlendMixedModels(
                    evidence,
                    baselines,
                    baselines.Select(item => item.ModelId).ToList())
                .ToDictionary(item => item.ModelId, StringComparer.OrdinalIgnoreCase);
        }
        if (regressed.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            QuotaModelCapacityCalibrationStore.Upsert(planName, period, regressed.Values.ToList());
        }
        var estimates = currentModels
            .Select(model => regressed.GetValueOrDefault(model) ??
                             currentApproved.GetValueOrDefault(model) ??
                             historicalPriors.GetValueOrDefault(model) ??
                             inferred.GetValueOrDefault(model) ??
                             saved.Estimates.FirstOrDefault(item => item.ModelId == model))
            .Where(item => item is not null)
            .Cast<QuotaModelCapacityEstimate>()
            .ToList();
        return new QuotaModelCapacityReport(planName, estimates);
    }

    internal static QuotaModelCapacityReport ReadSaved(
        CodexQuotaCycle period, QuotaCycleAnalysisResult result)
    {
        if (!File.Exists(MonitorSettingsDatabase.Path))
            return new("-", Array.Empty<QuotaModelCapacityEstimate>());
        var planName = ResolvePlanName(period);
        var models = result.Models.Where(item => item.QuotaDropPercent > MinimumSavedExposure)
            .Select(item => CodexModelCost.ModelKey(item.ModelId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var estimates = QuotaModelCapacityCalibrationStore.LoadExact(
                planName, period.PeriodStart, QuotaModelCapacitySource.CurrentPeriodBlended)
            .Where(item => models.Contains(CodexModelCost.ModelKey(item.ModelId)))
            .ToList();
        return new(planName, estimates);
    }

    private const decimal MinimumSavedExposure = QuotaModelCapacityEstimator.MinimumResidualDropPercent;

    private static IReadOnlyList<QuotaModelCapacityEstimate> LoadHistoricalEvidence(
        string planName, DateTimeOffset periodStart, IReadOnlyCollection<string> models,
        CancellationToken cancellationToken)
    {
        var history = QuotaModelCapacityCalibrationStore.LoadHistoryBefore(
            planName, periodStart, models, QuotaModelCapacitySource.PreviousPeriodApproved);
        return FilterSparseHistoricalEvidence(history, estimate =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var historicalPeriod = new CodexQuotaCycle(
                estimate.CalibrationPeriodStart, estimate.CalibrationPeriodEnd!.Value,
                estimate.CalibrationPeriodStart.AddDays(7), 0, null, false);
            return QuotaCycleAnalysisCalculator.BuildCached(historicalPeriod, currentWeek: null, cancellationToken);
        });
    }

    internal static IReadOnlyList<QuotaModelCapacityEstimate> FilterSparseHistoricalEvidence(
        IReadOnlyList<QuotaModelCapacityEstimate> history,
        Func<QuotaModelCapacityEstimate, QuotaCycleAnalysisResult> readPeriod)
    {
        var periods = new Dictionary<(DateTimeOffset, DateTimeOffset?), QuotaCycleAnalysisResult>();
        return history.Where(estimate =>
        {
            if (estimate.BandCount > 1) return true;
            if (estimate.CalibrationPeriodEnd is null) return false;
            var key = (estimate.CalibrationPeriodStart, estimate.CalibrationPeriodEnd);
            if (!periods.TryGetValue(key, out var analysis))
                periods[key] = analysis = readPeriod(estimate);
            // Old versions promoted tiny contributions in one mixed band into
            // precise historical priors. Validate their observed exposure before
            // reuse; an exhausted-quota tail provides no new quota evidence.
            return analysis.Models.Any(model =>
                CodexModelCost.ModelKey(model.ModelId) == estimate.ModelId &&
                model.QuotaDropPercent > QuotaModelCapacityEstimator.MinimumResidualDropPercent);
        }).ToList();
    }

    private static string ResolvePlanName(CodexQuotaCycle period)
    {
        var summary = SubscriptionPlanStore.Summarize(period.PeriodStart, period.PeriodEnd);
        if (!summary.HasRecords)
        {
            return "未设置套餐";
        }

        return summary.Records
            .GroupBy(item => item.PlanName, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Name = group.Key,
                Ticks = group.Sum(item => Math.Max(0L,
                    (Min(period.PeriodEnd, item.EndLocal) - Max(period.PeriodStart, item.StartLocal)).Ticks))
            })
            .OrderByDescending(item => item.Ticks)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .First().Name;
    }

    private static DateTimeOffset Max(DateTimeOffset first, DateTimeOffset second) =>
        first >= second ? first : second;

    private static DateTimeOffset Min(DateTimeOffset first, DateTimeOffset second) =>
        first <= second ? first : second;
}
