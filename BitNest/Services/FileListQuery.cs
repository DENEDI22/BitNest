using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BitNest.Services;

public enum FileListScope { Unsorted, All, Collection }

public enum FileListSort { Uploaded, Name, Size, Type }

/// <summary>A rejected GET /api/files request: <paramref name="Code"/> is invalid_parameter, invalid_cursor or cursor_mismatch.</summary>
public sealed record FileListError(string Code, string Field, string Message);

/// <summary>
/// The validated parameters of GET /api/files (bitnest-files-api-v1-contract §2, §3, §7). Parsing checks the
/// parameters in the contract's order and stops at the first error.
/// </summary>
public sealed partial class FileListQuery
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;
    public const int MaxQueryLength = 200;
    public const int MaxQueryTokens = 10;
    public const int MaxExtensions = 20;

    private static readonly string[] ScalarParameters =
        ["scope", "collectionId", "q", "uploadedFrom", "uploadedTo", "sort", "order", "limit", "cursor"];

    private static readonly string[] InstantFormats =
        ["yyyy-MM-dd'T'HH:mm:ss'Z'", .. Enumerable.Range(1, 7).Select(n => $"yyyy-MM-dd'T'HH:mm:ss.{new string('f', n)}'Z'")];

    public FileListScope Scope { get; private init; }
    public int? CollectionId { get; private init; }
    /// <summary>The normalized search text, or null when not searching.</summary>
    public string? Search { get; private init; }
    public IReadOnlyList<string> SearchTokens { get; private init; } = [];
    public IReadOnlyList<string> Types { get; private init; } = [];
    public IReadOnlyList<string> Extensions { get; private init; } = [];
    public DateTime? UploadedFrom { get; private init; }
    public DateTime? UploadedTo { get; private init; }
    public FileListSort Sort { get; private init; }
    public bool Descending { get; private init; }
    public int Limit { get; private init; }
    /// <summary>The position after which the page starts, or null for the first page.</summary>
    public FileListCursor? After { get; private set; }

    public static string SortName(FileListSort sort) => sort.ToString().ToLowerInvariant();
    public static string OrderName(bool descending) => descending ? "desc" : "asc";

    public static FileListQuery Parse(IQueryCollection query, out FileListError? error)
    {
        error = null;
        foreach (var name in ScalarParameters)
            if (query[name].Count > 1)
                return Fail(out error, name, $"The parameter {name} may be given only once.");

        var scopeText = Scalar(query, "scope");
        var scope = scopeText switch
        {
            null or "unsorted" => FileListScope.Unsorted,
            "all" => FileListScope.All,
            "collection" => FileListScope.Collection,
            _ => (FileListScope?)null
        };
        if (scope is null) return Fail(out error, "scope", "scope must be unsorted, all or collection.");

        int? collectionId = null;
        if (Scalar(query, "collectionId") is { } collectionText)
        {
            if (scope != FileListScope.Collection)
                return Fail(out error, "collectionId", "collectionId is only allowed with scope=collection.");
            if (!int.TryParse(collectionText, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                return Fail(out error, "collectionId", "collectionId must be a positive integer.");
            collectionId = id;
        }
        else if (scope == FileListScope.Collection)
            return Fail(out error, "collectionId", "scope=collection requires collectionId.");

        string? search = null;
        string[] tokens = [];
        if (query["q"].FirstOrDefault() is { Length: > 0 } rawSearch)
        {
            var normalized = rawSearch.Normalize(NormalizationForm.FormC);
            if (normalized.Any(c => char.GetUnicodeCategory(c) == UnicodeCategory.Control))
                return Fail(out error, "q", "q must not contain control characters.");
            normalized = Whitespace().Replace(normalized.Trim(), " ");
            if (normalized.Length > 0)
            {
                if (normalized.EnumerateRunes().Count() > MaxQueryLength)
                    return Fail(out error, "q", $"q may be at most {MaxQueryLength} characters long.");
                tokens = normalized.Split(' ');
                if (tokens.Length > MaxQueryTokens)
                    return Fail(out error, "q", $"q may contain at most {MaxQueryTokens} words.");
                search = normalized;
            }
        }

        var types = List(query, "type");
        if (types.FirstOrDefault(t => !FileTypes.IsType(t)) is { } unknownType)
            return Fail(out error, "type", $"Unknown file type '{unknownType}'.");

        var extensions = new List<string>();
        foreach (var raw in List(query, "ext"))
        {
            var ext = (raw.StartsWith('.') ? raw[1..] : raw).ToLowerInvariant();
            if (!ExtensionPattern().IsMatch(ext))
                return Fail(out error, "ext", "Each ext must be 1 to 16 letters or digits, optionally after one dot.");
            if (!extensions.Contains(ext)) extensions.Add(ext);
        }
        if (extensions.Count > MaxExtensions)
            return Fail(out error, "ext", $"At most {MaxExtensions} extensions may be given.");

        DateTime? from = null, to = null;
        if (Scalar(query, "uploadedFrom") is { } fromText)
        {
            if (!TryParseInstant(fromText, out var value))
                return Fail(out error, "uploadedFrom", "uploadedFrom must be a UTC time like 2026-12-01T00:00:00Z.");
            from = value;
        }
        if (Scalar(query, "uploadedTo") is { } toText)
        {
            if (!TryParseInstant(toText, out var value))
                return Fail(out error, "uploadedTo", "uploadedTo must be a UTC time like 2026-12-01T00:00:00Z.");
            if (from >= value)
                return Fail(out error, "uploadedTo", "uploadedTo must be later than uploadedFrom.");
            to = value;
        }

        var sortText = Scalar(query, "sort");
        var sort = sortText switch
        {
            null or "uploaded" => FileListSort.Uploaded,
            "name" => FileListSort.Name,
            "size" => FileListSort.Size,
            "type" => FileListSort.Type,
            _ => (FileListSort?)null
        };
        if (sort is null) return Fail(out error, "sort", "sort must be uploaded, name, size or type.");
        bool descending;
        switch (Scalar(query, "order"))
        {
            case null: descending = sort is FileListSort.Uploaded or FileListSort.Size; break;
            case "asc": descending = false; break;
            case "desc": descending = true; break;
            default: return Fail(out error, "order", "order must be asc or desc.");
        }

        var limit = DefaultLimit;
        if (Scalar(query, "limit") is { } limitText &&
            (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > MaxLimit))
            return Fail(out error, "limit", $"limit must be between 1 and {MaxLimit}.");

        var result = new FileListQuery
        {
            Scope = scope.Value,
            CollectionId = collectionId,
            Search = search,
            SearchTokens = tokens,
            Types = types.Distinct().ToList(),
            Extensions = extensions,
            UploadedFrom = from,
            UploadedTo = to,
            Sort = sort.Value,
            Descending = descending,
            Limit = limit
        };

        if (Scalar(query, "cursor") is { } cursorText)
        {
            var after = FileListCursor.Decode(cursorText, out var cursorError);
            if (after == null) return Fail(out error, cursorError!);
            if (after.Sort != result.Sort || after.Descending != result.Descending ||
                after.Fingerprint != result.Fingerprint())
                return Fail(out error, new FileListError("cursor_mismatch", "cursor",
                    "The cursor belongs to a different search, filter or sort order. Start again without it."));
            result.After = after;
        }
        return result;
    }

    /// <summary>
    /// Identifies everything that decides which files are listed and in which order, so a cursor cannot be
    /// carried over to a different listing. The limit is left out: it may change between pages.
    /// </summary>
    public string Fingerprint()
    {
        var canonical = string.Join('|',
            Scope.ToString().ToLowerInvariant(),
            CollectionId?.ToString(CultureInfo.InvariantCulture) ?? "",
            Search ?? "",
            string.Join(',', Types.Order(StringComparer.Ordinal)),
            string.Join(',', Extensions.Order(StringComparer.Ordinal)),
            UploadedFrom?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "",
            UploadedTo?.Ticks.ToString(CultureInfo.InvariantCulture) ?? "",
            SortName(Sort),
            OrderName(Descending));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..16];
    }

    /// <summary>A single-valued parameter; empty or blank counts as not given.</summary>
    private static string? Scalar(IQueryCollection query, string name) =>
        query[name].FirstOrDefault() is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>A list parameter: comma separated, repeated, or both. Blank entries are dropped.</summary>
    private static List<string> List(IQueryCollection query, string name) =>
        query[name].SelectMany(v => (v ?? "").Split(','))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct()
            .ToList();

    private static bool TryParseInstant(string text, out DateTime value) =>
        DateTime.TryParseExact(text, InstantFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);

    private static FileListQuery Fail(out FileListError error, string field, string message) =>
        Fail(out error, new FileListError("invalid_parameter", field, message));

    private static FileListQuery Fail(out FileListError error, FileListError value)
    {
        error = value;
        return null!;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex("^[a-z0-9]{1,16}$")]
    private static partial Regex ExtensionPattern();
}

