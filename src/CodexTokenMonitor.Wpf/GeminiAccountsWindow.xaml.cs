using System.Windows;
using System.Windows.Controls;

namespace CodexTokenMonitor;

internal partial class GeminiAccountsWindow : Window
{
    private readonly GeminiAccountService service = GeminiAccountService.Instance;
    private bool hasConflict;
    private bool isBusy;

    public GeminiAccountsWindow()
    {
        InitializeComponent();
        AccountsList.SelectionChanged += (_, _) => UpdateButtons();
        Loaded += async (_, _) => await ReloadAsync();
        Closing += (_, e) => e.Cancel = isBusy;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await ReloadAsync(progressMessage: "正在核对当前账号和额度…", synchronizeCurrent: true);

    internal void SetCliInstallRequired(bool required)
    {
        CliInstallPrompt.Visibility = required ? Visibility.Visible : Visibility.Collapsed;
        MinHeight = required ? 492 : 440;
    }

    internal Func<Window, Button, Task>? InstallCli { get; init; }
    internal Func<Task>? QueryQuota { get; init; }

    private async void InstallCli_Click(object sender, RoutedEventArgs e)
    {
        if (InstallCli is null) return;
        await InstallCli(this, InstallCliButton);
        if (IsVisible) await ReloadAsync();
    }

    private async void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        var warning = hasConflict ? ConflictWarning : "将保存当前会话。";
        if (MessageBox.Show(this, warning + "即将重新打开 Antigravity 的登录界面。请先保存工作并结束正在运行的任务。残留的 Antigravity 后台进程会一并退出。继续？",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        await ReloadAsync(() => service.AddAccountAsync(hasConflict), "请在 Antigravity 完成 Google 登录，再回来点「刷新」。",
            "正在打开 Antigravity 登录界面…");
    }

    private async void RemoveAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not AccountRow { Account: var account }) return;
        if (MessageBox.Show(this, $"移除 {account.Email} 在本机的切换记录？", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        await ReloadAsync(() => Task.Run(() => service.Remove(account.Id)), "已移除本机切换记录。");
    }

    private async void SwitchAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not AccountRow { Account: var account, IsCurrent: false }) return;
        var warning = hasConflict ? ConflictWarning : "";
        if (MessageBox.Show(this, warning + $"切换到 {account.Email} 会关闭并重新启动 Antigravity，残留的 Antigravity 后台进程也会退出。请先保存工作并结束正在运行的任务。现在切换？",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        await ReloadAsync(() => service.SwitchAsync(account.Id, hasConflict),
            progressMessage: "正在重新启动 Antigravity 并核对登录账号…", switchTarget: account.Email);
    }

    private const string ConflictWarning = "账号不一致，当前会话无法备份，继续后可能需要重新登录。已保存的记录会保留。\n\n";

    private async Task ReloadAsync(Func<Task>? operation = null,
        string successMessage = "凭据加密保存在当前 Windows 用户下。", string progressMessage = "正在更新账号列表…",
        bool synchronizeCurrent = false, string? switchTarget = null)
    {
        if (isBusy) return;
        isBusy = true;
        UpdateButtons();
        StatusText.Text = progressMessage;
        try
        {
            SetCliInstallRequired(await Task.Run(() => GeminiCliQuotaReader.FindExecutable() is null));
            if (operation is not null) await operation();
            var expected = synchronizeCurrent ? (await Task.Run(service.ReadState)).Login.QueryEmail : null;
            if ((synchronizeCurrent || switchTarget is not null) && QueryQuota is not null) await QueryQuota();
            var (state, rows) = await Task.Run(() =>
            {
                var state = expected is not null ? service.SynchronizeCurrent(expected) : service.ReadState();
                var now = BeijingClock.Now;
                var rows = state.Accounts.Select(account => AccountRow.Create(account, state.Login, now))
                    .OrderByDescending(row => row.IsCurrent).ToArray();
                return (state, rows);
            });
            hasConflict = state.Login.Conflict is not null;
            CurrentAccountText.Text = hasConflict ? "账号不一致，已暂停同步" :
                state.CurrentEmail ?? "未检测到已登录的个人 Google 账号";
            LoginHintText.Text = state.Login.Conflict ?? "在 Antigravity 完成登录后，点「刷新」核对并保存当前账号。";

            var selectedId = (AccountsList.SelectedItem as AccountRow)?.Account.Id;
            AccountsList.ItemsSource = rows;
            AccountsList.SelectedItem = rows.FirstOrDefault(row => row.Account.Id == selectedId)
                ?? rows.FirstOrDefault(row => !row.IsCurrent) ?? rows.FirstOrDefault();
            StatusText.Text = DescribeState(state, switchTarget, synchronizeCurrent, expected, successMessage);
        }
        catch (InvalidOperationException ex)
        {
            StatusText.Text = ex.Message;
        }
        catch (Exception)
        {
            StatusText.Text = "账号操作失败。请刷新后重试。";
        }
        finally
        {
            isBusy = false;
            UpdateButtons();
        }
    }

    private static string DescribeState(GeminiAccountState state, string? switchTarget,
        bool synchronizeCurrent, string? expected, string successMessage)
    {
        if (state.Login.Conflict is not null)
            return "已保留原记录。请等桌面版加载完成后刷新，仍不一致时请在 Antigravity 中核对登录。";
        if (state.StorageProblem is not null) return state.StorageProblem;
        if (switchTarget is not null)
        {
            var matched = string.Equals(state.CurrentEmail, switchTarget, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(state.Login.DesktopEmail, switchTarget, StringComparison.OrdinalIgnoreCase);
            return matched ? $"桌面登录记录与 Windows 凭据一致，当前为 {switchTarget}。"
                : $"尚未确认切换到 {switchTarget}。请核对 Antigravity 的登录状态后刷新。";
        }
        if (!synchronizeCurrent) return successMessage;
        if (state.CurrentEmail is null || expected is null)
            return "请在 Antigravity 桌面版的账号设置中确认登录状态，再点「刷新」。";
        return state.Added ? $"已新增 {state.CurrentEmail}，共 {state.Accounts.Count} 个账号。"
            : $"已更新 {state.CurrentEmail}，未新增账号。";
    }

    private void UpdateButtons()
    {
        var selected = AccountsList.SelectedItem as AccountRow;
        AccountsList.IsEnabled = !isBusy;
        RefreshButton.IsEnabled = !isBusy;
        CloseButton.IsEnabled = !isBusy;
        AddAccountButton.IsEnabled = !isBusy;
        InstallCliButton.IsEnabled = !isBusy;
        RemoveAccountButton.IsEnabled = !isBusy && selected is not null;
        SwitchAccountButton.IsEnabled = !isBusy && selected is { IsCurrent: false };
    }

    private sealed record AccountRow(GeminiSavedAccount Account, bool IsCurrent, string Remaining, string Reset, string QuotaDetail)
    {
        public string LoginStatus => IsCurrent ? "当前" : "";

        public static AccountRow Create(GeminiSavedAccount account, GeminiLogin login, DateTimeOffset now)
        {
            if (login.Conflict is not null && string.Equals(account.Email, login.CredentialEmail, StringComparison.OrdinalIgnoreCase))
                return new(account, false, "待核对", "—", "账号不一致，已隐藏此账号的缓存额度。");
            var isCurrent = string.Equals(account.Email, login.Email, StringComparison.OrdinalIgnoreCase);
            if (GeminiRateLimitLog.ReadLastCliWeek(account.Id) is not { } reading)
                return new(account, isCurrent, "暂无读数", "—", "等待该账号的 Antigravity CLI 读数。");

            var reset = reading.ResetAt.ToOffset(CodexUsageReader.BeijingOffset);
            var observed = reading.ObservedAt.ToOffset(CodexUsageReader.BeijingOffset);
            var expired = reset <= now;
            var remaining = $"{100 - reading.UsedPercent:0.#}%";
            var detail = expired ? "预计重置时间已过，等待新读数。" : "显示该账号上次读取的额度。";
            return new(account, isCurrent, expired ? $"{remaining} · 待更新" : remaining, $"{reset:MM-dd HH:mm}",
                $"{detail}\n上次读取 {observed:yyyy-MM-dd HH:mm:ss}（北京时间）");
        }
    }
}
