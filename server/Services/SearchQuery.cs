using System.Text;
using System.Text.RegularExpressions;

namespace CardVault.Services;

/// <summary>
/// What someone meant by what they typed, before it's aimed at anything.
///
/// Parsing is kept apart from the SQL it becomes because working out that "056/094"
/// is a collector number is the hard part, and import uses it too.
/// </summary>
/// <param name="Raw">Set when the input used field syntax, which can't be searched.</param>
public sealed record SearchIntent(
    string? Name,
    string? Number,
    int? PrintedTotal,
    string? SetId,
    string? Raw)
{
    /// <summary>True when there's nothing to search for at all.</summary>
    public bool IsEmpty => Name is null && Number is null && PrintedTotal is null && SetId is null && Raw is null;

    /// <summary>Whether the catalogue can answer this.</summary>
    public bool CanRunLocally => Raw is null && !IsEmpty;
}

/// <summary>
/// Turns what someone typed into a catalogue search.
///
/// The important case is working through a physical stack: you're holding a card
/// reading "4/102", so typing that should find that card. Treating a bare number
/// as part of a card's *name* — which is what a naive wildcard search does — is
/// almost never what was meant.
///
/// The denominator does most of the work. It's the set's printed total, and the
/// catalogue can filter on it directly, so "4/102" narrows
/// 20,000-odd cards to about two without needing to know which set that is.
/// </summary>
public static partial class SearchQuery
{
    /// <summary>
    /// A collector number: optional short prefix, digits, optional suffix letter —
    /// "4", "58", "TG12", "SV49", "H5", "SWSH039".
    ///
    /// The prefix is capped so real card names that happen to end in a digit
    /// ("Porygon2") aren't mistaken for numbers. Four characters, not three: the
    /// promo sets number their cards "SWSH039" and "HGSS01", and at three those
    /// fell through to a name search that could never match them.
    /// </summary>
    [GeneratedRegex(@"^[A-Za-z]{0,4}\d+[A-Za-z]?$", RegexOptions.CultureInvariant)]
    private static partial Regex CollectorNumber();

