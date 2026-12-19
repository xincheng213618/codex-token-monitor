namespace CodexTokenMonitor;

/// <summary>
/// Reads Qoder session segment logs. Each model.response.completed record is one
/// finished model call carrying input/output/cache-read/cache-creation token
/// counts. Qoder routes per request and currently logs the model as "auto"; it
/// may also log zero counts while token telemetry is unavailable, so a completed
/// response still counts as an event even when every token field is 0.
/// </summary>
internal sealed class QoderUsageReader() : DailyUsageEventReader(UsageSource.Qoder, CacheFolder)
{
    internal const string CacheFolder = "QoderTokenMonitor";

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
                foreach (var file in Directory.EnumerateFiles(root, "*.jsonl", new EnumerationOptions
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
                CacheOperationDiagnostics.Report(root, "Read Qoder sessions", ex);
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
        if (UsageLogPaths.GetOverrideRoot(UsageSource.Qoder) is { } isolated)
        {
            yield return isolated;
            yield break;
        }
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".qoder", "logs", "sessions");
    }

    private static bool ReadFile(string file, DateTimeOffset start, DateTimeOffset end,
        List<TokenUsageEvent> events, CancellationToken cancellationToken)
    {
        var complete = true;
        var segmentsDirectory = Directory.GetParent(file);
        var identity = $"{segmentsDirectory?.Parent?.Parent?.Name}/{segmentsDirectory?.Parent?.Name}";
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!line.Contains("model.response.completed", StringComparison.Ordinal)) continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    // The substring prefilter also matches unrelated records that
                    // merely echo the marker text (e.g. a tool command containing
                    // "model.response.completed"). Those are not usage events at
                    // all, so skip them without blocking day completion.
                    if (String(root, "type") != "model.response.completed") continue;
                    if (!root.TryGetProperty("ts", out var ts) ||
                        ts.ValueKind != JsonValueKind.String ||
                        !ts.TryGetDateTimeOffset(out var timestamp) ||
                        !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                    {
                        complete = false;
                        continue;
                    }
                    timestamp = timestamp.ToOffset(CodexUsageReader.BeijingOffset);
                    if (timestamp < start || timestamp >= end) continue;
                    if (!OptionalNumber(data, "input_tokens", out var input) ||
                        !OptionalNumber(data, "cache_read_input_tokens", out var cached) ||
                        !OptionalNumber(data, "cache_creation_input_tokens", out var written) ||
                        !OptionalNumber(data, "output_tokens", out var output))
                    {
                        complete = false;
                        continue;
                    }
                    var requestIdentity = String(root, "request_id") ??
                        (Number(root, "seq", out var seq) ? $"seq{seq}" : null);
                    var key = $"qoder:{identity}:{requestIdentity ?? timestamp.ToString("O")}";
                    events.Add(new(timestamp, input, cached, output, 0,
                        TokenCountMath.AddNonNegative(input, output),
                        key, written, ModelId: String(data, "model")));
                }
                catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException or FormatException)
                {
                    // Retry a partially flushed tail instead of sealing history.
                    complete = false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CacheOperationDiagnostics.Report(file, "Read Qoder usage", ex);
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
