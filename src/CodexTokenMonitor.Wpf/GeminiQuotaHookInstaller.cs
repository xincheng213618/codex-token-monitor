using System.IO;
using System.Text;
using System.Text.Json;

namespace CodexTokenMonitor;

internal enum GeminiQuotaHookInstallStatus
{
    Installed,
    Unchanged,
    Isolated,
    InvalidConfiguration,
    ConflictingHook,
    Unavailable,
    Failed
}

internal static class GeminiQuotaHookInstaller
{
    private const string HookName = "codex-token-monitor-quota";
    private const string ScriptName = "gemini-quota-stop.ps1";
    private const string ResourceName = "CodexTokenMonitor.GeminiQuotaStop.ps1";
    private const string PowerShellOptions = "-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy RemoteSigned";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    public static GeminiQuotaHookInstallStatus EnsureInstalled()
    {
        if (MonitorCachePaths.IsIsolated) return GeminiQuotaHookInstallStatus.Isolated;

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = MonitorCachePaths.LocalAppData;
        if (!Path.IsPathFullyQualified(profile) || !Path.IsPathFullyQualified(localAppData))
            return GeminiQuotaHookInstallStatus.Unavailable;

        var gemini = Path.Combine(profile, ".gemini");
        if (!Directory.Exists(gemini) && GeminiCliQuotaReader.FindExecutable() is null)
            return GeminiQuotaHookInstallStatus.Unavailable;

        return EnsureInstalled(Path.Combine(gemini, "config", "hooks.json"),
            Path.Combine(localAppData, GeminiUsageReader.CacheFolder, ScriptName));
    }

    internal static GeminiQuotaHookInstallStatus EnsureInstalled(string hooksPath, string scriptPath)
    {
        try
        {
            var powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(powerShell)) return GeminiQuotaHookInstallStatus.Unavailable;

            var command = BuildCommand(powerShell, scriptPath);
            var originalBytes = ReadOptionalFile(hooksPath);
            var hasBom = originalBytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
            var original = originalBytes is null ? "{}" : Utf8.GetString(originalBytes.AsSpan(hasBom ? Encoding.UTF8.Preamble.Length : 0));
            using var parsed = JsonDocument.Parse(original);
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return GeminiQuotaHookInstallStatus.InvalidConfiguration;

            var alreadyInstalled = root.EnumerateObject().Any(group => ContainsStopCommand(group.Value, command));
            if (!alreadyInstalled && root.TryGetProperty(HookName, out _)) return GeminiQuotaHookInstallStatus.ConflictingHook;

            using var resource = typeof(GeminiQuotaHookInstaller).Assembly.GetManifestResourceStream(ResourceName);
            if (resource is null) return GeminiQuotaHookInstallStatus.Unavailable;

            using var script = new MemoryStream();
            resource.CopyTo(script);
            var scriptBytes = script.ToArray();
            var installedScript = ReadOptionalFile(scriptPath);
            if (!scriptBytes.AsSpan().SequenceEqual(installedScript))
                WriteAtomic(scriptPath, scriptBytes, installedScript);

            if (alreadyInstalled) return GeminiQuotaHookInstallStatus.Unchanged;

            var updated = AppendGroup(original, command, root.EnumerateObject().Any());
            var configBytes = Utf8.GetBytes(hasBom ? "\uFEFF" + updated : updated);
            WriteAtomic(hooksPath, configBytes, originalBytes);
            return GeminiQuotaHookInstallStatus.Installed;
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            return GeminiQuotaHookInstallStatus.InvalidConfiguration;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return GeminiQuotaHookInstallStatus.Failed;
        }
    }

    private static string BuildCommand(string powerShell, string scriptPath)
    {
        var executable = powerShell.Contains(' ') ? $"\"{powerShell}\"" : powerShell;
        if (scriptPath.IndexOfAny(['%', '!']) < 0)
            return $"{executable} {PowerShellOptions} -File \"{scriptPath}\"";

        // cmd expands percent variables and may expand exclamation marks even in quoted paths.
        var invocation = $"& '{scriptPath.Replace("'", "''", StringComparison.Ordinal)}'";
        return $"{executable} {PowerShellOptions} -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(invocation))}";
    }

    private static bool ContainsStopCommand(JsonElement hook, string command) =>
        hook.ValueKind == JsonValueKind.Object &&
        hook.TryGetProperty("Stop", out var handlers) && handlers.ValueKind == JsonValueKind.Array &&
        handlers.EnumerateArray().Any(handler => HasCommand(handler, command) ||
            (handler.ValueKind == JsonValueKind.Object && handler.TryGetProperty("hooks", out var nested) &&
                nested.ValueKind == JsonValueKind.Array && nested.EnumerateArray().Any(item => HasCommand(item, command))));

    private static bool HasCommand(JsonElement handler, string command) =>
        handler.ValueKind == JsonValueKind.Object &&
        handler.TryGetProperty("command", out var value) && value.ValueKind == JsonValueKind.String &&
        string.Equals(value.GetString(), command, StringComparison.OrdinalIgnoreCase);

    private static string AppendGroup(string original, string command, bool hasProperties)
    {
        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var group = JsonSerializer.Serialize(new
        {
            Stop = new[] { new { type = "command", command, timeout = 5 } }
        }, IndentedJson);

        var close = original.LastIndexOf('}');
        var before = original[..close].TrimEnd();
        var entry = $"  \"{HookName}\": {group.Replace("\n", newline + "  ", StringComparison.Ordinal)}";
        return before + (hasProperties ? "," : "") + newline + entry + newline + original[close..];
    }

    private static byte[]? ReadOptionalFile(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static void WriteAtomic(string path, byte[] content, byte[]? expectedPrevious)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, content);
            if (expectedPrevious is null)
            {
                File.Move(temporary, path);
                return;
            }

            if (!expectedPrevious.AsSpan().SequenceEqual(ReadOptionalFile(path)))
                throw new IOException("The file changed during hook installation.");
            File.Replace(temporary, path, destinationBackupFileName: null);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
