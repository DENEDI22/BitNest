using System.Linq.Expressions;
using BitNest.Models;
using Microsoft.EntityFrameworkCore.Query;

namespace BitNest.Services;

public sealed record FileTypeCategory(string Type, IReadOnlyList<string> Extensions);

/// <summary>
/// The file type categories of GET /api/files: the single source of truth for filtering by type, sorting by
/// type and the list the frontend builds its choices from. The order is the rank used by sort=type. Every
/// extension is in at most one category; "other" is everything not listed, including files without one.
/// </summary>
public static class FileTypes
{
    public const string Other = "other";

    public static readonly IReadOnlyList<FileTypeCategory> Categories =
    [
        new("image", ["png", "jpg", "jpeg", "gif", "webp", "avif", "bmp", "svg", "tif", "tiff", "heic", "heif", "ico"]),
        new("video", ["mp4", "m4v", "mov", "mkv", "webm", "avi", "wmv", "mpg", "mpeg"]),
        new("audio", ["mp3", "wav", "flac", "ogg", "oga", "opus", "m4a", "aac", "wma"]),
        new("document", ["pdf", "doc", "docx", "odt", "rtf", "txt", "md"]),
        new("spreadsheet", ["xls", "xlsx", "ods", "csv", "tsv"]),
        new("presentation", ["ppt", "pptx", "odp", "key"]),
        new("archive", ["zip", "7z", "rar", "tar", "gz", "tgz", "bz2", "xz", "zst"]),
        new(Other, [])
    ];

    public static readonly int OtherRank = Categories.Count - 1;

    private static readonly string[] KnownExtensions = Categories.SelectMany(c => c.Extensions).ToArray();

    public static bool IsType(string type) => Categories.Any(c => c.Type == type);

    public static int RankOf(string extNorm)
    {
        for (var rank = 0; rank < OtherRank; rank++)
            if (Categories[rank].Extensions.Contains(extNorm)) return rank;
        return OtherRank;
    }

    public static string TypeOf(string extNorm) => Categories[RankOf(extNorm)].Type;

    /// <summary>The stored extension as the API shows and compares it: lower case, without the leading dot.</summary>
    public static readonly Expression<Func<FileMetadata, string>> ExtNorm = f => f.Extention.TrimStart('.').ToLower();

    /// <summary>The CASE expression giving the category rank of a file, evaluated by the database.</summary>
    public static readonly Expression<Func<FileMetadata, int>> Rank = WithExtNorm(BuildRank());

    /// <summary>Files whose extension falls in one of <paramref name="types"/>.</summary>
    public static Expression<Func<FileMetadata, bool>> IsAnyOf(IReadOnlyCollection<string> types)
    {
        var listed = Categories.Where(c => types.Contains(c.Type)).SelectMany(c => c.Extensions).ToArray();
        var known = KnownExtensions;
        return types.Contains(Other)
            ? WithExtNorm<bool>(e => listed.Contains(e) || !known.Contains(e))
            : WithExtNorm<bool>(e => listed.Contains(e));
    }

    /// <summary>Files whose normalized extension is one of <paramref name="extensions"/>.</summary>
    public static Expression<Func<FileMetadata, bool>> HasExtension(string[] extensions) =>
        WithExtNorm<bool>(e => extensions.Contains(e));

    private static Expression<Func<string, int>> BuildRank()
    {
        var e = Expression.Parameter(typeof(string), "e");
        Expression body = Expression.Constant(OtherRank);
        for (var rank = OtherRank - 1; rank >= 0; rank--)
        {
            var contains = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(string)],
                Expression.Constant(Categories[rank].Extensions.ToArray()), e);
            body = Expression.Condition(contains, Expression.Constant(rank), body);
        }
        return Expression.Lambda<Func<string, int>>(body, e);
    }

    /// <summary>Applies <paramref name="body"/> to a file's normalized extension.</summary>
    private static Expression<Func<FileMetadata, T>> WithExtNorm<T>(Expression<Func<string, T>> body) =>
        Expression.Lambda<Func<FileMetadata, T>>(
            ReplacingExpressionVisitor.Replace(body.Parameters[0], ExtNorm.Body, body.Body), ExtNorm.Parameters);
}
