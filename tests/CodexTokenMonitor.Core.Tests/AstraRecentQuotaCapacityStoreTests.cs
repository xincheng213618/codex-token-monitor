using Xunit;

namespace CodexTokenMonitor.Tests;

public sealed class AstraRecentQuotaCapacityStoreTests
{
    [Fact]
    public void SaveKeepsTheLatestEvidencePerPlanAndLoadDoesNotCreateSettings()
    {
        var directory = Directory.CreateTempSubdirectory("AstraRecentQuotaCapacity-");
        using var scope = MonitorCachePaths.PushLocalAppDataRoot(directory.FullName);
        var databasePath = MonitorSettingsDatabase.Path;
        var latest = new DateTimeOffset(2026, 11, 28, 3, 24, 1, TimeSpan.FromHours(8));
        var observed = new AstraRecentQuotaCapacity(2, 771.7m, 766.4m, 777m, latest, true);

        try
        {
            Assert.Null(AstraRecentQuotaCapacityStore.Load("Pro 20x", latest));
            Assert.False(File.Exists(databasePath));
            using (var connection = MonitorSettingsDatabase.OpenConnection(databasePath))
            {
                Assert.Null(AstraRecentQuotaCapacityStore.Load("Pro 20x", latest));
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'";
                Assert.Equal(0L, command.ExecuteScalar());
            }

            AstraRecentQuotaCapacityStore.Save("Pro 20x", observed);
            var older = observed with
            {
                LatestSampleAt = latest.AddMinutes(-1).ToOffset(TimeSpan.FromHours(11)),
                FullQuotaCost = 900m
            };
            AstraRecentQuotaCapacityStore.Save("PRO 20X", older);
            AstraRecentQuotaCapacityStore.Save("Pro 20x", observed with { SampleCount = 1, IsCalibrated = false });
            Assert.Null(AstraRecentQuotaCapacityStore.Load("Pro 20x", latest.AddTicks(-1)));
            Assert.Null(AstraRecentQuotaCapacityStore.Load("Pro 5x", latest));
            Assert.Equal(observed, AstraRecentQuotaCapacityStore.Load("pro 20X", latest));

            var updated = observed with { SampleCount = 3, LatestSampleAt = latest.AddMinutes(1) };
            AstraRecentQuotaCapacityStore.Save("Pro 20x", updated);
            Assert.Equal(updated, AstraRecentQuotaCapacityStore.Load("Pro 20x", updated.LatestSampleAt));
        }
        finally
        {
            if (File.Exists(databasePath)) File.Delete(databasePath);
            var databaseDirectory = Path.GetDirectoryName(databasePath)!;
            if (Directory.Exists(databaseDirectory)) Directory.Delete(databaseDirectory);
            directory.Delete();
        }
    }
}
