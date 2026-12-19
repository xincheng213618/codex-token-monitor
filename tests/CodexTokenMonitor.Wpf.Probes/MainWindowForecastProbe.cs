using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CodexTokenMonitor;

namespace CodexTokenMonitor.Wpf.Probes;

internal static partial class MainWindowProbe
{
    private static async Task CheckMainForecastAsync()
    {
        var root = Path.Combine(isolatedRoot, "main-forecast");
        var logs = Path.Combine(root, "logs");
        using var cacheScope = MonitorCachePaths.PushLocalAppDataRoot(root);
        using var logScope = UsageLogPaths.PushRoot(logs);
        Directory.CreateDirectory(logs);
        new CodexDataSharingSettings { AutoStart = false }.Save();
        var now = BeijingClock.Now;
        var last = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
        var range = new SelectedRange(BeijingClock.StartOfDay(last), last.AddTicks(1), "今日用量", "用量明细",
            RangeMode.Day, FollowsCurrent: true);
        var result = SeedForecastDay(range, last);
        var window = CreateWindow();
        try
        {
            var modules = Get<IReadOnlyDictionary<UsageSource, UsageSourceModule>>(window, "usageModules");
            var tabs = Get<TabControl>(window, "TrendViewTabs");
            var title = Get<TextBlock>(window, "TrendTitle");
            var unit = Get<TextBlock>(window, "TrendUnitText");
            var legend = Get<FrameworkElement>(window, "TrendForecastLegend");
            var note = Get<TextBlock>(window, "TrendForecastText");
            var timing = Get<TextBlock>(window, "TrendForecastTiming");
            var host = Get<Grid>(window, "TimelineHost");
            var trend = Get<WpfTokenTimelineControl>(window, "Timeline");
            var chart = Get<QuotaConsumptionTimelineChart>(window, "TrendForecastChart");
            var details = Get<TabControl>(window, "DetailsTabs");
            var card = Get<Border>(window, "DetailsCard");
            var grid = Get<DataGrid>(window, "BreakdownGrid");

            void Publish(UsageSource source, UsageQueryResult data)
            {
                var module = modules[source];
                Select(window, module, RangeMode.Day);
                module.PickerValue = range.Start.Date;
                Invoke(window, "UpdateRangeControls");
                module.StoreDisplay(range, data);
                Invoke(window, "ApplySummary", range, data, module);
            }

            void SwitchTrend(int index)
            {
                SetSuppressed(window, false);
                try { tabs.SelectedIndex = index; }
                finally { SetSuppressed(window, true); }
            }

            Publish(UsageSource.Codex, result);
            await DrainBindingsAsync(window);
            Require(host.Visibility == Visibility.Visible && tabs.Visibility == Visibility.Visible &&
                tabs.SelectedIndex == 0 && tabs.SelectedItem is TabItem { Header: "用量趋势" } &&
                title.Visibility == Visibility.Collapsed && trend.Visibility == Visibility.Visible &&
                chart.Visibility != Visibility.Visible && grid.Items.Count > 0, "Codex defaults to the existing usage trend");
            var rows = grid.ItemsSource;
            grid.SelectedIndex = 0;
            var selected = grid.SelectedItem;
            static Rect Bounds(FrameworkElement element) =>
                new(element.TranslatePoint(new Point(), Window.GetWindow(element)), element.RenderSize);
            var sizes = new[] { (Width: 1380, Height: 940), (Width: 1060, Height: 800) };
            var original = new Dictionary<int, (Rect Plot, Rect Details)>();
            var trendCard = Get<Border>(window, "UsageTrendPanel");
            var plotHeights = new List<object>();
            foreach (var (width, height) in sizes)
            {
                await RenderContentAsync(window, Path.Combine(outputRoot, $"main-trend-{width}.png"), width, () =>
                {
                    var detailTab = (TabItem)details.SelectedItem;
                    Require(trend.IsVisible && tabs.IsVisible && unit.IsVisible && !legend.IsVisible &&
                        Math.Abs(Bounds((TabItem)tabs.Items[0]).Left - Bounds(detailTab).Left) <= 1 &&
                        Bounds(tabs).Bottom <= Bounds(trend).Top + 1 && Bounds(tabs).Right <= Bounds(unit).Left,
                        "the upper-left trend selector aligns with the detail tabs and leaves the unit on the right");
                    Require(tabs.Items.Cast<TabItem>().All(item => item.Header is string &&
                            ReferenceEquals(item.Template, detailTab.Template) && item.Padding == detailTab.Padding) &&
                        (VisualTreeHelper.GetChild(tabs, 0) is not Border frame || frame.BorderThickness == default &&
                            frame.Background is null or SolidColorBrush { Color.A: 0 }),
                        "trend tabs use the same plain text as detail tabs without a surrounding frame");
                    var borders = trendCard.BorderThickness.Top + trendCard.BorderThickness.Bottom;
                    var overhead = trendCard.ActualHeight - trend.ActualHeight;
                    var plotGain = 10 + 28 + 10 + borders - overhead;
                    Require(tabs.Items.Cast<TabItem>().All(item => Math.Abs(item.ActualHeight - detailTab.ActualHeight) < 1) &&
                        Math.Abs(plotGain - 12) < 1, $"matching detail tabs should give the plot 12 DIP at {width}×{height}, got {plotGain}");
                    plotHeights.Add(new { width, height, tabHeight = ((TabItem)tabs.SelectedItem).ActualHeight,
                        detailTabHeight = detailTab.ActualHeight, cardHeight = trendCard.ActualHeight,
                        plotHeight = trend.ActualHeight, borders, overhead, plotGain });
                    original[width] = (Bounds(trend), Bounds(card));
                }, height);
            }

            SwitchTrend(1);
            // The last hour moved from 60% to 80% used. Another hour at that rate exhausts the week.
            var expected = $"预计 {last.AddHours(1):MM-dd HH:mm} 到 0%";
            for (var i = 0; i < 200 && !note.Text.Contains(expected); i++) await Task.Delay(50);
            Require(tabs.SelectedIndex == 1 && tabs.SelectedItem is TabItem { Header: "消耗时间线" } &&
                title.Visibility == Visibility.Collapsed && note.Text.Contains(expected) &&
                GetObject(chart, "forecastOverlay") is QuotaTimelineForecastOverlay { RatePerHour: 20m, RemainingPercent: 20m },
                $"the chart and header agree on '{expected}', got '{note.Text}'");
            foreach (var (width, height) in sizes)
            {
                await RenderContentAsync(window, Path.Combine(outputRoot, $"main-forecast-{width}.png"), width, () =>
                {
                    Require(chart.IsVisible && !trend.IsVisible && chart.RenderedPointCount > 1 &&
                        note.IsVisible && timing.IsVisible && timing.Text.Contains("本周期剩余 20%") &&
                        !unit.IsVisible && legend.IsVisible && Bounds(tabs).Right <= Bounds(note).Left &&
                        Bounds(note).Right <= Bounds(timing).Left && Bounds(timing).Right <= Bounds(legend).Left &&
                        Bounds(chart) == original[width].Plot, $"the forecast fits the original plot at {width}px");
                    Require(grid.IsVisible && details.SelectedIndex == 0 && Bounds(card) == original[width].Details &&
                        ReferenceEquals(rows, grid.ItemsSource) && ReferenceEquals(selected, grid.SelectedItem) &&
                        window.OwnedWindows.Count == 0, "the forecast preserves the lower detail table and its selection");
                }, height);
            }
            var summary = $"{note.Text} {timing.Text}";
            // Cycle navigation and rollover can replace the selected item without a selection event.
            var codex = (CodexUsageModule)modules[UsageSource.Codex];
            var reset = result.Quota!.Week!.ResetAtLocal!.Value;
            var current = new CodexQuotaCycle(reset.AddDays(-7), last, reset, 37, 80, true);
            var past = current with { PeriodEnd = last.AddMinutes(-10), IsCurrent = false };
            codex.Mode = RangeMode.Cycle;
            codex.QuotaCycles = [current, past];
            codex.SelectedCycle = past;
            Invoke(window, "UpdateRangeControls");
            for (var i = 0; i < 200 && !note.Text.Contains("历史周期"); i++) await Task.Delay(25);
            Require(note.Text.Contains("历史周期") && GetObject(chart, "forecastOverlay") is null,
                "history keeps only the observed curve");
            codex.SelectedCycle = current;
            Invoke(window, "UpdateRangeControls");
            for (var i = 0; i < 200 && !note.Text.Contains(expected); i++) await Task.Delay(25);
            Require(note.Text.Contains(expected), "returning to the current cycle restores its projection");

            SwitchTrend(0);
            await DrainBindingsAsync(window);
            Require(tabs.SelectedItem is TabItem { Header: "用量趋势" } && unit.Visibility == Visibility.Visible &&
                title.Visibility == Visibility.Collapsed && trend.Visibility == Visibility.Visible &&
                chart.Visibility != Visibility.Visible && note.Visibility != Visibility.Visible,
                "returning to the usage trend hides the forecast");
            SwitchTrend(1);
            Publish(UsageSource.Kimi, result with { Quota = null, QuotaSnapshots = [] });
            await DrainBindingsAsync(window);
            Require(host.Visibility == Visibility.Visible && tabs.Visibility != Visibility.Visible &&
                title.Visibility == Visibility.Visible && title.Text == "用量趋势" &&
                chart.Visibility != Visibility.Visible && trend.Visibility == Visibility.Visible,
                "Kimi keeps only its usage trend");
            Results.Add(new { check = "main-quota-forecast", summary, plotHeights, projectedRunout = true, samePlotBounds = true,
                detailsPreserved = true, trendRestored = true, historyHasNoForecast = true, hiddenOnKimi = true });
        }
        finally
        {
            await CloseWindowAsync(window);
        }
    }

