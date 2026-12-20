using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodexTokenMonitor;
using Microsoft.Data.Sqlite;

namespace CodexTokenMonitor.Wpf.Probes;

internal static class AnalysisProbe
{
    private static readonly List<object> Results = new();
    private static readonly List<Window> Windows = new();
    private static readonly HashSet<Window> ClosedWindows = new();
    private static string outputRoot = "";
    private static string isolatedRoot = "";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static MonitorRuntime? suiteRuntime;

    internal static void Run(string output)
    {
        outputRoot = output;
        isolatedRoot = Path.Combine(outputRoot, "isolated-" + Guid.NewGuid().ToString("N"));
        var logRoot = Path.Combine(isolatedRoot, "logs");
        MonitorCachePaths.TestProcessRoot = isolatedRoot;
        using var logs = UsageLogPaths.PushRoot(logRoot);
        Directory.CreateDirectory(logRoot);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/CodexTokenMonitor;component/Themes/MonitorTheme.xaml", UriKind.Relative)
        });
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            Exception? failure = null;
            try
            {
                await RunAsync();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            foreach (var window in Windows.Where(window => !ClosedWindows.Contains(window)).Reverse().ToArray())
            {
                try { await CloseAsync(window); }
                catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
            }
            try
            {
                if (suiteRuntime is not null)
                    Require((await suiteRuntime.StopAsync(Budget)).Completed, "cleanup drains the suite runtime");
            }
            catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
            Environment.ExitCode = failure is null ? 0 : 1;
            try { WriteReport(failure is null, failure?.ToString()); }
            finally { app.Shutdown(Environment.ExitCode); }
        }));
        app.Run();
    }

    private static async Task RunAsync()
    {
        var logRoot = Path.Combine(isolatedRoot, "logs");
        Require(Path.GetFullPath(MonitorCachePaths.LocalAppData) == isolatedRoot, "isolated application cache root");
        foreach (var source in Enum.GetValues<UsageSource>())
            Require(UsageLogPaths.GetOverrideRoot(source)!.StartsWith(logRoot, StringComparison.OrdinalIgnoreCase), "isolated log root");
        CheckModelLabels();

        var appServerCommands = CodexCliLocator.FindAll().Count;
        Require(appServerCommands == 0, "isolated analysis cannot start a Codex account CLI");
        var (quota, periods) = SeedCaches();
        using var runtime = new MonitorRuntime();
        suiteRuntime = runtime;

        await CheckCachedWindowsAndResolvedPeriodsAsync(runtime, quota, periods);
        await CheckWindowCancellationAsync(runtime, periods[^1]);
        await CheckCycleFaultAndRecoveryAsync(runtime, periods[1], periods[0]);
        await CheckCurrentTimelineAsync(runtime);
        await CheckPostZeroStageAndRefreshAsync(runtime);
        await CheckParentShutdownAsync(periods[1]);

        var stopped = await runtime.StopAsync(Budget);
        Require(stopped.Completed, "primary probe runtime drains");
        Require(!Directory.EnumerateFiles(logRoot, "*", SearchOption.AllDirectories).Any(), "source log fixtures remain empty");
        Require(Windows.All(ClosedWindows.Contains), "all shown windows reached real Closed");
        Results.Add(new { check = "isolation-and-exit", isolatedRoot, logRoot, mainWindowConstructed = false,
            appServerCommands, sharingServerStarted = false, windowsShown = Windows.Count, allClosed = true });
    }

    private static void CheckModelLabels()
    {
        var models = new[]
        {
            (Id: "gpt-6.2-sol", Label: "6.2 sol"),
            (Id: "gpt-6.2-astra", Label: "6.2 astra"),
            (Id: "gpt-6.3-astra", Label: "6.3 astra")
        };
        foreach (var model in models)
        {
            var snapshot = $"openai/{model.Id.ToUpperInvariant()}-2026-12-11";
            Require(QuotaCycleModelPalette.ShortName(model.Id) == model.Label &&
                    QuotaCycleModelPalette.ShortName(snapshot) == model.Label,
                $"{model.Label} identifies both base and provider-prefixed snapshot IDs");
        }
        Results.Add(new { check = "model-labels", models = models.Select(item => item.Id) });
    }

    private static async Task CheckCachedWindowsAndResolvedPeriodsAsync(
        MonitorRuntime runtime, CodexQuotaEstimate quota, IReadOnlyList<CodexQuotaCycle> periods)
    {
        var timelineBefore = TimelineCount();
        Require(timelineBefore == 0, "fixture begins without materialized quota anchors");
        var curve = PrepareWindow(new QuotaCostCurveWindow(quota, periods, runtime));
        var estimate = PrepareWindow(new QuotaEstimateWindow(quota, [], runtime));
        await runtime.SharedIoGate.WaitAsync();
        try
        {
            await ShowAsync(curve);
            await ShowAsync(estimate);
            await WaitUntilAsync(() => !curve.CurveLoadingProgress.IsVisible && !estimate.LoadingProgress.IsVisible, "cached windows finish behind held parent gate");
            var curveResult = Get<QuotaCostCurveResult>(curve, "loadedResult");
            Require(curve.CurveHost.IsVisible && curveResult.Curves.Count > 0 && curveResult.Curves.Sum(item => item.Points.Count) > 3,
                "read-only curve projects missing anchors into memory");
            var grid = estimate.WeeklyGrid;
            var loadedPeriods = grid.Items.Cast<QuotaWeeklyCycleRow>().OrderBy(row => row.PeriodStart).ToArray();
            Require(loadedPeriods.Length == periods.Count, "estimate displays the three fixture periods");
            Require(TimelineCount() == timelineBefore, "cached windows do not materialize database timeline rows");
            Results.Add(new { check = "cached-windows-bypass-gate", curveCount = curveResult.Curves.Count,
                curvePoints = curveResult.Curves.Sum(item => item.Points.Count), weeklyRows = loadedPeriods.Length,
                timelineBefore, timelineAfter = TimelineCount() });

            Invoke(estimate, "QuotaCurveButton_Click", estimate, new RoutedEventArgs());
            await WaitUntilAsync(() => estimate.OwnedWindows.OfType<QuotaCostCurveWindow>().Any(),
                "estimate opens the quota curve on demand");
            var onDemandCurve = estimate.OwnedWindows.OfType<QuotaCostCurveWindow>().Single();
            RegisterWindow(onDemandCurve);
            onDemandCurve.Left = onDemandCurve.Top = -20000;
            onDemandCurve.ShowInTaskbar = false;
            await WaitUntilAsync(() => !onDemandCurve.CurveLoadingProgress.IsVisible, "on-demand curve finishes loading");
            Require(onDemandCurve.CurveHost.IsVisible,
                "on-demand curve receives cached data");
            await CloseAsync(onDemandCurve);
            // The constructor received no periods. The right-click child must
            // use the actual successfully loaded period set, including its predecessor.
            var selected = loadedPeriods[1];
            var previous = loadedPeriods[0];
            grid.SelectedItem = selected;
            grid.ContextMenu.Items.OfType<MenuItem>().Single().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var status = estimate.StatusText;
            Require(!status.Text.Contains("周期定位失败"), $"cycle analysis opens without errors: {status.ToolTip}");
            await WaitUntilAsync(() => estimate.OwnedWindows.OfType<QuotaCycleAnalysisWindow>().Any(), "right-click creates cycle analysis child");
            var child = estimate.OwnedWindows.OfType<QuotaCycleAnalysisWindow>().Single();
            RegisterWindow(child);
            child.Left = child.Top = -20000;
            child.ShowInTaskbar = false;
            Require(Get<CodexQuotaCycle>(child, "previousPeriod").PeriodStart == previous.PeriodStart, "fallback child receives predecessor");
            await CloseAsync(child);
            Results.Add(new { check = "empty-known-period-fallback", loadedPeriods = loadedPeriods.Length,
                selectedStart = selected.PeriodStart, previousStart = previous.PeriodStart });
        }
        finally
        {
            runtime.SharedIoGate.Release();
        }
        await CheckCachedWindowFaultAndRecoveryAsync(curve, estimate);
        await CloseAsync(curve);
        await CloseAsync(estimate);
    }

    private static async Task CheckCachedWindowFaultAndRecoveryAsync(QuotaCostCurveWindow curve, QuotaEstimateWindow estimate)
    {
        var grid = estimate.WeeklyGrid;
        var rowsBefore = grid.Items.Cast<QuotaWeeklyCycleRow>().ToArray();
        var curveHost = curve.CurveHost;
        var points = Get<QuotaCostCurveResult>(curve, "loadedResult").Curves.SelectMany(series => series.Points).ToArray();
        Require(curveHost.IsVisible && points.Length > 0 && rowsBefore.Length == 3,
            "cached windows show the curve and three weekly rows before corruption");

        var path = FixtureDatabasePath();
        var backup = path + ".cached-windows-healthy-backup";
        Checkpoint(path);
        SqliteConnection.ClearAllPools();
        File.Copy(path, backup, overwrite: true);
        string curveFaultStatus;
        string estimateFaultStatus;
        try
        {
            File.WriteAllText(path, "Deliberately corrupt isolated SQLite fixture for cached window preservation.");
            await Task.WhenAll(InvokeTask(curve, "LoadAsync"), InvokeTask(estimate, "LoadRowsAsync")).WaitAsync(Budget);
            curveFaultStatus = curve.StatusText.Text;
            estimateFaultStatus = estimate.StatusText.Text;
            Require(IsFailureText(curveFaultStatus) && IsFailureText(estimateFaultStatus), "both cached windows report actual database failure");
            Require(curve.StatusText.ToolTip is not null && estimate.StatusText.ToolTip is not null,
                "both cached windows expose cache fault diagnostics");
            Require(curveHost.IsVisible && Get<QuotaCostCurveResult>(curve, "loadedResult").Curves
                    .SelectMany(series => series.Points).SequenceEqual(points), "failure preserves the plotted cost history");
            Require(grid.Items.Cast<QuotaWeeklyCycleRow>().SequenceEqual(rowsBefore), "failure preserves weekly estimates");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Copy(backup, path, overwrite: true);
        }

        await Task.WhenAll(InvokeTask(curve, "LoadAsync"), InvokeTask(estimate, "LoadRowsAsync")).WaitAsync(Budget);
        Require(curveHost.IsVisible && Get<QuotaCostCurveResult>(curve, "loadedResult").Curves.Count == 3 &&
                grid.Items.Cast<QuotaWeeklyCycleRow>().Select(row => row.PeriodStart).SequenceEqual(rowsBefore.Select(row => row.PeriodStart)),
            "restored cached windows show the same three periods");
        Require(curve.StatusText.ToolTip is null && estimate.StatusText.ToolTip is null,
            "restored cached windows clear prior failure tooltips");
        Require(!IsFailureText(curve.StatusText.Text) && !IsFailureText(estimate.StatusText.Text),
            "restored cached windows clear prior failure statuses");

        Results.Add(new { check = "cached-windows-corruption-recovery", curveFaultStatus, estimateFaultStatus,
            successfulDataPreservedDuringFailure = true, recoveredPeriods = 3, tooltipsCleared = true });
    }

    private static bool IsFailureText(string text) => text.Contains("失败", StringComparison.Ordinal) || text.Contains("不可用", StringComparison.Ordinal);

    private static async Task CheckWindowCancellationAsync(MonitorRuntime runtime, CodexQuotaCycle period)
    {
        var window = PrepareWindow(new QuotaCycleAnalysisWindow(period, runtime: runtime));
        var session = Get<AnalysisQuerySession>(window, "querySession");
        await runtime.SharedIoGate.WaitAsync();
        try
        {
            var timelineBefore = TimelineCount();
            await ShowAsync(window);
            await WaitUntilAsync(() => window.StatusText.Text.Contains("缓存分析"), "cycle renders cached preview while parent gate remains held");
            Require(window.EquivalentCostNote.Text.Contains("tokens", StringComparison.Ordinal) &&
                    window.ModelShareList.Items.Count > 0,
                "cached usage and model composition remain visible");
            Require(window.BandGrid.Items.Count == 0 &&
                    window.ChartHost.Visibility == Visibility.Collapsed &&
                    window.ForecastCard.Visibility == Visibility.Collapsed &&
                    window.VolatilityValue.Text == "—" &&
                    window.ChartPendingText.Visibility == Visibility.Visible,
                "sparse cache does not publish interpolated detail, forecast, or a volatility value while full analysis waits");
            Require(TimelineCount() == timelineBefore, "cycle preview does not persist quota anchors");
            Require(!window.RefreshAnalysisButton.IsEnabled, "analysis waits for parent shared gate");
            var answered = false;
            await window.Dispatcher.InvokeAsync(() => answered = true, DispatcherPriority.Background);
            Require(answered, "dispatcher responds while analysis waits");
            await CloseAsync(window);
            await WaitUntilAsync(() => !Get<bool>(window, "analysisLoading"), "closed window query drains");
            Require(session.IsStopping && !runtime.IsStopping, "closing a window does not stop application runtime");
            await runtime.Run("probe parent remains usable", _ => Task.CompletedTask);
            Results.Add(new { check = "single-window-close", cachedPreviewVisibleBehindGate = true,
                previewDoesNotWriteTimeline = true, dispatcherResponsive = true, queryDrained = true, parentStillUsable = true });
        }
        finally
        {
            runtime.SharedIoGate.Release();
        }
    }

    private static async Task CheckCycleFaultAndRecoveryAsync(MonitorRuntime runtime, CodexQuotaCycle period, CodexQuotaCycle previous)
    {
        var window = PrepareWindow(new QuotaCycleAnalysisWindow(period, previousPeriod: previous, runtime: runtime));
        await ShowAsync(window);
        await WaitUntilAsync(() => window.RefreshAnalysisButton.IsEnabled, "cycle analysis completes");
        var grid = window.BandGrid;
        var rowsBefore = grid.Items.Cast<QuotaCycleBandRow>().Select(row => (row.Level, row.Band.Tokens, row.Reliability)).ToArray();
        var chart = window.ChartHost.Content;
        var analysisBefore = Get<QuotaCycleAnalysisResult>(chart, "result");
        Require(analysisBefore.HasData && grid.Items.Count > 0, "cycle fixture produces plotted bands");
        Require(grid.Items.Cast<QuotaCycleBandRow>().Any(row => row.Reliability == "插值") &&
                window.VolatilityValue.Text == "—" &&
                window.ChartPendingText.Visibility == Visibility.Collapsed,
            "full analysis identifies interpolated detail and omits unmeasured volatility");
        var countBefore = grid.Items.Count;
        var totalBefore = window.EquivalentCostValue.Text;
        var path = FixtureDatabasePath();
        var backup = path + ".healthy-backup";
        Checkpoint(path);
        SqliteConnection.ClearAllPools();
        File.Copy(path, backup, overwrite: true);
        string faultStatus;
        try
        {
            File.WriteAllText(path, "Deliberately corrupt isolated SQLite fixture for round 3.");
            await InvokeTask(window, "LoadAnalysisAsync").WaitAsync(Budget);
            faultStatus = window.StatusText.Text;
            Require(faultStatus.Contains("失败", StringComparison.Ordinal) || faultStatus.Contains("不可用", StringComparison.Ordinal), "cycle cache fault is visible");
            Require(window.StatusText.ToolTip is not null, "cycle warning contains diagnostics");
            Require(grid.Items.Cast<QuotaCycleBandRow>().Select(row => (row.Level, row.Band.Tokens, row.Reliability)).SequenceEqual(rowsBefore) &&
                    Get<QuotaCycleAnalysisResult>(chart, "result").Tokens == analysisBefore.Tokens,
                "cache failure preserves displayed bands and chart usage");
            Require(window.EquivalentCostValue.Text == totalBefore, "cache failure preserves summary value");
            await RenderAsync(window, "cycle-cache-failure-preserved.png");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Copy(backup, path, overwrite: true);
        }

        await InvokeTask(window, "LoadAnalysisAsync").WaitAsync(Budget);
        var recovered = Get<QuotaCycleAnalysisResult>(chart, "result");
        Require(recovered.HasData && grid.Items.Count == countBefore && recovered.Tokens == analysisBefore.Tokens, "restored database refresh recovers statistics");
        Require(window.StatusText.ToolTip is null, "recovery clears diagnostic tooltip");
        Require(window.ModelCapacityValue.Text.Contains("本期稳健回归", StringComparison.Ordinal),
            "cycle labels current-only robust regression accurately");
        await RenderAsync(window, "cycle-analysis-recovered.png");
        window.ChartViewTabs.SelectedIndex = 0;
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Require(window.ModelCompositionPanel.IsVisible &&
                window.ModelCompositionDescription.Text.Contains("M Token"),
            "switching to cost view reveals the Token totals");
        Results.Add(new { check = "cycle-corruption-recovery", faultStatus, preservedBandCount = countBefore,
            recoveredTokens = recovered.Tokens, tooltipCleared = true, sameTableAndChartPreservedDuringFailure = true });
        CheckTokenCapacityPresentation(window, period);
        await CloseAsync(window);
    }

    private static void CheckTokenCapacityPresentation(QuotaCycleAnalysisWindow window, CodexQuotaCycle period)
    {
        var models = new[]
        {
            new QuotaCycleModelShare("gpt-6-sol", 4m, 80m, 10_000_000, 10m, 25m, true),
            new QuotaCycleModelShare("gpt-6-astra", 1m, 20m, 30_000_000, 30m, 75m, true)
        };
        var band = new QuotaCycleAnalysisBand(0, 0m, 5m, period.PeriodStart,
            period.PeriodStart.AddHours(1), 5m, 40_000_000, 40m, 800m, "gpt-6-sol", models);
        var analysis = new QuotaCycleAnalysisResult(period, new[] { band }, models, 3, 5m,
            40_000_000, 40m, 800m, 800m, 800m, 0m, "gpt-6-sol", "")
        {
            UsageSamples = new[] { new QuotaCycleUsageSample(period.PeriodStart, 40_000_000,
                0, 0, 0, 40_000_000, 2) }
        };
        var capacities = new QuotaModelCapacityReport("Pro 20X", new[]
        {
            new QuotaModelCapacityEstimate("gpt-6-sol", 3, 1200m, 1000m, 1400m,
                QuotaModelCapacitySource.CurrentPeriodApproved, period.PeriodStart),
            new QuotaModelCapacityEstimate("gpt-6-astra", 3, 1400m, 1200m, 1600m,
                QuotaModelCapacitySource.CurrentPeriodApproved, period.PeriodStart)
        });
        Invoke(window, "ApplyResult", analysis, capacities);
        Require(window.FullEstimateCaption.Text == "100% 容量（模型校准）" &&
                window.FullEstimateValue.Text == $"${1344m:N0}" &&
                window.FullEstimateNote.Text.Contains($"已闭合区间外推 ${800m:N0}"),
            "calibrated capacity and direct period extrapolation remain distinct and visible");
        var capacityText = window.ModelTokenCapacityValue.Text;
        Require(capacityText.Contains("600.0M Token") && capacityText.Contains("140.0M Token") &&
                !capacityText.Contains('×'), "full quota tokens render without a reference model or multiplier");
        var row = (QuotaCycleBandRow)window.BandGrid.Items[0];
        Require(row.FittedEstimate != "-" && row.FittedEstimate != "待校准" && row.FitDifference.Contains('%'),
            "available model calibration renders both fitted capacity and residual");
        Require(row.Reliability == "重置首段", "a measured opening segment identifies the reset boundary");
        Require(row.FitDetail.Contains("模型代价占比"), "fit explains its harmonic cost-share basis");
        var datedBand = band with { Models = models.Select(model => model with
            { ModelId = model.ModelId + "-2026-09-30" }).ToArray() };
        var datedRow = QuotaCycleBandRow.From(datedBand, 800m, capacities.Estimates);
        Require(datedRow.FittedEstimate == row.FittedEstimate && datedRow.FitDifference == row.FitDifference,
            "dated model ids preserve fitted capacity and residual");
        var missingRow = QuotaCycleBandRow.From(band, 800m, capacities.Estimates.Take(1).ToArray());
        Require(missingRow.FittedEstimate == "待校准" && missingRow.FitDetail.Contains("astra"),
            "an incomplete fit identifies the model whose calibration is missing");
        Require(row.ModelMix.Contains("astra 75%") && row.ModelMix.Contains("6 sol 25%"),
            "model composition renders cost shares rather than quota shares");
        Require(window.DominantModelValue.Text == "astra",
            "dominant model follows the same cost composition");
        var shares = window.ModelShareList.Items.Cast<QuotaCycleModelRow>().ToArray();
        Require(shares[0].Model == "astra" && shares[0].ShareValue == 75d && shares[0].Share == "30.000M",
            "model composition sidebar defaults to token volumes and token shares");
        Results.Add(new { check = "full-quota-token-capacity", capacityText, modelMix = row.ModelMix });

        var withNewModel = analysis with
        {
            Models = models.Concat(new[]
            {
                new QuotaCycleModelShare("gpt-6.1-sol", .4m, 8m, 1_000_000, 6m, 10m, true),
                new QuotaCycleModelShare("gpt-unlisted", .1m, 2m, 1_000_000, 0m, 0m, false)
            }).ToArray()
        };
        Invoke(window, "ApplyResult", withNewModel, capacities);
        capacityText = window.ModelTokenCapacityValue.Text;
        var fullCostText = window.ModelCapacityValue.Text;
        Require(capacityText.Contains("6.1 sol：100% ≈ 750.0M Token（本期占比外推）") &&
                !capacityText.Contains("样本不足或未计价"),
            "priced 6.1 Sol renders its quota-share reference rather than an unpriced message");
        Require(fullCostText.Contains("6.1 sol ≈$1,500 [本期占比外推，仅供参考]"),
            "full-quota cost shows the same marked reference");
        Require(capacityText.Contains("gpt-unlisted：未设置可用价格"),
            "a genuinely unpriced model has a separate message");
        Results.Add(new { check = "new-model-quota-share-reference", capacityText, fullCostText });

        var datedNewModel = withNewModel with
        {
            Models = withNewModel.Models.Select(item => item.ModelId == "gpt-6.1-sol"
                ? item with { ModelId = "gpt-6.1-sol-2026-09-30" } : item).ToArray()
        };
        Invoke(window, "ApplyResult", datedNewModel, new QuotaModelCapacityReport("Pro 20X", Array.Empty<QuotaModelCapacityEstimate>()));
        Require(window.ModelTokenCapacityValue.Text.Contains("6.1 sol：100% ≈ 750.0M Token（本期占比外推）"),
            "quota-share references also render when there are no calibrated models");
        Require(!window.ModelCapacityValue.Text.Contains("样本不足"),
            "dated model ids share the reference identity without a duplicate insufficient-sample label");
        CheckFittedModelComparison(window, analysis);
        CheckModelCompositionModes(window, period, capacities);
    }

    private static void CheckFittedModelComparison(QuotaCycleAnalysisWindow window, QuotaCycleAnalysisResult original)
    {
        const string older = "gpt-6.2-astra";
        const string newer = "gpt-6.3-astra";
        var models = new[]
        {
            original.Models[0] with { ModelId = older },
            original.Models[1] with { ModelId = newer }
        };
        var band = original.Bands[0] with { Models = models, DominantModel = older };
        var analysis = original with { Models = models, Bands = [band], DominantModel = older };
        var baseline = new QuotaModelCapacityEstimate(older, 8, 800m, 750m, 900m,
            QuotaModelCapacitySource.CurrentPeriodBlended, analysis.Period.PeriodStart);
        var current = new QuotaModelCapacityEstimate(newer, 1, 2000m, 1700m, 2500m,
            QuotaModelCapacitySource.CurrentPeriodInferred, analysis.Period.PeriodStart, MixedBandCount: 1);
        var report = new QuotaModelCapacityReport("Pro 20x", [baseline, current]);
        var cost = window.ModelCapacityValue;
        var tokens = window.ModelTokenCapacityValue;
        Invoke(window, "ApplyResult", analysis, report);
        Require(cost.Text.Contains($"6.2 astra ≈${800m:N0}") && cost.Text.Contains($"6.3 astra ≈${2000m:N0}") &&
                cost.Text.Contains("本期混用推算") && cost.Text.Contains("本期稳健回归"),
            "both Astra generations show their fitted estimates and sources");
        Require(tokens.Text.Contains($"{100m:N1}M Token") && tokens.Text.Contains($"{250m:N1}M Token") &&
                tokens.ToolTip is string detail && detail.Contains($"6.3 astra / 6.2 astra ≈ {2.5:N2}×"),
            "same-mix comparisons calculate ratios directly from the supplied fits");
        Invoke(window, "ApplyResult", analysis, report with { Estimates = [baseline] });
        Require(tokens.Text.Contains("本期占比外推") && tokens.ToolTip is string fallback &&
                !fallback.Contains("6.3 astra / 6.2 astra"),
            "a quota-share extrapolation cannot replace a missing fitted ratio");
        Results.Add(new { check = "fitted-model-comparison", sources = true, ratio = true, fallbackExcluded = true });
    }

    private static void CheckModelCompositionModes(
        QuotaCycleAnalysisWindow window, CodexQuotaCycle period, QuotaModelCapacityReport capacities)
    {
        var models = new[]
        {
            new QuotaCycleModelShare("gpt-6-astra", 3m, 60m, 4_920_000, 6.1m, 61m, true),
            new QuotaCycleModelShare("gpt-6.1-sol", 2m, 40m, 27_668_000, 3.9m, 39m, true),
            new QuotaCycleModelShare("gpt-unlisted", 0m, 0m, 2_000_000, 0m, 0m, false)
        };
        var band = new QuotaCycleAnalysisBand(0, 0m, 5m, period.PeriodStart,
            period.PeriodStart.AddHours(1), 5m, 34_588_000, 10m, 200m, "gpt-6-astra", models);
        var analysis = new QuotaCycleAnalysisResult(period, new[] { band }, models, 3, 5m,
            34_588_000, 10m, 200m, 200m, 200m, 0m, "gpt-6-astra", "");
        var selector = window.ModelCompositionSelector;
        var list = window.ModelShareList;
        Invoke(window, "ApplyResult", analysis, capacities);
        Require(((QuotaCycleModelRow)list.Items[0]).Model == "6.1 sol",
            "initial model ranking uses token volume even when another model costs more");
        selector.SelectedIndex = 0;
        Require(((QuotaCycleModelRow)list.Items[0]).Model == "astra" &&
                ((QuotaCycleModelRow)list.Items[0]).Share == "61.0%",
            "cost mode retains cost ordering and percentages");

        selector.SelectedIndex = 1;
        var shares = list.Items.Cast<QuotaCycleModelRow>().ToArray();
        Require(shares[0].Model == "6.1 sol" && shares[0].Share == "27.668M" &&
                shares[1].Model == "astra" && shares[1].Share == "4.920M" && shares[2].Share == "2.000M",
            "token mode orders by usage and includes unpriced model tokens");
        Require(Math.Abs(shares.Sum(item => item.ShareValue) - 100d) < .0001 &&
                Math.Abs(shares[0].ShareValue - 27_668_000 * 100d / 34_588_000) < .0001,
            "token bars use token shares independently of cost");
        Require(window.ModelCompositionDescription.Text.Contains("34.588M Token"),
            "token mode shows cycle total");
        var refreshed = analysis with
        {
            Tokens = analysis.Tokens + 1_000_000,
            Models = models.Select(item => item.ModelId == "gpt-6-astra"
                ? item with { Tokens = item.Tokens + 1_000_000 } : item).ToArray()
        };
        Invoke(window, "ApplyResult", refreshed, capacities);
        Require(selector.SelectedIndex == 1 && ((QuotaCycleModelRow)list.Items[1]).Share == "5.920M" &&
                window.ModelCompositionDescription.Text.Contains("35.588M Token"),
            "refresh updates token totals while preserving the selected mode");
        Invoke(window, "ApplyResult", QuotaCycleAnalysisResult.Empty(period, "no usage"), capacities);
        Require(list.Items.Count == 0 && window.ModelCompositionDescription.Text.Contains("0.000M"),
            "empty results clear old model totals");
        selector.SelectedIndex = 0;
        Invoke(window, "ApplyResult", analysis, capacities);
        Require(((QuotaCycleModelRow)list.Items[0]).Share == "61.0%",
            "refresh preserves manually selected cost view and shares");
        Results.Add(new { check = "model-composition-modes", totalTokens = analysis.Tokens,
            tokenRows = shares.Select(item => new { item.Model, item.Share, item.ShareValue }), refreshPreservesMode = true });
    }

    private static async Task CheckCurrentTimelineAsync(MonitorRuntime runtime)
    {
        var end = BeijingClock.Now;
        var period = new CodexQuotaCycle(end.AddHours(-1), end, end.AddDays(5), 7, 76m, true);
        var samples = Enumerable.Range(0, 7).Select(i =>
        {
            var time = period.PeriodStart.AddMinutes(i * 10);
            var usage = new TokenUsageBucket { StartLocal = time };
            if (i > 0) usage.Add(new TokenUsageEvent(time, 3_000_000, 0, 0, 0, 3_000_000, ModelId: "gpt-6.3-astra"));
            return new QuotaCycleAnalysisSample(time, 70m + i, usage);
        }).ToArray();
        var source = new SampleCycleSource(QuotaCycleAnalysisCalculator.BuildFromSamples(period, samples, 1m));
        var window = PrepareWindow(new QuotaCycleAnalysisWindow(period, runtime: runtime, analysisSource: source));
        await ShowAsync(window);
        await WaitUntilAsync(() => window.RefreshAnalysisButton.IsEnabled, "current cycle loads");
        var panel = window.ForecastPanel;
        var status = panel.ForecastStatusText;
        Require(panel.IsVisible && panel.ForecastValueText.Text == end.AddHours(4).ToString("MM-dd HH:mm") &&
                status.IsVisible && !string.IsNullOrWhiteSpace(status.Text),
            "the forecast shows the projected time and an explanation");
        Results.Add(new { check = "cycle-current-forecast", remainingPercent = 24, hoursToZero = 4 });
        await CloseAsync(window);
    }

    private static async Task CheckPostZeroStageAndRefreshAsync(MonitorRuntime runtime)
    {
        var start = BeijingClock.Now.AddHours(-5);
        var period = new CodexQuotaCycle(start, start.AddHours(3), start.AddDays(7), 3, 100m, true);
        TokenUsageBucket Usage(long tokens)
        {
            var bucket = new TokenUsageBucket { StartLocal = start };
            bucket.Add(new TokenUsageEvent(start, tokens, 0, 0, 0, tokens,
                ModelId: "gpt-6.1-sol", ServiceTier: "default"));
            return bucket;
        }
        var samples = new[]
        {
            new QuotaCycleAnalysisSample(start, 0m, Usage(0)),
            new QuotaCycleAnalysisSample(start.AddHours(1), 100m, Usage(100_000_000)),
            new QuotaCycleAnalysisSample(start.AddHours(3), 100m, Usage(100_000_000))
        };
        var source = new SampleCycleSource(QuotaCycleAnalysisCalculator.BuildFromSamples(period, samples, 1m));
        var window = PrepareWindow(new QuotaCycleAnalysisWindow(period, runtime: runtime, analysisSource: source));
        await ShowAsync(window);
        await WaitUntilAsync(() => window.RefreshAnalysisButton.IsEnabled, "post-zero cycle completes");
        var grid = window.BandGrid;
        Require(grid.Items.Count == 101 && source.Analysis.Bands.Count == 100, "101 displayed stages preserve 100 calibration bands");
        var tailRow = (QuotaCycleBandRow)grid.Items[100];
        Require(tailRow.Level == 101 && tailRow.IsPostZero && tailRow.QuotaRange == "0% → 结束" &&
                tailRow.Reliability == "记录中" && tailRow.FittedEstimate == "—" && tailRow.ConsumptionRate == "—",
            "101st stage tracks usage without inventing a percentage fit or rate");
        Require(window.PostZeroUsagePanel.Visibility == Visibility.Visible &&
                window.PostZeroUsageValue.Text.Contains("100.000M"), "post-zero stage is visible without a tooltip");
        var refreshTimer = Get<DispatcherTimer>(window, "refreshTimer");
        Require(refreshTimer.IsEnabled, "current cycle keeps refreshing at zero");
        grid.SelectedItem = tailRow;
        grid.ScrollIntoView(tailRow);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.AnalysisScrollViewer.ScrollToEnd();
        window.ChartViewTabs.SelectedIndex = 0;

        window.ChartViewTabs.SelectedIndex = 1;
        var forecast = window.ForecastPanel;
        Require(forecast.ForecastValueText.Text == "实际停止时间未知" &&
                forecast.ForecastStatusText.Text.Contains("继续累计"),
            "zero readout does not forecast actual service exhaustion");
        var timeline = window.ConsumptionTimelineView;
        Require(Get<QuotaCycleAnalysisResult>(timeline, "analysis").Bands.Count == 101 &&
                timeline.SummaryText.Text.Contains("0% 后仍记录"), "timeline includes the continuing 101st stage");

        var previousCalls = source.AnalysisCalls;
        source.Analysis = QuotaCycleAnalysisCalculator.BuildFromSamples(period,
            samples.Append(new QuotaCycleAnalysisSample(start.AddHours(4), 100m, Usage(50_000_000))).ToArray(), 1m);
        Invoke(window, "RefreshTimer_Tick", window, EventArgs.Empty);
        await WaitUntilAsync(() => source.AnalysisCalls > previousCalls && window.RefreshAnalysisButton.IsEnabled,
            "automatic refresh publishes later post-zero usage");
        tailRow = (QuotaCycleBandRow)grid.Items[100];
        Require(grid.Items.Count == 101 && tailRow.Band.Tokens == 150_000_000 &&
                tailRow.Band.EndLocal == start.AddHours(4) && ((QuotaCycleBandRow)grid.SelectedItem).IsPostZero,
            "automatic refresh updates the 101st stage and preserves selection");
        Require(window.EquivalentCostNote.Text.Contains("250.000M") &&
                window.PostZeroUsageValue.Text.Contains("150.000M"), "all summaries retain new post-zero tokens");
        window.ModelCompositionSelector.SelectedIndex = 1;
        Require(((QuotaCycleModelRow)window.ModelShareList.Items[0]).Share == "250.000M",
            "model token totals include refreshed post-zero usage");
        Invoke(window, "ApplyResult", source.Analysis with { Bands = Array.Empty<QuotaCycleAnalysisBand>() },
            new QuotaModelCapacityReport("test", Array.Empty<QuotaModelCapacityEstimate>()));
        Require(((QuotaCycleModelRow)window.ModelShareList.Items[0]).Share == "250.000M",
            "model totals remain available when there are no quota-drop bands");
        Results.Add(new { check = "post-zero-101-stages-and-refresh", displayedStages = grid.Items.Count,
            calibrationBands = source.Analysis.Bands.Count, postZeroTokens = tailRow.Band.Tokens,
            updatedAfterZero = true, exhaustionNotAssumed = true });
        await CloseAsync(window);
        Require(!refreshTimer.IsEnabled, "closing the cycle stops automatic refresh");
    }

    private sealed class SampleCycleSource(QuotaCycleAnalysisResult analysis) : IQuotaCycleAnalysisSource
    {
        public QuotaCycleAnalysisResult Analysis { get; set; } = analysis;
        public int AnalysisCalls { get; private set; }
        public bool ResolvesCurrentPeriod => false;
        public IReadOnlyList<CodexQuotaSnapshot> ReadSnapshots(DateTimeOffset start, DateTimeOffset end, CancellationToken token) =>
            Array.Empty<CodexQuotaSnapshot>();
        public QuotaCycleAnalysisResult BuildAnalysis(CodexQuotaCycle period, CodexQuotaWindowEstimate? currentWeek,
            decimal bandSizePercent, CancellationToken token) { AnalysisCalls++; return Analysis; }
        public QuotaModelCapacityReport BuildCapacities(CodexQuotaCycle period, QuotaCycleAnalysisResult analysis,
            CodexQuotaCycle? previousPeriod, CancellationToken token) => new("test", Array.Empty<QuotaModelCapacityEstimate>());
    }

    private static async Task CheckParentShutdownAsync(CodexQuotaCycle period)
    {
        using var runtime = new MonitorRuntime();
        var window = PrepareWindow(new QuotaCycleAnalysisWindow(period, runtime: runtime));
        var session = Get<AnalysisQuerySession>(window, "querySession");
        await runtime.SharedIoGate.WaitAsync();
        try
        {
            await ShowAsync(window);
            await WaitUntilAsync(() => window.StatusText.Text.Contains("缓存分析") &&
                !window.RefreshAnalysisButton.IsEnabled,
                "child query admitted after cache preview and before parent shutdown");
            var statusAtStop = window.StatusText.Text;
            var rowsAtStop = window.BandGrid.Items.Count;
            var stopped = await runtime.StopAsync(Budget);
            Require(stopped.Completed && stopped.PendingOperations.Count == 0, "parent waits for registered child to drain");
            await WaitUntilAsync(() => !Get<bool>(window, "analysisLoading"), "cancelled child UI load completes");
            Require(window.StatusText.Text == statusAtStop && window.BandGrid.Items.Count == rowsAtStop,
                "shutdown prevents late child publication");
            var called = false;
            try
            {
                await session.RunAsync("rejected after parent stop", _ => { called = true; return 1; });
                throw new InvalidOperationException("Probe failed: stopped parent accepted query");
            }
            catch (OperationCanceledException) { }
            Require(!called, "stopped parent rejects child delegate");
            await CloseAsync(window);
            Results.Add(new { check = "parent-shutdown", childDrained = true, latePublication = false, newQueryRejected = true });
        }
        finally
        {
            runtime.SharedIoGate.Release();
        }
    }

    private static (CodexQuotaEstimate Quota, IReadOnlyList<CodexQuotaCycle> Periods) SeedCaches()
    {
        var today = BeijingClock.Now;
        var start = new DateTimeOffset(today.Year, today.Month, today.Day, 0, 0, 0, CodexUsageReader.BeijingOffset).AddDays(-20);
        var usage = UsageCacheStore.Load();
        var quotaCache = QuotaSnapshotCacheStore.Load("CodexTokenMonitor");
        var periods = new List<CodexQuotaCycle>();
        for (var cycle = 0; cycle < 3; cycle++)
        {
            var cycleStart = start.AddDays(cycle * 7);
            var reset = cycleStart.AddDays(7);
            var events = Enumerable.Range(0, 9).Select(index => new TokenUsageEvent(
                cycleStart.AddHours(9 + index), 100_000 + index * 10_000, 20_000, 10_000, 0,
                110_000 + index * 10_000, $"round3:{cycle}:{index}", ModelId: "gpt-5.4")).ToArray();
            var bucket = new TokenUsageBucket { StartLocal = cycleStart };
            foreach (var item in events) bucket.Add(item);
            usage.Put(bucket, isComplete: true, scannedThroughLocal: cycleStart.AddDays(1).AddTicks(-1), detailEvents: events);
            var snapshots = events.Select((item, index) => new CodexQuotaSnapshot(
                item.Timestamp, "codex", "Codex", 10m + index, item.Timestamp.AddHours(5), index * 5m, reset)).ToArray();
            quotaCache.Put(DateOnly.FromDateTime(cycleStart.DateTime), snapshots, true, cycleStart.AddDays(1).AddTicks(-1));
            periods.Add(new(cycleStart, cycle == 2 ? today : reset, reset, snapshots.Length, 40m, cycle == 2));
        }
        usage.Save();
        var current = periods[^1];
        var summary = UsageCacheStore.Load().ReadRange(current.PeriodStart, today);
        var week = new CodexQuotaWindowEstimate("7d", 45m, 7 * 24 * 60, current.PeriodStart, today,
            current.ResetAt, summary, 1m, 2m, 2_000_000);
        return (new CodexQuotaEstimate(today, "codex", "Codex", null, week), periods);
    }

    private static long TimelineCount()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = FixtureDatabasePath(), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM quota_7d_timeline";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string FixtureDatabasePath()
    {
        var path = Path.GetFullPath(UsageCacheStore.GetCachePath("CodexTokenMonitor"));
        Require(path.StartsWith(Path.GetFullPath(isolatedRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "all database mutations remain isolated");
        return path;
    }

    private static void Checkpoint(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        command.ExecuteNonQuery();
    }

    private static T PrepareWindow<T>(T window) where T : Window
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -20000;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        RegisterWindow(window);
        return window;
    }

    private static void RegisterWindow(Window window)
    {
        if (Windows.Contains(window)) return;
        Windows.Add(window);
        window.Closed += (_, _) => ClosedWindows.Add(window);
    }

    private static async Task ShowAsync(Window window)
    {
        window.Show();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Require(window.IsLoaded, "real WPF Loaded lifecycle entered");
    }

    private static async Task CloseAsync(Window window)
    {
        if (!ClosedWindows.Contains(window)) window.Close();
        await WaitUntilAsync(() => ClosedWindows.Contains(window), "real WPF Closed event");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed > Budget) throw new TimeoutException("Probe timed out: " + description);
            await Task.Delay(10);
        }
    }

    private static async Task RenderAsync(Window window, string filename)
    {
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        var path = Path.Combine(outputRoot, filename);
        using var file = File.Create(path);
        encoder.Save(file);
        Results.Add(new { check = "render", path, width, height });
    }

    private static T Get<T>(object target, string name) => (T)GetObject(target, name)!;
    private static object? GetObject(object target, string name)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        return target.GetType().GetField(name, flags) is { } field
            ? field.GetValue(target)
            : target.GetType().GetProperty(name, flags)!.GetValue(target);
    }
    private static object? Invoke(object target, string name, params object?[] arguments) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, arguments);
    private static Task InvokeTask(object target, string name) => (Task)Invoke(target, name)!;
    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("Probe failed: " + description);
    }
    private static void WriteReport(bool passed, string? error) =>
        ProbeReport.Write(outputRoot, "analysis", passed, error, Results);
}
