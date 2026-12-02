using System.Globalization;

namespace CodexTokenMonitor;

internal static class AstraRecentQuotaCapacityStore
{
    internal static AstraRecentQuotaCapacity? Load(string planName, DateTimeOffset asOf)
    {
        var path = MonitorSettingsDatabase.Path;
        if (!File.Exists(path)) return null;

        using var connection = MonitorSettingsDatabase.OpenConnection(path, create: false);
        using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'astra_recent_quota_capacities'";
        if (exists.ExecuteScalar() is null) return null;

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT sample_count, full_quota_cost, minimum_full_quota_cost,
                   maximum_full_quota_cost, latest_sample_at, is_calibrated
            FROM astra_recent_quota_capacities
            WHERE plan_name = $plan_name AND latest_sample_at <= $as_of
            """;
        command.Parameters.AddWithValue("$plan_name", planName);
        command.Parameters.AddWithValue("$as_of", FormatUtc(asOf));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        return new AstraRecentQuotaCapacity(reader.GetInt32(0),
            decimal.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
            decimal.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
            decimal.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture), reader.GetBoolean(5));
    }

    internal static void Save(string planName, AstraRecentQuotaCapacity recent)
    {
        using var connection = MonitorSettingsDatabase.OpenConnection(MonitorSettingsDatabase.Path);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS astra_recent_quota_capacities (
                plan_name TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
                sample_count INTEGER NOT NULL,
                full_quota_cost TEXT NOT NULL,
                minimum_full_quota_cost TEXT NOT NULL,
                maximum_full_quota_cost TEXT NOT NULL,
                latest_sample_at TEXT NOT NULL,
                is_calibrated INTEGER NOT NULL
            );
            INSERT INTO astra_recent_quota_capacities VALUES (
                $plan_name, $count, $cost, $minimum, $maximum, $latest, $calibrated)
            ON CONFLICT(plan_name) DO UPDATE SET
                sample_count = excluded.sample_count,
                full_quota_cost = excluded.full_quota_cost,
                minimum_full_quota_cost = excluded.minimum_full_quota_cost,
                maximum_full_quota_cost = excluded.maximum_full_quota_cost,
                latest_sample_at = excluded.latest_sample_at,
                is_calibrated = excluded.is_calibrated
            WHERE excluded.latest_sample_at > astra_recent_quota_capacities.latest_sample_at
                OR (excluded.latest_sample_at = astra_recent_quota_capacities.latest_sample_at AND (
                    excluded.is_calibrated > astra_recent_quota_capacities.is_calibrated
                    OR (excluded.is_calibrated = astra_recent_quota_capacities.is_calibrated AND
                        excluded.sample_count >= astra_recent_quota_capacities.sample_count)))
            """;
        command.Parameters.AddWithValue("$plan_name", planName);
        command.Parameters.AddWithValue("$count", recent.SampleCount);
        command.Parameters.AddWithValue("$cost", recent.FullQuotaCost.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$minimum", recent.MinimumFullQuotaCost.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$maximum", recent.MaximumFullQuotaCost.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$latest", FormatUtc(recent.LatestSampleAt));
        command.Parameters.AddWithValue("$calibrated", recent.IsCalibrated ? 1 : 0);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static string FormatUtc(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
