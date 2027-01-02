using System.Text.Json;
using Microsoft.Data.Sqlite;
using CardVault.Data;
using CardVault.Models;

namespace CardVault.Services;

/// <summary>
/// Set metadata and completion tracking. Sets come from the catalogue and are mirrored
/// into each collection's database, so completion is computed entirely from local data.
/// </summary>
public sealed class SetsService(Db db, CatalogueService catalogue, CardCache cache)
{
    /// <summary>All sets with your completion against each.</summary>
    public List<SetSummary> List()
    {
        UpsertSets(catalogue.Sets());

        var owned = OwnedBySet();
        return CachedSets()
            .Select(s => s with
            {
                OwnedDistinct = owned.GetValueOrDefault(s.Id).Distinct,
                OwnedTotal = owned.GetValueOrDefault(s.Id).Total,
            })
            .ToList();
    }

    /// <summary>
    /// Every card in a set, flagged with how many you own. This is the binder page:
    /// the full checklist, not just what you have.
    /// </summary>
    public List<SetCard> CardsInSet(string setId)
        => Checklist(setId).Select(c => c.Card).ToList();

    /// <summary>The same page, with the full card data behind each entry.</summary>
    public List<(string Payload, SetCard Card)> Checklist(string setId)
    {
        var cards = catalogue.PayloadsInSet(setId)
            .Select(c =>
            {
                using var doc = JsonDocument.Parse(c.Payload);
                return cache.Latest(doc.RootElement).GetRawText();
            })
            .ToList();

        // Before the catalogue holds whole cards, show what has been cached.
        if (cards.Count == 0) cards = cache.FindPayloads(setId, null, null, limit: 1000);

        var owned = OwnedByCard();
        var wanted = WantedCards();

        return cards
            .Select(p => (Payload: p, Card: ToSetCard(p, owned, wanted)))
            .OrderBy(c => c.Card.NumberSort)
            .ThenBy(c => c.Card.Number, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>How many cards the set says it has, not counting secret rares. 0 if unknown.</summary>
    public int PrintedTotal(string setId)
        => catalogue.Sets()
            .Where(s => Text(s, "id") == setId && s.TryGetProperty("printedTotal", out var n)
                        && n.ValueKind == JsonValueKind.Number)
            .Select(s => s.GetProperty("printedTotal").GetInt32())
            .FirstOrDefault();

    // ------------------------------------------------------------------ storage

    private void UpsertSets(IEnumerable<JsonElement> sets)
    {
        using var conn = db.Open();
        using var tx = conn.BeginTransaction();

        foreach (var set in sets)
        {
            var images = set.TryGetProperty("images", out var im) ? im : default;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO sets (id, name, series, printed_total, total, release_date, logo, symbol, cached_at)
                VALUES ($id, $name, $series, $printedTotal, $total, $releaseDate, $logo, $symbol, $cachedAt)
                ON CONFLICT(id) DO UPDATE SET
                    name=excluded.name, series=excluded.series, printed_total=excluded.printed_total,
                    total=excluded.total, release_date=excluded.release_date,
                    logo=excluded.logo, symbol=excluded.symbol, cached_at=excluded.cached_at;
                """;
            cmd.Parameters.AddWithValue("$id", Text(set, "id") ?? "");
            cmd.Parameters.AddWithValue("$name", Text(set, "name") ?? "");
            cmd.Parameters.AddWithValue("$series", (object?)Text(set, "series") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$printedTotal", Number(set, "printedTotal"));
            cmd.Parameters.AddWithValue("$total", Number(set, "total"));
            cmd.Parameters.AddWithValue("$releaseDate", (object?)Text(set, "releaseDate") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$logo", (object?)Text(images, "logo") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$symbol", (object?)Text(images, "symbol") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cachedAt", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private List<SetSummary> CachedSets()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, series, printed_total, total, release_date, logo, symbol
            FROM sets ORDER BY release_date DESC
            """;

        var sets = new List<SetSummary>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            sets.Add(new SetSummary(
                Id: r.GetString(0),
                Name: r.GetString(1),
                Series: r.IsDBNull(2) ? null : r.GetString(2),
                PrintedTotal: r.IsDBNull(3) ? 0 : r.GetInt32(3),
                Total: r.IsDBNull(4) ? 0 : r.GetInt32(4),
                ReleaseDate: r.IsDBNull(5) ? null : r.GetString(5),
                Logo: r.IsDBNull(6) ? null : r.GetString(6),
                Symbol: r.IsDBNull(7) ? null : r.GetString(7),
                OwnedDistinct: 0,
                OwnedTotal: 0));
        }
        return sets;
    }

    /// <summary>Distinct cards and total copies owned, keyed by set.</summary>
    private Dictionary<string, (int Distinct, int Total)> OwnedBySet()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT k.set_id, COUNT(DISTINCT c.card_id), COALESCE(SUM(c.quantity), 0)
            FROM collection c
            JOIN cards k ON k.id = c.card_id
            WHERE k.set_id IS NOT NULL
            GROUP BY k.set_id
            """;

        var map = new Dictionary<string, (int, int)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetString(0)] = (r.GetInt32(1), r.GetInt32(2));
        return map;
    }

    private Dictionary<string, int> OwnedByCard()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT card_id, COALESCE(SUM(quantity), 0) FROM collection GROUP BY card_id";

        var map = new Dictionary<string, int>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetString(0)] = r.GetInt32(1);
        return map;
    }

    private HashSet<string> WantedCards()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT card_id FROM wants";

        var ids = new HashSet<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetString(0));
        return ids;
    }

    private static SetCard ToSetCard(
        string payload, IReadOnlyDictionary<string, int> owned, IReadOnlySet<string> wanted)
    {
        using var doc = JsonDocument.Parse(payload);
        var card = doc.RootElement;
        var images = card.TryGetProperty("images", out var im) ? im : default;
        var price = Pricing.ForVariant(card, null);
        var id = Text(card, "id") ?? "";
        var number = Text(card, "number") ?? "";

        return new SetCard(
            CardId: id,
            Name: Text(card, "name") ?? "",
            Number: number,
            NumberSort: LeadingNumber(number),
            Rarity: Text(card, "rarity"),
            Supertype: Text(card, "supertype"),
            ImageSmall: Text(images, "small"),
            MarketPrice: price.Market,
            Variants: Pricing.AvailableVariants(card),
            OwnedQuantity: owned.GetValueOrDefault(id),
            Wanted: wanted.Contains(id));
    }

    /// <summary>
    /// Card numbers aren't plain integers — "4", "SV49" and "TG12" all occur — so
    /// sort on the leading digits and fall back to text for the rest.
    /// </summary>
    private static int LeadingNumber(string number)
    {
        var digits = new string(number.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var n) ? n : int.MaxValue;
    }

    private static string? Text(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object
           && el.TryGetProperty(prop, out var v)
           && v.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? v.ToString()
            : null;

    private static object Number(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object
           && el.TryGetProperty(prop, out var v)
           && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : DBNull.Value;
}
