using System.Net;
using System.Text.Json;
using CardVault.Data;
using CardVault.Models;
using CardVault.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CardVault.Tests;

/// <summary>
/// Price alerts go to other people's servers, so what matters is that they carry real
/// news once, survive a failed send, and never give the link away.
/// </summary>
public sealed class AlertTests : IDisposable
{
    private const string Discord = "https://discord.com/api/webhooks/123456/secret-token-abcdWXYZ";
    private const string Ntfy = "https://ntfy.sh/my-private-topic-9f3k";

    private readonly string _dir;
    private readonly Db _db;
    private readonly CollectionService _collection;
    private readonly WantsService _wants;
    private readonly AlertService _alerts;
    private readonly FakeDestination _destination = new();

    public AlertTests()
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
        _collection = new CollectionService(_db, settings, []);
        _wants = new WantsService(_db, _collection, settings, []);
        _alerts = new AlertService(
            _db, settings, _wants, new MoversService(_db, settings, []),
            new VaultRegistry(paths, NullLogger<VaultRegistry>.Instance),
            _destination, [], NullLogger<AlertService>.Instance);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* a temp dir is not worth failing over */ }
    }

    // --------------------------------------------------------------- setting up

    [Fact]
    public async Task Nothing_is_sent_until_a_link_is_saved()
    {
        Want("base1-4", market: 40, target: 50);

        Assert.Equal(0, await Run());
        Assert.Empty(_destination.Requests);
    }

    [Theory]
    [InlineData("not a link")]
    [InlineData("ftp://example.com/topic")]
    [InlineData("https://ntfy.sh")]
    [InlineData("https://user:pw@ntfy.sh/topic")]
    [InlineData("https://discord.com/channels/1/2")]
    [InlineData("http://discord.com/api/webhooks/1/abc")]
    public void A_link_that_cannot_work_is_refused(string url)
    {
        Assert.NotNull(_alerts.Save(new AlertSettingsRequest(url, true, true, 2)));
        Assert.False(_alerts.Status().Configured);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void A_minimum_below_zero_or_not_a_number_is_refused(double amount)
        => Assert.NotNull(_alerts.Save(new AlertSettingsRequest(Ntfy, true, true, amount)));

    [Fact]
    public void The_status_never_hands_the_link_back()
    {
        Save(Discord);

        var json = JsonSerializer.Serialize(_alerts.Status());

        Assert.DoesNotContain("secret-token", json);
        Assert.DoesNotContain("123456", json);
        Assert.Equal("Discord webhook, ending WXYZ", _alerts.Status().Destination);
    }

    [Fact]
    public void Saving_without_a_link_keeps_the_saved_one()
    {
        Save(Ntfy);

        Assert.Null(_alerts.Save(new AlertSettingsRequest("", false, true, 5)));

        var status = _alerts.Status();
        Assert.True(status.Configured);
        Assert.False(status.Wants);
        Assert.Equal(5, status.MinAmount);
    }

    [Fact]
    public async Task Removing_the_link_stops_the_alerts()
    {
        Save(Ntfy);
        Want("base1-4", market: 40, target: 50);

        _alerts.Remove();

        Assert.Equal(0, await Run());
        Assert.Empty(_destination.Requests);
    }

    // --------------------------------------------------------------- wanted cards

    [Fact]
    public async Task A_wanted_card_at_target_is_sent_once()
    {
        Save(Ntfy);
        Want("base1-4", market: 40, target: 50);

        Assert.Equal(1, await Run());
        Assert.Equal(0, await Run());

        var body = Assert.Single(_destination.Requests).Body;
        Assert.Contains("Charizard (Base #4): $40.00 (your target $50.00)", body);
    }

    [Fact]
    public async Task A_wanted_card_is_news_again_after_going_back_above_target()
    {
        Save(Ntfy);
        Want("base1-4", market: 40, target: 50);
        await Run();

        Price("base1-4", 0, 60);
        Assert.Equal(0, await Run());

        Price("base1-4", 0, 45);
        Assert.Equal(1, await Run());
        Assert.Equal(2, _destination.Requests.Count);
    }

    [Fact]
    public async Task A_failed_send_is_tried_again_and_the_error_is_kept_until_then()
    {
        Save(Ntfy);
        Want("base1-4", market: 40, target: 50);

        _destination.Status = HttpStatusCode.NotFound;
        Assert.Equal(0, await Run());
        Assert.Contains("404", _alerts.Status().LastError);
        Assert.Null(_alerts.Status().LastSentAt);

        _destination.Status = HttpStatusCode.OK;
        Assert.Equal(1, await Run());
        Assert.Null(_alerts.Status().LastError);
        Assert.NotNull(_alerts.Status().LastSentAt);
    }

    [Fact]
    public async Task An_unreachable_destination_is_reported_without_the_link()
    {
        Save(Discord);
        _destination.Fail = true;

        var error = await _alerts.SendTestAsync(CancellationToken.None);

        Assert.NotNull(error);
        Assert.DoesNotContain("secret-token", error);
    }

    [Theory]
    [InlineData("holofoil", 0)]        // that printing is in the binder
    [InlineData("reverseHolofoil", 1)] // only the other one is
    [InlineData("normal", 0)]          // a printing it doesn't come in, so mislabelled
    public async Task A_wanted_card_already_owned_is_not_announced(string ownedVariant, int sent)
    {
        Save(Ntfy);
        Execute("""
            INSERT INTO cards (id, name, set_name, number, payload, cached_at)
            VALUES ('base1-4', 'Charizard', 'Base', '4', $payload, $now)
            """,
            ("$payload", """
                {"id":"base1-4","tcgplayer":{"prices":{"holofoil":{"market":40},"reverseHolofoil":{"market":45}}}}
                """),
            ("$now", DateTime.UtcNow.ToString("o")));
        _wants.Add(new AddWantRequest("base1-4", "holofoil", TargetPrice: 50));
        _collection.Add(new AddEntryRequest(CardId: "base1-4", Quantity: 1, Variant: ownedVariant));

        Assert.Equal(sent, await Run());
    }

    // --------------------------------------------------------------- owned cards

    [Fact]
    public async Task A_big_move_is_sent_and_a_small_one_is_not()
    {
        Save(Ntfy);
        Moved("base1-4", "Charizard", was: 10, now: 14);
        Moved("base1-2", "Blastoise", was: 1, now: 2);

        Assert.Equal(1, await Run());

        var body = Assert.Single(_destination.Requests).Body;
        Assert.Contains("▲ Charizard (Base #4): $10.00 → $14.00 (+40%)", body);
        Assert.DoesNotContain("Blastoise", body);
    }

    [Fact]
    public async Task A_move_is_not_repeated_while_it_stands()
    {
        Save(Ntfy);
        Moved("base1-4", "Charizard", was: 10, now: 14);
        await Run();

        Age(days: 30);

        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task A_move_that_ends_and_returns_within_a_week_stays_quiet()
    {
        Save(Ntfy);
        Moved("base1-4", "Charizard", was: 10, now: 14);
        await Run();

        Price("base1-4", 0, 10);
        await Run();
        Price("base1-4", 0, 14);

        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task A_move_that_ends_and_returns_after_a_week_is_news()
    {
        Save(Ntfy);
        Moved("base1-4", "Charizard", was: 10, now: 14);
        await Run();

        Age(days: 8);
        Price("base1-4", 0, 10);
        await Run();
        Price("base1-4", 0, 14);

        Assert.Equal(1, await Run());
    }

    [Fact]
    public async Task A_switched_off_kind_is_not_sent()
    {
        Assert.Null(_alerts.Save(new AlertSettingsRequest(Ntfy, Wants: false, Moves: false, 2)));
        Want("base1-58", market: 40, target: 50);
        Moved("base1-4", "Charizard", was: 10, now: 14);

        Assert.Equal(0, await Run());
        Assert.Empty(_destination.Requests);
    }

    // --------------------------------------------------------------- the message

    [Fact]
    public async Task A_long_list_is_cut_short_and_not_sent_again()
    {
        Save(Ntfy);
        for (var i = 1; i <= 12; i++) Moved($"base1-{i}", $"Card {i}", was: 10, now: 10 + i * 3);

        Assert.Equal(12, await Run());
        Assert.Equal(0, await Run());

        var body = Assert.Single(_destination.Requests).Body;
        Assert.Contains("…and 4 more in CardVault", body);
        Assert.True(body.Length <= 1900);
    }

    [Fact]
    public async Task Discord_gets_json_that_cannot_ping_anyone()
    {
        Save(Discord);

        Assert.Null(await _alerts.SendTestAsync(CancellationToken.None));

        var request = Assert.Single(_destination.Requests);
        Assert.Equal("application/json", request.ContentType);
        using var json = JsonDocument.Parse(request.Body);
        Assert.Contains("Test message", json.RootElement.GetProperty("content").GetString());
        Assert.Empty(json.RootElement.GetProperty("allowed_mentions").GetProperty("parse").EnumerateArray());
    }

    [Fact]
    public async Task Ntfy_gets_plain_text_with_a_title()
    {
        Save(Ntfy);

        await _alerts.SendTestAsync(CancellationToken.None);

        var request = Assert.Single(_destination.Requests);
        Assert.Equal("text/plain", request.ContentType);
        Assert.Equal("CardVault", request.Title);
        Assert.StartsWith("CardVault price alerts\n", request.Body);
    }

    [Fact]
    public async Task The_message_names_the_collection_when_there_is_more_than_one()
    {
        var paths = new DataPaths(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["CardVault:DataDirectory"] = _dir })
                .Build(),
            NullLogger<DataPaths>.Instance);
        var registry = new VaultRegistry(paths, NullLogger<VaultRegistry>.Instance);
        Assert.True(registry.Create("Second binder").Ok);
        Save(Ntfy);

        await _alerts.SendTestAsync(CancellationToken.None);

        var first = registry.List()[0].Name;
        Assert.StartsWith($"CardVault price alerts: {first}\n", Assert.Single(_destination.Requests).Body);
    }

    // --------------------------------------------------------------- helpers

    private void Save(string url) => Assert.Null(_alerts.Save(new AlertSettingsRequest(url, true, true, 2)));

    private Task<int> Run() => _alerts.RunAsync(CancellationToken.None);

    private void Want(string cardId, double market, double target)
    {
        SeedCard(cardId, "Charizard");
        Price(cardId, 0, market);
        _wants.Add(new AddWantRequest(cardId, TargetPrice: target));
    }

    private void Moved(string cardId, string name, double was, double now)
    {
        SeedCard(cardId, name);
        _collection.Add(new AddEntryRequest(CardId: cardId, Quantity: 1));
        Price(cardId, -10, was);
        Price(cardId, 0, now);
    }

    private void SeedCard(string cardId, string name)
    {
        Execute("""
            INSERT OR IGNORE INTO cards (id, name, set_name, number, payload, cached_at)
            VALUES ($id, $name, 'Base', '4', $payload, $now)
            """,
            ("$id", cardId), ("$name", name),
            ("$payload", JsonSerializer.Serialize(new { id = cardId, name })),
            ("$now", DateTime.UtcNow.ToString("o")));
    }

    private void Price(string cardId, int daysAgo, double market)
        => Execute("""
            INSERT INTO price_history (card_id, variant, source, currency, captured_on, market)
            VALUES ($id, 'normal', 'tcgplayer', 'USD', $day, $market)
            ON CONFLICT(card_id, variant, source, captured_on) DO UPDATE SET market = excluded.market
            """,
            ("$id", cardId), ("$day", DateTime.UtcNow.AddDays(daysAgo).ToString("yyyy-MM-dd")),
            ("$market", market));

    /// <summary>Makes what has been sent look this old.</summary>
    private void Age(int days)
        => Execute("UPDATE alerts_sent SET sent_at = $at", ("$at", DateTime.UtcNow.AddDays(-days).ToString("o")));

    private void Execute(string sql, params (string Name, object Value)[] values)
    {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private sealed record Captured(string Body, string? ContentType, string? Title);

    private sealed class FakeDestination : HttpMessageHandler, IHttpClientFactory
    {
        public List<Captured> Requests { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Fail { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            // A real failure carries the address in its message.
            if (Fail) throw new HttpRequestException($"No route to {request.RequestUri}");

            Requests.Add(new Captured(
                await request.Content!.ReadAsStringAsync(ct),
                request.Content.Headers.ContentType?.MediaType,
                request.Headers.TryGetValues("Title", out var title) ? title.First() : null));
            return new HttpResponseMessage(Status);
        }
    }
}
