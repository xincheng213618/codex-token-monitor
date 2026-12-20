using System.IO;
using System.Text.Json;

namespace CodexTokenMonitor.Wpf.Probes;

internal static class GeminiAccountsProbe
{
    private const string First = "first@example.test";
    private const string Second = "second@example.test";
    private const string Third = "third@example.test";
    private const string Active = GeminiAccountService.ActiveTarget;

    public static void Run(string output)
    {
        var store = new FakeStore();
        var desktop = new FakeDesktop();
        var fallbackPresent = false;
        var service = new GeminiAccountService(store, () => desktop, () => fallbackPresent);
        Check(service.ReadQuotaAccountId() is null, "Legacy quota remains selected until an account is saved.");

        store.Write(Active, "antigravity", MakeCredential(First, "initial"));
        Check(service.ReadState() is { CurrentEmail: First, Accounts.Count: 0 }, "Opening the account manager only reads state.");
        var first = service.SynchronizeCurrent().Accounts.Single();
        Check(first.Email == First, "Refreshing synchronizes the signed-in account to the saved list.");
        var updatedFirst = MakeCredential(First, "refreshed");
        store.Write(Active, "antigravity", updatedFirst);
        Check(service.SynchronizeCurrent().Accounts.Single().Id == first.Id &&
              store.GetBytes(GeminiAccountService.ProfilePrefix + first.Id).AsSpan().SequenceEqual(updatedFirst),
            "Refreshing an existing account updates its credentials without creating a duplicate.");
        store.Write(Active, "antigravity", MakeCredential(Second, "initial"));
        var second = service.SynchronizeCurrent().Accounts.Single(account => account.Email == Second);
        Check(service.ReadQuotaAccountId() == second.Id, "Quotas use the current account scope.");

        var refreshed = MakeCredential(Second, "refreshed-on-exit");
        desktop.DuringStop = () => store.Write(Active, "antigravity", refreshed);
        service.SwitchAsync(first.Id).GetAwaiter().GetResult();
        Check(service.ReadState().CurrentEmail == First && desktop.IsRunning, "A saved account is restored and the app restarted.");
        Check(store.GetBytes(GeminiAccountService.ProfilePrefix + second.Id).AsSpan().SequenceEqual(refreshed),
            "A token refresh during shutdown is saved before switching.");
        Check(service.ReadQuotaAccountId() == first.Id, "Quotas move to the new scope.");

        desktop.DuringStop = null;
        desktop.FailNextStart = true;
        var firstBefore = store.GetBytes(Active).ToArray();
        MustFail(() => service.SwitchAsync(second.Id).GetAwaiter().GetResult());
        Check(service.ReadState().CurrentEmail == First && desktop.IsRunning &&
              store.GetBytes(Active).AsSpan().SequenceEqual(firstBefore), "Launch failure restores and relaunches the original login.");

        desktop.FailNextStart = true;
        MustFail(() => service.AddAccountAsync().GetAwaiter().GetResult());
        Check(service.ReadState().CurrentEmail == First && desktop.IsRunning,
            "A failed launch into native sign-in restores the original login.");
        service.AddAccountAsync().GetAwaiter().GetResult();
        Check(service.ReadState() is { CurrentEmail: null, Accounts.Count: 2 } && desktop.IsRunning,
            "Adding an account opens native sign-in and keeps both saved accounts.");
        Check(service.SynchronizeCurrent() is { CurrentEmail: null, Accounts.Count: 2 },
            "Refreshing while signed out still displays the saved accounts.");
        service.SwitchAsync(first.Id).GetAwaiter().GetResult();

        store.Write(Active, "antigravity", MakeCredential(First, "mismatch", jwtEmail: Second));
        var stops = desktop.Stops;
        MustFail(() => service.SwitchAsync(second.Id).GetAwaiter().GetResult());
        Check(desktop.Stops == stops, "Conflicting local identity claims are rejected before closing the app.");
        Check(service.ReadQuotaAccountId() == GeminiAccountService.UnavailableQuotaAccountId,
            "Unrecognized identity cannot write to another account's quota history.");

        store.Delete(Active);
        fallbackPresent = true;
        Check(service.SynchronizeCurrent() is { CurrentEmail: null, Accounts.Count: 2 },
            "Refreshing with unsupported storage leaves the saved accounts intact.");
        MustFail(() => service.SwitchAsync(second.Id).GetAwaiter().GetResult());
        Check(desktop.Stops == stops, "The file-backed setup is left to native sign-in.");

        fallbackPresent = false;
        service.SwitchAsync(second.Id).GetAwaiter().GetResult();
        service.Remove(second.Id);
        Check(service.ReadState().CurrentEmail == Second && service.ReadState().Accounts.Single().Id == first.Id,
            "Removing a saved account leaves the active native session intact.");

        VerifyThreeAccounts(output);
        VerifyWindowsCredentialRoundTrip();
        ProbeReport.Write(output, "gemini-accounts", true, null, new object[]
        {
            "Account sync, repeat refresh, signed-out refresh, native sign-in preparation, scoped quota identity, refresh during shutdown, launch-failure rollback, invalid identity, removal, and isolated Windows credential I/O passed.",
            "Three profiles, third-to-first switch, desktop and CLI mismatch protection, unverified quota rejection, mid-query account changes, and recovery passed.",
        });
    }

