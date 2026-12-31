using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CardVault.Services;

/// <summary>A TCGplayer set as TCGCSV lists it.</summary>
public sealed record FeedGroup(int GroupId, string Name);

/// <summary>One TCGplayer product with a price per printing, keyed the way the card payload keys them.</summary>
public sealed record FeedProduct(
    int ProductId, string Name, string Number, IReadOnlyDictionary<string, PriceSet> Prices, string? Rarity = null);

/// <summary>
/// Current TCGplayer prices from TCGCSV (tcgcsv.com), a free daily mirror.
///
/// <see cref="ApplyAsync"/> writes them into a card payload's tcgplayer block, which
/// is what every screen reads. A card that can't be matched is left alone, keeping its
/// old date, so it is never passed off as fresh.
/// </summary>
public sealed partial class TcgCsvFeed(HttpClient http, IConfiguration config, ILogger<TcgCsvFeed> log)
{
    private const string Base = "https://tcgcsv.com";
    private const int PokemonCategory = 3;
    private const int JumboGroup = 1528;

    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Pacing = TimeSpan.FromMilliseconds(100);

    private readonly ConcurrentDictionary<int, (DateTime At, IReadOnlyList<FeedProduct> Products)> _products = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTime At, IReadOnlyList<FeedGroup> Groups, string Date)? _index;
    private DateTime _failedAt = DateTime.MinValue;

    public bool Enabled => config.GetValue("CardVault:LivePrices", true);
    private bool Available => Enabled && DateTime.UtcNow - _failedAt >= RetryAfterFailure;

    /// <summary>
    /// The card with current TCGplayer prices written into it, or null when there is
    /// nothing better to offer: unmatched card, feed unreachable, or switched off.
    /// </summary>
    public async Task<JsonElement?> ApplyAsync(JsonElement card, CancellationToken ct)
    {
        if (!Available) return null;

        // A jumbo card was chosen as a particular product, so there's nothing to match.
        if (JumboCards.ProductId(Text(card, "id")) is { } productId)
        {
            return await TryAsync(async () =>
            {
                var (products, date) = await JumboAsync(ct);
                var product = products.FirstOrDefault(p => p.ProductId == productId);
                return product is { Prices.Count: > 0 } ? (JsonElement?)Overlay(card, product, date) : null;
            }, ct);
        }

        var name = Text(card, "name");
        var number = Text(card, "number");
        var setName = card.TryGetProperty("set", out var set) ? Text(set, "name") : null;
        if (name is null || number is null || setName is null) return null;

        return await TryAsync(async () =>
        {
            var index = await IndexAsync(ct);
            var match = Pick(await CandidatesAsync(setName, index.Groups, ct), name, number);
            return match is null ? null : (JsonElement?)Overlay(card, match, index.Date);
        }, ct);
    }

    /// <summary>The date of the newest price list, or null when it can't be had.</summary>
    public async Task<string?> LatestDateAsync(CancellationToken ct)
        => Available ? await TryAsync(async () => (await IndexAsync(ct)).Date, ct) : null;

    /// <summary>
    /// The price block for every card in one set that the price list has, keyed by
    /// card id. Null when the list couldn't be reached, which is worth trying again.
    /// </summary>
    public async Task<Dictionary<string, string>?> PriceSetAsync(
        string setName, IReadOnlyList<(string Id, string Name, string Number)> cards, CancellationToken ct)
    {
        if (!Available) return null;

        return await TryAsync(async () =>
        {
            var index = await IndexAsync(ct);
            var byNumber = (await CandidatesAsync(setName, index.Groups, ct)).ToLookup(p => NumberKey(p.Number));
            using var empty = JsonDocument.Parse("{}");

            var blocks = new Dictionary<string, string>();
            foreach (var (id, name, number) in cards)
            {
                if (Pick([.. byNumber[NumberKey(number)]], name, number) is not { } match) continue;
                blocks[id] = Overlay(empty.RootElement, match, index.Date).GetProperty("tcgplayer").GetRawText();
            }
            return blocks;
        }, ct);
    }

    /// <summary>Every jumbo card TCGplayer sells, priced or not, and the date of the prices.</summary>
    public async Task<(IReadOnlyList<FeedProduct> Products, string Date)> JumboAsync(CancellationToken ct)
    {
        var index = await IndexAsync(ct);
        return (await ProductsAsync(JumboGroup, ct, everyProduct: true), index.Date);
    }

    private async Task<List<FeedProduct>> CandidatesAsync(
        string setName, IReadOnlyList<FeedGroup> groups, CancellationToken ct)
    {
        var candidates = new List<FeedProduct>();
        foreach (var group in FindGroups(setName, groups))
            candidates.AddRange(await ProductsAsync(group.GroupId, ct));
        return candidates;
    }

    /// <summary>Runs a lookup, treating an unreachable or unreadable feed as "no answer".</summary>
    private async Task<T?> TryAsync<T>(Func<Task<T>> lookup, CancellationToken ct)
    {
        try
        {
            return await lookup();
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException
                                  || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            _failedAt = DateTime.UtcNow;
            log.LogWarning(e, "Could not get current prices from TCGCSV; keeping the existing ones");
            return default;
        }
    }

    private async Task<(IReadOnlyList<FeedGroup> Groups, string Date)> IndexAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_index is { } cached && DateTime.UtcNow - cached.At < CacheFor) return (cached.Groups, cached.Date);

            var updated = (await GetStringAsync($"{Base}/last-updated.txt", ct)).Trim();
            var date = DateTimeOffset.Parse(updated, CultureInfo.InvariantCulture)
                .UtcDateTime.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);

            using var doc = JsonDocument.Parse(
                await GetStringAsync($"{Base}/tcgplayer/{PokemonCategory}/groups", ct));
            var groups = doc.RootElement.GetProperty("results").EnumerateArray()
                .Select(g => new FeedGroup(g.GetProperty("groupId").GetInt32(), g.GetProperty("name").GetString() ?? ""))
                .ToList();

            _index = (DateTime.UtcNow, groups, date);
            _products.Clear();
            return (groups, date);
        }
        finally { _gate.Release(); }
    }

    private async Task<IReadOnlyList<FeedProduct>> ProductsAsync(
        int groupId, CancellationToken ct, bool everyProduct = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_products.TryGetValue(groupId, out var cached) && DateTime.UtcNow - cached.At < CacheFor)
                return cached.Products;

            var root = $"{Base}/tcgplayer/{PokemonCategory}/{groupId}";
            var products = ParseProducts(
                await GetStringAsync($"{root}/products", ct),
                await GetStringAsync($"{root}/prices", ct),
                everyProduct);

            _products[groupId] = (DateTime.UtcNow, products);
            return products;
        }
        finally { _gate.Release(); }
    }

    private async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        await Task.Delay(Pacing, ct);
        return await http.GetStringAsync(url, ct);
    }

    /// <param name="everyProduct">
    /// Keeps products with no number or no price too. Only right for a group that holds
    /// nothing but cards.
    /// </param>
    internal static IReadOnlyList<FeedProduct> ParseProducts(
        string productsJson, string pricesJson, bool everyProduct = false)
    {
        var prices = new Dictionary<int, Dictionary<string, PriceSet>>();
        using (var doc = JsonDocument.Parse(pricesJson))
        {
            foreach (var p in doc.RootElement.GetProperty("results").EnumerateArray())
            {
                var id = p.GetProperty("productId").GetInt32();
                var printing = VariantKey(p.GetProperty("subTypeName").GetString() ?? "Normal");
                if (!prices.TryGetValue(id, out var byPrinting)) prices[id] = byPrinting = [];
                byPrinting[printing] = new PriceSet(
                    Num(p, "marketPrice"), Num(p, "lowPrice"), Num(p, "midPrice"), Num(p, "highPrice"));
            }
        }

        var products = new List<FeedProduct>();
        using var list = JsonDocument.Parse(productsJson);
        foreach (var p in list.RootElement.GetProperty("results").EnumerateArray())
        {
            string? Extended(string field)
                => p.TryGetProperty("extendedData", out var data)
                    ? data.EnumerateArray()
                        .Where(e => Text(e, "name") == field)
                        .Select(e => Text(e, "value"))
                        .FirstOrDefault()
                    : null;

            // Sealed product has no collector number; it isn't a card.
            var number = Extended("Number");
            if (number is null && !everyProduct) continue;

            var id = p.GetProperty("productId").GetInt32();
            if (!prices.TryGetValue(id, out var byPrinting))
            {
                if (!everyProduct) continue;
                byPrinting = [];
            }

            products.Add(new FeedProduct(
                id, p.GetProperty("name").GetString() ?? "", number ?? "", byPrinting, Extended("Rarity")));
        }

        return products;
    }

    /// <summary>"Reverse Holofoil" becomes "reverseHolofoil", as the payload spells it.</summary>
    internal static string VariantKey(string subTypeName)
    {
        var joined = subTypeName.Replace(" ", "");
        return joined.Length == 0 ? "normal" : char.ToLowerInvariant(joined[0]) + joined[1..];
    }

    /// <summary>Set names the two catalogues spell differently beyond a prefix.</summary>
    private static readonly Dictionary<string, string> SetAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Base"] = "Base Set",
        ["151"] = "Scarlet & Violet 151",
        ["Scarlet & Violet"] = "Scarlet & Violet Base Set",
        ["Sword & Shield"] = "Sword & Shield Base Set",
        ["Sun & Moon"] = "SM Base Set",
        ["XY"] = "XY Base Set",
        ["Expedition Base Set"] = "Expedition",
        ["HS—Triumphant"] = "Triumphant",
        ["HS—Undaunted"] = "Undaunted",
        ["HS—Unleashed"] = "Unleashed",
        ["Scarlet & Violet Black Star Promos"] = "Scarlet & Violet Promo Cards",
        ["SWSH Black Star Promos"] = "Sword & Shield Promo Cards",
        ["SM Black Star Promos"] = "SM Promos",
        ["XY Black Star Promos"] = "XY Promos",
        ["BW Black Star Promos"] = "Black and White Promos",
        ["McDonald's Collection 2022"] = "McDonald's Promos 2022",
    };

    /// <summary>Subsets TCGplayer lists as sets of their own.</summary>
    private static readonly string[] Subsets = ["trainergallery", "galariangallery", "shinyvault", "radiantcollection"];

    internal static IReadOnlyList<FeedGroup> FindGroups(string setName, IReadOnlyList<FeedGroup> groups)
    {
        var key = Simple(SetAliases.GetValueOrDefault(setName, setName));

        return groups.Where(g =>
        {
            var full = Simple(g.Name);
            var bare = Simple(GroupPrefix().Replace(g.Name, ""));
            return full == key || bare == key || Subsets.Any(s => bare == key + s);
        }).ToList();
    }

    /// <summary>
    /// The product for this card: the same collector number, and a name that agrees.
    /// The plain product wins over "(Poke Ball Pattern)" and the like.
    /// </summary>
    internal static FeedProduct? Pick(IReadOnlyList<FeedProduct> products, string name, string number)
    {
        var wanted = NumberKey(number);
        var numbered = products.Where(p => NumberKey(p.Number) == wanted).ToList();
        var key = CardName(name);
        if (key.Length == 0) return null;

        var named = numbered.Where(p => CardName(p.Name) == key).ToList();
        if (named.Count == 0)
        {
            named = numbered
                .Where(p => CardName(p.Name) is { Length: > 0 } other && (other.Contains(key) || key.Contains(other)))
                .ToList();
        }

        return named.FirstOrDefault(p => !p.Name.Contains('(')) ?? named.FirstOrDefault();
    }

    /// <summary>"006/128" and "6" are the same card; so are "TG06/TG30" and "TG6".</summary>
    internal static string NumberKey(string number)
    {
        var head = number.Split('/')[0].Trim().ToUpperInvariant();
        var m = NumberParts().Match(head);
        return m.Success ? m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value : head;
    }

    private static string CardName(string name)
    {
        var n = name.Replace("♀", " F").Replace("♂", " M").Replace("δ", "");
        n = Parenthesised().Replace(n, "");
        return Simple(TrailingNumber().Replace(n, ""));
    }

    /// <summary>
    /// "Iron Valiant ex - 068/182" is shown as "Iron Valiant ex", and anything in brackets
    /// after the number is kept.
    /// </summary>
    internal static string WithoutNumber(string name) => ShownNumber().Replace(name, "");

    internal static string Simple(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s.Replace("&", "and").Normalize(NormalizationForm.FormD))
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>
    /// Replaces the payload's tcgplayer prices with the product's. First Edition and
    /// Unlimited printings the feed lists elsewhere are kept; every other printing it
    /// doesn't list is dropped, because its old figure is exactly the stale one.
    /// </summary>
    internal static JsonElement Overlay(JsonElement card, FeedProduct product, string date)
    {
        var root = JsonNode.Parse(card.GetRawText())!.AsObject();
        var tcg = root["tcgplayer"] as JsonObject;
        if (tcg is null) root["tcgplayer"] = tcg = new JsonObject();

        var prices = new JsonObject();
        foreach (var (printing, p) in product.Prices)
        {
            prices[printing] = new JsonObject
            {
                ["market"] = p.Market, ["low"] = p.Low, ["mid"] = p.Mid, ["high"] = p.High,
            };
        }

        if (tcg["prices"] is JsonObject old)
        {
            foreach (var (printing, value) in old)
            {
                if (!prices.ContainsKey(printing) && value is JsonObject kept
                    && (printing.StartsWith("1stEdition") || printing.StartsWith("unlimited")))
                {
                    // Still shown, but marked with its own date so it is never
                    // recorded in the history as today's price.
                    var copy = kept.DeepClone().AsObject();
                    copy["asOf"] ??= tcg["updatedAt"]?.DeepClone() ?? "unknown";
                    prices[printing] = copy;
                }
            }
        }

        tcg["prices"] = prices;
        tcg["updatedAt"] = date;
        tcg["productId"] = product.ProductId;

        using var doc = JsonDocument.Parse(root.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static string? Text(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object
           && el.TryGetProperty(prop, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static double? Num(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    [GeneratedRegex(@"^(?:SM - |XY - |EX |(?:SWSH|SVE|SV|MEE|ME)\d*(?:\.\d+)?[a-z]?:\s*)")]
    private static partial Regex GroupPrefix();

    [GeneratedRegex(@"^([A-Z]*)0*(\d+)([A-Z]*)$")]
    private static partial Regex NumberParts();

    [GeneratedRegex(@"\s*\([^)]*\)")]
    private static partial Regex Parenthesised();

    [GeneratedRegex(@"\s*-\s*[A-Z]*\d+[A-Z]*(/[A-Z]*\d+)?\s*$")]
    private static partial Regex TrailingNumber();

    [GeneratedRegex(@"\s*-\s*[A-Z]*\d+[A-Z]*(/[A-Z]*\d+)?(?=\s*(\(|$))")]
    private static partial Regex ShownNumber();
}
