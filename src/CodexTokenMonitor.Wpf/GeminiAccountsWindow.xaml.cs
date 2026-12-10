using System.Windows;

namespace CodexTokenMonitor;

internal partial class GeminiAccountsWindow : Window
{
    private readonly GeminiAccountService service = GeminiAccountService.Instance;
    private string? currentEmail;
    private bool isBusy;
    private bool hasReadAccount;

    public GeminiAccountsWindow()
    {
        InitializeComponent();
        AccountsList.SelectionChanged += (_, _) => UpdateButtons();
        Loaded += async (_, _) => await ReloadAsync();
        Closing += (_, e) => e.Cancel = isBusy;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await ReloadAsync(successMessage: "已同步当前账号。", progressMessage: "正在同步当前账号…", synchronizeCurrent: true);

    private async void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "将保存当前会话并重新打开 Antigravity 的登录界面。请先保存工作并结束正在运行的任务。残留的 Antigravity 后台进程会一并退出。继续？",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        await ReloadAsync(service.AddAccountAsync, "请在 Antigravity 完成 Google 登录，再回来点「刷新」。",
            "正在打开 Antigravity 登录界面…");
    }

    private async void RemoveAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not GeminiSavedAccount account) return;
        if (MessageBox.Show(this, $"移除 {account.Email} 在本机的切换记录？", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        await ReloadAsync(() => Task.Run(() => service.Remove(account.Id)), "已移除本机切换记录。");
    }

    private async void SwitchAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not GeminiSavedAccount account || IsCurrent(account)) return;
        if (MessageBox.Show(this, $"切换到 {account.Email} 会关闭并重新启动 Antigravity，残留的 Antigravity 后台进程也会退出。请先保存工作并结束正在运行的任务。现在切换？",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        await ReloadAsync(() => service.SwitchAsync(account.Id),
            "已应用所选账号并启动 Antigravity。若 Google 要求重新授权，请完成登录后点「刷新」。", "正在切换并重新启动 Antigravity…");
    }

    private async Task ReloadAsync(Func<Task>? operation = null,
        string successMessage = "凭据加密保存在当前 Windows 用户下。", string progressMessage = "正在更新账号列表…",
        bool synchronizeCurrent = false)
    {
        if (isBusy) return;
        isBusy = true;
        UpdateButtons();
        StatusText.Text = progressMessage;
        try
        {
            if (operation is not null) await operation();
            Func<GeminiAccountState> readState = synchronizeCurrent ? service.SynchronizeCurrent : service.ReadState;
            var state = await Task.Run(readState);
            var emailChanged = hasReadAccount && !string.Equals(currentEmail, state.CurrentEmail, StringComparison.OrdinalIgnoreCase);
            hasReadAccount = true;
            currentEmail = state.CurrentEmail;
            CurrentAccountText.Text = currentEmail ?? "未检测到已登录的个人 Google 账号";

            var selectedId = (AccountsList.SelectedItem as GeminiSavedAccount)?.Id;
            AccountsList.ItemsSource = state.Accounts;
            AccountsList.SelectedItem = state.Accounts.FirstOrDefault(a => a.Id == selectedId)
                ?? state.Accounts.FirstOrDefault(a => !IsCurrent(a)) ?? state.Accounts.FirstOrDefault();
            StatusText.Text = synchronizeCurrent && currentEmail is null
                ? "请在 Antigravity 桌面版的账号设置中确认登录状态，再点「刷新」。"
                : successMessage;
            if (emailChanged) CurrentAccountChanged?.Invoke(this, EventArgs.Empty);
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

    internal event EventHandler? CurrentAccountChanged;

    private bool IsCurrent(GeminiSavedAccount account) =>
        string.Equals(account.Email, currentEmail, StringComparison.OrdinalIgnoreCase);

    private void UpdateButtons()
    {
        var selected = AccountsList.SelectedItem as GeminiSavedAccount;
        AccountsList.IsEnabled = !isBusy;
        RefreshButton.IsEnabled = !isBusy;
        CloseButton.IsEnabled = !isBusy;
        AddAccountButton.IsEnabled = !isBusy;
        RemoveAccountButton.IsEnabled = !isBusy && selected is not null;
        SwitchAccountButton.IsEnabled = !isBusy && selected is not null && !IsCurrent(selected);
    }
}