    /// <summary>
    /// "4/102", "SV49/SV94", "102 / 102" — number over set total.
    ///
    /// A space or a hyphen counts as the separator as well as a slash. Typing the
    /// number off a card is the fastest way to find it, and the slash is the one
    /// character in that sequence needing a deliberate reach — "056 094" is the
    /// same three keystrokes plus a thumb. Nothing is lost by accepting it: both
    /// sides have to look like collector numbers for this to match at all, and a
    /// card name never does.
    /// </summary>
    [GeneratedRegex(
        @"^(?<num>[A-Za-z]{0,4}\d+[A-Za-z]?)(?:\s*[/\-]\s*|\s+)(?<total>[A-Za-z]{0,4}\d+[A-Za-z]?)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex NumberOverTotal();

    [GeneratedRegex(
        @"(^|\s)(name|number|rarity|types|subtypes|supertype|artist|hp|set\.\w+|legalities\.\w+|nationalPokedexNumbers):\S",
        RegexOptions.CultureInvariant)]
    private static partial Regex FieldSyntax();

    /// <summary>Works out what was meant. Rendering it is someone else's job.</summary>
    public static SearchIntent Parse(string? input, string? setId)
    {
        var text = input?.Trim() ?? "";
        var set = string.IsNullOrWhiteSpace(setId) ? null : Clean(setId);

        if (text.Length == 0) return new SearchIntent(null, null, null, set, null);

        // Field searches ("rarity:...") were the old card API's own syntax. They're
        // recognised so the search box can say so. A colon alone isn't enough:
        // "Type: Null" is a card.
        if (FieldSyntax().IsMatch(text)) return new SearchIntent(null, null, null, set, text);

        // "4/102" — number plus the set's printed total.
        if (NumberOverTotal().Match(text) is { Success: true } slash)
        {
            var (number, total) = NumberAndTotal(slash);
            return new SearchIntent(null, number, total, set, null);
        }

        // "45094" — the pair run together, with no separator at all.
        if (SplitRunTogether(text) is var (runNumber, runTotal))
            return new SearchIntent(null, runNumber, runTotal, set, null);

        // "4", "056", "TG12" — a bare collector number.
        if (CollectorNumber().IsMatch(text))
            return new SearchIntent(null, Number(text), null, set, null);

        // A name with a number after it. Taken word by word rather than by the last
        // space, because now that a space can separate a number from its total,
        // "charizard 4 102" has to mean the same as "charizard 4/102" — and
        // splitting on the last space alone would read it as a card called
        // "charizard 4", numbered 102.
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length >= 2)
        {
            // "charizard 4/102" — the pair is one word.
            if (NumberOverTotal().Match(words[^1]) is { Success: true } tailPair)
            {
                var (number, total) = NumberAndTotal(tailPair);
                return new SearchIntent(Clean(string.Join(' ', words[..^1])), number, total, set, null);
            }

            // "charizard 4 102" — the pair is the last two words.
            if (words.Length >= 3
                && NumberOverTotal().Match($"{words[^2]} {words[^1]}") is { Success: true } splitPair)
            {
                var (number, total) = NumberAndTotal(splitPair);
                return new SearchIntent(Clean(string.Join(' ', words[..^2])), number, total, set, null);
            }

            // "charizard 4" — just a number on the end.
            if (CollectorNumber().IsMatch(words[^1]))
                return new SearchIntent(Clean(string.Join(' ', words[..^1])), Number(words[^1]), null, set, null);
        }

        return new SearchIntent(Clean(text), null, null, set, null);
    }

    /// <summary>
    /// The same intent as a WHERE clause over the offline catalogue, with its
    /// parameters. Names match on substring.
    ///
    /// Returns null for a query the catalogue can't answer.
    /// </summary>
    public static (string Where, Dictionary<string, object> Parameters)? ToSql(SearchIntent intent)
    {
        if (!intent.CanRunLocally) return null;

        var clauses = new List<string>();
        var parameters = new Dictionary<string, object>();

        if (intent.Name is { } name)
        {
            // LIKE is case-insensitive for ASCII in SQLite by default, which matches
            // what people expect of a name search.
            clauses.Add(@"name LIKE $name ESCAPE '\'");
            parameters["$name"] = $"%{Escape(name)}%";
        }

        if (intent.Number is { } number)
        {
            // Stored as printed, so "4" must not also match "14" or "40".
            clauses.Add("number = $number COLLATE NOCASE");
            parameters["$number"] = number;
        }

        if (intent.PrintedTotal is { } total)
        {
            clauses.Add("printed_total = $printedTotal");
            parameters["$printedTotal"] = total;
        }

        if (intent.SetId is { } set)
        {
            clauses.Add("set_id = $setId COLLATE NOCASE");
            parameters["$setId"] = set;
        }

        return clauses.Count == 0 ? null : (string.Join(" AND ", clauses), parameters);
    }

    /// <summary>
    /// Splits a run of digits typed with no separator at all — "45094" meaning
    /// 45/094 — or null when it can't be read that way.
    ///
    /// This is genuinely ambiguous in general: "45094" could be 45/094, 4/5094 or
    /// 450/94. What settles it is that a printed set total is a real quantity, not
    /// any number: it has to be at least ten, and a card's number cannot exceed the
    /// total it is out of. That rules out every reading but one for the shapes
    /// people actually type.
    ///
    /// Where two readings survive — "1264" is both 1/264 and 12/64 — the
    /// three-digit total wins, because modern sets are overwhelmingly three-digit.
    /// Type the slash when you mean the other one.
    ///
    /// Only lengths four to seven are considered. Below that it is an ordinary card
    /// number, and splitting "102" would be actively wrong.
    /// </summary>
    private static (string Number, int Total)? SplitRunTogether(string text)
    {
        if (text.Length is < 4 or > 7 || !text.All(char.IsAsciiDigit)) return null;

        foreach (var totalLength in (int[])[3, 2])
        {
            if (text.Length - totalLength < 1) continue;

            if (!int.TryParse(text[..^totalLength], out var number)) continue;
            if (!int.TryParse(text[^totalLength..], out var total)) continue;

            // A card numbered zero doesn't exist, a set of fewer than ten cards is
            // not a thing anyone is typing, and no card is numbered above its own
            // total. Between them these leave one reading standing.
            if (number < 1 || total < 10 || number > total) continue;

            return (number.ToString(), total);
        }

        return null;
    }

    private static (string Number, int? Total) NumberAndTotal(Match match)
    {
        var number = Number(match.Groups["num"].Value);
        var totalText = match.Groups["total"].Value;

        // Only numeric totals map to a printed total. Some modern subsets print a
        // non-numeric denominator ("SV49/SV94"), which nothing can filter on.
        return totalText.All(char.IsAsciiDigit) && int.TryParse(totalText, out var total)
            ? (number, total)
            : (number, null);
    }

    /// <summary>
    /// A collector number as the catalogue stores it, which is not always how the
    /// card prints it.
    ///
    /// Cards read "056/094", but the number is held as "56" — so typing what's
    /// printed on the card, which is the whole point of this parser, found nothing.
    /// Leading zeros are dropped from a purely numeric one to close that gap. The
    /// API confirms nothing is lost: no card anywhere has a numeric collector
    /// number with a leading zero, so "56" is the only form that can match.
    ///
    /// Prefixed numbers keep theirs. "SWSH001" is stored with its zeros intact and
    /// "SWSH1" matches nothing at all, so trimming there would break every promo
    /// it touched.
    /// </summary>
    private static string Number(string value)
    {
        var cleaned = Clean(value);
        if (!cleaned.All(char.IsAsciiDigit)) return cleaned;

        var trimmed = cleaned.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    /// <summary>Strips characters that would break out of the query's own syntax.</summary>
    private static string Clean(string value)
        => value.Replace("\"", "").Replace("\\", "").Replace("(", "").Replace(")", "").Trim();

    /// <summary>
    /// Neutralises LIKE's own wildcards so a card name containing % or _ searches
    /// for those characters rather than matching everything.
    /// </summary>
    private static string Escape(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '%' or '_' or '\\') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }
}
