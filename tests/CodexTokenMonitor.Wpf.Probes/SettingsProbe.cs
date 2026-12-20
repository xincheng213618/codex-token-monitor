using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CodexTokenMonitor;
using Microsoft.Data.Sqlite;

namespace CodexTokenMonitor.Wpf.Probes;

internal static class SettingsProbe
{
    private static readonly List<object> Results = new();
    private static readonly List<Window> Windows = new();
    private static readonly HashSet<Window> ClosedWindows = new();
    private static readonly byte[] CorruptBytes = Encoding.UTF8.GetBytes("phase4 isolated settings corruption fixture");
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static string outputRoot = "";
    private static string isolatedRoot = "";
    private static string pricePath = "";
    private static string settingsPath = "";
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
                try
                {
                    window.Close();
                    await WaitUntilAsync(() => ClosedWindows.Contains(window), "cleanup reaches real Closed");
                }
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
        pricePath = SafePath(Path.Combine(MonitorCachePaths.LocalAppData, "CodexTokenMonitor", "price-settings.json"));
        settingsPath = SafePath(MonitorSettingsDatabase.Path);
        foreach (var source in Enum.GetValues<UsageSource>())
            Require(UsageLogPaths.GetOverrideRoot(source)!.StartsWith(logRoot, StringComparison.OrdinalIgnoreCase), "isolated logs");
        var appServerCommands = CodexCliLocator.FindAll().Count;
        Require(appServerCommands == 0, "isolated settings cannot start a Codex account CLI");
        Seed();
        using var runtime = new MonitorRuntime();
        suiteRuntime = runtime;
        foreach (var kind in new[] { "ModelPricesWindow", "SubscriptionPlanWindow", "ResetOpportunityWindow" })
        {
            var dialog = OpenDialog(kind, runtime);
            await WaitLoadedAsync(dialog);
            Require(dialog.SaveButton.IsEnabled, kind + " normal save enabled");
            Require(dialog.StatusText.ToolTip is null, kind + " normal tooltip clear");
            dialog.Window.Close();
            await dialog.Completion.WaitAsync(Budget);
            Require(ClosedWindows.Contains(dialog.Window), kind + " real Closed");
            Results.Add(new { check = "normal-load", window = kind, saveEnabled = true });
        }

        foreach (var kind in new[] { "ModelPricesWindow", "SubscriptionPlanWindow", "ResetOpportunityWindow" })
            await CheckFailedLoadAndRetryAsync(kind, runtime);
        foreach (var kind in new[] { "ModelPricesWindow", "SubscriptionPlanWindow", "ResetOpportunityWindow" })
            await CheckFailedSaveAndRetryAsync(kind, runtime);

