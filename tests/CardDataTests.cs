using System.Text.Json;
using CardVault.Data;
using CardVault.Services;
using CardVault.Services.PriceSources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CardVault.Tests;

/// <summary>
/// Card data now comes from the downloaded catalogue, which has no prices. These pin
/// down that a card read from it is complete, that re-reading it can't wipe a price,
/// and that old figures aren't recorded as today's.
/// </summary>
public sealed class CardDataTests : IDisposable
{
    private readonly string _dir;
    private readonly Db _db;
    private readonly CatalogueService _catalogue;
    private readonly CardCache _cache;

    public CardDataTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "cardvault-tests-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "vault.db"), []);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CardVault:DataDirectory"] = _dir })
            .Build();

        var paths = new DataPaths(config, NullLogger<DataPaths>.Instance);
        _db = new Db(paths);
        _db.Initialize();
        _cache = new CardCache(_db);

        var provider = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        _catalogue = new CatalogueService(
            _db, paths, new SettingsService(_db, config),
            provider.GetRequiredService<IHttpClientFactory>(), NullLogger<CatalogueService>.Instance);

        using var set = JsonDocument.Parse("""
            {"id":"sv2","name":"Paldea Evolved","series":"Scarlet & Violet","printedTotal":193,
             "total":279,"ptcgoCode":"PAL","releaseDate":"2023/06/09","images":{"logo":"x"}}
            """);
        using var cards = JsonDocument.Parse("""
            [{"id":"sv2-4","name":"Sprigatito","number":"4","rarity":"Common","supertype":"Pokémon",
              "subtypes":["Basic"],"legalities":{"standard":"Legal"},
              "images":{"small":"https://example/4.png","large":"https://example/4_hires.png"}}]
            """);
        _catalogue.UpsertSet("sv2", set.RootElement, cards.RootElement);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* a temp dir is not worth failing over */ }
    }

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void A_catalogue_card_carries_its_set_and_the_fields_decks_check()
    {
        var card = _catalogue.Payload("sv2-4")!.Value;

        Assert.Equal("Paldea Evolved", card.GetProperty("set").GetProperty("name").GetString());
        Assert.Equal("Legal", card.GetProperty("legalities").GetProperty("standard").GetString());
        Assert.Equal("Basic", card.GetProperty("subtypes")[0].GetString());
    }

    [Fact]
    public void Sets_come_from_the_catalogue()
        => Assert.Equal("PAL", Assert.Single(_catalogue.Sets()).GetProperty("ptcgoCode").GetString());

    [Fact]
    public void A_card_is_found_by_the_set_code_or_set_name_on_an_import_row()
    {
        Assert.Equal("sv2-4", Assert.Single(_catalogue.Lookup(setCode: "pal", number: "4")).Id);
        Assert.Equal("sv2-4", Assert.Single(_catalogue.Lookup(setName: "paldea evolved", number: "4")).Id);
        Assert.Empty(_catalogue.Lookup(setCode: "OBF", number: "4"));
    }

    [Fact]
    public void The_catalogue_is_read_from_the_first_collection_whichever_is_open()
        => CurrentVault.With("second", () => Assert.NotNull(_catalogue.Payload("sv2-4")));

    [Fact]
    public void Saving_a_card_from_the_catalogue_keeps_the_prices_already_held()
    {
        _cache.Upsert(Json("""
            {"id":"sv2-4","name":"Sprigatito","tcgplayer":{"updatedAt":"2026/10/01","prices":{"normal":{"market":0.1}}},
             "cardmarket":{"prices":{"trendPrice":0.05}}}
            """));

        _cache.Upsert(_catalogue.Payload("sv2-4")!.Value);

        var stored = Json(_cache.GetPayload("sv2-4")!);
        Assert.Equal(0.1, Pricing.ForVariant(stored, "normal").Market);
        Assert.True(stored.TryGetProperty("cardmarket", out _));
        Assert.Equal("Legal", stored.GetProperty("legalities").GetProperty("standard").GetString());
    }

    [Fact]
    public async Task A_price_held_over_from_an_earlier_date_is_shown_but_not_recorded_again()
    {
        var card = Json("""
            {"tcgplayer":{"updatedAt":"2026/10/01","prices":{"1stEditionHolofoil":{"market":90}}}}
            """);
        var product = new FeedProduct(7, "Charizard", "4",
            new Dictionary<string, PriceSet> { ["holofoil"] = new(12, 10, 11, 20) });

        var priced = TcgCsvFeed.Overlay(card, product, "2026/12/30");

        Assert.Equal(90, Pricing.ForVariant(priced, "1stEditionHolofoil").Market);
        Assert.Equal(7, priced.GetProperty("tcgplayer").GetProperty("productId").GetInt32());

        var recorded = await new TcgPlayerPriceSource().GetPricesAsync("base1-4", priced, default);
        Assert.Equal("holofoil", Assert.Single(recorded).Variant);
    }

    [Fact]
    public void Cardmarket_figures_that_stopped_moving_are_not_recorded()
    {
        var source = new CardmarketPriceSource();

        Assert.False(source.CanPrice("x", Json("""{"cardmarket":{"updatedAt":"2020/01/01","prices":{}}}""")));
        var today = DateTime.UtcNow.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(source.CanPrice("x", Json("{\"cardmarket\":{\"updatedAt\":\"" + today + "\",\"prices\":{}}}")));
    }

    [Fact]
    public void Stored_prices_come_with_the_card()
    {
        _catalogue.SavePrices(new Dictionary<string, string>
        {
            ["sv2-4"] = """{"updatedAt":"2026/12/30","prices":{"normal":{"market":0.25}}}""",
        });

        Assert.Equal(0.25, Pricing.ForVariant(_catalogue.Payload("sv2-4")!.Value, "normal").Market);
        Assert.Contains("0.25", Assert.Single(_catalogue.PayloadsInSet("sv2")).Payload);
        // Card details alone stay price-free, so a refresh can't file a stored figure as new.
        Assert.False(_catalogue.StoredPayload("sv2-4")!.Value.TryGetProperty("tcgplayer", out _));
    }

    [Theory]
    [InlineData("2026/10/15", 0.25)] // the held price is older: today's wins
    [InlineData("2026/12/30", 9.0)]  // same day: the one already held stands
    public void The_newer_of_the_two_prices_is_shown(string heldDate, double expected)
    {
        _catalogue.SavePrices(new Dictionary<string, string>
        {
            ["sv2-4"] = """{"updatedAt":"2026/12/30","prices":{"normal":{"market":0.25}}}""",
        });
        _cache.Upsert(Json($$"""
            {"id":"sv2-4","name":"Sprigatito","tcgplayer":{"updatedAt":"{{heldDate}}","prices":{"normal":{"market":9} } } }
            """));

        var shown = _cache.Latest(_catalogue.Payload("sv2-4")!.Value);

        Assert.Equal(expected, Pricing.ForVariant(shown, "normal").Market);
    }

    private static readonly FeedProduct[] Jumbos =
    [
        new(531864, "Iron Valiant ex - 068", "068",
            new Dictionary<string, PriceSet> { ["holofoil"] = new(1.78, 1, 2, 3) }, "Promo"),
        new(100, "Pikachu", "58/102", new Dictionary<string, PriceSet>()),
    ];

    [Theory]
    [InlineData("iron valiant", 531864)]
    [InlineData("iron valiant 68", 531864)]
    [InlineData("068", 531864)]
    [InlineData("58/102", 100)]
    [InlineData("https://www.tcgplayer.com/product/531864/pokemon-jumbo-cards-iron-valiant-ex-068?Language=English&page=1", 531864)]
    public void Jumbo_cards_are_found_by_name_number_or_link(string typed, int product)
        => Assert.Equal(product, Assert.Single(JumboCards.Matching(Jumbos, typed)).ProductId);

    [Theory]
    [InlineData("")]
    [InlineData("https://www.tcgplayer.com/product/999/not-a-jumbo")]
    public void Anything_else_finds_no_jumbo(string typed)
        => Assert.Empty(JumboCards.Matching(Jumbos, typed));

    [Fact]
    public void A_jumbo_card_carries_its_price_and_an_id_that_says_what_it_is()
    {
        var card = JumboCards.Card(Jumbos[0], "2026/12/30");

        Assert.Equal("jumbo-531864", card.GetProperty("id").GetString());
        Assert.Equal("Iron Valiant ex", card.GetProperty("name").GetString());
        Assert.Equal("68", card.GetProperty("number").GetString());
        Assert.Equal(1.78, Pricing.ForVariant(card, "holofoil").Market);
        Assert.Equal(531864, JumboCards.ProductId("jumbo-531864"));
        Assert.Null(JumboCards.ProductId("sv2-4"));
    }

    [Theory]
    [InlineData("Luxray ex - 068/167 (Meddling Sparks Premium Collection)", "Luxray ex (Meddling Sparks Premium Collection)")]
    [InlineData("Charizard ex - 054", "Charizard ex")]
    [InlineData("Porygon-Z", "Porygon-Z")]
    public void The_number_is_left_out_of_a_jumbo_name(string listed, string shown)
        => Assert.Equal(shown, TcgCsvFeed.WithoutNumber(listed));

    [Fact]
    public void A_jumbo_card_is_never_offered_for_a_number_on_an_import_row()
    {
        _cache.Upsert(JumboCards.Card(Jumbos[1], "2026/12/30"));

        Assert.Empty(_cache.FindPayloads(null, "58", "Pikachu"));
    }
}
