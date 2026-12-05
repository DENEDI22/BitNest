using System.Linq.Expressions;
using BitNest.Models;

namespace BitNest.Services;

/// <summary>
/// The access rules of docs/collections.md as EF-translatable predicates, so every endpoint asks the same
/// question. The uploader always has full rights on a file; anyone else gets rights only through the
/// collections that contain it. A collection's creator has every right on it.
/// </summary>
public static class AccessRules
{
    /// <summary>The file exists and was not deleted.</summary>
    public static readonly Expression<Func<FileMetadata, bool>> IsLive =
        f => !f.IsDeleted && f.IsUploaded && f.ContentHash != "";

    /// <summary>The user may see and download the file.</summary>
    public static Expression<Func<FileMetadata, bool>> CanView(int userId) =>
        f => f.OwnerUserId == userId || f.Collections.Any(cf =>
            cf.Collection.CreatedByUserId == userId ||
            cf.Collection.Permissions.Any(p => p.UserId == userId && p.CanViewDownload));

    /// <summary>
    /// The user may delete the file globally. CanRemove only applies to files the user can see some other
    /// way: without a view right they have no way to pick a file (an open point of docs/collections.md §11).
    /// </summary>
    public static Expression<Func<FileMetadata, bool>> CanDelete(int userId) =>
        f => f.OwnerUserId == userId || f.Collections.Any(cf => cf.Collection.CreatedByUserId == userId) ||
             (f.Collections.Any(cf => cf.Collection.Permissions.Any(p => p.UserId == userId && p.CanRemove)) &&
              f.Collections.Any(cf => cf.Collection.Permissions.Any(p => p.UserId == userId && p.CanViewDownload)));

    public static Expression<Func<Collection, bool>> CanOpen(int userId) =>
        c => c.CreatedByUserId == userId || c.Permissions.Any(p => p.UserId == userId && p.CanViewDownload);

    public static Expression<Func<Collection, bool>> CanAdd(int userId) =>
        c => c.CreatedByUserId == userId || c.Permissions.Any(p => p.UserId == userId && p.CanAdd);

    public static Expression<Func<Collection, bool>> CanRemove(int userId) =>
        c => c.CreatedByUserId == userId || c.Permissions.Any(p => p.UserId == userId && p.CanRemove);

    /// <summary>The user knows the collection exists: they created it or hold any right on it.</summary>
    public static Expression<Func<Collection, bool>> IsMember(int userId) =>
        c => c.CreatedByUserId == userId || c.Permissions.Any(p => p.UserId == userId);
}