    private static UsageQueryResult SeedForecastDay(SelectedRange range, DateTimeOffset last)
    {
        var reset = last.AddHours(4);
        decimal[] used = [12, 13, 14, 18, 20, 20, 22, 26, 29, 30, 32, 32, 35, 36, 40, 43, 43, 46, 49,
            50, 53, 54, 55, 59, 60, 61, 61, 63, 66, 68, 69, 69, 71, 73, 77, 78, 80];
        var snapshots = used.Select((percent, i) => new CodexQuotaSnapshot(last.AddMinutes((i + 1 - used.Length) * 5),
            "codex", "Codex", 10m + i, last.AddHours(1), percent, reset)).ToArray();
        var cache = QuotaSnapshotCacheStore.Load("CodexTokenMonitor");
        // The current week can span two cache days even when the display starts at midnight.
        foreach (var day in snapshots.GroupBy(s => DateOnly.FromDateTime(s.SnapshotLocal.Date)))
            cache.Put(day.Key, day.ToArray(), isComplete: false, scannedThroughLocal: day.Last().SnapshotLocal,
                propagateErrors: true);

        var today = snapshots.Where(s => s.SnapshotLocal >= range.Start).ToArray();
        var rows = today.Select((s, i) =>
        {
            var row = new TokenUsageBucket { StartLocal = s.SnapshotLocal };
            row.Add(new TokenUsageEvent(s.SnapshotLocal, 500_000 + i * 1000, 450_000, 10_000, 0, 510_000 + i * 1000,
                $"forecast:{i}", ModelId: "gpt-6.2-astra"));
            return row;
        }).ToArray();
        var summary = UsageSummaryBuilder.FromRows(range.Start, range.End, rows);
        var fiveHour = new CodexQuotaWindowEstimate("5h", snapshots[^1].FiveHourUsedPercent!.Value, 300,
            last.AddHours(-4), last, last.AddHours(1), summary, 46m, 100m, 42_000_000);
        var week = new CodexQuotaWindowEstimate("7d", used[^1], 10080, reset.AddDays(-7), last, reset,
            summary, 80m, 100m, 24_000_000);
        var quota = new CodexQuotaEstimate(last, "codex", "Codex", fiveHour, week);
        return new UsageQueryResult(summary, rows, TimeSpan.FromMinutes(45), quota, today);
    }
}