        await CheckDisplaySlotsAsync(runtime);
        var stop = await runtime.StopAsync(Budget);
        Require(stop.Completed, "runtime drained");
        Require(Windows.All(ClosedWindows.Contains), "every window raised Closed");
        Require(!Directory.EnumerateFiles(logRoot, "*", SearchOption.AllDirectories).Any(), "no source logs touched");
        Results.Add(new { check = "isolation-and-shutdown", isolatedRoot, logRoot, settingsPath, pricePath,
            windowsShown = Windows.Count, allClosed = true, mainWindowCreated = false, appServerCommands,
            sharedNetworkStarted = false, runtimeDrained = true });
    }

    private static void Seed()
    {
        var prices = PriceSettingsStore.Defaults();
        prices.CodexPresets.Insert(0, new PricePreset
        {
            Group = PricePresetGroups.Codex, Provider = "Probe vendor", Model = "phase4-fixture-model",
            CurrencySymbol = "$", UnitLabel = "USD / 1M tokens", Divisor = 1_000_000m,
            UncachedInput = 3.21m, CachedInput = .32m, Output = 6.54m, Source = "isolated UI fixture"
        });
        PriceSettingsStore.Save(prices);
        var now = BeijingClock.Now;
        SubscriptionPlanStore.Save(new[]
        {
            new SubscriptionPlanRecord { Id = "phase4-plan", StartLocal = now.AddDays(-1), EndLocal = now.AddDays(29), PlanName = "Probe plan", AmountCny = 123.45m }
        });
        ResetOpportunityStore.Save(new[]
        {
            new ResetOpportunityRecord { Id = "phase4-reset", GrantedLocal = now.AddDays(-1), ExpiresLocal = now.AddDays(29), Note = "isolated reset fixture" }
        });
        _ = UsageCacheStore.Load();
    }

    private static async Task CheckFailedLoadAndRetryAsync(string kind, MonitorRuntime runtime)
    {
        var path = kind == "ModelPricesWindow" ? pricePath : settingsPath;
        var healthy = Backup(path);
        var dialog = default(DialogHandle);
        try
        {
            File.WriteAllBytes(path, CorruptBytes);
            dialog = OpenDialog(kind, runtime);
            await WaitLoadedAsync(dialog);
            Require(!dialog.SaveButton.IsEnabled, kind + " save disabled after failed load");
            Require(dialog.RetryLoadButton.IsEnabled, kind + " retry available");
            var status = dialog.StatusText;
            Require(status.Text.Contains("读取失败") && status.ToolTip is not null, kind + " read warning visible");
            if (dialog.Window is SubscriptionPlanWindow plans)
            {
                Require(plans.CurrentPlanText.Text == "暂不可用", "failed plan load never says no active plan");
                Require(plans.CurrentPlanDetailText.Text.Contains("读取失败"), "plan header explains read failure");
                Require(plans.PlanRecordCountText.Text == "读取失败", "failed plan load never says zero rows");
            }
            else if (dialog.Window is ResetOpportunityWindow resets)
            {
                Require(resets.AvailableCountText.Text == "暂不可用", "failed reset load never reports available count");
                Require(resets.ExpirySummaryText.Text == "读取失败", "reset expiry explains read failure");
                Require(resets.ResetRecordCountText.Text == "读取失败", "failed reset load never says zero rows");
            }
            dialog.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var restore = dialog.Window is ModelPricesWindow prices ? prices.RestoreButton : FindButton(dialog.Window, "恢复示例");
            Require(restore is { IsEnabled: false }, "restore disabled after failed load");
            restore!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            // Account import/sync is intentionally never invoked: a regression
            // in its UI guard must not give this fixture access to real auth or
            // a network service. Assert its disabled entry point instead.
            if (kind == "SubscriptionPlanWindow") Require(FindButton(dialog.Window, "从 Codex 导入") is { IsEnabled: false }, "account import disabled after failed load");
            if (kind == "ResetOpportunityWindow") Require(FindButton(dialog.Window, "从 Codex 同步") is { IsEnabled: false }, "network sync disabled after failed load");
            Require(ReadBytes(path).SequenceEqual(CorruptBytes), "disabled actions preserve corrupt file bytes");
            await RenderAsync(dialog.Window, kind + "-load-failure.png");
            Restore(path, healthy);
            dialog.RetryLoadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitLoadedAsync(dialog);
            Require(dialog.SaveButton.IsEnabled, kind + " retry recovers");
            Require(dialog.StatusText.ToolTip is null, kind + " retry clears warning");
            Require(dialog.RetryLoadButton.Visibility == Visibility.Collapsed, "retry hidden after success");
            var row = FixtureRow(dialog.Grid);
            if (kind != "ModelPricesWindow")
            {
                if (row is SubscriptionPlanWindow.SubscriptionPlanRow plan) plan.AmountText = "333.33";
                else ((ResetOpportunityWindow.ResetOpportunityRow)row).Note = "reload failure preserves unsaved edit";
                var summary = dialog.Window is SubscriptionPlanWindow planWindow
                    ? planWindow.CurrentPlanText : ((ResetOpportunityWindow)dialog.Window).AvailableCountText;
                var header = summary.Text;
                _ = Backup(path);
                File.WriteAllBytes(path, CorruptBytes);
                dialog.RetryLoadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitLoadedAsync(dialog);
                Require(FixtureRow(dialog.Grid) is SubscriptionPlanWindow.SubscriptionPlanRow { AmountText: "333.33" }
                    or ResetOpportunityWindow.ResetOpportunityRow { Note: "reload failure preserves unsaved edit" },
                    "failed reload preserves unsaved editing");
                Require(summary.Text == header && header != "暂不可用", "failed reload preserves prior summary");
                Restore(path, healthy);
                dialog.RetryLoadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitLoadedAsync(dialog);
                Require(dialog.StatusText.ToolTip is null, "second recovery clears warning");
            }
            Results.Add(new { check = "failed-load-and-retry", window = kind, staticCacheDidNotMaskFailure = true,
                saveAndOverwriteDisabled = true, corruptBytesPreserved = true, originalRowsRecovered = true, tooltipCleared = true,
                initialHeaderNotMisleading = true, reloadRetainsEdits = kind != "ModelPricesWindow" ? (bool?)true : null });
        }
        finally
        {
            Restore(path, healthy);
            if (dialog is not null && !ClosedWindows.Contains(dialog.Window)) dialog.Window.Close();
            if (dialog is not null) await dialog.Completion.WaitAsync(Budget);
        }
    }

    private static async Task CheckFailedSaveAndRetryAsync(string kind, MonitorRuntime runtime)
    {
        var path = kind == "ModelPricesWindow" ? pricePath : settingsPath;
        var dialog = OpenDialog(kind, runtime);
        await WaitLoadedAsync(dialog);
        Require(dialog.SaveButton.IsEnabled, kind + " ready to edit");
        var grid = dialog.Grid;
        var row = FixtureRow(dialog.Grid);
        if (row is ModelPriceRow price)
        {
            var preset = price.Preset.Clone();
            preset.UncachedInput = 4.5678m;
            price.Replace(preset);
        }
        else if (row is SubscriptionPlanWindow.SubscriptionPlanRow plan) plan.AmountText = "246.80";
        else ((ResetOpportunityWindow.ResetOpportunityRow)row).Note = "phase4 unsaved edit retained";
        grid.SelectedItem = row;
        grid.ScrollIntoView(row);
        var healthy = Backup(path);
        try
        {
            File.WriteAllBytes(path, CorruptBytes);
            dialog.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => dialog.SaveButton.IsEnabled, kind + " failed save finishes");
            Require(!ClosedWindows.Contains(dialog.Window) && !dialog.Completion.IsCompleted, kind + " failed save keeps dialog open");
            Require(FixtureRow(dialog.Grid) is ModelPriceRow { Preset.UncachedInput: 4.5678m }
                or SubscriptionPlanWindow.SubscriptionPlanRow { AmountText: "246.80" }
                or ResetOpportunityWindow.ResetOpportunityRow { Note: "phase4 unsaved edit retained" },
                kind + " unsaved value preserved");
            Require(dialog.SaveButton.IsEnabled, kind + " can retry save directly");
            var status = dialog.StatusText;
            Require(status.Text.Contains("保存失败") && status.ToolTip is not null, kind + " save failure visible");
            Require(ReadBytes(path).SequenceEqual(CorruptBytes), kind + " failed save does not overwrite bad data");
            await RenderAsync(dialog.Window, kind + "-save-failure.png");
        }
        finally { Restore(path, healthy); }

        dialog.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntilAsync(() => dialog.Completion.IsCompleted, kind + " successful retry closes dialog");
        Require(await dialog.Completion.WaitAsync(Budget) == true && ClosedWindows.Contains(dialog.Window), kind + " DialogResult true after actual save");
        using var diagnostics = CacheOperationDiagnostics.Begin();
        var persisted = kind switch
        {
            "ModelPricesWindow" => PriceSettingsStore.Load(forceReload: true).CodexPresets.Single(item => item.Model == "phase4-fixture-model").UncachedInput == 4.5678m,
            "SubscriptionPlanWindow" => SubscriptionPlanStore.Load(forceReload: true).Single(item => item.Id == "phase4-plan").AmountCny == 246.80m,
            _ => ResetOpportunityStore.Load(forceReload: true).Single(item => item.Id == "phase4-reset").Note == "phase4 unsaved edit retained"
        };
        Require(persisted && diagnostics.Warnings.Count == 0, kind + " edit persisted to healthy storage");
        Results.Add(new { check = "failed-save-and-retry", window = kind, dialogRemainedOpen = true,
            editPreserved = true, corruptBytesPreserved = true, retryDialogResult = true, persisted = true });
    }

    private static object FixtureRow(DataGrid grid) =>
        grid.Items.Cast<object>().Single(row =>
            row is ModelPriceRow { Preset.Model: "phase4-fixture-model" }
                or SubscriptionPlanWindow.SubscriptionPlanRow { Id: "phase4-plan" }
                or ResetOpportunityWindow.ResetOpportunityRow { Id: "phase4-reset" });

    private static DialogHandle OpenDialog(string kind, MonitorRuntime runtime)
    {
        Window window = kind switch
        {
            "ModelPricesWindow" => new ModelPricesWindow(PricePresetGroups.Codex, runtime),
            "PriceSettingsWindow" => new PriceSettingsWindow(PricePresetGroups.Codex, runtime),
            "SubscriptionPlanWindow" => new SubscriptionPlanWindow(runtime),
            "ResetOpportunityWindow" => new ResetOpportunityWindow(runtime),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -20000;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        Windows.Add(window);
        window.Closed += (_, _) => ClosedWindows.Add(window);
        var completion = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Dispatcher.BeginInvoke(new Action(() =>
        {
            try { completion.TrySetResult(window.ShowDialog()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }));
        return window switch
        {
            ModelPricesWindow w => new(w, completion.Task, w.SaveButton, w.RetryLoadButton, w.StatusText, w.PriceGrid),
            PriceSettingsWindow w => new(w, completion.Task, w.SaveButton, w.RetryLoadButton, w.StatusText, w.SlotGrid),
            SubscriptionPlanWindow w => new(w, completion.Task, w.SaveButton, w.RetryLoadButton, w.StatusText, w.PlansGrid),
            ResetOpportunityWindow w => new(w, completion.Task, w.SaveButton, w.RetryLoadButton, w.StatusText, w.ResetGrid),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    private static async Task CheckDisplaySlotsAsync(MonitorRuntime runtime)
    {
        var healthy = Backup(pricePath);
        var dialog = OpenDialog("PriceSettingsWindow", runtime);
        await WaitLoadedAsync(dialog);
        Require(dialog.SaveButton.IsEnabled, "display settings loaded");
        var grid = dialog.Grid;
        var rows = ((IEnumerable)grid.ItemsSource).Cast<PriceDisplaySlotRow>().ToArray();
        Require(rows.Length == 10, "exactly ten display slots");
        rows[0].SelectedProvider = "OpenAI";
        Require(rows[0].Models.All(model => model.Provider == "OpenAI"), "provider filters models");
        rows[0].SelectedModel = rows[0].Models.Single(model => model.ModelId == "gpt-6.1-sol");
        rows[1].Clear();
        var tabs = ((PriceSettingsWindow)dialog.Window).SourceTabs;
        tabs.SelectedIndex = UsageSourceRegistry.IndexOf(UsageSource.Dsh);
        var dshRows = ((IEnumerable)grid.ItemsSource).Cast<PriceDisplaySlotRow>().ToArray();
        Require(dshRows.Length == 10 && dshRows[0].SelectedModel!.Provider == "DeepSeek", "sources have independent selections");
        tabs.SelectedIndex = UsageSourceRegistry.IndexOf(UsageSource.Codex);
        Require(rows[0].SelectedModel!.ModelId == "gpt-6.1-sol" && rows[1].SelectedModel is null, "switching sources retains edits");
        // Open the child through the actual settings entry, then confirm a draft.
        _ = dialog.Window.Dispatcher.BeginInvoke(new Action(() =>
            ((PriceSettingsWindow)dialog.Window).ModelPricesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
        await WaitUntilAsync(() => Application.Current.Windows.OfType<ModelPricesWindow>().Any(window => window.IsLoaded &&
            window.SaveButton.IsEnabled), "model prices entry opens");
        var child = Application.Current.Windows.OfType<ModelPricesWindow>().Single();
        Windows.Add(child);
        child.Closed += (_, _) => ClosedWindows.Add(child);
        var filter = child.ProviderFilter;
        filter.SelectedItem = "OpenAI";
        var prices = child.PriceGrid;
        Require(prices.Items.Cast<ModelPriceRow>().All(row => row.Provider == "OpenAI"), "price page provider filter");
        var sol = prices.Items.Cast<ModelPriceRow>().Single(row => row.Preset.ModelId == "gpt-6.1-sol");
        var edited = sol.Preset.Clone();
        edited.UncachedInput = 3m;
        sol.Replace(edited);
        child.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntilAsync(() => ClosedWindows.Contains(child), "confirmed model prices closes");
        await WaitUntilAsync(() => grid.Items.Cast<PriceDisplaySlotRow>().First().SelectedModel?.UncachedInput == 3m,
            "parent receives confirmed prices");
        await dialog.Window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Require(ReadBytes(pricePath).SequenceEqual(healthy), "child confirmation does not persist before parent save");
        rows = ((IEnumerable)grid.ItemsSource).Cast<PriceDisplaySlotRow>().ToArray();
        Require(rows[0].SelectedModel!.UncachedInput == 3m, "confirmed prices refresh selected slot");
        dialog.Window.Close();
        await dialog.Completion.WaitAsync(Budget);
        Require(ReadBytes(pricePath).SequenceEqual(healthy), "cancelling settings discards confirmed child edits");

        // The new display editor also protects corrupt files and retains failed-save edits.
        File.WriteAllBytes(pricePath, CorruptBytes);
        dialog = OpenDialog("PriceSettingsWindow", runtime);
        await WaitLoadedAsync(dialog);
        Require(!dialog.SaveButton.IsEnabled &&
            !((PriceSettingsWindow)dialog.Window).ModelPricesButton.IsEnabled, "failed display load disables editing");
        Require(ReadBytes(pricePath).SequenceEqual(CorruptBytes), "failed display load preserves corrupt data");
        Restore(pricePath, healthy);
        dialog.RetryLoadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntilAsync(() => dialog.SaveButton.IsEnabled, "display load retry");
        grid = dialog.Grid;
        rows = ((IEnumerable)grid.ItemsSource).Cast<PriceDisplaySlotRow>().ToArray();
        rows[0].SelectedProvider = "OpenAI";
        rows[0].SelectedModel = rows[0].Models.Single(model => model.ModelId == "gpt-6.1-sol");
        rows[1].Clear();
        File.WriteAllBytes(pricePath, CorruptBytes);
        dialog.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntilAsync(() => dialog.SaveButton.IsEnabled, "display save failure ends");
        Require(!ClosedWindows.Contains(dialog.Window) && rows[0].SelectedModel!.ModelId == "gpt-6.1-sol" &&
            ReadBytes(pricePath).SequenceEqual(CorruptBytes), "display save failure preserves edits and corrupt file");
        Restore(pricePath, healthy);
        dialog.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(await dialog.Completion.WaitAsync(Budget) == true, "display save retry closes with true");
        var saved = PriceSettingsStore.Load(forceReload: true);
        Require(saved.DisplaySlotsForGroup(PricePresetGroups.Codex).Count == 10 &&
            saved.DisplayPresetsForGroup(PricePresetGroups.Codex)[0].ModelId == "gpt-6.1-sol" &&
            saved.DisplaySlotsForGroup(PricePresetGroups.Codex)[1] == "", "ten selections and empty slot persisted");
        Results.Add(new { check = "ten-display-slots", providerModelBinding = true, independentSources = true,
            nestedPriceEntry = true, draftCancelSafe = true, corruptLoadAndSaveSafe = true, saved = true });
    }

    private static Task WaitLoadedAsync(DialogHandle dialog) =>
        WaitUntilAsync(() => dialog.Window.IsLoaded && dialog.RetryLoadButton.IsEnabled, "window load finishes");

    private static byte[] Backup(string path)
    {
        SafePath(path);
        if (path == settingsPath)
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
        }
        return File.ReadAllBytes(path);
    }

    private static void Restore(string path, byte[] healthy)
    {
        SafePath(path);
        SqliteConnection.ClearAllPools();
        File.WriteAllBytes(path, healthy);
    }

    private static byte[] ReadBytes(string path)
    {
        SafePath(path);
        if (path == settingsPath) SqliteConnection.ClearAllPools();
        return File.ReadAllBytes(path);
    }

    private static string SafePath(string path)
    {
        var full = Path.GetFullPath(path);
        Require(full.StartsWith(isolatedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "fixture remains inside isolated root");
        return full;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > Budget) throw new TimeoutException(description);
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

    private static Button? FindButton(DependencyObject parent, string content)
    {
        if (parent is Button button && Equals(button.Content, content)) return button;
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            if (FindButton(child, content) is { } found) return found;
        return null;
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException("Probe failed: " + message); }
    private static void WriteReport(bool passed, string? error) =>
        ProbeReport.Write(outputRoot, "settings", passed, error, Results);
    private sealed record DialogHandle(Window Window, Task<bool?> Completion,
        Button SaveButton, Button RetryLoadButton, TextBlock StatusText, DataGrid Grid);
}
