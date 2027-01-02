using System.Text.Json;
using CardVault.Models;

namespace CardVault.Services;

/// <summary>
/// Puts a set's missing cards on the want list in one go.
///
/// A card already owned, or already wanted in any printing, is left exactly as it
/// is: a target somebody chose is never overwritten by one worked out here.
/// </summary>
public sealed class SetWantsService(SetsService sets, CardCache cache, WantsService wants)
{
    /// <summary>Returns what is wrong with the request, or what was added.</summary>
    public (string? Error, SetWantsResult? Result) AddMissing(string setId, SetWantsRequest req)
    {
        if (req.PercentBelow is < 1 or > 90)
            return ("The target has to be between 1 and 90 percent below today's price.", null);
        if (!double.IsFinite(req.MinPrice) || req.MinPrice < 0)
            return ("The minimum price has to be zero or more.", null);

        var checklist = sets.Checklist(setId);
        if (checklist.Count == 0) return ($"No cards found for set '{setId}'.", null);

        var printedTotal = sets.PrintedTotal(setId);
        var ids = new List<long>();
        var cardIds = new List<string>();
        var withTarget = 0;

        foreach (var (payload, card) in checklist)
        {
            if (card.OwnedQuantity > 0 || card.Wanted) continue;

            // Secret rares are numbered past the total printed on the cards.
            if (!req.IncludeSecrets && printedTotal > 0 && card.NumberSort > printedTotal) continue;

            using var doc = JsonDocument.Parse(payload);
            cache.Upsert(doc.RootElement);

            var target = Target(card.MarketPrice, req);
            if (target is not null) withTarget++;

            ids.Add(wants.Add(new AddWantRequest(
                card.CardId, Printing(doc.RootElement, card.Rarity), target)));
            cardIds.Add(card.CardId);
        }

        return (null, new SetWantsResult(ids.Count, withTarget, ids, cardIds));
    }

    /// <summary>The printing the set page quotes a price for, so the two agree.</summary>
    private static string Printing(JsonElement card, string? rarity)
    {
        if (Pricing.DefaultVariant(card) is { } priced) return priced;

        var released = card.TryGetProperty("set", out var set) && set.ValueKind == JsonValueKind.Object
                       && set.TryGetProperty("releaseDate", out var date)
            ? date.GetString()
            : null;
        return Pricing.LikelyVariants(rarity, released)[0];
    }

    private static double? Target(double? market, SetWantsRequest req)
    {
        if (req.PercentBelow is not { } percent || market is not { } price || price < req.MinPrice)
            return null;

        // Rounded down to the cent, so the target is never above what was asked for.
        var target = Math.Floor(price * (100 - percent) + 1e-6) / 100;
        return target >= 0.01 ? target : null;
    }
}
