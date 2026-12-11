using System.ComponentModel;
using System.Text.RegularExpressions;

namespace CodexTokenMonitor;

internal enum GeminiCliInstallStatus
{
    Installed,
    AlreadyInstalled,
    InstallationInProgress,
    TimedOut,
    DownloadFailed,
    InstallationFailed,
    VerificationFailed
}

internal sealed record GeminiCliInstallResult(GeminiCliInstallStatus Status, string? Version = null);

internal static class GeminiCliInstaller
{
    private const string InstallerUrl = "https://antigravity.google/cli/install.ps1";
    private const string InstallerPathVariable = "CODEX_TOKEN_MONITOR_AGY_INSTALLER_PATH";
    // Windows PowerShell 5.1 requires safe parsing to avoid a prompt from the vendor's download.
    // Preserve the official PATH setup and leave existing shell aliases alone.
    private const string InstallCommand = """
        $ErrorActionPreference = 'Stop'
        $PSDefaultParameterValues['Invoke-WebRequest:UseBasicParsing'] = $true
        $PSDefaultParameterValues['Invoke-RestMethod:UseBasicParsing'] = $true
        try {
            $source = Get-Content -LiteralPath $env:CODEX_TOKEN_MONITOR_AGY_INSTALLER_PATH -Raw -Encoding UTF8
            $installer = [ScriptBlock]::Create($source)
            & $installer --skip-aliases
        } catch { exit 1 }
        exit 0
        """;

    private static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 256 * 1024
    };
    private static readonly Regex VersionPattern = new(
        @"\A(?:agy (?:version )?|Antigravity CLI (?:version )?)?v?(?<version>[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static async Task<GeminiCliInstallResult> InstallAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return new(GeminiCliInstallStatus.InstallationFailed);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(6));
        try
        {
            Directory.CreateDirectory(GeminiQuotaStorage.SharedRoot);
            using var gate = OpenInstallLock();
            if (gate is null) return new(GeminiCliInstallStatus.InstallationInProgress);
            if (GeminiCliQuotaReader.FindExecutable() is { } existing)
                return await VerifyAsync(existing, GeminiCliInstallStatus.AlreadyInstalled, deadline.Token).ConfigureAwait(false);

            var powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(powerShell)) return new(GeminiCliInstallStatus.InstallationFailed);

            byte[] installer;
            try
            {
                installer = await Client.GetByteArrayAsync(InstallerUrl, deadline.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                return new(GeminiCliInstallStatus.DownloadFailed);
            }
            if (installer.Length == 0) return new(GeminiCliInstallStatus.DownloadFailed);

            var scriptPath = Path.GetTempFileName();
            try
            {
                await File.WriteAllBytesAsync(scriptPath, installer, deadline.Token).ConfigureAwait(false);
                var start = GeminiCliQuotaReader.CreateStartInfo(powerShell,
                    ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", InstallCommand]);
                start.Environment[InstallerPathVariable] = scriptPath;
                var result = await GeminiCliQuotaReader.RunAsync(start, deadline.Token).ConfigureAwait(false);
                if (result.ExitCode != 0) return new(GeminiCliInstallStatus.InstallationFailed);
            }
            finally
            {
                try { File.Delete(scriptPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            return GeminiCliQuotaReader.FindExecutable() is { } installed
                ? await VerifyAsync(installed, GeminiCliInstallStatus.Installed, deadline.Token).ConfigureAwait(false)
                : new(GeminiCliInstallStatus.VerificationFailed);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(GeminiCliInstallStatus.TimedOut);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return new(GeminiCliInstallStatus.InstallationFailed);
        }
    }

    private static FileStream? OpenInstallLock()
    {
        try
        {
            return new FileStream(Path.Combine(GeminiQuotaStorage.SharedRoot, "agy-install.lock"),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            return null;
        }
    }

    private static async Task<GeminiCliInstallResult> VerifyAsync(
        string executable, GeminiCliInstallStatus success, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var start = GeminiCliQuotaReader.CreateStartInfo(executable, ["--version"]);
            var result = await GeminiCliQuotaReader.RunAsync(start, deadline.Token).ConfigureAwait(false);
            if (result.ExitCode == 0 && ParseVersion(result.Output) is { } version) return new(success, version);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException) { }
        return new(GeminiCliInstallStatus.VerificationFailed);
    }

    internal static string? ParseVersion(string output)
    {
        var match = VersionPattern.Match(output.Trim().TrimStart('\uFEFF'));
        return match.Success ? match.Groups["version"].Value : null;
    }
}
