using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace CodexTokenMonitor;

public partial class MainWindow
{
    private const string GeminiQuotaWaiting = "等待 Gemini 任务结束后更新";
    private string? geminiQuotaAccountId;
    private string? geminiQuotaEmail;
    private string? geminiDisputedEmail;
    private string? geminiQuotaStatus;
    private bool geminiCliInstallRequired;
    private bool geminiCliInstalling;
    private string? geminiQuotaHookProblem;
    private (string AccountId, string? Status)? geminiLastQuotaAttempt;
    private bool geminiQuotaPageOpened;
    private string? geminiQuotaReadAccountId;
    private Task? geminiQuotaRead;
    private Task<GeminiLogin>? geminiSessionRead;

    // The CLI and the local header start together. Share one in-flight lookup
    // so they don't contend for the credential store's mutex.
    private Task<GeminiLogin> ReadGeminiSessionAsync() =>
        geminiSessionRead is { IsCompleted: false } pending ? pending :
            geminiSessionRead = Task.Run(GeminiAccountService.Instance.ReadQuotaSession, runtime.LifetimeToken);

    private async Task ReadGeminiActivityAsync(GeminiUsageModule geminiModule)
    {
        var accountId = await RefreshGeminiQuotaAccountAsync(geminiModule);
        if (isClosed || CurrentModule() != geminiModule) return;
        var rangeChanged = false;
        var shouldRefreshRhythm = geminiMessageHistory is null ||
            DateTimeOffset.UtcNow - geminiMessageHistory.UpdatedAt >= TimeSpan.FromSeconds(15);
        using var quotaScope = GeminiQuotaStorage.UseAccount(accountId);
        try
        {
            var email = geminiQuotaEmail;
            var disputed = geminiDisputedEmail;
            var isCached = geminiQuotaStatus is not null;
            var weeklyAccounts = await Task.Run(() => ReadGeminiWeeklyAccounts(
                GeminiAccountService.Instance.ReadSavedAccounts(), accountId, email, BeijingClock.Now, isCached, disputed),
                runtime.LifetimeToken);
            if (!isClosed && ReferenceEquals(CurrentModule(), geminiModule) && accountId == geminiQuotaAccountId &&
                disputed == geminiDisputedEmail)
                ApplyGeminiWeeklyAccounts(weeklyAccounts);

            GeminiActivitySnapshot snapshot;
            IReadOnlyList<ClaudeQuotaReading> readings;
            IReadOnlyList<CodexQuotaCycle> initialCycles;
            // Compare the controls, since the end of a live range advances during a read.
            (RangeMode, DateTime, DateTimeOffset?, CodexQuotaCycle?, TimeSpan) Selection() =>
                (geminiModule.Mode, geminiModule.PickerValue, geminiModule.CustomStartLocal,
                    geminiModule.SelectedCycle, dayTimeZone.Offset);
            CodexMessageHistory? updatedRhythm = null;
            await usageQueryGate.WaitAsync(runtime.LifetimeToken);
            var selection = Selection();
            try
            {
                if (isClosed || !ReferenceEquals(CurrentModule(), geminiModule) || accountId != geminiQuotaAccountId)
                    return;
                var range = GetSelectedRange();
                var needCycles = geminiModule.QuotaCycles.Count == 0;
                (snapshot, readings, updatedRhythm, initialCycles) = await Task.Run(() =>
                {
                    var loadedReadings = GeminiQuotaReadingStore.Load();
                    var currentSnapshot = GeminiActivityReader.ReadCurrent(
                        range.Start, range.End, BeijingClock.Now, loadedReadings, runtime.LifetimeToken);
                    if (accountId != GeminiAccountService.UnavailableQuotaAccountId &&
                        GeminiQuotaEstimator.RecordSnapshot(currentSnapshot, loadedReadings))
                    {
                        loadedReadings = GeminiQuotaReadingStore.Load();
                    }

                    CodexMessageHistory? rhythm = null;
                    if (shouldRefreshRhythm)
                    {
                        try { rhythm = GeminiRhythmReader.Read(DateTimeOffset.UtcNow, runtime.LifetimeToken); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { }
                    }

                    var cycles = needCycles && currentSnapshot.WeekWindow?.ReportedUsedPercent is not null
                        ? ReadInitialGeminiCycles(loadedReadings) : [];
                    return (currentSnapshot, loadedReadings, rhythm, cycles);
                }, runtime.LifetimeToken);
            }
            finally
            {
                usageQueryGate.Release();
            }

            if (!isClosed && updatedRhythm is not null)
            {
                ApplyRhythmHistory(UsageSource.Gemini, updatedRhythm);
            }

            if (!isClosed && CurrentModule() is GeminiUsageModule current && ReferenceEquals(current, geminiModule))
            {
                if (accountId != await RefreshGeminiQuotaAccountAsync(geminiModule) ||
                    isClosed || CurrentModule() != geminiModule) return;
                rangeChanged = selection != Selection();
                if (rangeChanged) return;
                geminiModule.CurrentActivity = snapshot;
                geminiModule.QuotaReadings = readings;
                ApplyGeminiActivitySummary(geminiModule);
                AdvanceGeminiCycle(geminiModule, snapshot.WeekWindow, initialCycles);
                UpdateTrendView();
            }
        }
        catch (OperationCanceledException) when (runtime.IsStopping || isClosed)
        {
        }
        catch (Exception ex)
        {
            if (!isClosed && ReferenceEquals(CurrentModule(), geminiModule) && accountId == geminiQuotaAccountId)
            {
                SetStatus($"Gemini 额度刷新失败：{ex.Message}");
            }
        }
        finally
        {
            if (!isClosed && !runtime.IsStopping && ReferenceEquals(CurrentModule(), geminiModule) &&
                (rangeChanged || accountId != geminiQuotaAccountId))
            {
                _ = quotaRefreshRunner.RequestAsync(UsageSource.Gemini);
            }
        }
    }

    private async Task WatchGeminiQuotaTurnsAsync(CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        await ReadGeminiSessionAsync();
        var installed = await Task.Run(() => GeminiQuotaHookInstaller.EnsureInstalled(), cancellationToken);

        if (installed is GeminiQuotaHookInstallStatus.Isolated or GeminiQuotaHookInstallStatus.Unavailable) return;
        if (installed is not (GeminiQuotaHookInstallStatus.Installed or GeminiQuotaHookInstallStatus.Unchanged))
        {
            geminiQuotaHookProblem = "未能启用 Antigravity 任务结束通知";
            if (CurrentModule() is GeminiUsageModule module && !isClosed)
            {
                geminiQuotaStatus = geminiQuotaHookProblem;
                ApplyGeminiActivitySummary(module);
            }
            return;
        }

        await Task.Run(() => GeminiQuotaTurnEvents.WatchAsync(startedAt,
            turn => Dispatcher.InvokeAsync(() => RunUiActionAsync(() => RequestGeminiQuotaAsync(cancellationToken, turn)),
                DispatcherPriority.Background, cancellationToken).Task.Unwrap(), cancellationToken), cancellationToken);
    }

    private void OpenGeminiQuotaPage()
    {
        geminiQuotaPageOpened = true;
        _ = runtime.Run("打开 Gemini 页时查询额度", token => RequestGeminiQuotaAsync(token));
        _ = RefreshQuotaSummaryAsync();
    }

    private async Task RequestGeminiQuotaAsync(CancellationToken cancellationToken, GeminiQuotaTurnCompletion? turn = null)
    {
        if (isClosed || (turn is not null && AutoRefreshBox.IsChecked != true))
            return;

        var session = await ReadGeminiSessionAsync();
        if (isClosed || (turn is null && CurrentModule() is not GeminiUsageModule)) return;
        var module = CurrentModule() as GeminiUsageModule;
        if (module is not null) ApplyGeminiQuotaSession(module, session);
        if (session.QueryEmail is not { } email)
        {
            if (module is null) return;
            var missing = await Task.Run(() => GeminiCliQuotaReader.FindExecutable() is null, cancellationToken);
            if (isClosed || CurrentModule() != module || session.AccountId != geminiQuotaAccountId) return;
            SetGeminiCliInstallRequired(missing);
            await RefreshQuotaSummaryAsync();
            return;
        }

        var accountId = GeminiAccountService.AccountId(email);
        if (geminiQuotaReadAccountId == accountId && geminiQuotaRead is { IsCompleted: false } pending)
        {
            await pending;
            return;
        }

        geminiQuotaReadAccountId = accountId;
        geminiQuotaRead = ReadGeminiQuotaOnceAsync(accountId, email, turn, cancellationToken);
        await geminiQuotaRead;
    }

    private async Task ReadGeminiQuotaOnceAsync(string accountId, string email, GeminiQuotaTurnCompletion? turn,
        CancellationToken cancellationToken)
    {
        string? status;
        await GeminiAccountService.QuotaSessionGate.WaitAsync(cancellationToken);
        try
        {
            if (!string.Equals((await ReadGeminiSessionAsync()).QueryEmail, email, StringComparison.OrdinalIgnoreCase) || isClosed ||
                (turn is not null && AutoRefreshBox.IsChecked != true)) return;

            using var scope = GeminiQuotaStorage.UseAccount(accountId);
            if (turn is not null && await Task.Run(GeminiQuotaStorage.GetSharedStatuslineStart, cancellationToken) is { } start &&
                turn.StartedUtc < start)
                return;

            if (geminiQuotaAccountId == accountId && CurrentModule() is GeminiUsageModule module)
            {
                geminiQuotaStatus = "正在通过 CLI 查询额度…";
                ApplyGeminiActivitySummary(module);
            }

            // ReadAsync locates and starts agy.exe before its first asynchronous wait.
            var result = await Task.Run(() => GeminiCliQuotaReader.ReadAsync(cancellationToken), cancellationToken);
            if (isClosed) return;

            SetGeminiCliInstallRequired(result.Status == GeminiCliQuotaReadStatus.NotInstalled);
            status = await Task.Run(() => GeminiAccountService.Instance.CommitQuotaRead(email, result), cancellationToken);
        }
        finally { GeminiAccountService.QuotaSessionGate.Release(); }

        geminiLastQuotaAttempt = (accountId, status);
        if (geminiQuotaAccountId == accountId) geminiQuotaStatus = status;
        if (isClosed || CurrentModule() is not GeminiUsageModule) return;
        if (refreshingQuotaSource == UsageSource.Gemini) await quotaRefreshRunner.Completion;
        if (!isClosed && CurrentModule() is GeminiUsageModule) await RefreshQuotaSummaryAsync();
    }

    private async Task<string?> RefreshGeminiQuotaAccountAsync(GeminiUsageModule module)
    {
        var session = await ReadGeminiSessionAsync();
        return isClosed || CurrentModule() != module ? null : ApplyGeminiQuotaSession(module, session);
    }

    private void SetGeminiCliInstallRequired(bool required)
    {
        geminiCliInstallRequired = required;
        GeminiCliInstallLink.Visibility = required ? Visibility.Visible : Visibility.Collapsed;
        GeminiBlockDetail.Visibility = required ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void GeminiCliInstall_Click(object sender, RoutedEventArgs e) => await InstallGeminiCliAsync(this);

    private Task InstallGeminiCliAsync(Window owner, Button? action = null) => RunUiActionAsync(async () =>
    {
        if (geminiCliInstalling) return;

        geminiCliInstalling = true;
        GeminiCliInstallAction.IsEnabled = false;
        GeminiCliInstallActionText.Text = "正在安装 CLI…";
        var originalLabel = action?.Content;
        if (action is not null)
        {
            action.IsEnabled = false;
            action.Content = "正在安装 CLI…";
        }

        try
        {
            SetStatus("正在安装 Antigravity CLI…");
            var result = await GeminiCliInstaller.InstallAsync(runtime.LifetimeToken);
            var verified = result.Status is GeminiCliInstallStatus.Installed or GeminiCliInstallStatus.AlreadyInstalled;
            if (verified)
            {
                SetGeminiCliInstallRequired(false);
                await RunUiActionAsync(() => RequestGeminiQuotaAsync(runtime.LifetimeToken));
            }

            if (isClosed || runtime.IsStopping) return;
            var message = GeminiCliInstallFeedback.Format(result);
            SetStatus(message);
            MessageBox.Show(owner.IsVisible ? owner : this, message, "Antigravity CLI",
                MessageBoxButton.OK, verified ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            geminiCliInstalling = false;
            GeminiCliInstallAction.IsEnabled = true;
            GeminiCliInstallActionText.Text = "安装 Antigravity CLI";
            if (action is not null)
            {
                action.Content = originalLabel;
                action.IsEnabled = true;
            }
        }
    });

    private string? ApplyGeminiQuotaSession(GeminiUsageModule module, GeminiLogin session)
    {
        var accountId = session.AccountId;
        var email = session.Email;
        var disputed = session.Conflict is null ? null : session.CredentialEmail;
        geminiQuotaEmail = email;
        GeminiCurrentAccountText.Text = disputed is not null ? "账号不一致，请点「切换账号」核对" : email ?? "未检测到登录账号";
        if (accountId == geminiQuotaAccountId && disputed == geminiDisputedEmail) return accountId;

        geminiDisputedEmail = disputed;
        geminiQuotaAccountId = accountId;
        ApplyGeminiWeeklyAccounts([]);
        geminiQuotaStatus = disputed is not null ? "账号不一致，已暂停同步" : email is null ? "请先登录 Antigravity" :
            geminiLastQuotaAttempt is { } last && last.AccountId == accountId
                ? last.Status
                : geminiQuotaHookProblem ?? GeminiQuotaWaiting;
        module.CurrentActivity = null;
        module.QuotaReadings = [];
        module.QuotaCycles = [];
        module.SelectedCycle = null;
        if (module.Mode == RangeMode.Cycle)
        {
            module.Mode = RangeMode.Day;
            MoveToCurrentPeriod(module);
            UpdateRangeControls();
            _ = RefreshUsageAsync();
        }
        else
        {
            SyncRangeModeItems(module);
        }

        ApplyGeminiActivitySummary(module);
        if (ReferenceEquals(module, CurrentModule())) UpdateTrendView();
        return accountId;
    }

    internal static IReadOnlyList<GeminiWeeklyAccountRow> ReadGeminiWeeklyAccounts(
        IReadOnlyList<GeminiSavedAccount> saved, string? activeId, string? activeEmail,
        DateTimeOffset now, bool activeIsCached, string? disputedEmail = null)
    {
        var accounts = saved.ToList();
        if (activeId is not null && activeEmail is not null && accounts.All(account => account.Id != activeId))
            accounts.Add(new(activeId, activeEmail));

        if (accounts.Count < 2) return [];
        return accounts.OrderByDescending(account => account.Id == activeId)
            .ThenBy(account => account.Email, StringComparer.OrdinalIgnoreCase)
            .Select(account => string.Equals(account.Email, disputedEmail, StringComparison.OrdinalIgnoreCase)
                ? new GeminiWeeklyAccountRow(account.Email, "待核对", "已暂停同步", "账号不一致，已隐藏此账号的缓存额度。", false)
                : GeminiWeeklyAccountRow.Create(account.Email, account.Id == activeId,
                    GeminiRateLimitLog.ReadLastCliWeek(account.Id), now, activeIsCached))
            .ToArray();
    }

    private void ApplyGeminiWeeklyAccounts(IReadOnlyList<GeminiWeeklyAccountRow> accounts)
    {
        var show = accounts.Count > 0;
        GeminiWeeklyAccounts.ItemsSource = accounts;
        GeminiWeeklyAccountsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        GeminiCurrentAccountText.Visibility = show && geminiQuotaEmail is not null
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ApplyGeminiActivitySummary(GeminiUsageModule module)
    {
        var activity = module.CurrentActivity;
        ApplyGeminiWindow(GeminiBlockValue, GeminiBlockDetail, activity?.FiveHourWindow);
        ApplyGeminiWindow(GeminiWeekValue, GeminiWeekDetail, activity?.WeekWindow);

        if (activity is not null)
        {
            ApplyGeminiModelMix(activity.Today);
            ApplyGeminiSessionSummary(activity.RangeStats);
        }
        else
        {
            GeminiPrimaryModelValue.Text = "-";
            GeminiPrimaryModelDetail.Text = "等待模型统计";
            GeminiSessionStatsValue.Text = "-";
            GeminiSessionStatsDetail.Text = "正在统计会话…";
        }
    }

    private void ApplyGeminiWindow(
        TextBlock valueBlock,
        TextBlock detailBlock,
        GeminiQuotaWindowUsage? window)
    {
        if (window?.ReportedUsedPercent is { } percent)
        {
            var remaining = Math.Max(0, 100 - percent);
            valueBlock.Text = $"剩余 {remaining:0.#}%";
            var sourceLabel = geminiQuotaStatus is null ? window.ReadingLabel : "CLI 缓存";
            detailBlock.Text = $"{window.ResetLabel} 重置（{sourceLabel}） · 已用 {percent:0.#}%";
            return;
        }

        valueBlock.Text = "未获取";
        detailBlock.Text = geminiQuotaStatus ?? "CLI 暂无此项额度";
    }

    private void ApplyGeminiModelMix(TokenUsageBucket today)
    {
        var models = today.ModelUsage
            .Where(pair => pair.Value.TotalTokens > 0)
            .OrderByDescending(pair => pair.Value.TotalTokens)
            .ToList();
        if (models.Count == 0 || today.TotalTokens <= 0)
        {
            GeminiPrimaryModelValue.Text = "-";
            GeminiPrimaryModelDetail.Text = "今天还没有请求";
            return;
        }

        string Share(KeyValuePair<string, TokenUsageBucket> pair) =>
            $"{ShortGeminiModel(pair.Key)} {pair.Value.TotalTokens * 100d / today.TotalTokens:N0}%";

        GeminiPrimaryModelValue.Text = Share(models[0]);
        if (models.Count == 1)
        {
            var savedUsd = GeminiActivityReader.EstimateCacheSavingsUsd(today);
            GeminiPrimaryModelDetail.Text = savedUsd > 0m
                ? $"缓存 {today.CacheRatioPercent:N0}% · 省 ${savedUsd:N2}"
                : $"{today.Events:N0} 次请求 · 缓存命中 {today.CacheRatioPercent:N1}%";
        }
        else
        {
            GeminiPrimaryModelDetail.Text = string.Join(" · ", models.Skip(1).Take(3).Select(Share));
        }
    }

    private void ApplyGeminiSessionSummary(GeminiRangeActivityStats stats)
    {
        var totalSessions = stats.MainSessions + stats.SubagentSessions;
        GeminiSessionStatsValue.Text = totalSessions == 0
            ? "0 会话"
            : stats.SubagentSessions > 0
                ? $"{stats.MainSessions:N0} 主 · {stats.SubagentSessions:N0} 子代理"
                : $"{stats.MainSessions:N0} 主会话";

        var desktopAgyEvents = Math.Max(0, stats.AntigravityEvents - stats.T3Events);
        string surface;
        if (stats.AntigravityEvents == 0 && stats.CliEvents == 0)
        {
            surface = "当前范围无活跃会话";
        }
        else if (stats.AntigravityEvents > 0 && stats.CliEvents == 0)
        {
            var hostLabel = desktopAgyEvents > 0 && stats.T3Events > 0
                ? $"AGY {desktopAgyEvents:N0} / T3 {stats.T3Events:N0}"
                : stats.T3Events > 0
                    ? "T3"
                    : "AGY";
            surface = $"{hostLabel} · 工具 {stats.ToolCalls:N0} 次";
        }
        else if (stats.AntigravityEvents == 0)
        {
            surface = $"CLI · {stats.CliEvents:N0} 条";
        }
        else
        {
            var parts = new List<string>(3);
            if (desktopAgyEvents > 0) parts.Add($"AGY {desktopAgyEvents:N0}");
            if (stats.T3Events > 0) parts.Add($"T3 {stats.T3Events:N0}");
            parts.Add($"CLI {stats.CliEvents:N0}");
            surface = string.Join(" / ", parts);
        }

        GeminiSessionStatsDetail.Text = surface;
    }

    private static string ShortGeminiModel(string modelId)
    {
        var key = CodexModelCost.FamilyKey(modelId);
        return key switch
        {
            "gemini-4-carbon" => "4 Carbon",
            "gemini-4-argon" => "4 Argon",
            "gemini-4-neon" => "4 Neon",
            "gemini-4-hydrogen" => "4 Hydrogen",
            "gemini-helium" => "Helium",
            "gemini-3.8-flash" => "3.8 Flash",
            "gemini-3.6-flash" => "3.6 Flash",
            "gemini-3.5-flash-lite" => "3.5 Lite",
            "gemini-3.1-pro" => "3.1 Pro",
            "gemini-3-flash" => "3 Flash",
            "gemini-2.5-pro" => "2.5 Pro",
            "gemini-2.5-flash" => "2.5 Flash",
            "gemini-2.5-flash-lite" => "2.5 Lite",
            _ => modelId.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                ? modelId["gemini-".Length..]
                : modelId
        };
    }

    private async void GeminiAccountButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new GeminiAccountsWindow
        {
            Owner = this, InstallCli = InstallGeminiCliAsync,
            QueryQuota = () => RequestGeminiQuotaAsync(runtime.LifetimeToken)
        };
        dialog.ShowDialog();
        await RunUiActionAsync(RefreshQuotaSummaryAsync);
    }

    private async void GeminiQuotaButton_Click(object sender, RoutedEventArgs e) =>
        await RunUiActionAsync(OpenGeminiQuotaDialogAsync);

    private async Task OpenGeminiQuotaDialogAsync()
    {
        if (CurrentModule() is not GeminiUsageModule module) return;
        await RefreshGeminiQuotaAccountAsync(module);
        if (isClosed || CurrentModule() != module) return;
        var dialog = new GeminiQuotaWindow(
            () => module.CurrentActivity,
            () => module.QuotaReadings,
            () => RefreshQuotaSummaryAsync(),
            runtime,
            quotaStatus: () => geminiQuotaStatus,
            quotaAccount: () => (geminiQuotaAccountId, geminiQuotaEmail),
            cliInstallRequired: () => geminiCliInstallRequired)
        {
            Owner = this,
            InstallCli = InstallGeminiCliAsync,
            QueryQuotaOnAccountChange = () => RequestGeminiQuotaAsync(runtime.LifetimeToken)
        };
        if (dialog.ShowDialog() != true || dialog.OpenCycle is not { } selected || isClosed) return;
        if (await RefreshGeminiQuotaAccountAsync(module) != dialog.OpenCycleAccountId ||
            isClosed || CurrentModule() != module) return;
        SelectGeminiCycle(module, dialog.Cycles, selected);
        await RefreshUsageAsync();
    }

    private void SelectGeminiCycle(
        GeminiUsageModule module,
        IReadOnlyList<GeminiQuotaCycleUsage> cycles,
        GeminiQuotaCycleUsage selected)
    {
        module.QuotaCycles = cycles.Select(cycle => cycle.ToCodexCycle()).ToArray();
        module.SelectedCycle = module.QuotaCycles.First(cycle =>
            cycle.PeriodStart == selected.Start && cycle.PeriodEnd == selected.End);
        module.CustomStartLocal = null;
        module.Mode = RangeMode.Cycle;
        SyncRangeModeItems(module);
        UpdateRangeControls();
    }

    private static IReadOnlyList<CodexQuotaCycle> ReadInitialGeminiCycles(IReadOnlyList<ClaudeQuotaReading> readings)
    {
        var now = BeijingClock.Now;
        var observations = GeminiQuotaCycleHistory.ReadWeekObservations(now);
        if (observations.Count == 0) return [];
        return GeminiQuotaCycleHistory.Build(now, observations, readings, [], complete: true)
            .Select(c => c.ToCodexCycle()).ToArray();
    }

    private void AdvanceGeminiCycle(GeminiUsageModule module, GeminiQuotaWindowUsage? window,
        IReadOnlyList<CodexQuotaCycle> initialCycles)
    {
        if (window is null || window.ReportedUsedPercent is null) return;
        var reset = GeminiQuotaCycleHistory.NormalizeReset(window.ResetLocal);
        if (module.QuotaCycles.Count == 0)
        {
            if (initialCycles.Count == 0) return;
            module.QuotaCycles = initialCycles;
            module.SelectedCycle = module.QuotaCycles.FirstOrDefault(c => c.IsCurrent) ?? module.QuotaCycles[0];
            SyncRangeModeItems(module);
            return;
        }

        var head = module.QuotaCycles[0];
        var startedNew = reset > head.ResetAt.AddMinutes(10) || window.StartLocal > head.PeriodStart.AddMinutes(2);
        if (!startedNew) return;

        var followCurrent = module.SelectedCycle?.IsCurrent == true;
        var closedHead = head with
        {
            PeriodEnd = window.StartLocal > head.PeriodStart && window.StartLocal < head.PeriodEnd ? window.StartLocal : head.PeriodEnd,
            IsCurrent = false
        };
        var current = new CodexQuotaCycle(window.StartLocal, reset, reset, 1, (decimal)window.ReportedUsedPercent.Value, true);
        module.QuotaCycles = new[] { current, closedHead }
            .Concat(module.QuotaCycles.Skip(1).Select(cycle => cycle with { IsCurrent = false }))
            .ToArray();
        if (followCurrent) module.SelectedCycle = current;
        SyncRangeModeItems(module);
        if (module.Mode != RangeMode.Cycle) return;
        UpdateRangeControls();
        if (followCurrent) _ = RefreshUsageAsync(isAutomaticRefresh: true);
    }
}

internal sealed record GeminiWeeklyAccountRow(string Email, string Amount, string Timing, string Tooltip, bool IsCurrent)
{
    internal static GeminiWeeklyAccountRow Create(string email, bool isCurrent, GeminiWeeklyQuotaObservation? reading,
        DateTimeOffset now, bool activeIsCached)
    {
        var accountRole = isCurrent && !activeIsCached ? "当前" : "缓存";
        if (reading is null)
        {
            var missing = isCurrent ? "当前 · 暂无读数" : "暂无读数";
            return new(email, missing, "等待该账号的 CLI 读数", $"{email} · {missing}", isCurrent);
        }

        var remaining = 100 - reading.UsedPercent;
        var reset = reading.ResetAt.ToOffset(CodexUsageReader.BeijingOffset);
        var observed = reading.ObservedAt.ToOffset(CodexUsageReader.BeijingOffset);
        var expired = reset <= now;
        var amount = expired ? $"待更新 · 7d {remaining:0.#}%" : $"{accountRole} · 7d {remaining:0.#}%";
        var resetLabel = expired ? "原预计重置" : "预计重置";
        var timing = $"{resetLabel} {reset:MM-dd HH:mm} · 读取 {observed:MM-dd HH:mm}";
        var status = expired ? "预计重置时间已过，百分比为上次读数"
            : !isCurrent || activeIsCached ? "上次读取的额度" : "当前账号的 CLI 读数";
        var tooltip = $"{email}\n{status} · 剩余 {remaining:0.##}%\n{resetLabel} {reset:yyyy-MM-dd HH:mm:ss}\n上次读取 {observed:yyyy-MM-dd HH:mm:ss}（北京时间）";
        return new(email, amount, timing, tooltip, isCurrent);
    }
}
