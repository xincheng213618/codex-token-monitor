using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace CodexTokenMonitor;

internal partial class GeminiQuotaWindow : Window
{
    private const string MissingAccountDetail = "登录 Antigravity 后会自动同步额度。";
    private const string WaitingForQuotaDetail = "等待 Antigravity CLI 自动同步";
    private const string ManagedQuotaDetail = "额度按账号保存，本机 Token 尚未区分账号。";
    private const string ManualEstimatePrompt = "输入两个剩余百分比后估算当前周期满额。";

    private readonly Func<GeminiActivitySnapshot?> activity;
    private readonly Func<IReadOnlyList<ClaudeQuotaReading>> readings;
    private readonly Func<Task> refreshQuota;
    private readonly Func<string?>? quotaStatus;
    private readonly Func<(string? AccountId, string? Email)>? quotaAccount;
    private readonly Func<bool>? cliInstallRequired;
    private readonly MonitorRuntime? runtime;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? historyLoad;
    private string? historyAccountId;
    private DateTimeOffset? historyWeekObservation;
    private bool isManualEstimating;
    private bool closed;

    internal IReadOnlyList<GeminiQuotaCycleUsage> Cycles { get; private set; } = [];
    internal GeminiQuotaCycleUsage? OpenCycle { get; private set; }
    internal string? OpenCycleAccountId { get; private set; }
    internal Func<Task>? QueryQuotaOnAccountChange { get; init; }
    internal Func<Window, Button, Task>? InstallCli { get; init; }

    public GeminiQuotaWindow(
        Func<GeminiActivitySnapshot?> activity,
        Func<IReadOnlyList<ClaudeQuotaReading>> readings,
        Func<Task> refreshQuota,
        MonitorRuntime? runtime = null,
        Func<string?>? quotaStatus = null,
        Func<(string? AccountId, string? Email)>? quotaAccount = null,
        Func<bool>? cliInstallRequired = null)
    {
        InitializeComponent();
        this.activity = activity;
        this.readings = readings;
        this.refreshQuota = refreshQuota;
        this.quotaStatus = quotaStatus;
        this.quotaAccount = quotaAccount;
        this.cliInstallRequired = cliInstallRequired;
        this.runtime = runtime;

        CycleHistoryGrid.SelectionChanged += (_, _) => UpdateQuotaAnalysisButtons();
        if (quotaAccount?.Invoke() is { } account)
        {
            historyAccountId = account.AccountId;
            SetCurrentAccountText(account.Email);
        }
        PrefillEstimate();
        timer.Tick += async (_, _) => await RefreshViewAsync();
        Loaded += async (_, _) =>
        {
            timer.Start();
            await Task.WhenAll(LoadHistoryAsync(), RefreshSharedQuotaAsync());
        };
        Closed += (_, _) =>
        {
            closed = true;
            timer.Stop();
            historyLoad?.Cancel();
        };
        Refresh();
    }

    private void PrefillEstimate()
    {
        if (historyAccountId is not null) return;
        if (CurrentCliWindow(activity()?.WeekWindow)?.ReportedUsedPercent is not { } used || used <= 0) return;
        ManualFromBox.Value = 100m;
        ManualToBox.Value = Math.Round((decimal)Math.Clamp(100 - used, 0, 100), 0);
    }

    private async void InstallCli_Click(object sender, RoutedEventArgs e)
    {
        if (InstallCli is null) return;
        await InstallCli(this, InstallCliButton);
        await RefreshViewAsync();
    }

