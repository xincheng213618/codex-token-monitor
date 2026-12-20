using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using CodexTokenMonitor;

namespace CodexTokenMonitor.Wpf.Probes;

internal static partial class MainWindowProbe
{
    private static readonly Dictionary<string, string> SourceFixtureHashes = new(StringComparer.OrdinalIgnoreCase);
    private static async Task CheckStatusSpeedAsync(MainWindow window, IReadOnlyDictionary<UsageSource, UsageSourceModule> modules,
        AgentSpeedStatusMonitor status, SemaphoreSlim gate)
    {
        var root = Path.Combine(UsageLogPaths.GetOverrideRoot(UsageSource.Codex)!, "sessions"); Directory.CreateDirectory(root);
        var path = Path.Combine(root, "status-speed.jsonl"); var now = BeijingClock.Now;
        string Line(DateTimeOffset time, string type, object payload) => JsonSerializer.Serialize(new { timestamp = time, type, payload }) + "\n";
        string Response(string id, DateTimeOffset end) => Line(end.AddSeconds(-4), "event_msg", new { type = "task_started" }) +
            Line(end, "token_usage_record", new { response_id = id, usage = new { input_tokens = 900, output_tokens = 400 } });
        File.WriteAllText(path, Line(now.AddSeconds(-15), "session_meta", new { id = "status-speed" }) +
            Line(now.AddSeconds(-14), "turn_context", new { model = "speed-fixture" }) + Response("r1", now.AddSeconds(-5)));
        Select(window, modules[UsageSource.Codex], RangeMode.Day);
        await gate.WaitAsync();
        try
        {
            Invoke(window, "StartSpeedStatus");
            await Wait(() => status.LastSnapshot?.Requests == 1 && !status.IsReading, "default-page footer sampling bypasses usage gate");
        }
        finally { gate.Release(); }
        Require(window.UsageAnalysisTab.IsSelected && status.IsActive && window.RealtimeDataHost.Content is null,
            "default usage page samples the footer without creating chart or session view");
        Require(status.LastSnapshot is { HasDetails: false, History.Count: 0, Agents.Count: 0, Models.Count: 0 },
            "footer sampling skips chart, session-tree and model-table calculations");
        window.RealtimeDataTab.IsSelected = true;
        var realtime = window.RealtimeDataHost.Content as RealtimeDataView
            ?? throw new InvalidOperationException("Selecting live data did not open the live view.");
        await Wait(() => realtime.LastSnapshot is { HasDetails: true, Requests: 1 } && !status.IsReading,
            "selecting live data computes a detailed snapshot even when automatic refresh is paused");
        Require(status.IsActive && realtime.LastSnapshot?.Requests == 1 && window.RealtimeSpeedText.Text.StartsWith("实时并行速度 "),
            "live-page sample updates the pure view and footer");
        window.AutoRefreshBox.IsChecked = true;
        File.AppendAllText(path, Response("r2", now.AddSeconds(-1)));
        await Wait(() => status.LastSnapshot?.Requests == 2 && !status.IsReading, "live timer reads appended usage");
        window.AutoRefreshBox.IsChecked = false;
        File.AppendAllText(path, Response("r3", BeijingClock.Now.AddMilliseconds(-100)));
        await Task.Delay(1200); Require(status.LastSnapshot?.Requests == 2 && !status.IsAutoRefreshing, "checkbox pauses live sampling");
        await status.RefreshAsync(); Require(status.LastSnapshot?.Requests == 3, "manual sampling works on paused live page");
        window.UsageAnalysisTab.IsSelected = true;
        var hiddenViewSnapshot = realtime.LastSnapshot;
        window.AutoRefreshBox.IsChecked = true;
        File.AppendAllText(path, Response("r4", BeijingClock.Now.AddMilliseconds(-100)));
        SourceFixtureHashes[path] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        await Wait(() => status.LastSnapshot?.Requests == 4 && !status.IsReading, "footer continues sampling the new request on the usage page");
        var firstHiddenSample = status.LastSnapshot!;
        Require(firstHiddenSample.Live > 0 && window.RealtimeSpeedText.Text.EndsWith($"{firstHiddenSample.Live:N1} tok/s"),
            "lightweight sampling publishes the current nonzero speed to the footer");
        await Wait(() => status.LastSnapshot!.Now > firstHiddenSample.Now && !status.IsReading, "footer continues automatic sampling while the chart page is hidden");
        Require(status.IsActive && status.IsAutoRefreshing && ReferenceEquals(hiddenViewSnapshot, realtime.LastSnapshot),
            "hidden chart and sessions retain their snapshot while the footer advances");
        Require(status.LastSnapshot is { HasDetails: false, History.Count: 0, Agents.Count: 0, Models.Count: 0 },
            "leaving live data also stops generating the hidden presentation data");
        Select(window, modules[UsageSource.ClaudeCode], RangeMode.Day);
        await Wait(() => status.LastSnapshot?.Requests == 0 && !status.IsReading, "hidden-page source change updates the footer");
        Require(ReferenceEquals(hiddenViewSnapshot, realtime.LastSnapshot), "hidden source change does not clear or redraw the realtime view");
        window.RealtimeDataTab.IsSelected = true;
        await Wait(() => realtime.LastSnapshot is { HasDetails: true, Requests: 0 } && !status.IsReading,
            "returning to live data computes current detail instead of applying a footer-only snapshot");
        Select(window, modules[UsageSource.Codex], RangeMode.Day);
        await Wait(() => status.LastSnapshot?.Requests == 4 && realtime.LastSnapshot?.Requests == 4 && !status.IsReading, "visible source return restores native data");
        window.AutoRefreshBox.IsChecked = false;
        Results.Add(new { check = "status-speed-refresh" });

        Select(window, modules[UsageSource.ClaudeCode], RangeMode.Day);
        await Wait(() => status.LastSnapshot?.Requests == 0 && realtime.LastSnapshot?.Requests == 0 && !status.IsReading, "empty source clears the live view");
        Select(window, modules[UsageSource.Codex], RangeMode.Day);
        await Wait(() => status.LastSnapshot?.Requests == 4 && realtime.LastSnapshot?.Requests == 4 && !status.IsReading, "source return restores native data");
        window.UsageAnalysisTab.IsSelected = true;
        new WindowInteropHelper(window).EnsureHandle();
        AgentSpeedWindow? popup = null;
        try
        {
            window.SpeedAnalysisButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            popup = window.OwnedWindows.OfType<AgentSpeedWindow>().Single();
            popup.Left = popup.Top = -20000; popup.ShowInTaskbar = false;
            var analysis = popup.View;
            await popup.RefreshAsync();
            await Wait(() => popup.LastSnapshot?.Requests == 4, "analysis window contains all four native requests");
            Require(analysis.ModelGrid.Items.Count == 1 && analysis.AgentGrid.Items.Count > 0, "model and session details live inside analysis window");
            window.SpeedAnalysisButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(window.OwnedWindows.OfType<AgentSpeedWindow>().Single() == popup,
                "repeated toolbar command activates the existing analysis window");
            analysis.ShowHistory();
            var history = analysis.HistoryView!;
            await history.IndexAsync().WaitAsync(TimeSpan.FromSeconds(15)); await history.RefreshRowsAsync();
            Require(history.VisibleRows.Sum(row => row.Requests) == 4 && history.IsVisible, "history remains within analysis window");
            Require(window.OwnedWindows.Cast<Window>().OfType<AgentSpeedWindow>().Count() == 1 && popup.OwnedWindows.Count == 0,
                "history does not open another window");
            analysis.ReturnToLive();
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            Require(!history.IsVisible && analysis.ModelGrid.IsVisible, "return action restores full live analysis");
            var beforeClose = popup.LastSnapshot; var pendingRead = popup.RefreshAsync();
            popup.Close();
            await pendingRead.WaitAsync(TimeSpan.FromSeconds(10));
            await popup.Completion.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(10));
            Require(ReferenceEquals(beforeClose, popup.LastSnapshot) && !window.OwnedWindows.OfType<AgentSpeedWindow>().Any(),
                "closed speed window drains without late publication");
            Results.Add(new { check = "speed-analysis-history", persistedRequests = 4, insideAnalysisWindow = true, returnToLive = true,
                workerDrained = true, latePublication = false });
        }
        finally
        {
            if (popup is not null)
            {
                popup.Close();
                await popup.Completion.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        CheckModelBreakdown(window, modules[UsageSource.Codex]);

        static async Task Wait(Func<bool> predicate, string message)
        {
            var watch = Stopwatch.StartNew();
            while (!predicate()) { if (watch.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException(message); await Task.Delay(20); }
        }
    }

    private static void CheckModelBreakdown(MainWindow window, UsageSourceModule module)
    {
        var usageTab = window.UsageAnalysisTab;
        var modelTab = window.ModelBreakdownTab;
        var modelHost = window.ModelBreakdownHost;
        var hasOriginalDisplay = module.TryGetDisplay(out var previousRange, out var previousResult);
        try
        {
            var range = new SelectedRange(SeedDay, SeedDay.AddDays(1), "模型占比样本", "样本明细", RangeMode.Day);
            var timestamp = SeedDay.AddHours(11);
            var sol = new TokenUsageEvent(timestamp, 6_000_000, 5_800_000, 100_000, 0, 6_100_000, ModelId: "gpt-6.2-sol");
            var astra = new TokenUsageEvent(timestamp.AddMinutes(1), 3_000_000, 2_900_000, 100_000, 0, 3_100_000, ModelId: "gpt-6.2-astra");
            var unknown = new TokenUsageEvent(timestamp.AddMinutes(2), 800_000, 0, 0, 0, 800_000);
            Publish(range, sol, astra, unknown);
            modelTab.IsSelected = true;
            var view = (ModelUsageBreakdownView)modelHost.Content;
            var grid = view.ModelGrid;
            var tokenStrip = view.TokenShareStrip;
            var costStrip = view.CostShareStrip;
            Require(grid.Items.Count == 3 && Segments(tokenStrip).Length == 3 && Segments(costStrip).Length == 2,
                "unattributed tokens remain in the token mix, while the cost mix contains priced models");
            Require(ShowsShare(Segment(tokenStrip, "gpt-6.2-sol"), 0.61) &&
                    ShowsShare(Segment(tokenStrip, "gpt-6.2-astra"), 0.31),
                "model token shares include unattributed tokens in the 10M total");
            Require(ShowsShare(Segment(costStrip, "gpt-6.2-astra"), 5.96 / 7.94) &&
                    ShowsShare(Segment(costStrip, "gpt-6.2-sol"), 1.98 / 7.94),
                "cost shares use each model's cache and output prices");

            var laterRange = range with { Start = range.Start.AddHours(1), Title = "模型占比更新样本" };
            Publish(laterRange, sol);
            Require(grid.Items.Count == 1 && Segments(tokenStrip).Length == 1 && Segments(costStrip).Length == 1 &&
                string.Equals(Segments(tokenStrip)[0].Tag as string, "gpt-6.2-sol", StringComparison.Ordinal),
                "a subsequent result replaces the selected range's model mix");
            Results.Add(new { check = "model-breakdown" });
        }
        finally
        {
            usageTab.IsSelected = true;
            if (hasOriginalDisplay)
            {
                module.StoreDisplay(previousRange, previousResult);
                Invoke(window, "ApplySummary", previousRange, previousResult, module);
            }
            else
            {
                module.ClearDisplay();
                Invoke(window, "ApplyEmptyModuleState", module);
            }
        }

        void Publish(SelectedRange range, params TokenUsageEvent[] events)
        {
            var summary = new TokenUsageSummary { StartLocal = range.Start, EndLocal = range.End };
            foreach (var item in events) summary.Add(item);
            var result = new UsageQueryResult(summary, new[] { summary }, TimeSpan.Zero, null, []);
            module.StoreDisplay(range, result);
            Invoke(window, "ApplySummary", range, result, module);
        }

        static bool ShowsShare(Border segment, double share) =>
            segment.ToolTip is string label && label.Contains($"{share * 100:0.0}%", StringComparison.Ordinal);
        static Border[] Segments(Grid strip) => strip.Children.OfType<Border>().ToArray();
        static Border Segment(Grid strip, string modelId) => Segments(strip)
            .Single(item => string.Equals(item.Tag as string, modelId, StringComparison.Ordinal));
    }
}