    private static void VerifyThreeAccounts(string output)
    {
        using var cache = MonitorCachePaths.PushLocalAppDataRoot(Path.Combine(output, "accounts"));
        using var sample = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
        {
            ["unrelated"] = Second, ["agy.onboarding.lastLoginUsername"] = Third
        }));
        Check(AntigravityDesktop.ReadLoginHint(sample) == Third, "Read only the desktop's last-login field.");
        var store = new FakeStore();
        var desktop = new FakeDesktop();
        string? hint = null;
        var service = new GeminiAccountService(store, () => desktop, () => false,
            GeminiQuotaStorage.ObserveStatuslineAccount, () => hint);
        foreach (var email in new[] { First, Second, Third })
        {
            hint = email;
            store.Write(Active, "antigravity", MakeCredential(email, "saved"));
            Check(service.SynchronizeCurrent(email).Added, "Each login adds a different profile.");
        }
        var initial = service.SynchronizeCurrent();
        Check(initial is { Added: false, CurrentEmail: Third, Accounts.Count: 3 }, "Repeat refresh preserves three accounts.");
        var firstId = initial.Accounts.Single(a => a.Email == First).Id;
        var thirdId = initial.Accounts.Single(a => a.Email == Third).Id;
        var firstTarget = GeminiAccountService.ProfilePrefix + firstId;
        var originalFirst = store.GetBytes(firstTarget).ToArray();
        var now = BeijingClock.Now;
        var snapshot = new GeminiRateLimitSnapshot(now, new(19.9, now.AddHours(4), now), new(73.2, now.AddDays(1), now));
        var thirdQuota = new GeminiCliQuotaReadResult(GeminiCliQuotaReadStatus.Success, snapshot, Third);
        Check(service.CommitQuotaRead(Third, thirdQuota) is null && GeminiRateLimitLog.ReadLastCliWeek(thirdId)?.UsedPercent == 73.2,
            "Verified quota is written under the third identity.");

        // Reproduce a desktop still reporting the third identity after the Windows slot changed to the first.
        store.Write(Active, "antigravity", MakeCredential(First, "disputed"));
        var disputed = service.SynchronizeCurrent();
        Check(disputed.CurrentEmail is null && disputed.Login.DesktopConflict && disputed.Login.QueryEmail is null &&
              service.ReadQuotaSession().AccountId == GeminiAccountService.UnavailableQuotaAccountId &&
              store.GetBytes(firstTarget).AsSpan().SequenceEqual(originalFirst),
            "A stale Windows label cannot claim the running desktop session or replace a saved profile.");
        Check(service.CommitQuotaRead(First, thirdQuota with { AccountEmail = First }) is not null &&
              GeminiRateLimitLog.ReadLastCliWeek(firstId) is null, "A conflicting desktop blocks even a matching CLI label.");
        MustFail(() => service.SwitchAsync(firstId).GetAwaiter().GetResult());
        Check(desktop.Stops == 0, "An unconfirmed session needs the warning before leaving it.");
        desktop.DuringStop = () => hint = First;
        service.SwitchAsync(firstId, allowUnconfirmed: true).GetAwaiter().GetResult();
        Check(desktop.Stops == 1 && store.GetBytes(Active).AsSpan().SequenceEqual(originalFirst) &&
              store.GetBytes(firstTarget).AsSpan().SequenceEqual(originalFirst),
            "Reselecting the disputed Windows account actually restores the saved login without overwriting it.");
        desktop.DuringStop = null;

        Check(service.CommitQuotaRead(First, thirdQuota) is not null &&
              service.ReadQuotaSession() is { Email: null, QueryEmail: First, CliConflict: not null } &&
              GeminiRateLimitLog.ReadLastCliWeek(firstId) is null, "The third account's quota cannot be attributed to the first.");
        store.Write(Active, "antigravity", MakeCredential(First, "cli-disputed"));
        Check(service.SynchronizeCurrent().CurrentEmail is null && store.GetBytes(firstTarget).AsSpan().SequenceEqual(originalFirst),
            "A CLI mismatch prevents profile replacement on refresh.");
        var rows = MainWindow.ReadGeminiWeeklyAccounts(initial.Accounts, null, null, now, true, First);
        Check(rows.Count == 3 && rows.All(row => !row.IsCurrent) && rows.Single(row => row.Email == First).Amount == "待核对",
            "All three accounts remain visible without an incorrect current badge.");

        var correct = thirdQuota with { AccountEmail = First, Snapshot = snapshot with { SevenDay = new(25, now.AddDays(3), now) } };
        Check(service.CommitQuotaRead(First, correct) is null && service.ReadQuotaSession().Email == First,
            "A fresh matching read recovers the account.");
        Check(service.CommitQuotaRead(First, thirdQuota with { AccountEmail = null }) is not null &&
              service.CommitQuotaRead(First, new(GeminiCliQuotaReadStatus.UnverifiedAccount)) is not null &&
              GeminiRateLimitLog.ReadLastCliWeek(firstId)?.UsedPercent == 25, "Unverified readings cannot replace a verified balance.");

        store.Write(Active, "antigravity", MakeCredential(Third, "new"));
        hint = Third;
        Check(service.CommitQuotaRead(First, correct) is not null && GeminiRateLimitLog.ReadLastCliWeek(thirdId)?.UsedPercent == 73.2,
            "A login change during an outstanding read discards the result.");
        MustFail(() => service.SynchronizeCurrent(First));
        desktop.DuringStop = () => hint = First;
        service.SwitchAsync(firstId).GetAwaiter().GetResult();
        Check(service.ReadState() is { CurrentEmail: First, Accounts.Count: 3 }, "Third-to-first switch preserves all three profiles.");
    }

    private static void VerifyWindowsCredentialRoundTrip()
    {
        var store = new GeminiWindowsCredentialStore();
        var prefix = $"CodexTokenMonitor:GeminiProbe:{Guid.NewGuid():N}:";
        var name = prefix + "test";
        var payload = MakeCredential(First, "native-probe");
        try
        {
            Check(store.Read(name) is null, "The unique test credential does not already exist.");
            store.Write(name, First, payload);
            using var read = store.Read(name);
            Check(read is not null && read.Blob.AsSpan().SequenceEqual(payload), "The Windows credential round-trips exactly.");
            Check(store.ListProfiles(prefix).Single().Email == First, "The scoped list returns the saved profile metadata.");
        }
        finally { store.Delete(name); }
        Check(store.Read(name) is null, "The test credential was removed.");
    }

    private static byte[] MakeCredential(string email, string tag, string? jwtEmail = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            id_token_email = email,
            id_token = jwtEmail is null ? null : "header." +
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { email = jwtEmail })).TrimEnd('=') + ".signature",
            auth_method = "consumer",
            token = new { access_token = "synthetic-access", refresh_token = $"synthetic-refresh-{tag}" },
        });

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void MustFail(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected the operation to fail.");
    }

    private sealed class FakeStore : IGeminiCredentialStore
    {
        private readonly Dictionary<string, (string? User, byte[] Blob)> entries = new();
        public GeminiCredential? Read(string target) => entries.TryGetValue(target, out var entry)
            ? new GeminiCredential(entry.User, entry.Blob.ToArray()) : null;
        public IReadOnlyList<GeminiSavedAccount> ListProfiles(string prefix) => entries
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(pair => new GeminiSavedAccount(pair.Key[prefix.Length..], pair.Value.User!)).ToArray();
        public void Write(string target, string? userName, byte[] blob) => entries[target] = (userName, blob.ToArray());
        public void Delete(string target) => entries.Remove(target);
        public byte[] GetBytes(string target) => entries[target].Blob;
    }

    private sealed class FakeDesktop : IAntigravityDesktop
    {
        public bool IsRunning { get; private set; } = true;
        public int Stops { get; private set; }
        public bool FailNextStart { get; set; }
        public Action? DuringStop { get; set; }
        public Task StopAsync()
        {
            Stops++;
            DuringStop?.Invoke();
            IsRunning = false;
            return Task.CompletedTask;
        }

        public void EnsureStopped() => Check(!IsRunning, "The desktop must stop before writing active credentials.");
        public void Start()
        {
            if (FailNextStart)
            {
                FailNextStart = false;
                throw new InvalidOperationException("synthetic launch failure");
            }
            IsRunning = true;
        }
    }
}