    private async void ManageAccounts_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new GeminiAccountsWindow { Owner = this, InstallCli = InstallCli };
        dialog.CurrentAccountChanged += async (_, _) => await RefreshSharedQuotaAsync(query: QueryQuotaOnAccountChange);
        dialog.ShowDialog();
        ManageAccountsButton.IsEnabled = false;
        try
        {
            await RefreshSharedQuotaAsync(reloadHistory: true);
        }
        finally
        {
            ManageAccountsButton.IsEnabled = true;
        }
    }

    private async Task RefreshSharedQuotaAsync(bool reloadHistory = false, Func<Task>? query = null)
    {
        try
        {
            await (query ?? refreshQuota)();
            await RefreshViewAsync(reloadHistory);
        }
        catch (OperationCanceledException) when (closed || runtime?.IsStopping == true) { }
        catch (Exception)
        {
            if (!closed) QuotaStatusText.Text = "Antigravity CLI 额度暂未同步，等待下次任务结束。";
        }
    }

    private async Task RefreshViewAsync(bool reloadHistory = false)
    {
        if (closed) return;
        var accountChanged = false;
        if (quotaAccount?.Invoke() is { } account)
        {
            SetCurrentAccountText(account.Email);
            accountChanged = account.AccountId != historyAccountId;
            if (accountChanged) ResetHistoryAccount(account.AccountId);
        }

        Refresh();
        if (reloadHistory || accountChanged || historyWeekObservation != CurrentWeekObservation())
        {
            await LoadHistoryAsync(replace: reloadHistory || accountChanged);
        }
    }

    private void ResetHistoryAccount(string? accountId)
    {
        historyLoad?.Cancel();
        historyLoad = null;
        historyAccountId = accountId;
        historyWeekObservation = null;
        Cycles = [];
        CycleHistoryGrid.ItemsSource = null;
        HistoryCountText.Text = "";
        ResetEstimateInputs();
        UpdateQuotaAnalysisButtons();
    }

    private void SetCurrentAccountText(string? email) => CurrentAccountText.Text = string.IsNullOrWhiteSpace(email)
        ? "暂未识别 Antigravity 登录账号"
        : $"Antigravity 当前账号 · {email}";

    private DateTimeOffset? CurrentWeekObservation() => CurrentCliWindow(activity()?.WeekWindow)?.ObservedLocal;

    private static GeminiQuotaWindowUsage? CurrentCliWindow(GeminiQuotaWindowUsage? window) =>
        window?.ReadingSource == ClaudeQuotaReadingSource.Official ? window : null;

    private void ResetEstimateInputs()
    {
        ManualFromBox.Value = 100m;
        ManualToBox.Value = 73m;
        ManualResultText.Text = historyAccountId is null ? ManualEstimatePrompt : ManagedQuotaDetail;
        ManualResultText.ToolTip = null;
    }

    internal static string InstallStatuslineScript()
    {
        using var resource = typeof(GeminiQuotaWindow).Assembly.GetManifestResourceStream("CodexTokenMonitor.GeminiStatusline.ps1")
            ?? throw new IOException("程序缺少 agy statusLine 脚本。");
        var directory = Path.Combine(MonitorCachePaths.LocalAppData, GeminiUsageReader.CacheFolder);
        Directory.CreateDirectory(directory);
        var scriptPath = Path.Combine(directory, "gemini-statusline.ps1");
        var temporary = Path.Combine(directory, $"gemini-statusline-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var target = File.Create(temporary)) resource.CopyTo(target);
            File.Move(temporary, scriptPath, overwrite: true);
            return scriptPath;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async void ManualEstimateButton_Click(object sender, RoutedEventArgs e)
    {
        if (isManualEstimating || historyLoad is not null || historyAccountId is not null) return;
        var snapshot = activity();
        isManualEstimating = true;
        ManualEstimateButton.IsEnabled = false;
        try
        {
            var fromRem = ManualFromBox.Value ?? 100m;
            var toRem = ManualToBox.Value ?? 73m;
            var currentWeek = snapshot?.WeekWindow;
            var knownCycles = Cycles;
            var summary = await Task.Run(() =>
                GeminiManualWeekEstimator.Build(currentWeek, knownCycles, fromRem, toRem));
            if (historyAccountId is null)
            {
                ManualResultText.Text = summary;
                ManualResultText.ToolTip = summary;
            }
        }
        catch (Exception ex)
        {
            if (historyAccountId is null) ManualResultText.Text = $"区间估算失败：{ex.Message}";
        }
        finally
        {
            isManualEstimating = false;
            UpdateQuotaAnalysisButtons();
        }
    }

    private async void RefreshHistory_Click(object sender, RoutedEventArgs e) => await LoadHistoryAsync();

    private async Task LoadHistoryAsync(bool replace = false)
    {
        if (!replace && historyLoad is not null) return;
        historyLoad?.Cancel();
        using var cancellation = new CancellationTokenSource();
        historyLoad = cancellation;
        UpdateQuotaAnalysisButtons();
        var selectedStart = (CycleHistoryGrid.SelectedItem as CycleRow)?.Cycle.Start;
        RefreshHistoryButton.IsEnabled = false;
        LoadingProgress.Visibility = Visibility.Visible;
        CycleHistoryStatus.Text = "正在读取本机历史周期…";
        try
        {
            var now = BeijingClock.Now;
            var accountId = historyAccountId;
            var weekObservation = CurrentWeekObservation();
            var cycles = await Task.Run(() =>
            {
                using var scope = GeminiQuotaStorage.UseAccount(accountId);
                return GeminiQuotaCycleHistory.Read(now, cancellation.Token);
            }, cancellation.Token);
            if (cancellation.IsCancellationRequested || historyAccountId != accountId) return;

            historyWeekObservation = weekObservation;
            Cycles = cycles;
            var rows = cycles.Select(cycle => new CycleRow(cycle, now)).ToArray();
            CycleHistoryGrid.ItemsSource = rows;
            CycleHistoryGrid.SelectedItem = rows.FirstOrDefault(row => row.Cycle.Start == selectedStart) ?? rows.FirstOrDefault();
            HistoryCountText.Text = $"{rows.Length:N0} 个周期";
            HistoryEmptyText.Text = accountId == GeminiAccountService.UnavailableQuotaAccountId
                ? MissingAccountDetail
                : "取得含重置时间的 7d 额度后，即可查看周期和提前重置记录。";
            if (accountId is not null)
            {
                ManualResultText.Text = ManagedQuotaDetail;
                CycleHistoryStatus.Text = ManagedQuotaDetail;
            }
            else
            {
                CycleHistoryStatus.Text = rows.Length == 0
                    ? "暂无历史周期 · CLI 读数会自动记录"
                    : $"已加载 {rows.Length:N0}/{rows.Length:N0} 个历史周期 · 支持提前重置自动切分，双击或点「分析所选周期」查看详情";
            }
            Refresh();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!cancellation.IsCancellationRequested)
                CycleHistoryStatus.Text = $"历史读取失败 · {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(historyLoad, cancellation))
            {
                historyLoad = null;
                if (!cancellation.IsCancellationRequested)
                {
                    UpdateQuotaAnalysisButtons();
                    RefreshHistoryButton.IsEnabled = true;
                    LoadingProgress.Visibility = Visibility.Collapsed;
                }
            }
        }
    }

    private void UpdateQuotaAnalysisButtons()
    {
        var canAnalyze = historyAccountId is null && historyLoad is null;
        var hasSelection = CycleHistoryGrid.SelectedItem is CycleRow;
        ManualEstimateButton.IsEnabled = canAnalyze && !isManualEstimating;
        QuotaCurveButton.IsEnabled = canAnalyze && Cycles.Count > 0;
        AnalyzeCycleButton.IsEnabled = canAnalyze && hasSelection;
        AnalyzeCycleMenuItem.IsEnabled = canAnalyze && hasSelection;
        OpenCycleButton.IsEnabled = hasSelection;
    }

    private void CycleHistoryGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var current = e.OriginalSource as DependencyObject;
        while (current is not null and not DataGridRow)
        {
            current = VisualTreeHelper.GetParent(current);
        }

        if (current is DataGridRow row)
        {
            row.IsSelected = true;
            row.Focus();
        }
    }

    private void CycleHistoryGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CycleHistoryGrid.SelectedItem is CycleRow)
        {
            AnalyzeSelectedCycle();
        }
    }

    private void AnalyzeCycle_Click(object sender, RoutedEventArgs e) => AnalyzeSelectedCycle();

    private void AnalyzeSelectedCycle()
    {
        if (historyAccountId is not null || CycleHistoryGrid.SelectedItem is not CycleRow row) return;
        var period = row.Cycle.ToCodexCycle();
        var prev = Cycles
            .Where(c => c.Start < row.Cycle.Start)
            .OrderByDescending(c => c.Start)
            .FirstOrDefault()
            ?.ToCodexCycle();
        var window = new QuotaCycleAnalysisWindow(
            period,
            currentWeek: null,
            previousPeriod: prev,
            runtime: runtime,
            analysisSource: new GeminiQuotaAnalysisSource(),
            cycleTitle: "Gemini 7d 周期",
            priceGroup: PricePresetGroups.Gemini)
        {
            Owner = this
        };
        window.Show();
        CycleHistoryStatus.Text = $"已打开周期分析：{row.Period}";
    }

    private void QuotaCurveButton_Click(object sender, RoutedEventArgs e)
    {
        if (historyAccountId is not null) return;
        var knownCycles = Cycles;
        var window = new QuotaCostCurveWindow(
            token => GeminiQuotaCostCurveBuilder.Build(knownCycles, cancellationToken: token),
            "Gemini 额度费用曲线",
            runtime: runtime)
        {
            Owner = this
        };
        window.Show();
    }

    private async void OpenCycle_Click(object sender, RoutedEventArgs e)
    {
        if (CycleHistoryGrid.SelectedItem is not CycleRow row) return;
        var displayedAccountId = historyAccountId;
        try
        {
            var currentAccountId = quotaAccount is null ? displayedAccountId :
                (await Task.Run(GeminiAccountService.Instance.ReadQuotaSession)).AccountId;
            if (!IsVisible || !ReferenceEquals(CycleHistoryGrid.SelectedItem, row)) return;
            if (displayedAccountId != currentAccountId)
            {
                await RefreshSharedQuotaAsync(reloadHistory: true);
                CycleHistoryStatus.Text = "Antigravity 账号已更改，请重新选择周期。";
                return;
            }

            OpenCycle = row.Cycle;
            OpenCycleAccountId = displayedAccountId;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            CycleHistoryStatus.Text = $"打开周期失败：{ex.Message}";
        }
    }

    private void Refresh()
    {
        var snapshot = activity();
        var samples = readings();
        var accountScoped = historyAccountId is not null;
        var fiveHour = CurrentCliWindow(snapshot?.FiveHourWindow);
        var week = CurrentCliWindow(snapshot?.WeekWindow);
        var status = quotaStatus?.Invoke();
        var needsCli = cliInstallRequired?.Invoke() == true;
        InstallCliButton.Visibility = needsCli ? Visibility.Visible : Visibility.Collapsed;
        QuotaStatusText.Text = needsCli
            ? $"{GeminiCliInstallFeedback.MissingCli}。点击安装后会检查版本并自动同步额度。"
            : status ?? (fiveHour is not null && week is not null ? "Antigravity CLI 自动同步" : WaitingForQuotaDetail);
        ApplyCard(ClaudeQuotaWindowKind.FiveHour, fiveHour, samples,
            FiveHourTotalValue, FiveHourSourceTag, FiveHourQuotaDetail, FiveHourSampleDetail, accountScoped, status);
        ApplyCard(ClaudeQuotaWindowKind.Week, week, samples,
            WeekTotalValue, WeekSourceTag, WeekQuotaDetail, WeekSampleDetail, accountScoped, status);
    }

    private static void ApplyCard(
        ClaudeQuotaWindowKind kind,
        GeminiQuotaWindowUsage? window,
        IReadOnlyList<ClaudeQuotaReading> samples,
        TextBlock mainValue,
        TextBlock sourceTag,
        TextBlock quotaDetail,
        TextBlock sampleDetail,
        bool accountScoped,
        string? status)
    {
        var reference = accountScoped ? null : GeminiQuotaReferenceCalculator.Estimate(kind, window, samples);
        if (window?.ReportedUsedPercent is { } percent)
        {
            var remaining = Math.Max(0, 100 - percent);
            mainValue.Text = $"{remaining:0.#}%";
            sourceTag.Text = status is null ? window.ReadingLabel : "CLI 缓存";

            var windowCost = GeminiQuotaEstimator.UsdCost(window.GeminiUsage);
            var fullLine = reference is { TotalCostUsd: > 0 }
                ? $"满额 100% ≈ {ClaudeQuotaWindow.FormatUsd(reference.TotalCostUsd)}（≈ {UsageDisplayFormatting.TokenAdaptive(reference.TotalTokens)} Token）"
                : "等待本机 Token 记录以折算满额";

            if (accountScoped)
            {
                quotaDetail.Text = $"已用 {percent:0.#}%";
            }
            else if (kind == ClaudeQuotaWindowKind.Week)
            {
                var now = BeijingClock.Now;
                var effectiveEnd = now < window.ResetLocal ? now : window.ResetLocal;
                var tempCycle = new CodexQuotaCycle(window.StartLocal, effectiveEnd, window.ResetLocal, 1, (decimal)percent, true);
                var pace = QuotaPaceAnalyzer.FormatWeeklyCycle(
                    tempCycle,
                    (decimal)percent,
                    windowCost,
                    reference?.TotalCostUsd,
                    FormatMoney);
                quotaDetail.Text = $"标准 API 等价 ${windowCost:N2} · 已用 {percent:0.#}% / 应 {pace.ExpectedText}（{pace.RhythmText}）\n{fullLine}";
            }
            else
            {
                quotaDetail.Text = $"标准 API 等价 ${windowCost:N2} · 已用 {percent:0.#}%\n{fullLine}";
            }

            sampleDetail.Text = $"{window.StartLocal:MM-dd HH:mm}-{window.ResetLabel} 重置 · 读数 {window.ObservedLocal:MM-dd HH:mm}";
            return;
        }

        mainValue.Text = "未获取";
        sourceTag.Text = reference is not null ? "历史参考" : "";
        if (accountScoped)
        {
            quotaDetail.Text = status ?? "CLI 暂无此项额度";
            sampleDetail.Text = "";
        }
        else if (window is not null && window.GeminiUsage.Events > 0)
        {
            var windowCost = GeminiQuotaEstimator.UsdCost(window.GeminiUsage);
            quotaDetail.Text = $"当前窗口已耗 ${windowCost:N2}（{UsageDisplayFormatting.TokenAdaptive(window.GeminiUsage.TotalTokens)} Token）\n" +
                (reference is { TotalCostUsd: > 0 }
                    ? $"历史满额参考 ≈ {ClaudeQuotaWindow.FormatUsd(reference.TotalCostUsd)}（≈ {UsageDisplayFormatting.TokenAdaptive(reference.TotalTokens)} Token）"
                    : "获取 Antigravity 剩余百分比后可反推满额");
            sampleDetail.Text = $"推断 {window.ResetLocal:MM-dd HH:mm} 重置 · 尚未取得官方剩余%";
        }
        else
        {
            quotaDetail.Text = reference is { TotalCostUsd: > 0 }
                ? $"历史满额参考 ≈ {ClaudeQuotaWindow.FormatUsd(reference.TotalCostUsd)}（≈ {UsageDisplayFormatting.TokenAdaptive(reference.TotalTokens)} Token）\n等待当前窗口读数"
                : "等待读取 Antigravity CLI 额度";
            sampleDetail.Text = reference is not null
                ? $"参考样本 {reference.RecordedLocal:MM-dd HH:mm}（已用 {reference.UsedPercent:0.#}%）"
                : "有已用百分比（≥1%）及本机 Token 后自动外推满额容量";
        }
    }

    private static string FormatMoney(decimal value) => value switch
    {
        >= 100 => $"${value:N0}",
        >= 10 => $"${value:N2}",
        >= 1 => $"${value:N2}",
        _ => $"${value:N4}"
    };

    private sealed class CycleRow
    {
        public CycleRow(GeminiQuotaCycleUsage cycle, DateTimeOffset now)
        {
            Cycle = cycle;
            var codexCycle = cycle.ToCodexCycle();
            var displayEnd = cycle.IsCurrent && now < cycle.End ? now : cycle.End;
            Period = $"{cycle.Start:MM-dd HH:mm} - {displayEnd:MM-dd HH:mm}";
            Duration = QuotaEstimateCalculator.FormatCycleDuration(codexCycle, now);
            ResetAt = cycle.Reset.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            SnapshotCount = cycle.SnapshotCount > 0 ? cycle.SnapshotCount.ToString("N0", CultureInfo.InvariantCulture) : "—";

            var maxUsed = cycle.MaxUsedPercent is { } u ? (decimal)Math.Clamp(u, 0.0, 100.0) : (decimal?)null;
            Remaining = maxUsed is { } remUsed ? $"{Math.Max(0m, 100m - remUsed):0.#}%" : "—";
            UsedPercent = maxUsed is { } uPct ? $"{uPct:0.#}%" : "—";

            var paceCycle = cycle.IsCurrent ? codexCycle with { PeriodEnd = displayEnd } : codexCycle;
            var pace = QuotaPaceAnalyzer.FormatWeeklyCycle(
                paceCycle,
                maxUsed,
                cycle.ApiCostUsd ?? 0m,
                cycle.FullReferenceUsd,
                FormatMoney);
            ExpectedPercent = pace.ExpectedText;
            Rhythm = pace.RhythmText;

            Requests = cycle.Requests is { } count ? $"{count:N0}" : "—";
            Tokens = cycle.Tokens is { } value ? $"{value / 1_000_000d:N3}M" : "—";
            Cost = cycle.ApiCostUsd is { } cost
                ? (cycle.UnpricedTokens > 0 ? "≥ " : "") + FormatMoney(cost)
                : "—";
            FullReference = cycle.FullReferenceUsd is { } amount
                ? FormatMoney(amount)
                : "—";
            ObservedAt = cycle.Observation is { } obs
                ? $"{obs.ObservedAt:MM-dd HH:mm} " + (obs.Source switch
                {
                    ClaudeQuotaReadingSource.Desktop => "桌面",
                    ClaudeQuotaReadingSource.Manual => "手动",
                    _ => "CLI"
                })
                : "—";

            var stateLabel = cycle.IsCurrent
                ? "进行中"
                : (cycle.End - cycle.Start) < TimeSpan.FromDays(6.9) && cycle.SnapshotCount > 0
                    ? "提前重置结束"
                    : "自然结束";
            UsageDetail = $"{stateLabel} · 周期 {cycle.Start:yyyy-MM-dd HH:mm} → {cycle.End:yyyy-MM-dd HH:mm}（原定重置 {cycle.Reset:yyyy-MM-dd HH:mm}）" +
                (cycle.UsageThrough is { } at ? $"\n本机用量统计至 {at:yyyy-MM-dd HH:mm}" : "") +
                (cycle.UsageIsPartial ? " · 仅有部分记录" : "");
        }

        public GeminiQuotaCycleUsage Cycle { get; }
        public string Period { get; }
        public string Duration { get; }
        public string ResetAt { get; }
        public string SnapshotCount { get; }
        public string Remaining { get; }
        public string UsedPercent { get; }
        public string ExpectedPercent { get; }
        public string Rhythm { get; }
        public string Requests { get; }
        public string Tokens { get; }
        public string Cost { get; }
        public string FullReference { get; }
        public string ObservedAt { get; }
        public string UsageDetail { get; }
    }
}
