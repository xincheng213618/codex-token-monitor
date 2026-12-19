namespace CodexTokenMonitor;

/// <summary>
/// Reads Kimi desktop/Code wire.jsonl usage.record entries. In protocol 1.4,
/// usageScope=turn records are per-call deltas, including calls in failed turns.
/// inputOther, inputCacheRead and inputCacheCreation are disjoint input counts.
/// Context occupancy and desktop segment totals are not additional usage.
/// </summary>
internal sealed class KimiUsageReader() : DailyUsageEventReader(UsageSource.Kimi, CacheFolder)
{
    internal const string CacheFolder = "KimiTokenMonitor";

    protected override UsageEventScanResult ScanEvents(DateTimeOffset start, DateTimeOffset end,
        CancellationToken cancellationToken, Action<int, int>? fileProgress) =>
        ReadEvents(start, end, cancellationToken, fileProgress);

    internal static UsageEventScanResult ReadEvents(DateTimeOffset start, DateTimeOffset end,
        CancellationToken cancellationToken = default, Action<int, int>? fileProgress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var events = new List<TokenUsageEvent>();
        if (start >= end) return new(events, true);
        var complete = true;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in GetLogRoots())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "wire.jsonl", new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.ReparsePoint
                }))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    files.Add(file);
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                complete = false;
                CacheOperationDiagnostics.Report(root, "Read Kimi sessions", ex);
            }
        }
        fileProgress?.Invoke(0, files.Count);
        var completed = 0;
        foreach (var file in files)
        {
            complete &= ReadFile(file, start, end, events, cancellationToken);
            fileProgress?.Invoke(++completed, files.Count);
        }
        return new(UsageEventMerger.Merge(events), complete);
    }

    private static IEnumerable<string> GetLogRoots()
    {
        if (UsageLogPaths.GetOverrideRoot(UsageSource.Kimi) is { } isolated)
        {
            yield return isolated;
            yield break;
        }
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kimi-code", "sessions");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "kimi-desktop", "daimon-share", "daimon", "runtime", "kimi-code", "home", "sessions");
    }

    private static bool ReadFile(string file, DateTimeOffset start, DateTimeOffset end,
        List<TokenUsageEvent> events, CancellationToken cancellationToken)
    {
        var complete = true;
        var agentDirectory = Directory.GetParent(file);
        var identity = $"{agentDirectory?.Parent?.Parent?.Name}/{agentDirectory?.Name}";
        string? requestIdentity = null;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!line.Contains("usage.record", StringComparison.Ordinal) &&
                    !line.Contains("llm.request", StringComparison.Ordinal)) continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    var type = String(root, "type");
                    if (type == "llm.request")
                    {
                        requestIdentity = Number(root, "time", out var requestTime)
                            ? $"{String(root, "turnStep")}/{requestTime}" : null;
                        continue;
                    }
                    // Exclude usage copied inside tool output and prompts.
                    if (type != "usage.record") continue;
                    if (String(root, "usageScope") != "turn" || !Number(root, "time", out var time) ||
                        !root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object ||
                        !Number(usage, "inputOther", out var other) || !Number(usage, "output", out var output) ||
                        !OptionalNumber(usage, "inputCacheRead", out var cached) ||
                        !OptionalNumber(usage, "inputCacheCreation", out var written))
                    {
                        complete = false;
                        continue;
                    }
                    var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(time).ToOffset(CodexUsageReader.BeijingOffset);
                    if (timestamp < start || timestamp >= end) continue;
                    var input = TokenCountMath.AddNonNegative(TokenCountMath.AddNonNegative(other, cached), written);
                    if (input == 0 && output == 0) continue;
                    events.Add(new(timestamp, input, cached, output, 0,
                        TokenCountMath.AddNonNegative(input, output),
                        $"kimi:{identity}:{requestIdentity}:{time}", written, ModelId: String(root, "model")));
                }
                catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException)
                {
                    // Retry a partially flushed tail instead of sealing history.
                    complete = false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CacheOperationDiagnostics.Report(file, "Read Kimi usage", ex);
            return false;
        }
        return complete;
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Number(JsonElement element, string name, out long number)
    {
        number = 0;
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out number) && number >= 0;
    }

    private static bool OptionalNumber(JsonElement element, string name, out long number)
    {
        number = 0;
        return !element.TryGetProperty(name, out _) || Number(element, name, out number);
    }
}
