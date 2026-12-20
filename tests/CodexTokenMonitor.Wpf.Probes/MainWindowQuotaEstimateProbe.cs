using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace CodexTokenMonitor.Wpf.Probes;

internal static partial class MainWindowProbe
{
    private static async Task CheckQuotaEstimateOpeningAsync(MainWindow window, CodexUsageModule module, SemaphoreSlim gate)
    {
        var previousQuota = module.CurrentQuotaEstimate;
        var previousPeriods = module.QuotaCycles;
        var now = BeijingClock.Now;
        var start = now.AddDays(-2);
        var week = new CodexQuotaWindowEstimate("7d", 20, 10080, start, now, start.AddDays(7),
            new TokenUsageSummary { StartLocal = start, EndLocal = now }, 0, null, null);
        module.CurrentQuotaEstimate = new(now, "codex", "Codex", null, week);
        module.QuotaCycles = Array.Empty<CodexQuotaCycle>();
        // Create only a native owner handle; keep the main Loaded lifecycle and
        // its startup network requests out of this isolated regression suite.
        new WindowInteropHelper(window).EnsureHandle();
        QuotaEstimateWindow? estimate = null;
        await gate.WaitAsync();
        try
        {
            var timer = Stopwatch.StartNew();
            window.QuotaEstimateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            estimate = window.OwnedWindows.Cast<Window>().OfType<QuotaEstimateWindow>().SingleOrDefault();
            Require(estimate is not null, "quota estimate opens immediately while the main I/O gate is held");
            var openMilliseconds = timer.Elapsed.TotalMilliseconds;
            estimate!.Left = estimate.Top = -20000;
            estimate.ShowInTaskbar = false;
            await estimate.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            while (estimate.LoadingProgress.IsVisible)
            {
                Require(timer.Elapsed < TimeSpan.FromSeconds(20), "quota estimate finishes behind the busy main gate");
                await Task.Delay(10);
            }
            Require(estimate.WeekValue.Text.Contains("80", StringComparison.Ordinal) && estimate.WeeklyGrid.Items.Count > 0,
                "quota estimate publishes its result behind the busy main gate");
            Results.Add(new { check = "quota-estimate-opens-behind-busy-gate", openMilliseconds,
                loadMilliseconds = timer.Elapsed.TotalMilliseconds, mainGateHeld = true });
        }
        finally
        {
            estimate?.Close();
            gate.Release();
            module.CurrentQuotaEstimate = previousQuota;
            module.QuotaCycles = previousPeriods;
        }
    }
}
