using System.IO;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexTokenMonitor;

internal sealed record GeminiSavedAccount(string Id, string Email);

internal sealed record GeminiAccountState(string? CurrentEmail, IReadOnlyList<GeminiSavedAccount> Accounts);

internal interface IAntigravityDesktop
{
    bool IsRunning { get; }
    Task StopAsync();
    void EnsureStopped();
    void Start();
}

internal sealed class GeminiAccountService(
    IGeminiCredentialStore store,
    Func<IAntigravityDesktop> findDesktop,
    Func<bool> hasFallbackCredential,
    Action<string?>? observeStatuslineAccount = null)
{
    internal const string ActiveTarget = "gemini:antigravity";
    internal const string ProfilePrefix = "CodexTokenMonitor:Gemini:";
    internal const string UnavailableQuotaAccountId = "antigravity-account-unavailable";

    private const string LockName = @"Local\CodexTokenMonitor.GeminiAccounts";
    private const string AntigravityCredentialUser = "antigravity";
    internal static SemaphoreSlim QuotaSessionGate { get; } = new(1, 1);

    public static GeminiAccountService Instance { get; } = new(
        new GeminiWindowsCredentialStore(),
        AntigravityDesktop.Find,
        () => File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini", "jetski-standalone-oauth-token")), GeminiQuotaStorage.ObserveStatuslineAccount);

    public GeminiAccountState ReadState() => ReadState(synchronizeCurrent: false);

    public GeminiAccountState SynchronizeCurrent() => WithAccountLock(() => ReadState(synchronizeCurrent: true));

    private GeminiAccountState ReadState(bool synchronizeCurrent)
    {
        using var active = hasFallbackCredential() ? null : store.Read(ActiveTarget);
        var email = TryReadEmail(active);
        if (synchronizeCurrent && email is not null) SaveProfile(active!, email);
        return new GeminiAccountState(email, ReadProfiles());
    }

    public IReadOnlyList<GeminiSavedAccount> ReadSavedAccounts()
    {
        if (MonitorCachePaths.IsIsolated && ReferenceEquals(this, Instance)) return [];
        try { return ReadProfiles(); }
        catch (InvalidOperationException) { return []; }
    }

    public string? ReadCurrentEmail() => ReadCurrentEmail(observeStatusline: false);

    internal (string? AccountId, string? Email) ReadQuotaSession()
    {
        if (MonitorCachePaths.IsIsolated && ReferenceEquals(this, Instance)) return (null, null);
        var email = ReadCurrentEmail(observeStatusline: true);
        return (email is null ? UnavailableQuotaAccountId : AccountId(email), email);
    }

    private string? ReadCurrentEmail(bool observeStatusline)
    {
        if (MonitorCachePaths.IsIsolated && ReferenceEquals(this, Instance)) return null;
        try
        {
            using var gate = new Mutex(false, LockName);
            if (!TryEnter(gate)) return null;
            try
            {
                if (hasFallbackCredential()) return null;
                using var active = store.Read(ActiveTarget);
                var email = TryReadEmail(active);
                if (observeStatusline && email is not null) observeStatuslineAccount?.Invoke(AccountId(email));
                return email;
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public string? ReadQuotaAccountId()
    {
        if (MonitorCachePaths.IsIsolated && ReferenceEquals(this, Instance)) return null;
        try
        {
            if (ReadProfiles().Length == 0) return null;
            return ReadCurrentEmail(observeStatusline: true) is { } email ? AccountId(email) : UnavailableQuotaAccountId;
        }
        catch (InvalidOperationException)
        {
            return UnavailableQuotaAccountId;
        }
    }

    public void Remove(string accountId) => UpdateAccounts(() => store.Delete(ProfileTarget(accountId)));

    public Task SwitchAsync(string accountId) => ChangeSessionAsync(accountId);

    public Task AddAccountAsync() => ChangeSessionAsync(null);

    private async Task ChangeSessionAsync(string? accountId)
    {
        await QuotaSessionGate.WaitAsync().ConfigureAwait(false);
        try { await Task.Run(() => UpdateAccounts(() => ChangeSession(accountId))).ConfigureAwait(false); }
        finally { QuotaSessionGate.Release(); }
    }

    private void ChangeSession(string? accountId)
    {
        RequireWindowsCredentialStorage();
        using var target = accountId is null ? null : store.Read(ProfileTarget(accountId));
        var targetEmail = TryReadEmail(target);
        if (accountId is not null && (targetEmail is null || AccountId(targetEmail) != accountId))
            throw new InvalidOperationException("已保存的账号凭据不可用，请在 Antigravity 登录该账号后刷新列表。");

        using (var current = store.Read(ActiveTarget))
        {
            var currentEmail = RequireCurrentEmail(current);
            if (targetEmail is not null && string.Equals(currentEmail, targetEmail, StringComparison.OrdinalIgnoreCase)) return;
            if (currentEmail is not null) observeStatuslineAccount?.Invoke(AccountId(currentEmail));
        }

        var desktop = findDesktop();
        var wasRunning = desktop.IsRunning;
        desktop.StopAsync().GetAwaiter().GetResult();

        GeminiCredential? previous = null;
        var startedWrite = false;
        try
        {
            RequireWindowsCredentialStorage();
            previous = store.Read(ActiveTarget);
            // Capture again after exit so a token refresh during shutdown is retained.
            if (RequireCurrentEmail(previous) is { } previousEmail)
                SaveProfile(previous!, previousEmail);

            desktop.EnsureStopped();

            startedWrite = true;
            if (target is null) store.Delete(ActiveTarget);
            else store.Write(ActiveTarget, AntigravityCredentialUser, target.Blob);
            using var restored = store.Read(ActiveTarget);
            if (target is null ? restored is not null : restored is null || !restored.Blob.AsSpan().SequenceEqual(target.Blob))
                throw new InvalidOperationException("无法确认本地登录会话已更新。");
            desktop.Start();
            observeStatuslineAccount?.Invoke(accountId);
        }
        catch (Exception exception)
        {
            try
            {
                if (startedWrite)
                {
                    if (previous is null) store.Delete(ActiveTarget);
                    else store.Write(ActiveTarget, previous.UserName, previous.Blob);
                }
            }
            catch (InvalidOperationException)
            {
                throw new InvalidOperationException("切换后无法恢复原 Windows 凭据。原账号已保存在列表中，请重新选择该账号或在 Antigravity 中登录。");
            }

            if (wasRunning && !desktop.IsRunning)
            {
                try { desktop.Start(); }
                catch (InvalidOperationException)
                {
                    throw new InvalidOperationException("切换失败，原账号凭据已保留。请手动打开 Antigravity。");
                }
            }

            var detail = exception is InvalidOperationException ? exception.Message : "请检查 Antigravity 是否能正常打开。";
            throw new InvalidOperationException($"账号操作未完成。{detail}");
        }
        finally { previous?.Dispose(); }
    }

    private void SaveProfile(GeminiCredential credential, string email) =>
        store.Write(ProfileTarget(AccountId(email)), email, credential.Blob);

    private GeminiSavedAccount[] ReadProfiles() => store.ListProfiles(ProfilePrefix)
        .Where(profile => NormalizeEmail(profile.Email) is { } email && AccountId(email) == profile.Id)
        .OrderBy(profile => profile.Email, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private void RequireWindowsCredentialStorage()
    {
        if (hasFallbackCredential())
            throw new InvalidOperationException("检测到 Antigravity 正使用文件形式的备用凭据。请在客户端用官方登录流程切换，此处支持 Windows 凭据管理器模式。");
    }

    private static string? RequireCurrentEmail(GeminiCredential? current) => current is null ? null :
        TryReadEmail(current) ?? throw new InvalidOperationException("无法确认当前 Windows 凭据属于哪个个人 Google 账号。请先在 Antigravity 中退出再登录。");

    private static string ProfileTarget(string accountId)
    {
        if (accountId.Length != 64 || !accountId.All(char.IsAsciiHexDigitUpper))
            throw new InvalidOperationException("请选择列表中已保存的账号。");
        return ProfilePrefix + accountId;
    }

    private static string AccountId(string email) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.ToUpperInvariant())));

    private static void UpdateAccounts(Action operation) => WithAccountLock(() =>
    {
        operation();
        return true;
    });

    private static T WithAccountLock<T>(Func<T> operation)
    {
        using var gate = new Mutex(false, LockName);
        if (!TryEnter(gate)) throw new InvalidOperationException("另一个 CodexTokenMonitor 正在操作 Gemini 账号，请稍后重试。");
        try { return operation(); }
        finally { gate.ReleaseMutex(); }
    }

    private static bool TryEnter(Mutex gate)
    {
        try { return gate.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    private static string? TryReadEmail(GeminiCredential? credential)
    {
        if (credential is null) return null;
        try
        {
            using var document = JsonDocument.Parse(credential.Blob);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                ReadString(root, "auth_method") is { } method && method != "consumer" ||
                !root.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.Object ||
                !HasValue(token, "access_token") || !HasValue(token, "refresh_token"))
                return null;

            var email = NormalizeEmail(ReadString(root, "id_token_email"));
            if (ReadString(root, "id_token") is not { Length: > 0 } jwt) return email;

            // Older Antigravity versions stored the email in the local identity token.
            var claimsPart = jwt.Split('.');
            if (claimsPart.Length != 3) return null;
            var base64 = claimsPart[1].Replace('-', '+').Replace('_', '/');
            var decoded = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
            try
            {
                using var claims = JsonDocument.Parse(decoded);
                var jwtEmail = claims.RootElement.ValueKind == JsonValueKind.Object
                    ? NormalizeEmail(ReadString(claims.RootElement, "email")) : null;
                return email is null || jwtEmail is null || string.Equals(email, jwtEmail, StringComparison.OrdinalIgnoreCase)
                    ? email ?? jwtEmail : null;
            }
            finally { CryptographicOperations.ZeroMemory(decoded); }
        }
        catch (Exception e) when (e is JsonException or FormatException) { return null; }
    }

    private static bool HasValue(JsonElement element, string key) => element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String && !value.ValueEquals(""u8);

    private static string? ReadString(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? NormalizeEmail(string? value)
    {
        var email = value?.Trim();
        return email is { Length: > 0 and <= 254 } && MailAddress.TryCreate(email, out var address) &&
            string.Equals(address.Address, email, StringComparison.Ordinal) ? email : null;
    }
}
