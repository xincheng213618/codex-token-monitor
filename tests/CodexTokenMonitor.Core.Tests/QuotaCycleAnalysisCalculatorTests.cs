using Xunit;

namespace CodexTokenMonitor.Tests;

public sealed class QuotaCycleAnalysisCalculatorTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 1, 8, 0, 0, TimeSpan.FromHours(8));

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 5)]
    [InlineData(5, 2)]
    [InlineData(10, 1)]
    public void SelectedBandSizePartitionsTheSameQuotaDrop(int bandSize, int expectedBands)
    {
        var samples = new[]
        {
            Sample(0, 0m, Bucket("model-a", 1)), Sample(1, 10m, Bucket("model-a", 100))
        };
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(),
            samples,
            bandSizePercent: bandSize,
            priceCatalog: Catalog());
        var fivePercent = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(), samples, bandSizePercent: 5m, priceCatalog: Catalog());

        Assert.Equal(expectedBands, result.Bands.Count);
        Assert.Equal(bandSize, result.BandSizePercent);
        Assert.Equal(10m, result.ObservedQuotaDropPercent);
        Assert.InRange(Math.Abs(result.EquivalentCost - fivePercent.EquivalentCost), 0m, 0.000001m);
        Assert.Equal(0m, result.Bands[0].UsedFromPercent);
        Assert.Equal(10m, result.Bands[^1].UsedToPercent);
        Assert.All(result.Bands, band => Assert.Equal((decimal)bandSize, band.QuotaDropPercent));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(10)]
    public void SmallerOrLargerBandsDoNotInventQuotaDrops(int bandSize)
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(),
            new[] { Sample(0, 0m, Bucket("model-a", 1)), Sample(1, 0m, Bucket("model-a", 100)) },
            bandSizePercent: bandSize,
            priceCatalog: Catalog());

        Assert.False(result.HasData);
        Assert.Equal(bandSize, result.BandSizePercent);
        Assert.Contains("没有可归因的额度下降", result.EmptyReason);
    }

    [Fact]
    public void BuildFromSamplesCreatesFivePercentModelBandsAndVolatility()
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(),
            new[]
            {
                Sample(0, 10m, Bucket("model-a", 1)),
                Sample(1, 15m, Bucket("model-a", 10)),
                Sample(2, 20m, Bucket("model-b", 20))
            },
            priceCatalog: Catalog());

        Assert.True(result.HasData);
        Assert.Equal(2, result.Bands.Count);
        Assert.Equal(10m, result.ObservedQuotaDropPercent);
        Assert.Equal(30m, result.EquivalentCost);
        Assert.Equal(300m, result.EstimatedFullQuotaCost);
        Assert.Equal(200m, result.MinimumBandEstimate);
        Assert.Equal(400m, result.MaximumBandEstimate);
        Assert.Equal(33.333m, result.VolatilityPercent, 3);

        Assert.Equal("model-a", result.Bands[0].DominantModel);
        Assert.Equal(90m, result.Bands[0].RemainingFromPercent);
        Assert.Equal(85m, result.Bands[0].RemainingToPercent);
        Assert.Equal("model-b", result.Bands[1].DominantModel);
        Assert.Equal("model-b", result.DominantModel);
    }

    [Fact]
    public void BuildFromSamplesAttributesMixedIntervalByEquivalentCost()
    {
        var mixed = new TokenUsageBucket { StartLocal = Start.AddMinutes(1) };
        mixed.Add(Event(1, "model-a", 10));
        mixed.Add(Event(1, "model-b", 30));

        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(),
            new[]
            {
                Sample(0, 0m, Bucket("model-a", 1)),
                Sample(1, 5m, mixed)
            },
            priceCatalog: Catalog());

        var band = Assert.Single(result.Bands);
        Assert.Equal("model-b", band.DominantModel);
        Assert.Equal(2, band.Models.Count);
        Assert.Equal(25m, band.Models.Single(item => item.ModelId == "model-a").QuotaSharePercent);
        Assert.Equal(75m, band.Models.Single(item => item.ModelId == "model-b").QuotaSharePercent);
    }

    [Fact]
    public void BuildFromSamplesKeepsUsageAcrossTemporaryQuotaRegression()
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(),
            new[]
            {
                Sample(0, 10m, Bucket("model-a", 1)),
                Sample(1, 9m, Bucket("model-a", 10)),
                Sample(2, 15m, Bucket("model-a", 10))
            },
            priceCatalog: Catalog());

        var band = Assert.Single(result.Bands);
        Assert.Equal(20m, band.EquivalentCost);
        Assert.Equal(400m, band.EstimatedFullQuotaCost);
        Assert.Equal(20, band.Tokens);
    }

    [Fact]
    public void CostCompositionAndDisplayDominantModelUseSummedCostRatherThanQuotaMovement()
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(), new[]
            {
                Sample(0, 0m, Bucket("model-a", 0)),
                Sample(1, 4m, Bucket("model-a", 10)),
                Sample(2, 5m, Bucket("model-b", 30))
            }, priceCatalog: Catalog());

        Assert.Equal(25m, result.Models.Single(item => item.ModelId == "model-a").CostSharePercent);
        Assert.Equal(75m, result.Models.Single(item => item.ModelId == "model-b").CostSharePercent);
        Assert.Equal("model-b", result.CostDominantModel);
        Assert.Equal("model-b", Assert.Single(result.Bands).CostDominantModel);
        Assert.Equal(40m, result.EquivalentCost);
    }

    [Fact]
    public void BuildFromSamplesIncludesOpenTailInLatestQuotaBand()
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(),
            new[]
            {
                Sample(0, 0m, Bucket("model-a", 0)),
                Sample(1, 2m, Bucket("model-a", 10)),
                Sample(2, 2m, Bucket("model-b", 20))
            },
            priceCatalog: Catalog());

        var band = Assert.Single(result.Bands);
        Assert.Equal(30m, band.EquivalentCost);
        Assert.Equal(1_500m, band.EstimatedFullQuotaCost);
        Assert.Equal(30, band.Tokens);
        Assert.Equal(Start.AddMinutes(2), band.EndLocal);
        Assert.Equal("model-b", band.DominantModel);
        Assert.Equal(20, band.Models.Single(item => item.ModelId == "model-b").Tokens);
    }

    [Fact]
    public void SingleObservedJumpCannotEstablishVolatilityAcrossInterpolatedBands()
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(),
            new[]
            {
                Sample(0, 0m, Bucket("model-a", 0)),
                Sample(1, 5m, Bucket("model-a", 57)),
                Sample(2, 5m, Bucket("model-b", 5))
            },
            bandSizePercent: 1m,
            priceCatalog: Catalog(),
            keepPendingUsageSeparate: true);

        Assert.Equal(5, result.Bands.Count);
        Assert.All(result.Bands, band =>
        {
            Assert.True(band.IsInterpolated);
            Assert.Equal(1_140m, band.EstimatedFullQuotaCost);
        });
        Assert.Empty(result.ObservedBands);
        Assert.False(result.IsVolatilityMeasured);
        Assert.Equal(1_140m, result.EstimatedFullQuotaCost);
        Assert.Equal(62m, result.EquivalentCost);
        Assert.Equal(62, result.Tokens);
        Assert.Equal(57, result.Models.Single(model => model.ModelId == "model-a").Tokens);
        Assert.Equal(5m, result.PendingCost);
        Assert.Equal(5, result.PendingTokens);
        Assert.Equal(5m, result.Models.Single(model => model.ModelId == "model-b").EquivalentCost);
    }

    [Fact]
    public void PendingUsageIsReportedBeforeFirstObservedQuotaDrop()
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(),
            new[]
            {
                Sample(0, 0m, Bucket("model-a", 0)),
                Sample(1, 0m, Bucket("model-a", 10))
            },
            priceCatalog: Catalog(),
            keepPendingUsageSeparate: true);

        Assert.False(result.HasData);
        Assert.Null(result.EstimatedFullQuotaCost);
        Assert.Equal(10, result.Tokens);
        Assert.Equal(10m, result.EquivalentCost);
        Assert.Equal(10, result.PendingTokens);
        Assert.Equal(10m, result.PendingCost);
        Assert.Equal(10, Assert.Single(result.Models).Tokens);
    }

    [Fact]
    public void InterpolatedInternalJumpDoesNotTrainMultipleCalibrationBands()
    {
        var evidence = QuotaCycleAnalysisCalculator.BuildCalibrationFromSamples(
            Period(),
            new[]
            {
                Sample(0, 0m, Bucket("model-a", 0)),
                Sample(1, 1m, Bucket("model-a", 10)),
                Sample(2, 16m, Bucket("model-a", 150))
            },
            priceCatalog: Catalog());

        Assert.Empty(evidence.ObservedBands);
        Assert.Empty(QuotaModelCapacityEstimator.EstimatePureModels(evidence));
        Assert.Empty(RobustQuotaModelCapacityEstimator.RegressCurrentPeriod(evidence,
            new[] { HistoricalEstimate("model-a", 1_000m, Start.AddDays(-7)) }));
    }

    [Fact]
    public void EstimatePureModelsTreatsNinetyNinePercentAsPureAndAveragesBands()
    {
        var result = ResultWithBands(
            CapacityBand(0, "gpt-5.6-sol", 100m, 2_000m),
            CapacityBand(1, "gpt-5.6-sol", 98.6m, 2_400m),
            CapacityBand(2, "gpt-5.6-sol", 98.4m, 8_000m));

        var estimate = Assert.Single(QuotaModelCapacityEstimator.EstimatePureModels(result));

        Assert.Equal("gpt-5.6-sol", estimate.ModelId);
        Assert.Equal(2, estimate.BandCount);
        Assert.Equal(2_200m, estimate.AverageFullQuotaCost);
        Assert.Equal(2_000m, estimate.MinimumFullQuotaCost);
        Assert.Equal(2_400m, estimate.MaximumFullQuotaCost);
        Assert.Equal(QuotaModelCapacitySource.CurrentPeriodApproved, estimate.Source);
    }

    [Fact]
    public void EstimatePureModelsAcceptsOnePureBand()
    {
        var result = ResultWithBands(
            CapacityBand(0, "gpt-6-astra", 100m, 1_350m));

        var estimate = Assert.Single(QuotaModelCapacityEstimator.EstimatePureModels(result));
        Assert.Equal(1_350m, estimate.AverageFullQuotaCost);
        Assert.Equal(1, estimate.BandCount);
    }

    [Fact]
    public void EstimatePureModelsIgnoresModelsThatDisplayAsZeroPercent()
    {
        var insignificant = CapacityBand(0, "codex-auto-review", 100m, 5m);
        var result = ResultWithBandsAndModels(
            new[] { insignificant },
            new QuotaCycleModelShare("codex-auto-review", 0.004m, 0.04m, 1, 0.25m, 0.04m, true));

        Assert.Empty(QuotaModelCapacityEstimator.EstimatePureModels(result));
    }

    [Fact]
    public void FailedPlanReadCannotOverwriteModelCalibrationAndRecoversOnNextBuild()
    {
        var root = Path.Combine(Path.GetTempPath(), "CalibrationSettings-" + Guid.NewGuid().ToString("N"));
        using var caches = MonitorCachePaths.PushLocalAppDataRoot(root);
        using var logs = UsageLogPaths.PushRoot(Path.Combine(root, "logs"));
        var period = Period();
        SubscriptionPlanStore.Save(new[] { new SubscriptionPlanRecord
        {
            Id = "probe-plan", StartLocal = period.PeriodStart, EndLocal = period.PeriodEnd.AddDays(1),
            PlanName = "Probe plan", AmountCny = 1234m
        } });
        QuotaModelCapacityCalibrationStore.Upsert("Probe plan", period,
            new[] { CapacityEstimate("gpt-6-astra", 999m, period.PeriodStart) });
        SetPlanStart("invalid date");
        var result = ResultWithBands(CapacityBand(0, "gpt-6-astra", 100m, 1350m));
        using (var failed = CacheOperationDiagnostics.Begin())
        {
            QuotaModelCapacityCalibrationService.Build(period, result, previousPeriod: null, CancellationToken.None);
            Assert.NotEmpty(failed.Warnings);
            Assert.Equal(999m, ReadCapacity());
        }
        SetPlanStart(period.PeriodStart.ToString("O"));
        using var recovered = CacheOperationDiagnostics.Begin();
        QuotaModelCapacityCalibrationService.Build(period, result, previousPeriod: null, CancellationToken.None);
        Assert.Empty(recovered.Warnings);
        Assert.Equal(1350m, ReadCapacity());

        decimal ReadCapacity() => Assert.Single(QuotaModelCapacityCalibrationStore.LoadExact(
            "Probe plan", period.PeriodStart, QuotaModelCapacitySource.CurrentPeriodApproved)).AverageFullQuotaCost;
        static void SetPlanStart(string value)
        {
            using var connection = MonitorSettingsDatabase.OpenConnection(MonitorSettingsDatabase.Path);
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE subscription_plans SET start_local = $start WHERE id = 'probe-plan'";
            command.Parameters.AddWithValue("$start", value);
            command.ExecuteNonQuery();
        }
    }

    [Fact]
    public void InferMixedModelUsesApprovedModelAsTheKnownPart()
    {
        var band = new QuotaCycleAnalysisBand(
            0,
            0m,
            5m,
            Start,
            Start.AddHours(1),
            5m,
            100,
            80m,
            1_600m,
            "gpt-5.6-sol",
            new[]
            {
                new QuotaCycleModelShare("gpt-5.6-sol", 3.75m, 75m, 75, 60m, 75m, true),
                new QuotaCycleModelShare("gpt-5.6-luna", 1.25m, 25m, 25, 20m, 25m, true)
            });
        var approved = new QuotaModelCapacityEstimate(
            "gpt-5.6-sol",
            2,
            2_400m,
            2_300m,
            2_500m,
            QuotaModelCapacitySource.CurrentPeriodApproved,
            Start);

        var estimate = Assert.Single(QuotaModelCapacityEstimator.InferMixedModels(
            ResultWithBands(band),
            new[] { approved }));

        Assert.Equal("gpt-5.6-luna", estimate.ModelId);
        Assert.Equal(800m, estimate.AverageFullQuotaCost);
        Assert.Equal(QuotaModelCapacitySource.CurrentPeriodInferred, estimate.Source);
    }

    [Fact]
    public void BlendMixedModelsUsesModelShareAsFractionalWeight()
    {
        var band = new QuotaCycleAnalysisBand(
            0,
            0m,
            5m,
            Start,
            Start.AddHours(1),
            5m,
            100,
            80m,
            1_600m,
            "gpt-5.6-sol",
            new[]
            {
                new QuotaCycleModelShare("gpt-5.6-sol", 2.5m, 50m, 50, 40m, 50m, true),
                new QuotaCycleModelShare("gpt-6-astra", 2.5m, 50m, 50, 40m, 50m, true)
            });
        var result = ResultWithBandsAndModels(
            new[] { band },
            new QuotaCycleModelShare("gpt-5.6-sol", 2.5m, 50m, 50, 40m, 50m, true),
            new QuotaCycleModelShare("gpt-6-astra", 2.5m, 50m, 50, 40m, 50m, true));
        var baselines = new[]
        {
            CapacityEstimate("gpt-5.6-sol", 1_000m, Start),
            CapacityEstimate("gpt-6-astra", 2_000m, Start)
        };

        var estimates = QuotaModelCapacityEstimator.BlendMixedModels(
            result,
            baselines,
            baselines.Select(item => item.ModelId).ToList());

        Assert.Equal(2, estimates.Count);
        var sol = estimates.Single(item => item.ModelId == "gpt-5.6-sol");
        var astra = estimates.Single(item => item.ModelId == "gpt-6-astra");
        Assert.Equal(1_066.667m, sol.AverageFullQuotaCost, 3);
        Assert.Equal(2_133.333m, astra.AverageFullQuotaCost, 3);
        Assert.Equal(1, sol.MixedBandCount);
        Assert.Equal(QuotaModelCapacitySource.CurrentPeriodBlended, sol.Source);
    }

    [Fact]
    public void HistoricalPriorUsesAllPeriodsAndSuppressesAnOutlier()
    {
        var history = new[]
        {
            HistoricalEstimate("gpt-5.6-sol", 980m, Start.AddDays(-28)),
            HistoricalEstimate("gpt-5.6-sol", 1_000m, Start.AddDays(-21)),
            HistoricalEstimate("gpt-5.6-sol", 1_050m, Start.AddDays(-14)),
            HistoricalEstimate("gpt-5.6-sol", 10_000m, Start.AddDays(-7))
        };

        var estimate = Assert.Single(RobustQuotaModelCapacityEstimator.BuildHistoricalPriors(history, Start));

        Assert.InRange(estimate.AverageFullQuotaCost, 900m, 1_300m);
        Assert.InRange(estimate.MinimumFullQuotaCost, 750m, 1_200m);
        Assert.InRange(estimate.MaximumFullQuotaCost, 950m, 1_500m);
        Assert.Equal(4, estimate.HistoricalPeriodCount);
        Assert.Equal(QuotaModelCapacitySource.PreviousPeriodApproved, estimate.Source);
    }

    [Fact]
    public void RobustRegressionSeparatesModelsAcrossDifferentMixtures()
    {
        var result = ResultWithBands(
            RegressionBand(0, 5m, ("model-a", 40m), ("model-b", 20m)),
            RegressionBand(1, 5m, ("model-a", 10m), ("model-b", 80m)));
        var baselines = new[]
        {
            CapacityEstimate("model-a", 1_300m, Start),
            CapacityEstimate("model-b", 1_600m, Start)
        };

        var estimates = RobustQuotaModelCapacityEstimator.RegressCurrentPeriod(result, baselines);

        Assert.Equal(2, estimates.Count);
        Assert.InRange(estimates.Single(item => item.ModelId == "model-a").AverageFullQuotaCost, 900m, 1_150m);
        Assert.InRange(estimates.Single(item => item.ModelId == "model-b").AverageFullQuotaCost, 1_750m, 2_200m);
        Assert.All(estimates, item => Assert.Equal(QuotaModelCapacitySource.CurrentPeriodBlended, item.Source));
    }

    [Fact]
    public void LowShareModelRemainsPriorDominated()
    {
        var result = ResultWithBands(
            RegressionBand(0, 5m, ("model-a", 49.95m), ("model-b", 0.05m)));
        var baselines = new[]
        {
            HistoricalEstimate("model-a", 1_000m, Start.AddDays(-7)),
            HistoricalEstimate("model-b", 2_000m, Start.AddDays(-7))
        };

        var estimate = RobustQuotaModelCapacityEstimator.RegressCurrentPeriod(result, baselines)
            .Single(item => item.ModelId == "model-b");

        Assert.InRange(estimate.AverageFullQuotaCost, 1_900m, 2_100m);
        Assert.Equal(1, estimate.HistoricalPeriodCount);
    }

    [Fact]
    public void RobustRegressionDownweightsAHighCostOutlierBand()
    {
        var result = ResultWithBands(
            RegressionBand(0, 5m, ("model-a", 50m)),
            RegressionBand(1, 5m, ("model-a", 50m)),
            RegressionBand(2, 5m, ("model-a", 50m)),
            RegressionBand(3, 5m, ("model-a", 50m)),
            RegressionBand(4, 5m, ("model-a", 50m)),
            RegressionBand(5, 5m, ("model-a", 200m)));
        var baseline = new[] { CapacityEstimate("model-a", 1_000m, Start) };

        var estimate = Assert.Single(RobustQuotaModelCapacityEstimator.RegressCurrentPeriod(result, baseline));

        Assert.InRange(estimate.AverageFullQuotaCost, 850m, 1_250m);
    }

    [Fact]
    public void RobustRegressionRejectsBandsWithUnpricedQuotaShare()
    {
        var priced = RegressionBand(0, 5m, ("model-a", 50m));
        var band = priced with
        {
            Models = priced.Models.Concat(new[]
            {
                new QuotaCycleModelShare("unknown", 0.1m, 2m, 1, 0m, 0m, false)
            }).ToList()
        };

        var estimates = RobustQuotaModelCapacityEstimator.RegressCurrentPeriod(
            ResultWithBands(band),
            new[] { CapacityEstimate("model-a", 1_000m, Start) });

        Assert.Empty(estimates);
    }

    [Fact]
    public void FitFullQuotaCostUsesEachModelsCostShare()
    {
        var band = MixedCapacityBand(
            1_600m,
            ("gpt-6-astra", 50m),
            ("gpt-5.6-sol", 30m),
            ("gpt-5.6-luna", 20m));
        var capacities = new[]
        {
            CapacityEstimate("gpt-6-astra", 2_000m, Start),
            CapacityEstimate("gpt-5.6-sol", 1_000m, Start),
            CapacityEstimate("gpt-5.6-luna", 500m, Start)
        };

        var fitted = QuotaModelCapacityEstimator.FitFullQuotaCost(band, capacities);

        Assert.NotNull(fitted);
        Assert.Equal(1_052.632m, fitted.Value, 3);
    }

    [Fact]
    public void CalibrationBuildUsesLatestPriorValuesAndDynamicallyBlendsAllModels()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuotaModelFallback-" + Guid.NewGuid().ToString("N"));
        using var caches = MonitorCachePaths.PushLocalAppDataRoot(root);
        using var logs = UsageLogPaths.PushRoot(Path.Combine(root, "logs"));
        var current = Period();
        var older = current with
        {
            PeriodStart = current.PeriodStart.AddDays(-14),
            PeriodEnd = current.PeriodStart.AddDays(-7),
            ResetAt = current.PeriodStart.AddDays(-7)
        };
        SubscriptionPlanStore.Save(new[] { new SubscriptionPlanRecord
        {
            Id = "plan", StartLocal = older.PeriodStart, EndLocal = current.PeriodEnd.AddDays(1),
            PlanName = "Pro 20x", AmountCny = 1_380m
        } });
        QuotaModelCapacityCalibrationStore.Upsert("Pro 20x", older, new[]
        {
            CapacityEstimate("gpt-5.6-sol", 1_000m, older.PeriodStart) with { BandCount = 2 },
            CapacityEstimate("gpt-5.6-luna", 500m, older.PeriodStart) with { BandCount = 2 }
        });
        var mixed = MixedCapacityBand(
            1_600m,
            ("gpt-6-astra", 50m),
            ("gpt-5.6-sol", 30m),
            ("gpt-5.6-luna", 20m));
        var result = ResultWithBandsAndModels(
            new[] { CapacityBand(0, "gpt-6-astra", 100m, 2_000m), mixed },
            mixed.Models.ToArray());

        var report = QuotaModelCapacityCalibrationService.Build(current, result, previousPeriod: null);

        Assert.Equal(3, report.Estimates.Count);
        Assert.All(report.Estimates, item => Assert.Equal(QuotaModelCapacitySource.CurrentPeriodBlended, item.Source));
        Assert.All(report.Estimates, item => Assert.Equal(current.PeriodStart, item.CalibrationPeriodStart));
        Assert.NotEqual(1_000m, report.Estimates.Single(item => item.ModelId == "gpt-5.6-sol").AverageFullQuotaCost);
        Assert.NotEqual(500m, report.Estimates.Single(item => item.ModelId == "gpt-5.6-luna").AverageFullQuotaCost);
    }

    [Fact]
    public void CalibrationBuildCarriesAllEarlierPeriodsIntoTheCurrentRegression()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuotaModelHistory-" + Guid.NewGuid().ToString("N"));
        using var caches = MonitorCachePaths.PushLocalAppDataRoot(root);
        using var logs = UsageLogPaths.PushRoot(Path.Combine(root, "logs"));
        var current = Period();
        SubscriptionPlanStore.Save(new[] { new SubscriptionPlanRecord
        {
            Id = "plan", StartLocal = current.PeriodStart.AddDays(-28), EndLocal = current.PeriodEnd.AddDays(1),
            PlanName = "Pro 20x", AmountCny = 1_380m
        } });
        foreach (var (days, capacity) in new[] { (-21, 950m), (-14, 1_000m), (-7, 1_050m) })
        {
            var historical = current with
            {
                PeriodStart = current.PeriodStart.AddDays(days),
                PeriodEnd = current.PeriodStart.AddDays(days + 7),
                ResetAt = current.PeriodStart.AddDays(days + 7)
            };
            QuotaModelCapacityCalibrationStore.Upsert("Pro 20x", historical,
                new[] { CapacityEstimate("model-a", capacity, historical.PeriodStart) with { BandCount = 2 } });
        }

        var currentBand = CapacityBand(0, "model-a", 100m, 1_000m);
        var report = QuotaModelCapacityCalibrationService.Build(
            current,
            ResultWithBandsAndModels(new[] { currentBand }, currentBand.Models.Single()),
            previousPeriod: null);

        var estimate = Assert.Single(report.Estimates);
        Assert.Equal(3, estimate.HistoricalPeriodCount);
        Assert.Equal(1, estimate.CurrentBandCount);
        Assert.Equal(1, estimate.BandCount);
        Assert.Equal(QuotaModelCapacitySource.CurrentPeriodBlended, estimate.Source);
        Assert.InRange(estimate.AverageFullQuotaCost, 950m, 1_050m);
    }

    [Fact]
    public void CalibrationStoreLoadsOnlyTheExactRequestedPeriod()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuotaModelCapacity-" + Guid.NewGuid().ToString("N"));
        using var scope = MonitorCachePaths.PushLocalAppDataRoot(root);
        var older = Period() with { PeriodStart = Start.AddDays(-14), PeriodEnd = Start.AddDays(-7) };
        var previous = Period() with { PeriodStart = Start.AddDays(-7), PeriodEnd = Start };
        QuotaModelCapacityCalibrationStore.Upsert("Pro 20x", older, new[]
        {
            CapacityEstimate("gpt-5.6-sol", 1_000m, older.PeriodStart)
        });
        QuotaModelCapacityCalibrationStore.Upsert("Pro 20x", previous, new[]
        {
            CapacityEstimate("gpt-5.6-sol", 2_400m, previous.PeriodStart)
        });

        var loaded = Assert.Single(QuotaModelCapacityCalibrationStore.LoadExact(
            "Pro 20x",
            previous.PeriodStart,
            QuotaModelCapacitySource.PreviousPeriodApproved));

        Assert.Equal(2_400m, loaded.AverageFullQuotaCost);
        Assert.Equal(previous.PeriodStart, loaded.CalibrationPeriodStart);
        Assert.Empty(QuotaModelCapacityCalibrationStore.LoadExact(
            "Pro 20x",
            Start,
            QuotaModelCapacitySource.CurrentPeriodApproved));

        var latest = Assert.Single(QuotaModelCapacityCalibrationStore.LoadLatestBefore(
            "Pro 20x",
            Start,
            new[] { "gpt-5.6-sol" },
            QuotaModelCapacitySource.PreviousPeriodApproved));
        Assert.Equal(2_400m, latest.AverageFullQuotaCost);
        Assert.Equal(previous.PeriodStart, latest.CalibrationPeriodStart);

        var history = QuotaModelCapacityCalibrationStore.LoadHistoryBefore(
            "PRO 20X",
            Start,
            new[] { "gpt-5.6-sol" },
            QuotaModelCapacitySource.PreviousPeriodApproved);
        Assert.Equal(2, history.Count);
        Assert.Equal(new[] { 1_000m, 2_400m }, history.Select(item => item.AverageFullQuotaCost));
    }

    [Fact]
    public void CalibrationHistoryExcludesCurrentOverlapAndDeduplicatesShiftedHistoricalWindows()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuotaModelOverlap-" + Guid.NewGuid().ToString("N"));
        using var scope = MonitorCachePaths.PushLocalAppDataRoot(root);
        var historical = Period() with { PeriodStart = Start.AddDays(-7), PeriodEnd = Start };
        var shiftedHistorical = historical with { PeriodStart = historical.PeriodStart.AddSeconds(-1) };
        var currentEarlierSnapshot = Period() with { PeriodStart = Start.AddSeconds(-1) };
        QuotaModelCapacityCalibrationStore.Upsert("Pro 20x", historical,
            new[] { CapacityEstimate("gpt-6-sol", 1_200m, historical.PeriodStart) });
        QuotaModelCapacityCalibrationStore.Upsert("Pro 20x", shiftedHistorical,
            new[] { CapacityEstimate("gpt-6-sol", 1_250m, shiftedHistorical.PeriodStart) });
        QuotaModelCapacityCalibrationStore.Upsert("Pro 20x", currentEarlierSnapshot,
            new[] { CapacityEstimate("gpt-6-sol", 1_759m, currentEarlierSnapshot.PeriodStart) });

        var history = QuotaModelCapacityCalibrationStore.LoadHistoryBefore("Pro 20x", Start,
            new[] { "gpt-6-sol" }, QuotaModelCapacitySource.PreviousPeriodApproved);
        Assert.Equal(1_200m, Assert.Single(history).AverageFullQuotaCost);
        var latest = QuotaModelCapacityCalibrationStore.LoadLatestBefore("Pro 20x", Start,
            new[] { "gpt-6-sol" }, QuotaModelCapacitySource.PreviousPeriodApproved);
        Assert.Equal(historical.PeriodStart, Assert.Single(latest).CalibrationPeriodStart);
        // The obsolete derived row remains inspectable; reads do not delete history.
        Assert.Single(QuotaModelCapacityCalibrationStore.LoadExact("Pro 20x",
            currentEarlierSnapshot.PeriodStart, QuotaModelCapacitySource.CurrentPeriodBlended));
    }

    [Fact]
    public void SingleBandHistoryNeedsObservableModelQuotaExposure()
    {
        var weak = CapacityEstimate("gpt-6-sol", 2_255m, Start.AddDays(-7)) with
        {
            CalibrationPeriodEnd = Start
        };
        var strong = weak with { ModelId = "gpt-5.6-sol", AverageFullQuotaCost = 2_400m };
        var missing = weak with { ModelId = "missing" };
        var band = RegressionBand(0, 5m, ("gpt-6-sol", 1m), ("gpt-5.6-sol", 99m));
        var reads = 0;
        var filtered = QuotaModelCapacityCalibrationService.FilterSparseHistoricalEvidence(
            new[] { weak, strong, missing }, _ =>
            {
                reads++;
                return ResultWithBandsAndModels(new[] { band }, band.Models.ToArray());
            });
        Assert.Equal("gpt-5.6-sol", Assert.Single(filtered).ModelId);
        Assert.Equal(1, reads);
    }

    [Fact]
    public void MixedInferenceRejectsResidualBelowQuotaReadoutResolution()
    {
        var band = RegressionBand(0, 5m, ("known", 96m), ("new-model", 4.7m));
        var inferred = QuotaModelCapacityEstimator.InferMixedModels(ResultWithBands(band),
            new[] { CapacityEstimate("known", 2_000m, Start) });
        // 5% - $96 / $2000 = 0.2 percentage points: too little evidence.
        Assert.Empty(inferred);
    }

    [Fact]
    public void NewModelIsInferredFromCurrentMixedBandWithoutTheWeakHistoricalPrior()
    {
        var band = RegressionBand(0, 4m,
            ("gpt-6-sol", 26.8456768m), ("gpt-6-astra", 20.441806m), ("gpt-5.6-sol", 0.715061m));
        var result = ResultWithBands(band);
        var baselines = new[]
        {
            HistoricalEstimate("gpt-6-astra", 1_367.5566m, Start.AddDays(-7)),
            HistoricalEstimate("gpt-5.6-sol", 2_423.2931m, Start.AddDays(-7))
        };
        var inferred = Assert.Single(QuotaModelCapacityEstimator.InferMixedModels(result, baselines));
        Assert.Equal("gpt-6-sol", inferred.ModelId);
        Assert.InRange(inferred.AverageFullQuotaCost, 1_080m, 1_090m);
        Assert.True(inferred.MinimumFullQuotaCost < inferred.AverageFullQuotaCost);
        Assert.True(inferred.MaximumFullQuotaCost > inferred.AverageFullQuotaCost);
        var regressed = RobustQuotaModelCapacityEstimator.RegressCurrentPeriod(
            result, baselines.Append(inferred).ToArray());
        var sol = regressed.Single(item => item.ModelId == "gpt-6-sol");
        Assert.Equal(QuotaModelCapacitySource.CurrentPeriodInferred, sol.Source);
        Assert.Equal(0, sol.HistoricalPeriodCount);
        Assert.Equal(1, sol.CurrentBandCount);
        Assert.Equal(band.EstimatedFullQuotaCost!.Value,
            QuotaModelCapacityEstimator.FitFullQuotaCost(band, regressed)!.Value, 4);
    }

    [Fact]
    public void BuildFromSamplesReturnsReasonWhenAnchorsAreInsufficient()
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(
            Period(),
            new[] { Sample(0, 10m, Bucket("model-a", 1)) },
            priceCatalog: Catalog());

        Assert.False(result.HasData);
        Assert.Contains("至少需要两个", result.EmptyReason);
    }

    [Fact]
    public void PostZeroUsageIsTrackedSeparatelyWithoutInflatingQuotaCapacity()
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(Period(), new[]
        {
            Sample(0, 95m, Bucket("model-a", 0)),
            Sample(1, 100m, Bucket("model-a", 10)),
            Sample(2, 100m, Bucket("model-b", 20))
        }, priceCatalog: Catalog());

        var band = Assert.Single(result.Bands);
        Assert.Equal(10m, band.EquivalentCost);
        Assert.Equal(200m, result.EstimatedFullQuotaCost);
        Assert.Equal(30m, result.EquivalentCost);
        Assert.Equal(30, result.Tokens);
        Assert.Equal(20, result.UnattributedTokens);
        Assert.Equal(20m, result.UnattributedCost);
        Assert.Equal(0m, result.Models.Single(model => model.ModelId == "model-b").QuotaDropPercent);
        Assert.Equal(Start.AddMinutes(1), band.EndLocal);
        Assert.Equal(20, result.UsageSamples[^1].TotalTokens);
        var tail = Assert.IsType<QuotaCyclePostZeroUsage>(result.PostZeroUsage);
        Assert.Equal(Start.AddMinutes(1), tail.StartLocal);
        Assert.Equal(Start.AddMinutes(2), tail.EndLocal);
        Assert.Equal(20, tail.Tokens);
        Assert.Equal(20m, tail.EquivalentCost);
        Assert.Equal("model-b", Assert.Single(tail.Models).ModelId);
        Assert.Equal(100m, tail.Models[0].CostSharePercent);
    }

    [Fact]
    public void MorePostZeroUsageUpdatesTotalsAndTimeWithoutChangingPercentageBands()
    {
        var samples = new[]
        {
            Sample(0, 95m, Bucket("model-a", 0)),
            Sample(1, 100m, Bucket("model-a", 10)),
            Sample(2, 100m, Bucket("model-b", 20)),
            Sample(5, 99m, Bucket("model-a", 30)), // Readout jitter does not reopen the last band.
            Sample(9, 100m, Bucket("model-b", 40))
        };
        var before = QuotaCycleAnalysisCalculator.BuildFromSamples(Period(), samples.Take(3).ToArray(), priceCatalog: Catalog());
        var after = QuotaCycleAnalysisCalculator.BuildFromSamples(Period(), samples, priceCatalog: Catalog());

        Assert.Equal(before.EstimatedFullQuotaCost, after.EstimatedFullQuotaCost);
        Assert.Equal(before.Bands.Single().Tokens, after.Bands.Single().Tokens);
        Assert.Equal(before.Bands.Single().EndLocal, after.Bands.Single().EndLocal);
        Assert.Equal(100, after.Tokens);
        Assert.Equal(100m, after.EquivalentCost);
        var tail = Assert.IsType<QuotaCyclePostZeroUsage>(after.PostZeroUsage);
        Assert.Equal(Start.AddMinutes(1), tail.StartLocal);
        Assert.Equal(Start.AddMinutes(9), tail.EndLocal);
        Assert.Equal(90, tail.Tokens);
        Assert.Equal(2, tail.Models.Count);
        Assert.Equal(60, tail.Models.Single(item => item.ModelId == "model-b").Tokens);
        Assert.Equal(100m, after.Timeline[^1].UsedPercent);
    }

    [Fact]
    public void ZeroOnlyObservationsStillRetainSubsequentUsageWithoutInventingBands()
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(Period(), new[]
        {
            Sample(0, 100m, Bucket("model-a", 0)),
            Sample(3, 100m, Bucket("model-b", 20))
        }, priceCatalog: Catalog());

        Assert.False(result.HasData);
        Assert.Empty(result.Bands);
        Assert.Null(result.EstimatedFullQuotaCost);
        Assert.Equal(20, result.Tokens);
        Assert.Equal(20m, result.EquivalentCost);
        Assert.Equal(20, result.PostZeroUsage!.Tokens);
        Assert.Equal(0m, Assert.Single(result.Models).QuotaDropPercent);
    }

    [Fact]
    public void FirstZeroReadoutStartsTrackingWithoutClaimingSubsequentUsage()
    {
        var result = QuotaCycleAnalysisCalculator.BuildFromSamples(Period(), new[]
        {
            Sample(0, 95m, Bucket("model-a", 0)),
            Sample(1, 100m, Bucket("model-a", 10))
        }, priceCatalog: Catalog());

        Assert.Equal(10, result.Tokens);
        Assert.Equal(0, result.PostZeroUsage!.Tokens);
        Assert.Equal(result.PostZeroUsage.StartLocal, result.PostZeroUsage.EndLocal);
        Assert.Empty(result.PostZeroUsage.Models);
    }

    [Fact]
    public void VaryingMixedBandsEstablishCapacitiesWithoutHistoricalOrPureSamples()
    {
        var bands = new[]
        {
            RegressionBand(0, 5m, ("model-a", 40m), ("model-b", 20m)),
            RegressionBand(1, 5m, ("model-a", 10m), ("model-b", 80m)),
            RegressionBand(2, 5m, ("model-a", 25m), ("model-b", 50m))
        };
        var result = ResultWithBandsAndModels(bands, bands[0].Models.ToArray());
        Assert.Empty(QuotaModelCapacityEstimator.EstimatePureModels(result));
        var estimates = RobustQuotaModelCapacityEstimator.EstimateMixedBaselines(result);
        Assert.Equal(1_000m, estimates.Single(item => item.ModelId == "model-a").AverageFullQuotaCost, 4);
        Assert.Equal(2_000m, estimates.Single(item => item.ModelId == "model-b").AverageFullQuotaCost, 4);
        Assert.All(bands, band => Assert.Equal(band.EstimatedFullQuotaCost!.Value,
            QuotaModelCapacityEstimator.FitFullQuotaCost(band, estimates)!.Value, 4));
    }

    [Fact]
    public void SingleMixedBandCannotBypassTheMinimumResidualForANewModel()
    {
        var result = ResultWithBands(
            RegressionBand(0, 5m, ("model-a", 50m)),
            RegressionBand(1, 5m, ("model-a", 50m)),
            RegressionBand(2, 5m, ("model-a", 48m), ("model-b", 6m)));
        var prior = CapacityEstimate("model-a", 1000m, Start);
        Assert.Empty(QuotaModelCapacityEstimator.InferMixedModels(result, [prior]));
        Assert.DoesNotContain(RobustQuotaModelCapacityEstimator.EstimateMixedBaselines(result),
            item => item.ModelId == "model-b");
    }

    [Fact]
    public void HighPriceShareWithNegligibleFittedQuotaIsNotACalibration()
    {
        var result = ResultWithBands(
            RegressionBand(0, 5m, ("model-a", 50m)),
            RegressionBand(1, 5m, ("model-a", 49m), ("model-b", 5m)),
            RegressionBand(2, 5m, ("model-a", 48m), ("model-b", 10m)));
        var estimate = Assert.Single(RobustQuotaModelCapacityEstimator.EstimateMixedBaselines(result));
        Assert.Equal("model-a", estimate.ModelId);
        Assert.Equal(1000m, estimate.AverageFullQuotaCost, 4);
    }

    [Fact]
    public void SamePriceAstraGenerationsUseTheJointFitEvenWhenALegacyOverrideExists()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuotaJointFit-" + Guid.NewGuid().ToString("N"));
        using var caches = MonitorCachePaths.PushLocalAppDataRoot(root);
        const string older = "gpt-6.2-astra";
        const string newer = "gpt-6.3-astra";
        var bands = new[]
        {
            RegressionBand(0, 5m, (older, 32m), (newer, 20m)),
            RegressionBand(1, 5m, (older, 8m), (newer, 80m)),
            RegressionBand(2, 5m, (older, 20m), (newer, 50m))
        };
        var result = ResultWithBandsAndModels(bands, bands[0].Models.ToArray()) with
        {
            UsageSamples = [new QuotaCycleUsageSample(Start, 1_000_000, 900_000, 0, 10_000, 1_010_000, 1)]
        };
        SubscriptionPlanStore.Save([new SubscriptionPlanRecord
        {
            Id = "plan", StartLocal = Start, EndLocal = Start.AddDays(8), PlanName = "Pro 20x", AmountCny = 1m
        }]);
        using (var connection = MonitorSettingsDatabase.OpenConnection(MonitorSettingsDatabase.Path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE astra_recent_quota_capacities AS SELECT 'Pro 20x' AS plan_name,
                    8 AS sample_count, '400' AS full_quota_cost, '390' AS minimum_full_quota_cost,
                    '410' AS maximum_full_quota_cost, $latest AS latest_sample_at, 1 AS is_calibrated
                """;
            command.Parameters.AddWithValue("$latest", Start.AddDays(6).ToUniversalTime().ToString("O"));
            command.ExecuteNonQuery();
        }
        var report = QuotaModelCapacityCalibrationService.Build(result.Period, result, null);
        Assert.Equal(800m, report.Estimates.Single(e => e.ModelId == older).AverageFullQuotaCost, 4);
        Assert.Equal(2000m, report.Estimates.Single(e => e.ModelId == newer).AverageFullQuotaCost, 4);
        var tokens = QuotaModelTokenCapacityCalculator.Calculate(result, report, PricePreset.Defaults());
        Assert.Equal(2.5m, tokens.Rows.Single(e => e.ModelId == newer).FullQuotaMillionTokens /
            tokens.Rows.Single(e => e.ModelId == older).FullQuotaMillionTokens, 4);
    }

    [Fact]
    public void IdenticalMixturesCannotInventSeparateModelCapacities()
    {
        var result = ResultWithBands(Enumerable.Range(0, 4)
            .Select(index => RegressionBand(index, 5m, ("model-a", 40m), ("model-b", 20m))).ToArray());
        Assert.Empty(RobustQuotaModelCapacityEstimator.EstimateMixedBaselines(result));
    }

    [Fact]
    public void TinyNewModelDoesNotPreventOtherMixedBandsFromEstablishingCapacities()
    {
        var result = ResultWithBands(
            RegressionBand(0, 5m, ("model-a", 40m), ("model-b", 20m)),
            RegressionBand(1, 5m, ("model-a", 10m), ("model-b", 80m)),
            RegressionBand(2, 5m, ("model-a", 25m), ("model-b", 50m)),
            RegressionBand(3, 5m, ("model-a", 40m), ("model-b", 20m), ("new-model", 0.1m)));
        var estimates = RobustQuotaModelCapacityEstimator.EstimateMixedBaselines(result);
        Assert.Equal(2, estimates.Count);
        Assert.DoesNotContain(estimates, item => item.ModelId == "new-model");
        Assert.NotNull(QuotaModelCapacityEstimator.FitFullQuotaCost(result.Bands[0], estimates));
        Assert.Null(QuotaModelCapacityEstimator.FitFullQuotaCost(result.Bands[^1], estimates));
    }

    [Fact]
    public void SavedFitSurvivesRebuildingAnUnidentifiableMixture()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuotaSavedFit-" + Guid.NewGuid().ToString("N"));
        using var caches = MonitorCachePaths.PushLocalAppDataRoot(root);
        using var logs = UsageLogPaths.PushRoot(Path.Combine(root, "logs"));
        var band = RegressionBand(0, 5m, ("model-a", 40m), ("model-b", 20m));
        var result = ResultWithBandsAndModels(new[] { band }, band.Models.ToArray());
        SubscriptionPlanStore.Save(new[] { new SubscriptionPlanRecord
        {
            Id = "plan", StartLocal = Start, EndLocal = Start.AddDays(8), PlanName = "test plan", AmountCny = 1m
        } });
        QuotaModelCapacityCalibrationStore.Upsert("test plan", Period(), new[]
        {
            CapacityEstimate("model-a", 1_000m, Start), CapacityEstimate("model-b", 2_000m, Start)
        });
        var saved = QuotaModelCapacityCalibrationService.ReadSaved(Period(), result);
        var rebuilt = QuotaModelCapacityCalibrationService.Build(Period(), result, null);
        Assert.Equal(2, saved.Estimates.Count);
        Assert.Equal(1_200m, QuotaModelCapacityEstimator.FitFullQuotaCost(band, saved.Estimates)!.Value, 4);
        Assert.Equal(1_200m, QuotaModelCapacityEstimator.FitFullQuotaCost(band, rebuilt.Estimates)!.Value, 4);
    }

    [Fact]
    public void CalibrationAndFitMatchDatedModelsWithTheirCanonicalIdentity()
    {
        var root = Path.Combine(Path.GetTempPath(), "QuotaDatedFit-" + Guid.NewGuid().ToString("N"));
        using var caches = MonitorCachePaths.PushLocalAppDataRoot(root);
        var band = RegressionBand(0, 5m, ("gpt-6-sol-2026-09-30", 50m));
        QuotaModelCapacityCalibrationStore.Upsert("plan", Period(), new[] { CapacityEstimate("gpt-6-sol", 1_000m, Start) });
        var history = QuotaModelCapacityCalibrationStore.LoadHistoryBefore("plan", Start.AddDays(8),
            new[] { "gpt-6-sol-2026-09-30" }, QuotaModelCapacitySource.PreviousPeriodApproved);
        Assert.Equal("gpt-6-sol", Assert.Single(history).ModelId);
        Assert.Equal(1_000m, QuotaModelCapacityEstimator.FitFullQuotaCost(band, history));
    }

    private static CodexQuotaCycle Period() => new(
        Start,
        Start.AddDays(7),
        Start.AddDays(7),
        10,
        20m,
        false);

    private static QuotaCycleAnalysisResult ResultWithBands(
        params QuotaCycleAnalysisBand[] bands) => new(
        Period(),
        bands,
        Array.Empty<QuotaCycleModelShare>(),
        0,
        bands.Sum(item => item.QuotaDropPercent),
        0,
        bands.Sum(item => item.EquivalentCost),
        null,
        0m,
        0m,
        0m,
        "",
        "");

    private static QuotaCycleAnalysisResult ResultWithBandsAndModels(
        IReadOnlyList<QuotaCycleAnalysisBand> bands,
        params QuotaCycleModelShare[] models) => new(
        Period(),
        bands,
        models,
        0,
        bands.Sum(item => item.QuotaDropPercent),
        0,
        bands.Sum(item => item.EquivalentCost),
        null,
        0m,
        0m,
        0m,
        "",
        "");

    private static QuotaCycleAnalysisBand CapacityBand(
        int index,
        string model,
        decimal modelShare,
        decimal fullQuotaCost)
    {
        const decimal drop = 5m;
        var cost = fullQuotaCost * drop / 100m;
        return new QuotaCycleAnalysisBand(
            index,
            index * drop,
            (index + 1) * drop,
            Start.AddMinutes(index),
            Start.AddMinutes(index + 1),
            drop,
            1,
            cost,
            fullQuotaCost,
            model,
            new[]
            {
                new QuotaCycleModelShare(model, drop, modelShare, 1, cost, modelShare, true)
            });
    }

    private static QuotaCycleAnalysisBand MixedCapacityBand(
        decimal observedFullQuotaCost,
        params (string Model, decimal CostSharePercent)[] models)
    {
        const decimal drop = 5m;
        var totalCost = observedFullQuotaCost * drop / 100m;
        return new QuotaCycleAnalysisBand(
            1,
            5m,
            10m,
            Start.AddMinutes(1),
            Start.AddMinutes(2),
            drop,
            100,
            totalCost,
            observedFullQuotaCost,
            models[0].Model,
            models.Select(item => new QuotaCycleModelShare(
                item.Model,
                drop * item.CostSharePercent / 100m,
                item.CostSharePercent,
                1,
                totalCost * item.CostSharePercent / 100m,
                item.CostSharePercent,
                true)).ToList());
    }

    private static QuotaCycleAnalysisBand RegressionBand(
        int index,
        decimal drop,
        params (string Model, decimal Cost)[] models)
    {
        var totalCost = models.Sum(item => item.Cost);
        return new QuotaCycleAnalysisBand(
            index,
            index * drop,
            (index + 1) * drop,
            Start.AddMinutes(index),
            Start.AddMinutes(index + 1),
            drop,
            100,
            totalCost,
            totalCost / drop * 100m,
            models.OrderByDescending(item => item.Cost).First().Model,
            models.Select(item => new QuotaCycleModelShare(
                item.Model,
                drop * item.Cost / totalCost,
                item.Cost / totalCost * 100m,
                1,
                item.Cost,
                item.Cost / totalCost * 100m,
                true)).ToList());
    }

    private static QuotaModelCapacityEstimate CapacityEstimate(
        string model,
        decimal value,
        DateTimeOffset periodStart) => new(
        model,
        1,
        value,
        value,
        value,
        QuotaModelCapacitySource.CurrentPeriodApproved,
        periodStart);

    private static QuotaModelCapacityEstimate HistoricalEstimate(
        string model,
        decimal value,
        DateTimeOffset periodStart) => new(
        model,
        4,
        value,
        value * 0.9m,
        value * 1.1m,
        QuotaModelCapacitySource.PreviousPeriodApproved,
        periodStart,
        HistoricalPeriodCount: 1);

    private static QuotaCycleAnalysisSample Sample(int minute, decimal used, TokenUsageBucket usage) =>
        new(Start.AddMinutes(minute), used, usage);

    private static TokenUsageBucket Bucket(string model, long tokens)
    {
        var bucket = new TokenUsageBucket { StartLocal = Start };
        bucket.Add(Event(0, model, tokens));
        return bucket;
    }

    private static TokenUsageEvent Event(int minute, string model, long tokens) => new(
        Start.AddMinutes(minute),
        tokens,
        0,
        0,
        0,
        tokens,
        ModelId: model,
        ServiceTier: "default");

    private static IReadOnlyList<PricePreset> Catalog() =>
    [
        Preset("model-a"),
        Preset("model-b")
    ];

    private static PricePreset Preset(string model) => new()
    {
        Group = PricePresetGroups.Codex,
        Provider = "OpenAI",
        Model = model,
        ModelId = model,
        CurrencySymbol = "$",
        UnitLabel = "$ / token",
        Divisor = 1m,
        UncachedInput = 1m,
        CachedInput = 1m,
        CacheWriteInput = 1m,
        Output = 1m,
        Source = "test"
    };
}
