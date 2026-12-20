using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static CodexTokenMonitor.GeminiCliQuotaReader;

namespace CodexTokenMonitor;

internal sealed record GeminiSavedAccount(string Id, string Email);

internal sealed record GeminiLogin(string? CredentialEmail, string? DesktopEmail = null, string? CliConflict = null,
    bool Isolated = false)
{
    public bool DesktopConflict => CredentialEmail is not null && DesktopEmail is not null &&
        !string.Equals(CredentialEmail, DesktopEmail, StringComparison.OrdinalIgnoreCase);
    public string? Conflict => DesktopConflict
        ? $"桌面版上次登录为 {DesktopEmail}，Windows 凭据为 {CredentialEmail}。"
        : CliConflict;
    public string? Email => Conflict is null ? CredentialEmail : null;
    // Recheck a CLI discrepancy on the next query, without displaying the disputed account as current.
    public string? QueryEmail => DesktopConflict ? null : CredentialEmail;
    public string? AccountId => Isolated ? null : Email is { } email
        ? GeminiAccountService.AccountId(email) : GeminiAccountService.UnavailableQuotaAccountId;
}

internal sealed record GeminiAccountState(GeminiLogin Login, IReadOnlyList<GeminiSavedAccount> Accounts,
    bool Added = false, string? StorageProblem = null)
{
    public string? CurrentEmail => Login.Email;
}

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
    Action<string?>? observeStatuslineAccount = null,
    Func<string?>? readDesktopEmail = null)
{
    internal const string ActiveTarget = "gemini:antigravity";
    internal const string ProfilePrefix = "CodexTokenMonitor:Gemini:";
    internal const string UnavailableQuotaAccountId = GeminiQuotaStorage.UnavailableAccountId;

    private const string LockName = @"Local\CodexTokenMonitor.GeminiAccounts";
    private const string AntigravityCredentialUser = "antigravity";
    private readonly Dictionary<string, string> cliConflicts = new(StringComparer.OrdinalIgnoreCase);
    internal static SemaphoreSlim QuotaSessionGate { get; } = new(1, 1);

    public static GeminiAccountService Instance { get; } = new(
        new GeminiWindowsCredentialStore(),
        AntigravityDesktop.Find,
        () => File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini", "jetski-standalone-oauth-token")), GeminiQuotaStorage.ObserveStatuslineAccount,
        AntigravityDesktop.ReadLoginHint);

    public GeminiAccountState ReadState() => WithAccountLock(() => ReadState(synchronizeCurrent: false));

    public GeminiAccountState SynchronizeCurrent(string? expectedEmail = null) =>
        WithAccountLock(() => ReadState(synchronizeCurrent: true, expectedEmail));

    private GeminiAccountState ReadState(bool synchronizeCurrent, string? expectedEmail = null)
    {
        var fallback = hasFallbackCredential();
        using var active = fallback ? null : store.Read(ActiveTarget);
        var login = GetLogin(TryReadEmail(active));
        var profiles = ReadProfiles();
        if (fallback) return new(login, profiles, StorageProblem: "检测到文件形式的备用凭据，请在 Antigravity 桌面版切换账号。");
        if (active is not null && login.CredentialEmail is null)
            return new(login, profiles, StorageProblem: "无法从 Windows 凭据确认个人 Google 账号，未同步。请在 Antigravity 中核对登录方式。");
        if (!synchronizeCurrent || login.Email is not { } email) return new(login, profiles);
        if (expectedEmail is not null && !string.Equals(expectedEmail, email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("核对期间登录账号已变化，请再次刷新。");
        var added = profiles.All(profile => profile.Id != login.AccountId);
        SaveProfile(active!, email);
        return new(login, ReadProfiles(), added);
    }

    private GeminiLogin GetLogin(string? email) => email is null ? new(null) :
        new(email, NormalizeEmail(readDesktopEmail?.Invoke()), cliConflicts.GetValueOrDefault(email));

    public IReadOnlyList<GeminiSavedAccount> ReadSavedAccounts()
    {
        if (MonitorCachePaths.IsIsolated && ReferenceEquals(this, Instance)) return [];
        try { return ReadProfiles(); }
        catch (InvalidOperationException) { return []; }
    }

    internal GeminiLogin ReadQuotaSession()
    {
        if (MonitorCachePaths.IsIsolated && ReferenceEquals(this, Instance)) return new(null, Isolated: true);
        try
        {
            return WithAccountLock(() =>
            {
                using var active = hasFallbackCredential() ? null : store.Read(ActiveTarget);
                var login = GetLogin(TryReadEmail(active));
                if (login.CredentialEmail is not null) observeStatuslineAccount?.Invoke(login.AccountId);
                return login;
            });
        }
        catch (InvalidOperationException)
        {
            return new(null);
        }
    }

    // The credential may change while the command runs. Check it again under the same lock
    // that guards profile changes and bind the write to the verified email, not a UI selection.
    internal string? CommitQuotaRead(string expectedEmail, GeminiCliQuotaReadResult result) => WithAccountLock(() =>
    {
        using var active = hasFallbackCredential() ? null : store.Read(ActiveTarget);
        var email = TryReadEmail(active);
        if (email is null || !string.Equals(email, expectedEmail, StringComparison.OrdinalIgnoreCase))
            return "查询期间登录账号已变化";

        var reported = NormalizeEmail(result.AccountEmail);
        if (result.Status == GeminiCliQuotaReadStatus.ConflictingAccounts)
            cliConflicts[email] = "同一次 CLI 查询返回了不同的登录账号。";
        else if (reported is not null && !string.Equals(reported, email, StringComparison.OrdinalIgnoreCase))
            cliConflicts[email] = $"CLI 登录为 {reported}，Windows 凭据为 {email}。";
        else if (result.Status == GeminiCliQuotaReadStatus.Success && reported is not null)
            cliConflicts.Remove(email);

        var login = GetLogin(email);
        if (login.Conflict is not null)
        {
            observeStatuslineAccount?.Invoke(UnavailableQuotaAccountId);
            return "账号不一致，已暂停同步";
        }
        if (result.Status == GeminiCliQuotaReadStatus.NotInstalled) return GeminiCliInstallFeedback.MissingCli;
        if (result.Status == GeminiCliQuotaReadStatus.Unavailable) return "本次 CLI 查询未取得额度";
        if (result.Status != GeminiCliQuotaReadStatus.Success || reported is null || result.Snapshot is not { } snapshot)
            return "未能核对 CLI 账号，本次额度未保存";

        observeStatuslineAccount?.Invoke(login.AccountId);
        using var scope = GeminiQuotaStorage.UseAccount(login.AccountId);
        GeminiRateLimitLog.SaveCurrent(snapshot);
        return null;
    });

    public string? ReadQuotaAccountId()
    {
        if (MonitorCachePaths.IsIsolated && ReferenceEquals(this, Instance)) return null;
        try
        {
            if (ReadProfiles().Length == 0) return null;
            return ReadQuotaSession().AccountId;
        }
        catch (InvalidOperationException)
        {
            return UnavailableQuotaAccountId;
        }
    }

    public void Remove(string accountId) => UpdateAccounts(() => store.Delete(ProfileTarget(accountId)));

    public Task SwitchAsync(string accountId, bool allowUnconfirmed = false) => ChangeSessionAsync(accountId, allowUnconfirmed);

    public Task AddAccountAsync(bool allowUnconfirmed = false) => ChangeSessionAsync(null, allowUnconfirmed);

    private async Task ChangeSessionAsync(string? accountId, bool allowUnconfirmed)
    {
        await QuotaSessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(async () =>
            {
                var target = WithAccountLock(() => ChangeSession(accountId, allowUnconfirmed));
                if (target is null || readDesktopEmail is null) return;
                // Starting Electron only launches the process. Give it time to load the selected account
                // before starting agy, which can itself refresh and rewrite the active Windows credential.
                var started = System.Diagnostics.Stopwatch.StartNew();
                while (started.Elapsed < TimeSpan.FromSeconds(12))
                {
                    if (string.Equals(readDesktopEmail(), target, StringComparison.OrdinalIgnoreCase)) break;
                    await Task.Delay(300).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        finally { QuotaSessionGate.Release(); }
    }

    private string? ChangeSession(string? accountId, bool allowUnconfirmed)
    {
        RequireWindowsCredentialStorage();
        using var target = accountId is null ? null : store.Read(ProfileTarget(accountId));
        var targetEmail = TryReadEmail(target);
        if (accountId is not null && (targetEmail is null || AccountId(targetEmail) != accountId))
            throw new InvalidOperationException("已保存的账号凭据不可用，请在 Antigravity 登录该账号后刷新列表。");

        GeminiLogin original;
        using (var current = store.Read(ActiveTarget))
        {
            original = GetLogin(RequireCurrentEmail(current));
            if (original.Conflict is not null && !allowUnconfirmed)
                throw new InvalidOperationException("当前账号不一致，无法备份。请刷新并确认后重试。");
            if (targetEmail is not null && string.Equals(original.Email, targetEmail, StringComparison.OrdinalIgnoreCase))
                return targetEmail;
            if (original.CredentialEmail is not null) observeStatuslineAccount?.Invoke(original.AccountId);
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
            {
                if (!string.Equals(original.CredentialEmail, previousEmail, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("关闭期间登录账号已变化，请刷新后重试。");
                if (original.Conflict is null) SaveProfile(previous!, previousEmail);
            }

            desktop.EnsureStopped();

            startedWrite = true;
            if (target is null) store.Delete(ActiveTarget);
            else store.Write(ActiveTarget, AntigravityCredentialUser, target.Blob);
            using var restored = store.Read(ActiveTarget);
            if (target is null ? restored is not null : restored is null || !restored.Blob.AsSpan().SequenceEqual(target.Blob))
                throw new InvalidOperationException("无法确认本地登录会话已更新。");
            desktop.Start();
            observeStatuslineAccount?.Invoke(accountId is null ? null : UnavailableQuotaAccountId);
            return targetEmail;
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
                throw new InvalidOperationException("切换后无法恢复原 Windows 凭据。请选择已保存的账号或在 Antigravity 中登录。");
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

    internal static string AccountId(string email) =>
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
        // Let short concurrent background reads finish without flashing a signed-out state.
        try { return gate.WaitOne(150); }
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
}
