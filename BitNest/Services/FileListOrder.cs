using System.Linq.Expressions;
using BitNest.Models;
using Microsoft.EntityFrameworkCore.Query;

namespace BitNest.Services;

/// <summary>
/// The order of GET /api/files and the keyset condition for "after this cursor" (contract §7). Both are built
/// from the same key expressions and run in the database, so string keys compare with the database collation
/// in ORDER BY and in the condition alike.
/// </summary>
public static class FileListOrder
{
    private static readonly Expression<Func<FileMetadata, string>> LowerName = f => f.Name.ToLower();
    private static readonly Expression<Func<FileMetadata, int>> Id = f => f.Id;
    private static readonly Expression<Func<FileMetadata, long>> Size = f => f.Size;
    private static readonly Expression<Func<FileMetadata, DateTime?>> UploadedAt = f => f.UploadedAt;
    private static readonly Expression<Func<FileMetadata, bool>> HasNoUploadTime = f => f.UploadedAt == null;

    /// <summary>The sort keys after the NULL flag of sort=uploaded, all in the requested direction.</summary>
    private static LambdaExpression[] Keys(FileListSort sort) => sort switch
    {
        FileListSort.Uploaded => [UploadedAt, Id],
        FileListSort.Name => [LowerName, Id],
        FileListSort.Size => [Size, Id],
        _ => [FileTypes.Rank, FileTypes.ExtNorm, LowerName, Id]
    };

    public static IQueryable<FileMetadata> Apply(IQueryable<FileMetadata> query, FileListSort sort, bool descending)
    {
        var first = true;
        if (sort == FileListSort.Uploaded)
        {
            // Files without an upload time come last in both directions.
            query = query.OrderBy(HasNoUploadTime);
            first = false;
        }
        foreach (var key in Keys(sort))
        {
            var method = (first, descending) switch
            {
                (true, false) => nameof(Queryable.OrderBy),
                (true, true) => nameof(Queryable.OrderByDescending),
                (false, false) => nameof(Queryable.ThenBy),
                _ => nameof(Queryable.ThenByDescending)
            };
            query = query.Provider.CreateQuery<FileMetadata>(Expression.Call(typeof(Queryable), method,
                [typeof(FileMetadata), key.ReturnType], query.Expression, Expression.Quote(key)));
            first = false;
        }
        return query;
    }

    /// <summary>Files strictly after <paramref name="cursor"/> in the order of <see cref="Apply"/>.</summary>
    public static Expression<Func<FileMetadata, bool>> After(FileListCursor cursor)
    {
        var f = Expression.Parameter(typeof(FileMetadata), "f");
        var desc = cursor.Descending;
        Expression body;
        switch (cursor.Sort)
        {
            case FileListSort.Uploaded:
                var isNull = Bind(HasNoUploadTime, f);
                body = cursor.UploadedAt is { } time
                    ? Expression.OrElse(
                        Expression.AndAlso(Expression.Not(isNull),
                            Tuple(f, desc, (UploadedAt, Value<DateTime?>(time)), (Id, Value(cursor.Id)))),
                        isNull)
                    : Expression.AndAlso(isNull, Tuple(f, desc, (Id, Value(cursor.Id))));
                break;
            case FileListSort.Name:
                body = Tuple(f, desc, (LowerName, Value(cursor.LowerName!)), (Id, Value(cursor.Id)));
                break;
            case FileListSort.Size:
                body = Tuple(f, desc, (Size, Value(cursor.Size)), (Id, Value(cursor.Id)));
                break;
            default:
                body = Tuple(f, desc, (FileTypes.Rank, Value(cursor.Rank)), (FileTypes.ExtNorm, Value(cursor.ExtNorm!)),
                    (LowerName, Value(cursor.LowerName!)), (Id, Value(cursor.Id)));
                break;
        }
        return Expression.Lambda<Func<FileMetadata, bool>>(body, f);
    }

    /// <summary>(k1, k2, …) after (v1, v2, …): k1 after v1, or k1 = v1 and the rest after the rest.</summary>
    private static Expression Tuple(ParameterExpression f, bool descending,
        params (LambdaExpression Key, Expression Value)[] keys)
    {
        Expression? result = null;
        for (var i = keys.Length - 1; i >= 0; i--)
        {
            var key = Bind(keys[i].Key, f);
            var value = keys[i].Value;
            var beyond = Beyond(key, value, descending);
            result = result == null
                ? beyond
                : Expression.OrElse(beyond, Expression.AndAlso(Expression.Equal(key, value), result));
        }
        return result!;
    }

    private static Expression Beyond(Expression key, Expression value, bool descending)
    {
        if (key.Type == typeof(string))
        {
            // string.Compare(a, b) > 0 becomes a > b in SQL, compared with the database collation.
            var compare = Expression.Call(typeof(string), nameof(string.Compare), null, key, value);
            return descending
                ? Expression.LessThan(compare, Expression.Constant(0))
                : Expression.GreaterThan(compare, Expression.Constant(0));
        }
        return descending ? Expression.LessThan(key, value) : Expression.GreaterThan(key, value);
    }

    private static Expression Bind(LambdaExpression key, ParameterExpression f) =>
        ReplacingExpressionVisitor.Replace(key.Parameters[0], f, key.Body);

    /// <summary>A captured value, which EF sends as a query parameter instead of a literal.</summary>
    private static Expression Value<T>(T value)
    {
        Expression<Func<T>> capture = () => value;
        return capture.Body;
    }
}
