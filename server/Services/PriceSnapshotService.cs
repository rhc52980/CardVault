using System.Text.Json;
using CardVault.Data;
using CardVault.Models;
using CardVault.Services.PriceSources;

namespace CardVault.Services;

/// <summary>
/// Refreshes prices for every card you own or want, recording one row per
/// card + printing + source + day. The API only ever reports today's price, so
/// this table is the only way to answer "what was my collection worth last month?".
///
/// Every registered source is asked about every card, so adding a source is a
/// registration rather than a change here.
/// </summary>
public sealed class PriceSnapshotService(
    Db db,
    PokemonTcgClient api,
    CardCache cache,
    IEnumerable<IPriceSource> sources,
    // Only for knowing which source's prices are the ones on screen. Every registered
    // source is asked about every card, but a gap is a gap in the figure you are
    // actually shown: a card with an eBay price and no TCGplayer one still reads as
    // unpriced in a vault set to TCGplayer.
    SettingsService settings,
    // Resolved lazily rather than injected: wants are refreshed as a consequence of a
    // capture, not something a capture needs in order to run, and taking the service
    // directly would tie this one's construction to a chain it has no business in.
    IServiceProvider services,
    ILogger<PriceSnapshotService> log,
    // Piggybacked on this loop rather than given its own: it is opt-in and
    // rate-limited to once a day internally, so it only needs somewhere that
    // already runs once a day on its own. Before this it only ran when someone
    // happened to open Settings, so a vault nobody looked at for a week never
    // checked at all.
    UpdateChecker updates,
    TcgCsvFeed feed) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>Gap between calls when catching up a batch, matching the import's own.</summary>
    private static readonly TimeSpan EnrichPacing = TimeSpan.FromMilliseconds(150);

    private readonly object _refreshLock = new();
    private PriceRefreshProgress _refresh = new(false, 0, 0, null, null, null);

    /// <summary>How a refresh is getting on, whether you started it or the timer did.</summary>
    public PriceRefreshProgress RefreshProgress => _refresh;

    /// <summary>
    /// Refreshes prices now, in the background, and reports whether it started.
    ///
    /// Returns false when one is already running rather than queueing a second: two
    /// concurrent sweeps would double the API load to reach the same answer, and the
    /// daily timer can be part-way through one at any moment.
    /// </summary>
    public bool StartRefresh(bool onlyMissing = false)
    {
        lock (_refreshLock)
        {
            if (_refresh.Running) return false;
            _refresh = new PriceRefreshProgress(true, 0, 0, "Starting", null, null, onlyMissing);
        }

        _ = Task.Run(async () =>
        {
            try { await CaptureAsync(CancellationToken.None, onlyMissing); }
            catch (Exception e) { log.LogError(e, "Manual price refresh failed"); }
        }, CancellationToken.None);

        return true;
    }

    /// <summary>
    /// Fetches one card's real data in the background, after it has already been
    /// added to the collection.
    ///
    /// This is for cards added from the offline catalogue, which arrive with no price
    /// and a guessed printing because nothing touched the network. The add itself
    /// stays instant and cannot fail; this catches up a few seconds later. When it
    /// doesn't — the API being the API — the daily refresh gets it within the day,
    /// which is why there is deliberately no retry here.
    /// </summary>
    public void QueueEnrich(string cardId)
    {
        _ = Task.Run(async () =>
        {
            if (await EnrichOneAsync(cardId, CancellationToken.None))
                log.LogInformation("Filled in prices for newly added {CardId}", cardId);
        }, CancellationToken.None);
    }

    /// <summary>
    /// The same catch-up for a batch of cards, walked one at a time.
    ///
    /// A CSV import can commit a hundred catalogue-seeded cards in one go, and calling
    /// <see cref="QueueEnrich"/> per card would put a hundred simultaneous requests
    /// into an API that is unreliable under no load whatsoever. One sequential pass,
    /// paced the way the import itself paces its lookups, reaches the same answer
    /// without being the reason it fails.
    /// </summary>
    public void QueueEnrichMany(IReadOnlyList<string> cardIds)
    {
        if (cardIds.Count == 0) return;

        _ = Task.Run(async () =>
        {
            var filled = 0;
            foreach (var cardId in cardIds)
            {
                if (await EnrichOneAsync(cardId, CancellationToken.None)) filled++;
                await Task.Delay(EnrichPacing, CancellationToken.None);
            }

            log.LogInformation(
                "Filled in prices for {Filled} of {Total} imported cards", filled, cardIds.Count);
        }, CancellationToken.None);
    }

    /// <summary>
    /// Fetches and records one card, reporting whether it worked. Failure is logged at
    /// debug and otherwise swallowed: the daily refresh re-fetches every owned card,
    /// so there is nothing here worth retrying or surfacing.
    /// </summary>
    private async Task<bool> EnrichOneAsync(string cardId, CancellationToken ct)
    {
        try
        {
            var (card, _) = await CurrentCardAsync(cardId, ct);
            if (card is null) return false;

            await RecordFromAllSourcesAsync(
                cardId, card.Value, DateTime.UtcNow.ToString("yyyy-MM-dd"), ct);
            return true;
        }
        catch (Exception e)
        {
            log.LogDebug(e, "Could not fill in prices for {CardId} yet; the daily refresh will", cardId);
            return false;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Let the web host settle before hitting the network.
        await Task.Delay(TimeSpan.FromSeconds(10), ct);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Every collection, not just the one whose cookie happened to be set
                // last. A vault whose prices silently stopped updating because someone
                // else's browser was the most recent visitor would be a baffling bug.
                var registry = services.GetRequiredService<Data.VaultRegistry>();
                foreach (var vault in registry.List())
                {
                    var captured = 0;
                    await Data.CurrentVault.WithAsync(vault.Id, async () => captured = await CaptureAsync(ct));
                    if (captured > 0)
                        log.LogInformation("Captured prices for {Count} cards in {Vault}", captured, vault.Name);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                log.LogError(e, "Price snapshot failed; will retry on the next cycle");
            }

            // Opt-in, at most once a day, and every failure is swallowed inside
            // it: an update check must never be the thing that stops prices
            // from capturing.
            await updates.MaybeCheckAsync(ct);

            try { await Task.Delay(Interval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Re-fetches every owned card and writes today's prices. Safe to call repeatedly —
    /// the snapshot table is keyed by day, so a second run just overwrites today.
    /// </summary>
    public async Task<int> CaptureAsync(CancellationToken ct, bool onlyMissing = false)
    {
        var cardIds = onlyMissing ? UnpricedCardIds() : OwnedCardIds();

        // Progress is tracked here rather than in the caller so the daily run reports
        // itself too — otherwise the UI would show "idle" while the timer was part-way
        // through a sweep, and pressing refresh would look like it did nothing.
        _refresh = new PriceRefreshProgress(true, 0, cardIds.Count, null, null, null, onlyMissing);

        if (cardIds.Count == 0)
        {
            _refresh = _refresh with { Running = false, FinishedAt = DateTime.UtcNow.ToString("o") };
            return 0;
        }

        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var captured = 0;

        // Counted apart from `captured` so the progress bar measures how far through
        // the collection we are, not how many cards the API happened to answer for.
        // A run where pokemontcg.io refuses half the cards has still finished; a bar
        // stopping at 50% with no explanation just looks broken.
        var processed = 0;

        try
        {
        foreach (var id in cardIds)
        {
            ct.ThrowIfCancellationRequested();

            // At the top, before any of the `continue`s below — a card we skip has
            // still been dealt with as far as progress is concerned.
            processed++;
            _refresh = _refresh with { Done = processed, Detail = id };

            if (CustomItemService.IsCustomId(id))
            {
                // Nothing to refresh from the catalogue — a custom item's payload is
                // whatever we stored when it was created. It's still worth pricing:
                // sources that go to a marketplace can put a live number on sealed
                // product and slabs, which is the only way those ever get one.
                var payload = cache.GetPayload(id);
                if (payload is null) continue;

                using var doc = JsonDocument.Parse(payload);
                await RecordFromAllSourcesAsync(id, doc.RootElement, today, ct);
                captured++;
            }
            else
            {
                JsonElement? card;
                bool askedApi;
                try
                {
                    (card, askedApi) = await CurrentCardAsync(id, ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    // One bad card shouldn't abandon the rest of the collection.
                    log.LogWarning(e, "Could not refresh prices for {CardId}", id);
                    continue;
                }

                if (card is null) continue;

                await RecordFromAllSourcesAsync(id, card.Value, today, ct);
                captured++;

                // Gentle pacing so a large collection doesn't trip the API's rate limit.
                if (askedApi) await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
        }

        return captured;
        }
        catch (Exception e)
        {
            _refresh = _refresh with { Error = e.Message };
            throw;
        }
        finally
        {
            // Fresh prices are exactly when a want can cross its target, so this is the
            // moment to work that out. In its own try: a want list that fails to update
            // is not a reason to report the capture itself as failed, and the next read
            // of the list recomputes it anyway.
            try
            {
                var crossed = services.GetRequiredService<WantsService>().RefreshAlerts();
                if (crossed.Count > 0)
                    log.LogInformation("{Count} wanted card(s) came down to your price", crossed.Count);
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Could not refresh want-list alerts after the price capture");
            }

            // Always clears, so a failure can't leave the UI spinning forever or
            // block the next refresh from starting.
            _refresh = _refresh with
            {
                Running = false,
                // Says so plainly when the API refused some of them, rather than
                // leaving a short count to be puzzled over.
                Detail = captured < processed ? $"{captured} of {processed} refreshed" : null,
                FinishedAt = DateTime.UtcNow.ToString("o"),
            };
        }
    }

    /// <summary>
    /// The card with today's prices, saved to the cache, and whether pokemontcg.io
    /// had to be asked. A card already fetched from there once only needs new prices,
    /// which come from TCGCSV, so its flakiness no longer leaves prices unrefreshed.
    /// </summary>
    private async Task<(JsonElement? Card, bool AskedApi)> CurrentCardAsync(string cardId, CancellationToken ct)
    {
        JsonElement? stored = null;
        if (cache.GetPayload(cardId) is { } payload)
        {
            using var doc = JsonDocument.Parse(payload);
            stored = doc.RootElement.Clone();
        }

        if (stored is { } have && CameFromApi(have) && await feed.ApplyAsync(have, ct) is { } repriced)
        {
            cache.Upsert(repriced);
            return (repriced, false);
        }

        JsonElement? fetched = null;
        Exception? failure = null;
        try { fetched = await api.GetCardAsync(cardId, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested) { failure = e; }

        if ((fetched ?? stored) is not { } card) return failure is null ? (null, true) : throw failure;

        var current = await feed.ApplyAsync(card, ct);

        // Nothing new from either side: leave the cache alone rather than re-recording
        // an old figure under today's date.
        if (current is null && fetched is null) return failure is null ? (null, true) : throw failure;

        cache.Upsert(current ?? card);
        return (current ?? card, true);
    }

    /// <summary>Cards seeded from the offline catalogue carry neither block.</summary>
    private static bool CameFromApi(JsonElement card)
        => card.TryGetProperty("cardmarket", out _)
           || (card.TryGetProperty("tcgplayer", out var t)
               && t.ValueKind == JsonValueKind.Object && t.TryGetProperty("url", out _));

    /// <summary>
    /// Writes today's prices for a single card straight from what's already cached.
    ///
    /// Called when a card is added so its chart has a point immediately. Without
    /// this the first data point wouldn't appear until the next daily cycle, and a
    /// card added this morning would show an empty chart all day.
    /// </summary>
    public async Task RecordCurrentPricesAsync(string cardId, CancellationToken ct)
    {
        if (!CustomItemService.IsCustomId(cardId)
            && cache.GetPayload(cardId) is { } stored)
        {
            using var old = JsonDocument.Parse(stored);
            if (await feed.ApplyAsync(old.RootElement, ct) is { } current) cache.Upsert(current);
        }

        await RecordCachedPricesAsync(cardId, ct);
    }

    private async Task RecordCachedPricesAsync(string cardId, CancellationToken ct)
    {
        var payload = cache.GetPayload(cardId);
        if (payload is null) return;

        using var doc = JsonDocument.Parse(payload);
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");

        await RecordFromAllSourcesAsync(cardId, doc.RootElement, today, ct);
    }

    /// <summary>
    /// Blocking version, for the CSV import loop.
    ///
    /// Safe there and only there: import only ever adds catalogue cards, and every
    /// source that can price one reads the cached payload and completes without
    /// touching the network. A custom item would reach eBay and must not come
    /// through here — <see cref="RecordCurrentPricesAsync"/> is the one to call.
    /// </summary>
    public void RecordCurrentPrices(string cardId)
    {
        if (CustomItemService.IsCustomId(cardId))
        {
            log.LogWarning("Custom item {CardId} routed through the blocking price seed; skipping", cardId);
            return;
        }

        RecordCachedPricesAsync(cardId, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Asks every registered source about this card and records whatever comes
    /// back. A source that fails is logged and skipped — one market being down
    /// must not cost you the others.
    /// </summary>
    private async Task RecordFromAllSourcesAsync(string cardId, JsonElement card, string day, CancellationToken ct)
    {
        foreach (var source in sources)
        {
            if (!source.CanPrice(cardId, card)) continue;

            try
            {
                foreach (var price in await source.GetPricesAsync(cardId, card, ct))
                {
                    RecordSnapshot(cardId, price.Variant, source.Id, source.Currency, day,
                        new PriceSet(price.Market, price.Low, price.Mid, price.High));
                }
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Price source {Source} failed for {CardId}", source.Id, cardId);
            }
        }
    }

    /// <summary>
    /// Price points for one card, newest last, as one series per printing and
    /// source. Currency rides along so the chart can label a euro line as euros
    /// rather than implying it's comparable to a dollar one.
    /// </summary>
    public List<PriceSeries> HistoryFor(string cardId)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT variant, source, currency, captured_on, market, low, high
            FROM price_history
            WHERE card_id = $cardId AND market IS NOT NULL
            ORDER BY source, variant, captured_on
            """;
        cmd.Parameters.AddWithValue("$cardId", cardId);

        var grouped = new Dictionary<(string Variant, string Source), (string Currency, List<PricePoint> Points)>();

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var key = (Variant: r.GetString(0), Source: r.GetString(1));
            if (!grouped.TryGetValue(key, out var entry))
                grouped[key] = entry = (r.GetString(2), []);

            entry.Points.Add(new PricePoint(
                Date: r.GetString(3),
                Market: r.GetDouble(4),
                Low: r.IsDBNull(5) ? null : r.GetDouble(5),
                High: r.IsDBNull(6) ? null : r.GetDouble(6)));
        }

        return grouped
            .Select(kv => new PriceSeries(
                Variant: kv.Key.Variant,
                Source: kv.Key.Source,
                // Your own valuations aren't a registered source — nothing fetches
                // them — so they'd otherwise be labelled with the raw column value.
                SourceName: kv.Key.Source == Valuations.Source
                    ? Valuations.SourceName
                    : sources.FirstOrDefault(s => s.Id == kv.Key.Source)?.DisplayName ?? kv.Key.Source,
                Currency: kv.Value.Currency,
                Points: kv.Value.Points))
            .OrderBy(s => s.Source)
            .ThenBy(s => s.Variant)
            .ToList();
    }

    /// <summary>Sources currently registered, for the settings screen.</summary>
    public IReadOnlyList<PriceSourceInfo> Sources() =>
        sources.Select(s => new PriceSourceInfo(s.Id, s.DisplayName, s.Currency)).ToList();

    /// <summary>
    /// Cards worth refreshing: everything you own, plus everything on the want list.
    /// A want with a target price is only useful if its market price is current.
    ///
    /// Custom items are included even though there's no catalogue entry behind them.
    /// Whether any source can actually price one is left to <see cref="IPriceSource.CanPrice"/>:
    /// the two catalogue sources decline them for want of a tcgplayer or cardmarket
    /// block in the payload, and eBay picks them up. Filtering them out here, as this
    /// used to, meant the marketplace source could never see the only items it exists
    /// to price.
    /// </summary>
    private List<string> OwnedCardIds()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT card_id FROM (
                SELECT c.card_id AS card_id FROM collection c
                UNION
                SELECT w.card_id FROM wants w
            )
            """;
        var ids = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetString(0));
        return ids;
    }

    /// <summary>
    /// The owned cards that have no price recorded for the chosen source.
    ///
    /// Worth its own sweep because the full one is an API call per card with pacing
    /// between them, so a few thousand cards take minutes — and after an import the
    /// handful that arrived without a price are the only ones you are waiting on.
    /// Cards added straight from the offline catalogue come in unpriced by design:
    /// the add never touches the network so it cannot fail, and a background fetch
    /// catches up afterwards. When that fetch doesn't land, this is how you ask again
    /// without re-pricing everything you already have.
    ///
    /// A row whose market is null is not a price. That is how the marketplace sources
    /// record "asked, got nothing", and a card in that state still has a gap to fill.
    /// </summary>
    private List<string> UnpricedCardIds()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT o.card_id FROM (
                SELECT c.card_id AS card_id FROM collection c
                UNION
                SELECT w.card_id FROM wants w
            ) o
            WHERE NOT EXISTS (
                SELECT 1 FROM price_history p
                WHERE p.card_id = o.card_id
                  AND p.source = $source
                  AND p.market IS NOT NULL
            )
            """;
        cmd.Parameters.AddWithValue("$source", settings.PreferredPriceSource);

        var ids = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetString(0));
        return ids;
    }

    /// <summary>
    /// How many cards a gap-filling run would touch. Read on demand rather than kept
    /// alongside the progress, so it is right after an import without anything having
    /// to remember to invalidate it.
    /// </summary>
    public int UnpricedCount()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM (
                SELECT DISTINCT o.card_id FROM (
                    SELECT c.card_id AS card_id FROM collection c
                    UNION
                    SELECT w.card_id FROM wants w
                ) o
                WHERE NOT EXISTS (
                    SELECT 1 FROM price_history p
                    WHERE p.card_id = o.card_id
                      AND p.source = $source
                      AND p.market IS NOT NULL
                )
            )
            """;
        cmd.Parameters.AddWithValue("$source", settings.PreferredPriceSource);

        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private void RecordSnapshot(string cardId, string variant, string source, string currency, string day, PriceSet p)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO price_history (card_id, variant, source, currency, captured_on, market, low, mid, high)
            VALUES ($cardId, $variant, $source, $currency, $day, $market, $low, $mid, $high)
            ON CONFLICT(card_id, variant, source, captured_on) DO UPDATE SET
                currency=excluded.currency, market=excluded.market,
                low=excluded.low, mid=excluded.mid, high=excluded.high;
            """;
        cmd.Parameters.AddWithValue("$cardId", cardId);
        cmd.Parameters.AddWithValue("$variant", variant);
        cmd.Parameters.AddWithValue("$source", source);
        cmd.Parameters.AddWithValue("$currency", currency);
        cmd.Parameters.AddWithValue("$day", day);
        cmd.Parameters.AddWithValue("$market", (object?)p.Market ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$low", (object?)p.Low ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mid", (object?)p.Mid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$high", (object?)p.High ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
}
