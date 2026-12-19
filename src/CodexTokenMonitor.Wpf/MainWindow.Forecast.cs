using System.Windows;
using System.Windows.Controls;

namespace CodexTokenMonitor;

public partial class MainWindow
{
    private CancellationTokenSource? trendRequest;
    private QuotaTrendQuery? activeTrend;

    private void TrendViewTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TrendForecastChart is not null && ReferenceEquals(e.Source, TrendViewTabs))
            UpdateTrendView();
    }

    private void UpdateTrendView(bool refresh = true)
    {
        if (isClosed) return;
        var module = CurrentModule();
        var supported = module is CodexUsageModule or ZCodeUsageModule or GeminiUsageModule;
        var show = supported && TimelineHost.Visibility == Visibility.Visible && TrendViewTabs.SelectedIndex == 1;
        TrendViewTabs.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        TrendTitle.Visibility = supported ? Visibility.Collapsed : Visibility.Visible;
        TrendUnitText.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        Timeline.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        TrendForecastText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        var query = show ? CreateTrendQuery(module) : null;
        var samePeriod = query is not null && activeTrend?.CoversSamePeriod(query) == true;
        if (!refresh && samePeriod) return;
        trendRequest?.Cancel();
        if (query is null)
        {
            ShowTrendMessage(show ? "暂无周期额度，请先刷新额度" : "");
            return;
        }

        // Retain the plot during a refresh, but never across accounts, plans or periods.
        if (!samePeriod) ShowTrendMessage("正在读取额度记录…");
        activeTrend = query;
        _ = LoadTrendForecastAsync(query);
    }

    private QuotaTrendQuery? CreateTrendQuery(UsageSourceModule module)
    {
        var period = module.Mode == RangeMode.Cycle ? module.SelectedCycle : null;
        string? scope = null;
        if (module is ZCodeUsageModule zcode)
        {
            if (zcode.CurrentQuotaSnapshot is not { Plans.Count: > 0 } snapshot) return null;
            var plan = ResolveSelectedPlan(zcode, snapshot);
            if (plan.PrimaryBalance is not { } balance) return null;
            scope = ZCodeQuotaAnalysisSource.HistoryLimitId(plan, balance);
            period ??= ZCodeQuotaAnalysisSource.CurrentPeriod(snapshot, plan);
        }
        else if (module is GeminiUsageModule)
        {
            scope = geminiQuotaAccountId;
            period ??= module.QuotaCycles.FirstOrDefault(cycle => cycle.IsCurrent);
        }
        else if (module is CodexUsageModule codex)
        {
            if (period is null && codex.CurrentQuotaEstimate?.Week is { ResetAtLocal: { } reset } week)
                period = new(week.WindowStartLocal, week.WindowEndLocal, reset, 0, week.UsedPercent, true);
            period ??= module.QuotaCycles.FirstOrDefault(cycle => cycle.IsCurrent);
        }
        return period is null ? null : new QuotaTrendQuery(module.Source, period, scope);
    }

    private void ShowTrendMessage(string message)
    {
        activeTrend = null;
        TrendForecastChart.Visibility = TrendForecastLegend.Visibility = Visibility.Collapsed;
        TrendForecastText.Text = "";
        TrendForecastText.ToolTip = null;
        TrendForecastEmpty.Text = message;
        TrendForecastEmpty.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task LoadTrendForecastAsync(QuotaTrendQuery query)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(runtime.LifetimeToken);
        trendRequest = request;
        var token = request.Token;
        try
        {
            var (analysis, forecast) = await runtime.Run("消耗时间线", _ => Task.Run(() =>
            {
                using var diagnostics = CacheOperationDiagnostics.Begin();
                var data = query.Read(BeijingClock.Now, token);
                if (diagnostics.Warnings.Count > 0)
                    throw new System.IO.IOException("无法完整读取额度记录");
                return (data, QuotaForecastCalculator.ForecastObserved(data, BeijingClock.Now));
            }, token));
            token.ThrowIfCancellationRequested();
            if (analysis.Timeline.Count == 0)
            {
                ShowTrendMessage("本周期暂无额度记录");
                return;
            }

            TrendForecastEmpty.Visibility = Visibility.Collapsed;
            TrendForecastChart.Visibility = Visibility.Visible;
            TrendForecastChart.SetData(analysis);
            TrendForecastLegend.Visibility = Visibility.Collapsed;
            TrendForecastText.ToolTip = forecast.Reason;
            var last = analysis.Timeline[^1].TimestampLocal;
            var reset = forecast.TargetResetLocal;
            var remaining = forecast.CurrentRemainingPercent.GetValueOrDefault();
            var expires = last + QuotaForecastCalculator.StaleAfter;
            if (reset < expires) expires = reset;
            if (forecast.Current.RunoutAtLocal is { } depletion && depletion < expires) expires = depletion;
            var validFor = expires - BeijingClock.Now;
            if (forecast.Current.Status != QuotaForecastStatus.Ready ||
                forecast.Current.RatePerHour is not { } rate || remaining <= 0 || validFor <= TimeSpan.Zero)
            {
                TrendForecastText.Text = DescribeObservedTrend(forecast, last, remaining);
                return;
            }

            var overlay = new QuotaTimelineForecastOverlay(last, remaining, rate, reset, "近期实测节奏");
            TrendForecastChart.SetForecast(overlay);
            var first = analysis.Timeline[0].TimestampLocal;
            TrendForecastChart.SetVisibleRange(last - first > TimeSpan.FromHours(3) ? last.AddHours(-3) : first,
                overlay.RecentEnd());
            TrendForecastLegend.Visibility = Visibility.Visible;
            TrendForecastText.Text = forecast.Current.RunoutAtLocal is { } runout && runout <= reset
                ? $"预计 {runout:MM-dd HH:mm} 到 0%"
                : $"重置时预计剩余 {forecast.Current.RemainingAtResetPercent:0.#}%";
            TrendForecastTiming.Text = $"·   本周期剩余 {remaining:0.#}%   ·   {reset:MM-dd HH:mm} 重置（北京时间）";
            TrendForecastText.ToolTip = $"按 {forecast.StartLocal:MM-dd HH:mm} 至 {last:MM-dd HH:mm} 的实测节奏，每小时消耗 {rate:0.##} 个百分点，含空闲时间。";

            // The projection must expire even if automatic refresh is disabled.
            await Task.Delay(validFor, token);
            token.ThrowIfCancellationRequested();
            TrendForecastChart.SetForecast(null);
            TrendForecastChart.ResetVisibleRange();
            TrendForecastLegend.Visibility = Visibility.Collapsed;
            TrendForecastText.Text = DescribeObservedTrend(forecast, last, remaining);
            TrendForecastText.ToolTip = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            System.Diagnostics.Trace.TraceWarning($"消耗时间线读取失败 {ex}");
            ShowTrendMessage("额度记录读取失败，请刷新后重试");
        }
        finally
        {
            if (ReferenceEquals(trendRequest, request)) trendRequest = null;
        }
    }

    private static string DescribeObservedTrend(QuotaForecastResult forecast, DateTimeOffset last, decimal remaining)
    {
        var reason = forecast.Status switch
        {
            QuotaForecastStatus.HistoricalPeriod => "历史周期，仅展示实测记录",
            _ when forecast.TargetResetLocal <= BeijingClock.Now => "本周期已结束",
            _ when remaining == 0 => "额度已用完",
            QuotaForecastStatus.InsufficientSamples => "至少需要两次实测，间隔不少于 5 分钟",
            QuotaForecastStatus.NoQuotaDrop => "未观测到额度下降，暂无法预测",
            QuotaForecastStatus.Ready when forecast.Current.RunoutAtLocal <= BeijingClock.Now => "已过预计用完时间，请刷新确认",
            QuotaForecastStatus.StaleSamples or QuotaForecastStatus.Ready => "额度记录已过期，刷新后再预测",
            _ => "暂无法预测"
        };
        return $"{last:MM-dd HH:mm} 实测剩余 {remaining:0.#}%   ·   {reason}";
    }
}
