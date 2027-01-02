using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using CardVault.Data;
using CardVault.Models;
using CardVault.Services.PriceSources;

namespace CardVault.Services;

/// <summary>What Settings shows. The link itself never leaves the server.</summary>
public sealed record AlertStatus(
    bool Configured,
    string? Destination,
    bool Wants,
    bool Moves,
    double MinAmount,
    string? LastSentAt,
    string? LastError);

/// <summary>A blank <paramref name="Url"/> keeps the saved link.</summary>
public sealed record AlertSettingsRequest(string? Url, bool Wants, bool Moves, double MinAmount);

/// <summary>
/// Sends price news to a Discord webhook or an ntfy topic after a price update:
/// wanted cards that have come down to their target, and owned cards that have moved
/// a lot. Off until a link is saved, and set per collection.
///
/// What has been sent is remembered, and only after the destination accepts it, so a
/// failed send is simply tried again after the next price update.
/// </summary>
public sealed class AlertService(
    Db db,
    SettingsService settings,
    WantsService wants,
    MoversService movers,
    VaultRegistry vaults,
    IHttpClientFactory http,
    IEnumerable<IPriceSource> sources,
    ILogger<AlertService> log)
{
    public const string HttpClientName = "alerts";

    private const string UrlSetting = "alerts_url";
    private const string WantsSetting = "alerts_wants";
    private const string MovesSetting = "alerts_moves";
    private const string MinAmountSetting = "alerts_min_amount";
    private const string LastSentSetting = "alerts_last_sent";
    private const string LastErrorSetting = "alerts_last_error";

    /// <summary>
    /// Deliberately not the Movers page settings. Those are low on purpose so the page
    /// is never empty, which as messages would be a stream of pennies.
    /// </summary>
    public const int MovePercent = 25;
    public const int MoveDays = 30;
    public const double DefaultMinAmount = 2;

    private static readonly TimeSpan MoveQuiet = TimeSpan.FromDays(7);
    private const int LinesPerSection = 8;

    // Discord refuses anything over 2000 characters.
    private const int MaxMessage = 1900;

    // The daily run and a manual refresh can finish together; without this both
    // would find the same news unsent.
    private readonly SemaphoreSlim _gate = new(1, 1);

    private sealed record Sent(string Kind, string CardId, string Variant);

    public AlertStatus Status()
    {
        var url = SavedUrl();
        return new AlertStatus(
            url is not null,
            url is null ? null : Describe(url),
            Enabled(WantsSetting),
            Enabled(MovesSetting),
            MinAmount(),
            settings.Get(LastSentSetting),
            settings.Get(LastErrorSetting));
    }

    /// <summary>Returns what is wrong with the request, or null once saved.</summary>
    public string? Save(AlertSettingsRequest req)
    {
        if (!double.IsFinite(req.MinAmount) || req.MinAmount < 0)
            return "The minimum has to be zero or more.";

        var url = req.Url?.Trim();
        if (string.IsNullOrEmpty(url))
        {
            if (SavedUrl() is null) return "Paste a Discord webhook or ntfy topic link first.";
        }
        else
        {
            if (Check(url) is { } problem) return problem;
            settings.Set(UrlSetting, url);
            settings.Delete(LastErrorSetting);
        }

        settings.Set(WantsSetting, req.Wants ? "1" : "0");
        settings.Set(MovesSetting, req.Moves ? "1" : "0");
        settings.Set(MinAmountSetting, req.MinAmount.ToString(CultureInfo.InvariantCulture));
        return null;
    }

    public void Remove()
    {
        settings.Delete(UrlSetting);
        settings.Delete(LastErrorSetting);
    }

    /// <summary>Returns why the test didn't arrive, or null if it was accepted.</summary>
    public async Task<string?> SendTestAsync(CancellationToken ct)
    {
        if (SavedUrl() is not { } url) return "Save a link first.";

        var error = await PostAsync(url, $"{Title()}\nTest message. Price alerts are set up.", ct);
        if (error is null) settings.Delete(LastErrorSetting);
        return error;
    }

    /// <summary>Sends anything new. Returns how many cards the message covered.</summary>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        if (SavedUrl() is not { } url) return 0;

        await _gate.WaitAsync(ct);
        try
        {
            var wanted = Enabled(WantsSetting) ? NewlyMet() : [];
            var moved = Enabled(MovesSetting) ? NewlyMoved() : [];
            if (wanted.Count == 0 && moved.Count == 0) return 0;

            if (await PostAsync(url, Compose(wanted, moved), ct) is { } error)
            {
                settings.Set(LastErrorSetting, error);
                return 0;
            }

            Remember(wanted.Select(w => new Sent("want", w.CardId, w.Variant))
                .Concat(moved.Select(m => new Sent(Direction(m), m.CardId, m.Variant))));

            settings.Set(LastSentSetting, DateTime.UtcNow.ToString("o"));
            settings.Delete(LastErrorSetting);
            return wanted.Count + moved.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- what is new

    private List<WantItem> NewlyMet()
    {
        var owned = OwnedPrintings();
        var met = wants.List().Where(w => w.AtOrBelowTarget && !AlreadyOwned(w, owned)).ToList();
        var current = met.Select(w => new Sent("want", w.CardId, w.Variant)).ToHashSet();
        var sent = SentRows();

        // Back above target, owned, or off the list: forget it, so a later drop is news.
        foreach (var row in sent.Keys.Where(s => s.Kind == "want" && !current.Contains(s)))
            Forget(row);

        return met.Where(w => !sent.ContainsKey(new Sent("want", w.CardId, w.Variant))).ToList();
    }

    /// <summary>
    /// A card scanned or imported stays on the want list, and "buy this" about a card
    /// already in the binder is worse than silence. A copy saved under a printing the
    /// card doesn't come in counts too: that is the card, mislabelled.
    /// </summary>
    private static bool AlreadyOwned(WantItem want, ILookup<string, string> owned)
        => owned[want.CardId].Any(variant => variant == want.Variant || !want.Variants.Contains(variant));

    private ILookup<string, string> OwnedPrintings()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT card_id, variant FROM collection WHERE quantity > 0";

        var rows = new List<(string Card, string Variant)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add((r.GetString(0), r.IsDBNull(1) ? "normal" : r.GetString(1)));
        return rows.ToLookup(x => x.Card, x => x.Variant);
    }

    private List<Mover> NewlyMoved()
    {
        var found = movers.Find(new MoverSettings(MoveDays, MovePercent, MinAmount()));
        var current = found.Select(m => new Sent(Direction(m), m.CardId, m.Variant)).ToHashSet();
        var sent = SentRows();

        // A move is news once. It can be news again only after it has dropped off the
        // list and a week has passed, so a price wobbling on the line stays quiet.
        foreach (var (row, at) in sent)
        {
            if (row.Kind != "want" && !current.Contains(row) && DateTime.UtcNow - at >= MoveQuiet)
                Forget(row);
        }

        return found.Where(m => !sent.ContainsKey(new Sent(Direction(m), m.CardId, m.Variant))).ToList();
    }

    private static string Direction(Mover m) => m.Change > 0 ? "up" : "down";

    private Dictionary<Sent, DateTime> SentRows()
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT kind, card_id, variant, sent_at FROM alerts_sent";

        var rows = new Dictionary<Sent, DateTime>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows[new Sent(r.GetString(0), r.GetString(1), r.GetString(2))] = DateTime.Parse(
                r.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }

        return rows;
    }

    private void Remember(IEnumerable<Sent> rows)
    {
        using var conn = db.Open();
        using var tx = conn.BeginTransaction();
        foreach (var row in rows)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO alerts_sent (kind, card_id, variant, sent_at)
                VALUES ($kind, $card, $variant, $at)
                """;
            cmd.Parameters.AddWithValue("$kind", row.Kind);
            cmd.Parameters.AddWithValue("$card", row.CardId);
            cmd.Parameters.AddWithValue("$variant", row.Variant);
            cmd.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private void Forget(Sent row)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM alerts_sent WHERE kind = $kind AND card_id = $card AND variant = $variant";
        cmd.Parameters.AddWithValue("$kind", row.Kind);
        cmd.Parameters.AddWithValue("$card", row.CardId);
        cmd.Parameters.AddWithValue("$variant", row.Variant);
        cmd.ExecuteNonQuery();
    }

    // ---------------------------------------------------------------- the message

    private string Title()
    {
        var all = vaults.List();
        var name = all.Count > 1 ? all.FirstOrDefault(v => v.Id == CurrentVault.Id)?.Name : null;
        return name is null ? "CardVault price alerts" : $"CardVault price alerts: {name}";
    }

    private string Compose(List<WantItem> wanted, List<Mover> moved)
    {
        var currency = sources.FirstOrDefault(s => s.Id == settings.PreferredPriceSource)?.Currency ?? "USD";
        string Money(double v) =>
            (currency == "EUR" ? "€" : "$") + v.ToString("N2", CultureInfo.InvariantCulture);

        var text = new StringBuilder(Title()).Append('\n');

        void Section(string heading, IReadOnlyList<string> lines)
        {
            if (lines.Count == 0) return;
            text.Append('\n').Append(heading).Append('\n');
            foreach (var line in lines.Take(LinesPerSection)) text.Append(line).Append('\n');
            if (lines.Count > LinesPerSection)
                text.Append($"…and {lines.Count - LinesPerSection} more in CardVault\n");
        }

        Section("Wanted cards at your price", wanted.Select(w =>
            $"• {Card(w.Name, w.SetName, w.Number, w.Variant)}: {Money(w.MarketPrice!.Value)}" +
            $" (your target {Money(w.TargetPrice!.Value)})").ToList());

        Section($"Your cards, last {MoveDays} days", moved.Select(m =>
            $"{(m.Change > 0 ? "▲" : "▼")} {Card(m.Name, m.SetName, m.Number, m.Variant)}" +
            $"{(m.Owned > 1 ? $" ×{m.Owned}" : "")}: {Money(m.Was)} → {Money(m.Now)}" +
            $" ({m.PercentChange.ToString("+0;-0", CultureInfo.InvariantCulture)}%)").ToList());

        var message = text.ToString().TrimEnd();
        return message.Length <= MaxMessage ? message : message[..(MaxMessage - 1)] + "…";
    }

    private static string Card(string name, string? set, string? number, string variant)
    {
        var details = new List<string>();
        if (set is not null) details.Add(number is null ? set : $"{set} #{number}");
        var printing = variant switch
        {
            "normal" => null,
            "holofoil" => "holo",
            "reverseHolofoil" => "reverse holo",
            "1stEditionHolofoil" => "1st edition holo",
            "1stEditionNormal" or "1stEdition" => "1st edition",
            _ => variant,
        };
        if (printing is not null) details.Add(printing);

        return details.Count == 0 ? name : $"{name} ({string.Join(", ", details)})";
    }

    // ---------------------------------------------------------------- destination

    private Uri? SavedUrl()
        => Uri.TryCreate(settings.Get(UrlSetting), UriKind.Absolute, out var url) ? url : null;

    private bool Enabled(string key) => settings.Get(key) != "0";

    private double MinAmount()
        => double.TryParse(settings.Get(MinAmountSetting), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var n) ? n : DefaultMinAmount;

    private static bool IsDiscord(Uri url)
        => url.Host.Equals("discord.com", StringComparison.OrdinalIgnoreCase)
           || url.Host.Equals("discordapp.com", StringComparison.OrdinalIgnoreCase)
           || url.Host.EndsWith(".discord.com", StringComparison.OrdinalIgnoreCase);

    private static string? Check(string text)
    {
        if (text.Length > 2000
            || !Uri.TryCreate(text, UriKind.Absolute, out var url)
            || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
            || url.UserInfo.Length > 0
            || url.AbsolutePath.Trim('/').Length == 0)
        {
            return "That isn't a webhook or topic link. Paste the whole address, starting with https://.";
        }

        if (IsDiscord(url) && (url.Scheme != Uri.UriSchemeHttps
                               || !url.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal)))
        {
            return "That Discord link isn't a webhook. In Discord, open the channel's settings, then " +
                   "Integrations, Webhooks, Copy Webhook URL.";
        }

        return null;
    }

    /// <summary>
    /// Enough to recognise the link without handing it back: anyone holding a webhook
    /// or topic address can post to it.
    /// </summary>
    private static string Describe(Uri url)
    {
        var name = IsDiscord(url) ? "Discord webhook" : url.Authority;
        var last = url.AbsolutePath.TrimEnd('/').Split('/')[^1];
        return last.Length >= 12 ? $"{name}, ending {last[^4..]}" : name;
    }

    private async Task<string?> PostAsync(Uri url, string message, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        if (IsDiscord(url))
        {
            // No mentions: a card or collection name must not be able to ping anyone.
            request.Content = JsonContent.Create(new
            {
                content = message,
                allowed_mentions = new { parse = Array.Empty<string>() },
            });
        }
        else
        {
            request.Content = new StringContent(message, Encoding.UTF8, "text/plain");
            request.Headers.Add("Title", "CardVault");
        }

        var who = IsDiscord(url) ? "Discord" : url.Host;
        try
        {
            using var response = await http.CreateClient(HttpClientName).SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return null;

            log.LogWarning("The alert destination replied {Status}", (int)response.StatusCode);
            return $"{who} turned the message down (error {(int)response.StatusCode}). " +
                   "Check that the link is still right.";
        }
        catch (Exception e) when (e is HttpRequestException
                                  || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // The type only: the message of a web error can carry the address.
            log.LogWarning("Could not reach the alert destination ({Reason})", e.GetType().Name);
            return $"Could not reach {who}. Check the link and the server's internet connection.";
        }
    }
}
