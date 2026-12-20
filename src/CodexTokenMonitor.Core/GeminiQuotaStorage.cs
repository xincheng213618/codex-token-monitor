using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexTokenMonitor;

internal static class GeminiQuotaStorage
{
    internal const string UnavailableAccountId = "antigravity-account-unavailable";
    private static readonly AsyncLocal<AccountScope?> CurrentScope = new();
    private static readonly object StatuslineGate = new();

    public static string? CurrentAccountId => CurrentScope.Value?.Id;

    public static string SharedRoot => Path.Combine(MonitorCachePaths.LocalAppData, GeminiUsageReader.CacheFolder);

    public static string Root => CurrentScope.Value?.Folder is { } folder ? Path.Combine(SharedRoot, "accounts", folder) : SharedRoot;

    private static string StatuslineAccountPath => Path.Combine(SharedRoot, "statusline-account.json");

    internal static void ObserveStatuslineAccount(string? accountId)
    {
        lock (StatuslineGate)
        {
            var previous = ReadStatuslineAccount();
            if (previous is not null && previous.AccountId == accountId) return;

            var start = accountId is not null && previous?.AccountId is null
                ? previous?.SinceUtc ?? DateTimeOffset.UnixEpoch : DateTimeOffset.UtcNow;
            var path = StatuslineAccountPath;
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(SharedRoot);
                File.WriteAllText(temporary, JsonSerializer.Serialize(new StatuslineAccount(accountId, start)));
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal static DateTimeOffset? GetSharedStatuslineStart() => CurrentAccountId is { } accountId && accountId != UnavailableAccountId &&
        ReadStatuslineAccount() is { } session && session.AccountId == accountId ? session.SinceUtc : null;

    private static StatuslineAccount? ReadStatuslineAccount()
    {
        try { return JsonSerializer.Deserialize<StatuslineAccount>(File.ReadAllText(StatuslineAccountPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private sealed record StatuslineAccount(string? AccountId, DateTimeOffset SinceUtc);

    // Capture the account for each operation so an in-flight read or write stays in its original scope.
    public static IDisposable UseAccount(string? accountId)
    {
        var scope = new AccountScope(accountId, CurrentScope.Value);
        CurrentScope.Value = scope;
        return scope;
    }

    private sealed class AccountScope(string? id, AccountScope? previous) : IDisposable
    {
        public string? Id { get; } = id;
        public string? Folder { get; } = id is null ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

        public void Dispose()
        {
            if (ReferenceEquals(CurrentScope.Value, this)) CurrentScope.Value = previous;
        }
    }
}