/// <summary>
/// The sort key of the last file of a page (contract §7.3). It carries no rights: the listing applies the
/// user's access again on every request, so a forged cursor only moves the position within what they may see.
/// </summary>
public sealed class FileListCursor
{
    public const int MaxLength = 1024;

    public required FileListSort Sort { get; init; }
    public required bool Descending { get; init; }
    public required string Fingerprint { get; init; }
    public required int Id { get; init; }
    /// <summary>sort=uploaded: microseconds since the Unix epoch, null for a file without an upload time.</summary>
    public long? UploadedAtMicros { get; init; }
    /// <summary>sort=name and sort=type: the database's lower(Name).</summary>
    public string? LowerName { get; init; }
    /// <summary>sort=size.</summary>
    public long Size { get; init; }
    /// <summary>sort=type.</summary>
    public int Rank { get; init; }
    /// <summary>sort=type.</summary>
    public string? ExtNorm { get; init; }

    public DateTime? UploadedAt => UploadedAtMicros is { } micros ? DateTime.UnixEpoch.AddTicks(micros * 10) : null;

    public static long ToMicros(DateTime value) =>
        (value.ToUniversalTime().Ticks - DateTime.UnixEpoch.Ticks) / 10;

    public string Encode()
    {
        object?[] key = Sort switch
        {
            FileListSort.Uploaded => [UploadedAtMicros is null, UploadedAtMicros, Id],
            FileListSort.Name => [LowerName, Id],
            FileListSort.Size => [Size, Id],
            _ => [Rank, ExtNorm, LowerName, Id]
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["v"] = 1, ["s"] = FileListQuery.SortName(Sort), ["o"] = FileListQuery.OrderName(Descending),
            ["f"] = Fingerprint, ["k"] = key
        });
        return Base64Url.EncodeToString(json);
    }

    /// <returns>The cursor, or null with an invalid_cursor <paramref name="error"/>.</returns>
    public static FileListCursor? Decode(string text, out FileListError? error)
    {
        error = new FileListError("invalid_cursor", "cursor", "The cursor is not valid. Start again without it.");
        if (text.Length > MaxLength || !Base64Url.IsValid(text)) return null;
        try
        {
            using var document = JsonDocument.Parse(Base64Url.DecodeFromChars(text));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version != 1 ||
                !root.TryGetProperty("s", out var s) || s.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("o", out var o) || o.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("f", out var f) || f.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("k", out var k) || k.ValueKind != JsonValueKind.Array)
                return null;
            bool descending;
            switch (o.GetString())
            {
                case "asc": descending = false; break;
                case "desc": descending = true; break;
                default: return null;
            }
            var key = k.EnumerateArray().ToArray();
            var cursor = s.GetString() switch
            {
                "uploaded" when key.Length == 3 && Int(key[2]) is { } id =>
                    key[0].ValueKind switch
                    {
                        JsonValueKind.True when key[1].ValueKind == JsonValueKind.Null =>
                            new FileListCursor { Sort = FileListSort.Uploaded, Descending = descending, Fingerprint = f.GetString()!, Id = id },
                        JsonValueKind.False when Long(key[1]) is { } micros && IsValidMicros(micros) =>
                            new FileListCursor { Sort = FileListSort.Uploaded, Descending = descending, Fingerprint = f.GetString()!, Id = id, UploadedAtMicros = micros },
                        _ => null
                    },
                "name" when key.Length == 2 && key[0].ValueKind == JsonValueKind.String && Int(key[1]) is { } id =>
                    new FileListCursor { Sort = FileListSort.Name, Descending = descending, Fingerprint = f.GetString()!, Id = id, LowerName = key[0].GetString() },
                "size" when key.Length == 2 && Long(key[0]) is { } size && Int(key[1]) is { } id =>
                    new FileListCursor { Sort = FileListSort.Size, Descending = descending, Fingerprint = f.GetString()!, Id = id, Size = size },
                "type" when key.Length == 4 && Int(key[0]) is { } rank && key[1].ValueKind == JsonValueKind.String &&
                            key[2].ValueKind == JsonValueKind.String && Int(key[3]) is { } id =>
                    new FileListCursor { Sort = FileListSort.Type, Descending = descending, Fingerprint = f.GetString()!, Id = id, Rank = rank, ExtNorm = key[1].GetString(), LowerName = key[2].GetString() },
                _ => null
            };
            if (cursor != null) error = null;
            return cursor;
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static int? Int(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var value) ? value : null;

    private static long? Long(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var value) ? value : null;

    private static bool IsValidMicros(long micros) =>
        micros >= (DateTime.MinValue.Ticks - DateTime.UnixEpoch.Ticks) / 10 &&
        micros <= (DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / 10;
}
