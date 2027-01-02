using System.Text.Json;
using CardVault.Data;
using CardVault.Models;
using CardVault.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CardVault.Tests;

/// <summary>
/// Adding a set's missing cards to the want list in one go. It must never change a
/// want that is already there, and the targets it works out are what alerts act on.
/// </summary>
public sealed class SetWantsTests : IDisposable
{
    private readonly string _dir;
    private readonly Db _db;
    private readonly CollectionService _collection;
    private readonly WantsService _wants;
    private readonly SetsService _sets;
    private readonly SetWantsService _setWants;

    public SetWantsTests()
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

        var settings = new SettingsService(_db, config);
        var cache = new CardCache(_db);
        var provider = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        var catalogue = new CatalogueService(
            _db, paths, settings, provider.GetRequiredService<IHttpClientFactory>(),
            NullLogger<CatalogueService>.Instance);

        // Three printed cards and one secret rare; the last printed one has no price.
        using var set = JsonDocument.Parse("""
            {"id":"t1","name":"Test Set","series":"Test","printedTotal":3,"total":4,
             "releaseDate":"2023/06/09","images":{"logo":"x"}}
            """);
        using var cards = JsonDocument.Parse("""
            [{"id":"t1-1","name":"One","number":"1","rarity":"Common","images":{}},
             {"id":"t1-2","name":"Two","number":"2","rarity":"Rare Holo","images":{}},
             {"id":"t1-3","name":"Three","number":"3","rarity":"Rare Holo","images":{}},
             {"id":"t1-4","name":"Secret","number":"4","rarity":"Rare Secret","images":{}}]
            """);
        catalogue.UpsertSet("t1", set.RootElement, cards.RootElement);
        catalogue.SavePrices(new Dictionary<string, string>
        {
            ["t1-1"] = """{"updatedAt":"2026/12/30","prices":{"normal":{"market":0.25},"reverseHolofoil":{"market":2}}}""",
            ["t1-2"] = """{"updatedAt":"2026/12/30","prices":{"holofoil":{"market":10.99}}}""",
            ["t1-4"] = """{"updatedAt":"2026/12/30","prices":{"holofoil":{"market":50}}}""",
        });

        _collection = new CollectionService(_db, settings, []);
        _wants = new WantsService(_db, _collection, settings, []);
        _sets = new SetsService(_db, catalogue, cache);
        _setWants = new SetWantsService(_sets, cache, _wants);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* a temp dir is not worth failing over */ }
    }

    [Fact]
    public void Secret_rares_are_left_out_unless_asked_for()
    {
        Assert.Equal(3, Add(new SetWantsRequest()).Added);
        Assert.Equal(1, Add(new SetWantsRequest(IncludeSecrets: true)).Added);
        Assert.Equal(4, _wants.List().Count);
    }

    [Fact]
    public void Targets_sit_below_todays_price_for_cards_worth_enough()
    {
        var result = Add(new SetWantsRequest(PercentBelow: 20, MinPrice: 1));

        Assert.Equal(1, result.WithTarget);
        var byId = _wants.List().ToDictionary(w => w.CardId);
        Assert.Equal(8.79, byId["t1-2"].TargetPrice);
        Assert.Null(byId["t1-1"].TargetPrice); // worth less than the minimum
        Assert.Null(byId["t1-3"].TargetPrice); // no price to work from
        Assert.All(byId.Values, w => Assert.False(w.AtOrBelowTarget));
    }

    [Fact]
    public void The_printing_wanted_is_the_one_the_page_prices()
    {
        Add(new SetWantsRequest());

        var byId = _wants.List().ToDictionary(w => w.CardId);
        Assert.Equal("normal", byId["t1-1"].Variant);
        Assert.Equal("holofoil", byId["t1-2"].Variant);
        Assert.Equal("holofoil", byId["t1-3"].Variant); // unpriced: guessed from its rarity
        Assert.Equal(0.25, byId["t1-1"].MarketPrice);
    }

    [Fact]
    public void Owned_cards_and_existing_wants_are_left_alone()
    {
        Add(new SetWantsRequest());
        foreach (var want in _wants.List()) _wants.Delete(want.Id);

        Own("t1-2");
        _wants.Add(new AddWantRequest("t1-1", "reverseHolofoil", TargetPrice: 1.5));

        var result = Add(new SetWantsRequest(PercentBelow: 50));

        Assert.Equal(["t1-3"], result.CardIds);
        var kept = _wants.List().Single(w => w.CardId == "t1-1");
        Assert.Equal(("reverseHolofoil", 1.5), (kept.Variant, kept.TargetPrice));
    }

    [Fact]
    public void Running_it_twice_adds_nothing_the_second_time()
    {
        Add(new SetWantsRequest());

        Assert.Equal(0, Add(new SetWantsRequest()).Added);
        Assert.All(_sets.CardsInSet("t1").Where(c => c.Number != "4"), c => Assert.True(c.Wanted));
    }

    [Fact]
    public void Even_the_deepest_discount_leaves_no_target_already_met()
    {
        Add(new SetWantsRequest(PercentBelow: 90, MinPrice: 0));

        Assert.All(_wants.List(), w => Assert.False(w.AtOrBelowTarget));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(91, 1)]
    [InlineData(20, -1)]
    [InlineData(20, double.NaN)]
    public void A_request_out_of_range_adds_nothing(int percent, double min)
    {
        var (error, result) = _setWants.AddMissing("t1", new SetWantsRequest(false, percent, min));

        Assert.NotNull(error);
        Assert.Null(result);
        Assert.Empty(_wants.List());
    }

    [Fact]
    public void An_unknown_set_is_an_error()
        => Assert.NotNull(_setWants.AddMissing("nope", new SetWantsRequest()).Error);

    private SetWantsResult Add(SetWantsRequest req)
    {
        var (error, result) = _setWants.AddMissing("t1", req);
        Assert.Null(error);
        return result!;
    }

    private void Own(string cardId) => _collection.Add(new AddEntryRequest(CardId: cardId, Quantity: 1));
}
