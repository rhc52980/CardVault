using System.Globalization;
using CardVault.Data;

namespace CardVault.Services;

public sealed record HealthReport(string Status, string Version, string? PricesAsOf, string? Warning);

/// <summary>
/// Whether prices are still arriving, for a monitor to ask.
///
/// Answering requests proves only that the app is running. Prices once stood still
/// for eleven weeks while everything looked fine, and this is the check for that.
/// </summary>
public sealed class PriceHealth(Db db, VaultRegistry vaults, string version)
{
    private const int StaleAfterDays = 7;
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    private readonly object _lock = new();
    private (DateTime At, HealthReport Report)? _cached;

    public HealthReport Check()
    {
        lock (_lock)
        {
            if (_cached is { } c && DateTime.UtcNow - c.At < CacheFor) return c.Report;

            // The collection furthest behind is the one worth reporting.
            var dates = new List<string>();
            foreach (var vault in vaults.List())
            {
                CurrentVault.With(vault.Id, () =>
                {
                    if (NewestPriceDate() is { } date) dates.Add(date);
                });
            }

            var report = Judge(dates.Min(StringComparer.Ordinal), version, DateTime.UtcNow);
            _cached = (DateTime.UtcNow, report);
            return report;
        }
    }

    /// <summary>Null when a collection has no priced cards, which is not a fault.</summary>
    private string? NewestPriceDate()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT MAX(json_extract(payload, '$.tcgplayer.updatedAt'))
            FROM cards WHERE id IN (SELECT card_id FROM collection)
            """;
        return cmd.ExecuteScalar() as string;
    }

    internal static HealthReport Judge(string? pricesAsOf, string version, DateTime now)
    {
        if (!DateTime.TryParseExact(pricesAsOf, "yyyy/MM/dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
            return new("ok", version, null, null);

        var warning = (now.Date - date).TotalDays > StaleAfterDays
            ? $"Prices have not updated since {date.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}"
            : null;

        return new(warning is null ? "ok" : "warning", version, pricesAsOf, warning);
    }
}
