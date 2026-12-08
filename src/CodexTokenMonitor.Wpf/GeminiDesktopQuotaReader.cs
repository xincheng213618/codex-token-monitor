using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace CodexTokenMonitor;

internal static class GeminiDesktopQuotaReader
{
    private static readonly object Gate = new();
    private static readonly Condition GroupHeading = new OrCondition(GeminiDesktopQuotaParser.GroupNames
        .Select(name => (Condition)new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase))
        .ToArray());
    private static readonly Condition TextElement = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);
    private static readonly Condition ButtonElement = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
    private static readonly Condition MenuElement = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu);
    private static readonly Condition ViewUsage = new AndCondition(Named("View Usage", "查看用量", "查看使用量", "查看额度"),
        new OrCondition(ButtonElement, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem)));
    private static readonly Condition Sidebar = Named("Sidebar", "侧边栏", "側邊欄");
    private static readonly Condition Settings = Named("Settings", "设置", "設定");
    private static readonly Condition SettingsButton = new AndCondition(Settings, ButtonElement);
    private static readonly Condition SettingsWindow = new AndCondition(Settings,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
    private static readonly Condition Models = Named("Models", "模型");
    private static readonly TimeSpan MenuWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PanelWait = TimeSpan.FromSeconds(3);
    private static DateTimeOffset nextRead;
    private static string? lastAccountId;

    public static GeminiRateLimitSnapshot? Synchronize(bool force = false) =>
        Synchronize(force, out _);

    public static GeminiRateLimitSnapshot? Synchronize(bool force, out double? unanchoredResetRemainingPercent) =>
        Synchronize(force, out unanchoredResetRemainingPercent, out _);

    public static GeminiRateLimitSnapshot? Synchronize(
        bool force, out double? unanchoredResetRemainingPercent, out GeminiDesktopQuotaPercentages? percentages)
    {
        unanchoredResetRemainingPercent = null;
        percentages = null;
        if (UsageLogPaths.GetOverrideRoot(UsageSource.Gemini) is not null) return null;
        var accountId = GeminiQuotaStorage.CurrentAccountId;
        if (accountId == GeminiAccountService.UnavailableQuotaAccountId) return null;
        lock (Gate)
        {
            if (accountId != GeminiAccountService.Instance.ReadQuotaAccountId()) return null;
            var now = BeijingClock.Now;
            if (!force && accountId == lastAccountId && now < nextRead) return null;
            lastAccountId = accountId;
            nextRead = now.AddSeconds(30);
            var previous = GeminiRateLimitLog.ReadLatest(now);
            var processes = Process.GetProcessesByName("Antigravity");
            try
            {
                foreach (var process in processes)
                {
                    var result = ReadWindow(process, now, previous, force, out var detectedRemaining, out var measured);
                    if (result is null && measured is null && detectedRemaining is null) continue;
                    if (accountId != GeminiAccountService.Instance.ReadQuotaAccountId()) return null;
                    unanchoredResetRemainingPercent ??= detectedRemaining;
                    if (measured is not null)
                    {
                        GeminiRateLimitLog.SaveDesktopPercentages(measured);
                        percentages = measured;
                    }
                    if (result is null)
                    {
                        if (percentages is not null) return null;
                        continue;
                    }
                    if (result.FiveHour is { } five && five != previous?.FiveHour ||
                        result.SevenDay is { } week && week != previous?.SevenDay)
                        GeminiRateLimitLog.SaveCurrent(result);
                    return result;
                }
                return null;
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
    }

    private static GeminiRateLimitSnapshot? ReadWindow(
        Process process,
        DateTimeOffset now,
        GeminiRateLimitSnapshot? previous,
        bool openUsage,
        out double? unanchoredResetRemainingPercent,
        out GeminiDesktopQuotaPercentages? percentages)
    {
        unanchoredResetRemainingPercent = null;
        percentages = null;
        GeminiRateLimitSnapshot? result = null;
        try
        {
            var handle = process.MainWindowHandle;
            if (handle == IntPtr.Zero) return null;

            var root = AutomationElement.FromHandle(handle);
            result = ReadPanel(root, now, previous, out unanchoredResetRemainingPercent, out percentages);
            if (!openUsage || IsComplete(result) || HasBothPercentages(percentages)) return result;
            if (TryOpenUsage(root))
            {
                result = WaitForPanel(root, previous, false, out var detectedRemaining, out var measured) ?? result;
                unanchoredResetRemainingPercent = detectedRemaining ?? unanchoredResetRemainingPercent;
                percentages = measured ?? percentages;
                if (IsComplete(result) || HasBothPercentages(percentages)) return result;
            }
            if (TryOpenModels(root))
            {
                result = WaitForPanel(root, previous, true, out var detectedRemaining, out var measured) ?? result;
                unanchoredResetRemainingPercent = detectedRemaining ?? unanchoredResetRemainingPercent;
                percentages = measured ?? percentages;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ElementNotAvailableException or
                                   COMException or UnauthorizedAccessException)
        {
            // The desktop window or quota panel can close during enumeration.
        }
        return result;
    }

    private static GeminiRateLimitSnapshot? WaitForPanel(
        AutomationElement root, GeminiRateLimitSnapshot? previous, bool preferPercentages,
        out double? unanchoredResetRemainingPercent, out GeminiDesktopQuotaPercentages? percentages)
    {
        GeminiRateLimitSnapshot? result = null;
        unanchoredResetRemainingPercent = null;
        percentages = null;
        var elapsed = Stopwatch.StartNew();
        do
        {
            var observed = ReadPanel(root, BeijingClock.Now, previous, out var detectedRemaining, out var measured);
            result = observed ?? result;
            if (percentages is null || HasBothPercentages(measured)) percentages = measured ?? percentages;
            unanchoredResetRemainingPercent = detectedRemaining ?? unanchoredResetRemainingPercent;
            if (IsComplete(result) || preferPercentages && HasBothPercentages(percentages)) break;
            Thread.Sleep(100);
        } while (elapsed.Elapsed < PanelWait);
        return result;
    }

    private static GeminiRateLimitSnapshot? ReadPanel(
        AutomationElement root,
        DateTimeOffset now,
        GeminiRateLimitSnapshot? previous,
        out double? unanchoredResetRemainingPercent,
        out GeminiDesktopQuotaPercentages? percentages)
    {
        GeminiRateLimitSnapshot? best = null;
        unanchoredResetRemainingPercent = null;
        percentages = null;
        foreach (AutomationElement heading in root.FindAll(TreeScope.Descendants, GroupHeading))
        {
            if (heading.Current.IsOffscreen) continue;
            var section = TreeWalker.ControlViewWalker.GetParent(heading);
            for (var depth = 0; depth < 4 && section is not null; depth++)
            {
                var text = section.FindAll(TreeScope.Descendants, TextElement)
                    .Cast<AutomationElement>().Select(element => element.Current.Name).ToArray();
                var observed = GeminiDesktopQuotaParser.Parse(text, now, previous, out var measured);
                if (percentages is null || HasBothPercentages(measured)) percentages = measured ?? percentages;
                if (IsComplete(observed)) return observed;
                best ??= observed;
                if (unanchoredResetRemainingPercent is null &&
                    GeminiDesktopQuotaParser.TryDetectUnanchoredWeekReset(text, previous, out var rem))
                    unanchoredResetRemainingPercent = rem;
                section = TreeWalker.ControlViewWalker.GetParent(section);
            }
        }
        return best;
    }

    private static bool TryOpenUsage(AutomationElement root)
    {
        if (TryInvokeUsage(root)) return true;
        var picker = root.FindAll(TreeScope.Descendants, ButtonElement).Cast<AutomationElement>()
            .FirstOrDefault(element => IsVisibleEnabled(element) && IsModelPicker(element.Current.Name));
        if (!TryInvoke(picker)) return false;

        return WaitForControl(() => TryInvokeUsage(root));
    }

    private static bool TryOpenModels(AutomationElement root)
    {
        if (TryInvokeModels(root)) return true;
        return root.FindAll(TreeScope.Descendants, Sidebar).Cast<AutomationElement>()
                   .Any(sidebar => TryInvokeNamed(sidebar, SettingsButton)) &&
               WaitForControl(() => TryInvokeModels(root));
    }

    private static bool TryInvokeUsage(AutomationElement root) =>
        root.FindAll(TreeScope.Descendants, MenuElement).Cast<AutomationElement>()
            .Any(menu => IsModelPicker(menu.Current.Name) && TryInvokeNamed(menu, ViewUsage));

    private static bool TryInvokeModels(AutomationElement root) =>
        root.FindAll(TreeScope.Descendants, SettingsWindow).Cast<AutomationElement>()
            .Any(dialog => TryInvokeNamed(dialog, Models));

    private static bool WaitForControl(Func<bool> tryInvoke)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            if (tryInvoke()) return true;
            Thread.Sleep(100);
        } while (elapsed.Elapsed < MenuWait);

        return false;
    }

    private static bool TryInvokeNamed(AutomationElement root, Condition control) =>
        root.FindAll(TreeScope.Descendants, control).Cast<AutomationElement>().Any(TryInvoke);

    private static Condition Named(params string[] names) => new OrCondition(names
        .Select(name => (Condition)new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase))
        .ToArray());

    private static bool TryInvoke(AutomationElement? element)
    {
        if (element is null || !IsVisibleEnabled(element)) return false;
        if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
        {
            ((InvokePattern)invoke).Invoke();
            return true;
        }
        if (!element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expansion)) return false;

        var menu = (ExpandCollapsePattern)expansion;
        var state = menu.Current.ExpandCollapseState;
        if (state == ExpandCollapseState.Collapsed)
        {
            element.SetFocus();
            menu.Expand();
        }
        return state != ExpandCollapseState.LeafNode;
    }

    private static bool IsVisibleEnabled(AutomationElement element) =>
        !element.Current.IsOffscreen && element.Current.IsEnabled;

    private static bool IsModelPicker(string name) =>
        name.Equals("Select model", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Select model, current:", StringComparison.OrdinalIgnoreCase) ||
        name is "选择模型" or "選擇模型" ||
        name.StartsWith("选择模型，当前", StringComparison.Ordinal) ||
        name.StartsWith("選擇模型，目前", StringComparison.Ordinal);

    private static bool IsComplete(GeminiRateLimitSnapshot? snapshot) =>
        snapshot is { FiveHour: not null, SevenDay: not null };

    private static bool HasBothPercentages(GeminiDesktopQuotaPercentages? percentages) =>
        percentages is { FiveHourRemaining: not null, SevenDayRemaining: not null };
}
