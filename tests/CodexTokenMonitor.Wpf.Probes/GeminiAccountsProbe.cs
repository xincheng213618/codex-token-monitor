using System.Text.Json;

namespace CodexTokenMonitor.Wpf.Probes;

internal static class GeminiAccountsProbe
{
    private const string First = "first@example.test";
    private const string Second = "second@example.test";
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

        VerifyWindowsCredentialRoundTrip();
        ProbeReport.Write(output, "gemini-accounts", true, null, new object[]
        {
            "Account sync, repeat refresh, signed-out refresh, native sign-in preparation, scoped quota identity, refresh during shutdown, launch-failure rollback, invalid identity, removal, and isolated Windows credential I/O passed.",
        });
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
