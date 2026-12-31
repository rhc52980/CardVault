using System.Text.Json;

namespace CardVault.Services.PriceSources;

/// <summary>
/// TCGplayer prices, as <see cref="TcgCsvFeed"/> writes them into the card payload.
///
/// No network call of its own, so reading them here costs nothing.
/// </summary>
public sealed class TcgPlayerPriceSource : IPriceSource
{
    public string Id => "tcgplayer";
    public string DisplayName => "TCGplayer";
    public string Currency => "USD";

    public bool CanPrice(string cardId, JsonElement card) => Pricing.AvailableVariants(card).Count > 0;

    public Task<IReadOnlyList<SourcedPrice>> GetPricesAsync(string cardId, JsonElement card, CancellationToken ct)
    {
        var prices = Pricing.AvailableVariants(card)
            .Where(variant => !IsCarriedOver(card, variant))
            .Select(variant =>
            {
                var p = Pricing.ForVariant(card, variant);
                return new SourcedPrice(variant, p.Market, p.Low, p.Mid, p.High);
            })
            .ToList();

        return Task.FromResult<IReadOnlyList<SourcedPrice>>(prices);
    }

    /// <summary>A figure held over from an earlier date, which isn't today's price.</summary>
    private static bool IsCarriedOver(JsonElement card, string variant)
        => card.GetProperty("tcgplayer").GetProperty("prices").GetProperty(variant) is var entry
           && entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("asOf", out _);
}
