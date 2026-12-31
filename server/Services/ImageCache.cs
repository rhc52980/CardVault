using Microsoft.Data.Sqlite;
using CardVault.Data;

namespace CardVault.Services;

/// <summary>
/// Downloads card art once and serves it from disk afterwards. Card images never
/// change, so this makes the grid instant on repeat visits and keeps the collection
/// viewable with no internet connection.
/// </summary>
public sealed class ImageCache(
    Db db, DataPaths paths, CatalogueService catalogue, HttpClient http, ILogger<ImageCache> log)
{
    private readonly string _dir = paths.ImagesDirectory;

    // Guards against a burst of grid requests all downloading the same file at once.
    private readonly SemaphoreSlim _gate = new(8);

    /// <summary>Whether a picture is already on disk.</summary>
    public bool IsSaved(string cardId, string size) => File.Exists(FilePath(cardId, size));

    private string FilePath(string cardId, string size)
    {
        var safeId = string.Concat(cardId.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        return Path.Combine(_dir, $"{safeId}_{(size == "large" ? "large" : "small")}.png");
    }

    public async Task<string?> GetLocalPathAsync(string cardId, string size, CancellationToken ct)
    {
        var wanted = size == "large" ? "large" : "small";
        if (!cardId.Any(char.IsLetterOrDigit)) return null;

        Directory.CreateDirectory(_dir);
        var file = FilePath(cardId, wanted);
        if (File.Exists(file)) return file;

        var remote = RemoteUrl(cardId, wanted);
        var fallback = TcgPlayerUrl(cardId, wanted);
        if (remote is null && fallback is null) return null;

        await _gate.WaitAsync(ct);
        try
        {
            // Another request may have finished the download while we waited.
            if (File.Exists(file)) return file;

            byte[] bytes;
            try
            {
                bytes = await http.GetByteArrayAsync(remote ?? fallback, ct);
            }
            catch (HttpRequestException) when (remote is not null && fallback is not null)
            {
                bytes = await http.GetByteArrayAsync(fallback, ct);
            }
            var temp = file + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.Move(temp, file, overwrite: true);
            return file;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Could not cache image for {CardId}", cardId);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>TCGplayer's picture of the product the card is priced as, if it has been priced.</summary>
    private string? TcgPlayerUrl(string cardId, string size)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json_extract(payload, '$.tcgplayer.productId') FROM cards WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", cardId);
        var dimensions = size == "large" ? "in_1000x1000" : "200w";
        return cmd.ExecuteScalar() is long product
            ? $"https://tcgplayer-cdn.tcgplayer.com/product/{product}_{dimensions}.jpg"
            : null;
    }

    private string? RemoteUrl(string cardId, string size)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT image_{size} FROM cards WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", cardId);
        if (cmd.ExecuteScalar() as string is { Length: > 0 } known) return known;

        // Nothing owned by that id. It may still be a card we know of from the offline
        // catalogue — an import row mid-review is exactly that, resolved but not yet
        // committed — and the review list is no use with the pictures missing.
        return catalogue.RemoteImageUrl(cardId, size);
    }
}
