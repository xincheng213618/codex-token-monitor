using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Mail;
using System.Text;
using System.Text.Json;

namespace CodexTokenMonitor;

internal enum GeminiCliQuotaReadStatus
{
    Success,
    NotInstalled,
    UnverifiedAccount,
    ConflictingAccounts,
    Unavailable
}

internal sealed record GeminiCliQuotaReadResult(
    GeminiCliQuotaReadStatus Status,
    GeminiRateLimitSnapshot? Snapshot = null,
    string? AccountEmail = null);

internal static class GeminiCliQuotaReader
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static async Task<GeminiCliQuotaReadResult> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executable = FindExecutable();
        if (executable is null) return new(GeminiCliQuotaReadStatus.NotInstalled);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        string? logPath = null;
        try
        {
            // agy 1.5.27 omits email from usage JSON and its usage subcommand rejects --log-file.
            // The equivalent slash command supports a private log for exactly this invocation.
            logPath = Path.GetTempFileName();
            var result = await RunAsync(executable,
                ["-p", "/usage", "--output-format", "json", "--log-file", logPath], deadline.Token).ConfigureAwait(false);

            if (result.ExitCode == 0 && Parse(result.Output, BeijingClock.Now) is { } reading)
                return ConfirmAccount(reading, File.ReadLines(logPath));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException) { }
        finally
        {
            if (logPath is not null)
            {
                try { File.Delete(logPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        return new(GeminiCliQuotaReadStatus.Unavailable);
    }

    internal static string? FindExecutable()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var installed = Path.Combine(local, "agy", "bin", "agy.exe");
        if (Path.IsPathFullyQualified(installed) && File.Exists(installed)) return installed;

        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, "agy.exe");
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    private static Task<(int ExitCode, string Output, string Error)> RunAsync(
        string executable, string[] arguments, CancellationToken cancellationToken) =>
        RunAsync(CreateStartInfo(executable, arguments), cancellationToken);

    internal static ProcessStartInfo CreateStartInfo(string executable, string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        start.Environment["CI"] = "true";
        start.Environment["TERM"] = "dumb";
        start.Environment["CODEX_TOKEN_MONITOR_GEMINI_QUOTA"] = "1";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    internal static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        ProcessStartInfo start, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Antigravity CLI。");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            throw;
        }
    }

    internal static string? NormalizeEmail(string? value)
    {
        var email = value?.Trim();
        return email is { Length: > 0 and <= 254 } && MailAddress.TryCreate(email, out var address) &&
            string.Equals(address.Address, email, StringComparison.Ordinal) ? email : null;
    }

    internal static GeminiCliQuotaReadResult ConfirmAccount(GeminiCliQuotaReadResult reading, IEnumerable<string> log)
    {
        const string marker = "] OAuth: authenticated successfully as ";
        var email = NormalizeEmail(reading.AccountEmail);
        if (reading.AccountEmail is not null && email is null) return new(GeminiCliQuotaReadStatus.UnverifiedAccount);
        foreach (var line in log)
        {
            var index = line.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0 || !line.AsSpan(0, index).Contains("server_oauth.go:", StringComparison.Ordinal)) continue;
            var candidate = NormalizeEmail(line[(index + marker.Length)..]);
            if (candidate is null) return new(GeminiCliQuotaReadStatus.UnverifiedAccount);
            if (email is not null && !string.Equals(candidate, email, StringComparison.OrdinalIgnoreCase))
                return new(GeminiCliQuotaReadStatus.ConflictingAccounts);
            email ??= candidate;
        }
        return email is null ? new(GeminiCliQuotaReadStatus.UnverifiedAccount) : reading with { AccountEmail = email };
    }

    internal static GeminiCliQuotaReadResult? Parse(string output, DateTimeOffset observed)
    {
        try
        {
            using var document = JsonDocument.Parse(output.Trim().TrimStart('\uFEFF'));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("num_turns", out var turns) || turns.ValueKind != JsonValueKind.Number ||
                !turns.TryGetInt32(out var count) || count != 0 ||
                !TryObject(root, "command", out var command) || ReadString(command, "name") != "usage" ||
                !TryObject(command, "data", out var data) ||
                !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
                return null;

            GeminiRateLimitWindow? five = null;
            GeminiRateLimitWindow? week = null;
            foreach (var group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("buckets", out var buckets) ||
                    buckets.ValueKind != JsonValueKind.Array) continue;

                foreach (var bucket in buckets.EnumerateArray())
                {
                    var id = ReadString(bucket, "id");
                    if (id is not ("gemini-5h" or "gemini-weekly") ||
                        !bucket.TryGetProperty("remaining_fraction", out var fractionValue) ||
                        fractionValue.ValueKind != JsonValueKind.Number || !fractionValue.TryGetDouble(out var fraction) ||
                        !double.IsFinite(fraction) || fraction is < 0 or > 1 ||
                        !DateTimeOffset.TryParse(ReadString(bucket, "reset_time"), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal, out var reset) || reset <= observed)
                        continue;

                    var window = new GeminiRateLimitWindow((1 - fraction) * 100,
                        reset.ToOffset(CodexUsageReader.BeijingOffset), observed);
                    if (id == "gemini-5h") five ??= window;
                    else week ??= window;
                }
            }

            if (five is null && week is null) return null;
            return new GeminiCliQuotaReadResult(GeminiCliQuotaReadStatus.Success,
                new GeminiRateLimitSnapshot(observed, five, week), ReadString(data, "email"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryObject(JsonElement parent, string property, out JsonElement value) =>
        parent.TryGetProperty(property, out value) && value.ValueKind == JsonValueKind.Object;
}
