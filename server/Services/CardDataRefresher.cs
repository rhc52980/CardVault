using CardVault.Data;

namespace CardVault.Services;

/// <summary>
/// Keeps what the app needs on this machine: the card catalogue, refreshed weekly,
/// its prices, refreshed daily, and the artwork for every card anyone here owns or wants. Once both are here,
/// an outside service going away can't empty the collection of details or pictures.
/// </summary>
public sealed class CardDataRefresher(
    CatalogueService catalogue,
    Db db,
    TcgCsvFeed feed,
    VaultRegistry vaults,
    IServiceScopeFactory scopes,
    ILogger<CardDataRefresher> log) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan Pacing = TimeSpan.FromMilliseconds(100);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(FirstRun, ct);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    catalogue.RefreshIfStale();
                    while (catalogue.IsRunning) await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    await PriceCatalogueAsync(ct);
                    await SaveArtworkAsync(ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    log.LogWarning(e, "Could not refresh card data; will try again later");
                }

                await Task.Delay(Interval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>
    /// Prices the whole card list, once for each new price list TCGCSV publishes. About
    /// two requests per set, paced by the feed.
    /// </summary>
    private async Task PriceCatalogueAsync(CancellationToken ct)
    {
        if (await feed.LatestDateAsync(ct) is not { } date) return;

        var stamp = $"{date}|{catalogue.DownloadedAt()}";
        if (catalogue.PricedFor == stamp) return;

        var priced = 0;
        foreach (var (setName, cards) in catalogue.CardsBySet())
        {
            // Unreachable part-way through: leave the stamp so it is done again.
            if (await feed.PriceSetAsync(setName, cards, ct) is not { } prices) return;
            catalogue.SavePrices(prices);
            priced += prices.Count;
        }

        catalogue.PricedFor = stamp;
        log.LogInformation("Priced {Count} cards in the card list, prices of {Date}", priced, date);
    }

    private async Task SaveArtworkAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var images = scope.ServiceProvider.GetRequiredService<ImageCache>();
        var saved = 0;

        foreach (var vault in vaults.List())
        {
            List<string> ids = [];
            CurrentVault.With(vault.Id, () => ids = KeptCardIds());

            await CurrentVault.WithAsync(vault.Id, async () =>
            {
                foreach (var id in ids)
                {
                    foreach (var size in (string[])["small", "large"])
                    {
                        // The catalogue's own thumbnail already serves the small size.
                        if (images.IsSaved(id, size) || (size == "small" && catalogue.ImageFile(id) is not null)) continue;

                        if (await images.GetLocalPathAsync(id, size, ct) is not null) saved++;
                        await Task.Delay(Pacing, ct);
                    }
                }
            });
        }

        if (saved > 0) log.LogInformation("Saved {Count} card pictures", saved);
    }

    private List<string> KeptCardIds()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT card_id FROM collection UNION SELECT card_id FROM wants";

        var ids = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0);
            if (!CustomItemService.IsCustomId(id)) ids.Add(id);
        }
        return ids;
    }
}
