using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

namespace CodexTokenMonitor;

internal sealed record GeminiQuotaTurnCompletion(string TurnId, DateTimeOffset OccurredUtc, DateTimeOffset StartedUtc);

internal static class GeminiQuotaTurnEvents
{
    private static readonly TimeSpan EventLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReceiptLifetime = TimeSpan.FromDays(2);

    public static string DirectoryPath => Path.Combine(GeminiQuotaStorage.SharedRoot, "quota-stop-events");

    public static async Task WatchAsync(DateTimeOffset notBefore, Func<GeminiQuotaTurnCompletion, Task> completed,
        CancellationToken cancellationToken)
    {
        var directory = DirectoryPath;
        Directory.CreateDirectory(directory);
        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        using var watcher = new FileSystemWatcher(directory, "*.json")
        {
            NotifyFilter = NotifyFilters.FileName
        };
        watcher.Created += (_, _) => changes.Writer.TryWrite(true);
        watcher.Renamed += (_, _) => changes.Writer.TryWrite(true);
        watcher.Error += (_, _) => changes.Writer.TryWrite(true);
        watcher.EnableRaisingEvents = true;

        RemoveOldReceipts(directory, notBefore);
        changes.Writer.TryWrite(true);
        await foreach (var _ in changes.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryClaim(file, notBefore, DateTimeOffset.UtcNow) is { } turn)
                    await completed(turn).ConfigureAwait(false);
            }
        }
    }

    internal static GeminiQuotaTurnCompletion? TryClaim(string file, DateTimeOffset notBefore, DateTimeOffset now)
    {
        var stem = Path.GetFileNameWithoutExtension(file);
        var parts = stem.Split('-');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out _) ||
            !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var startedTicks))
            return null;

        try
        {
            var receipt = Path.ChangeExtension(file, ".done");
            if (File.Exists(receipt))
            {
                File.Delete(file);
                return null;
            }

            if (new FileInfo(file).Length > 1024) return null;
            var turn = JsonSerializer.Deserialize<GeminiQuotaTurnCompletion>(File.ReadAllText(file));

            // Keep the receipt across watcher notifications and monitor restarts.
            File.Move(file, receipt);
            File.SetLastWriteTimeUtc(receipt, now.UtcDateTime);
            return turn is not null && turn.TurnId == stem && turn.StartedUtc.UtcTicks == startedTicks &&
                   turn.StartedUtc <= turn.OccurredUtc && turn.OccurredUtc >= notBefore &&
                   turn.OccurredUtc >= now - EventLifetime && turn.OccurredUtc <= now.AddSeconds(5)
                ? turn
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void RemoveOldReceipts(string directory, DateTimeOffset now)
    {
        foreach (var receipt in Directory.EnumerateFiles(directory, "*.done"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(receipt) < now.UtcDateTime - ReceiptLifetime)
                    File.Delete(receipt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
