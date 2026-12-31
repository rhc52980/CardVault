using System.Text.Json;
using CardVault.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CardVault.Tests;

/// <summary>
/// Matching a card to its TCGplayer product, and writing that product's prices into
/// the card. A wrong match puts another card's price on yours, so the awkward
/// spellings found in a real collection are pinned down here.
/// </summary>
public class TcgCsvFeedTests
{
    private static FeedProduct Product(int id, string name, string number, string printing = "normal", double market = 1)
        => new(id, name, number, new Dictionary<string, PriceSet> { [printing] = new(market, market, market, market) });

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Theory]
    [InlineData("006/128", "6")]
    [InlineData("TG06/TG30", "TG6")]
    [InlineData("SWSH001", "swsh1")]
    public void The_same_number_written_two_ways_is_one_number(string theirs, string ours)
        => Assert.Equal(FeedNumber(theirs), FeedNumber(ours));

    private static string FeedNumber(string n) => TcgCsvFeed.NumberKey(n);

    [Theory]
    [InlineData("Articuno", "Articuno - 018/128")]
    [InlineData("Pokégear 3.0", "Pokegear 3.0")]
    [InlineData("Nidoran ♀ δ", "Nidoran F (Delta Species)")]
    [InlineData("Charizard", "Charizard (Cosmos Holo)")]
    public void Spellings_that_differ_between_the_catalogues_still_match(string ours, string theirs)
        => Assert.NotNull(TcgCsvFeed.Pick([Product(1, theirs, "18/100")], ours, "18"));

    [Fact]
    public void The_plain_product_beats_the_pattern_versions()
    {
        var picked = TcgCsvFeed.Pick(
            [Product(1, "Pokegear 3.0 (Poke Ball Pattern)", "084/086"), Product(2, "Pokegear 3.0", "084/086")],
            "Pokégear 3.0", "84");

        Assert.Equal(2, picked!.ProductId);
    }

    [Fact]
    public void A_right_number_with_another_name_is_not_a_match()
        => Assert.Null(TcgCsvFeed.Pick([Product(1, "Escavalier", "060/086")], "Antique Cover Fossil", "60"));

    [Theory]
    [InlineData("Crimson Invasion", "SM - Crimson Invasion")]
    [InlineData("Dragon Frontiers", "EX Dragon Frontiers")]
    [InlineData("Base", "Base Set")]
    [InlineData("Chaos Rising", "ME04: Chaos Rising")]
    [InlineData("SWSH Black Star Promos", "SWSH: Sword & Shield Promo Cards")]
    [InlineData("Hidden Fates", "Hidden Fates: Shiny Vault")]
    [InlineData("Scarlet & Violet Energies", "SVE: Scarlet & Violet Energies")]
    public void A_set_is_found_under_its_TCGplayer_name(string ours, string theirs)
        => Assert.Single(TcgCsvFeed.FindGroups(ours, [new FeedGroup(1, theirs), new FeedGroup(2, "Base Set 2")]));

    [Fact]
    public void Printings_are_keyed_the_way_the_card_payload_keys_them()
    {
        Assert.Equal("reverseHolofoil", TcgCsvFeed.VariantKey("Reverse Holofoil"));
        Assert.Equal("1stEditionHolofoil", TcgCsvFeed.VariantKey("1st Edition Holofoil"));
    }

    [Fact]
    public void Sealed_product_and_unpriced_products_are_left_out()
    {
        var products = TcgCsvFeed.ParseProducts(
            """
            {"results":[
              {"productId":1,"name":"Booster Box"},
              {"productId":2,"name":"Mew","extendedData":[{"name":"Number","value":"1/10"}]},
              {"productId":3,"name":"Muk","extendedData":[{"name":"Number","value":"2/10"}]}
            ]}
            """,
            """{"results":[{"productId":2,"subTypeName":"Holofoil","marketPrice":3.5,"lowPrice":null}]}""");

        var mew = Assert.Single(products);
        Assert.Equal(3.5, mew.Prices["holofoil"].Market);
    }

    [Fact]
    public void New_prices_replace_the_stale_ones_and_move_the_date()
    {
        var card = Json("""
            {"id":"x-1","tcgplayer":{"url":"u","updatedAt":"2026/10/15",
             "prices":{"normal":{"market":38.35},"1stEditionHolofoil":{"market":90}}}}
            """);

        var updated = TcgCsvFeed.Overlay(card, Product(1, "Eevee", "1", "holofoil", 45.86), "2026/12/30");

        Assert.Equal(45.86, Pricing.ForVariant(updated, "holofoil").Market);
        // The stale "normal" figure must not survive to be quoted as current.
        Assert.Equal(45.86, Pricing.ForVariant(updated, "normal").Market);
        Assert.Contains("1stEditionHolofoil", Pricing.AvailableVariants(updated));
        Assert.Equal("2026/12/30", Pricing.TcgUpdatedAt(updated));
        Assert.Equal("u", updated.GetProperty("tcgplayer").GetProperty("url").GetString());
    }

    [Fact]
    public void A_later_save_with_older_prices_does_not_undo_them()
    {
        var stored = """{"id":"x-1","tcgplayer":{"updatedAt":"2026/12/30","prices":{"normal":{"market":2}}}}""";
        var fromApi = Json("""{"id":"x-1","hp":"60","tcgplayer":{"updatedAt":"2026/10/15","prices":{"normal":{"market":1}}}}""");

        var kept = Json(CardCache.KeepNewerPrices(stored, fromApi));

        Assert.Equal(2, Pricing.ForVariant(kept, "normal").Market);
        Assert.Equal("60", kept.GetProperty("hp").GetString());
    }

    [Fact]
    public void Newer_incoming_prices_are_stored_as_they_are()
    {
        var stored = """{"id":"x-1","tcgplayer":{"updatedAt":"2026/10/15","prices":{"normal":{"market":1}}}}""";
        var incoming = Json("""{"id":"x-1","tcgplayer":{"updatedAt":"2026/12/30","prices":{"normal":{"market":2}}}}""");

        Assert.Equal(2, Pricing.ForVariant(Json(CardCache.KeepNewerPrices(stored, incoming)), "normal").Market);
    }

    [Fact]
    public async Task An_unreachable_feed_changes_nothing()
    {
        var feed = new TcgCsvFeed(
            new HttpClient(new Unreachable()),
            new ConfigurationBuilder().Build(),
            NullLogger<TcgCsvFeed>.Instance);

        var card = Json("""{"id":"x-1","name":"Mew","number":"1","set":{"name":"Base"}}""");

        Assert.Null(await feed.ApplyAsync(card, CancellationToken.None));
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new HttpRequestException("offline");
    }
}
