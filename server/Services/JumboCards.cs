using System.Text.Json;
using System.Text.RegularExpressions;

namespace CardVault.Services;

/// <summary>
/// The oversized cards TCGplayer sells, which the card catalogue doesn't list.
///
/// They come straight from the price list, as their own "Jumbo Cards" group, so each
/// is identified by its TCGplayer product: id "jumbo-531864". They belong to no set
/// the catalogue knows, so they never count towards set completion.
/// </summary>
public sealed partial class JumboCards(TcgCsvFeed feed)
{
    private const string Prefix = "jumbo-";

    /// <summary>The TCGplayer product behind a jumbo card id, or null for any other id.</summary>
    public static int? ProductId(string? cardId)
        => cardId is not null && cardId.StartsWith(Prefix, StringComparison.Ordinal)
           && int.TryParse(cardId.AsSpan(Prefix.Length), out var id)
            ? id
            : null;

    public static string ImageUrl(int productId, string size)
        => $"https://tcgplayer-cdn.tcgplayer.com/product/{productId}_{(size == "large" ? "in_1000x1000" : "200w")}.jpg";

    /// <summary>
    /// Jumbo cards matching a name, a number, both, or a pasted TCGplayer link; newest
    /// products first.
    /// </summary>
    public async Task<List<JsonElement>> SearchAsync(string query, CancellationToken ct)
    {
        var (products, date) = await feed.JumboAsync(ct);
        return Matching(products, query)
            .OrderByDescending(p => p.ProductId)
            .Select(p => Card(p, date))
            .ToList();
    }

    public async Task<JsonElement?> CardAsync(string cardId, CancellationToken ct)
    {
        if (ProductId(cardId) is not { } productId || !feed.Enabled) return null;

        var (products, date) = await feed.JumboAsync(ct);
        return products.FirstOrDefault(p => p.ProductId == productId) is { } product ? Card(product, date) : null;
    }

    internal static IEnumerable<FeedProduct> Matching(IEnumerable<FeedProduct> products, string query)
    {
        var text = query.Trim();
        if (ProductLink().Match(text) is { Success: true } link)
        {
            var wanted = int.TryParse(link.Groups[1].Value, out var id) ? id : 0;
            return products.Where(p => p.ProductId == wanted);
        }

        var intent = SearchQuery.Parse(text, null);
        var name = TcgCsvFeed.Simple(intent.Name ?? intent.Raw ?? "");
        var number = intent.Number is { } n ? TcgCsvFeed.NumberKey(n) : null;
        if (name.Length == 0 && number is null) return [];

        return products.Where(p =>
            (name.Length == 0 || TcgCsvFeed.Simple(p.Name).Contains(name, StringComparison.Ordinal))
            && (number is null || TcgCsvFeed.NumberKey(p.Number) == number));
    }

    /// <summary>A product in the same shape as a catalogue card.</summary>
    internal static JsonElement Card(FeedProduct product, string date)
    {
        var number = product.Number.Split('/')[0].Trim().TrimStart('0');
        return JsonSerializer.SerializeToElement(new
        {
            id = $"{Prefix}{product.ProductId}",
            name = TcgCsvFeed.WithoutNumber(product.Name),
            number,
            rarity = product.Rarity,
            set = new { id = "jumbo", name = "Jumbo Cards", series = "Jumbo" },
            images = new
            {
                small = ImageUrl(product.ProductId, "small"),
                large = ImageUrl(product.ProductId, "large"),
            },
            tcgplayer = new
            {
                url = $"https://www.tcgplayer.com/product/{product.ProductId}",
                productId = product.ProductId,
                updatedAt = date,
                prices = product.Prices.ToDictionary(
                    p => p.Key,
                    p => new { market = p.Value.Market, low = p.Value.Low, mid = p.Value.Mid, high = p.Value.High }),
            },
        });
    }

    [GeneratedRegex(@"tcgplayer\.com/product/(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProductLink();
}
