using BitNest.Data;
using BitNest.Models;
using Microsoft.EntityFrameworkCore;

namespace BitNest.Services;

public enum CollectionOutcome
{
    Ok,
    /// <summary>The collection or file does not exist for this user; indistinguishable from missing.</summary>
    NotFound,
    /// <summary>The user knows the collection but lacks the right for this action.</summary>
    Forbidden,
    Invalid,
    /// <summary>Deleting a non-empty collection needs explicit confirmation.</summary>
    ConfirmationRequired
}

public sealed record CollectionSummary(int Id, string Name, bool IsCreator, string CreatedBy, bool CanViewDownload,
    bool CanAdd, bool CanRemove, int? FileCount, int MemberCount);

public sealed record CollectionMember(string Username, bool CanViewDownload, bool CanAdd, bool CanRemove);

public sealed record DeletionImpact(IReadOnlyList<string> SharedCollections, int OtherSharedCollections, int ActiveShareLinks);

/// <summary>Collections: creation, membership, rights and the file links between them (docs/collections.md).</summary>
public sealed class CollectionService(AppDbContext db, StorageService storage, SharingClient? sharing = null)
{
    public static string? ValidateName(string? name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > Collection.MaxNameLength ? null : trimmed;
    }

    public async Task<List<CollectionSummary>> ListAsync(int userId)
    {
        var rows = await db.Collections.Where(AccessRules.IsMember(userId))
            .OrderBy(c => c.Name).ThenBy(c => c.Id)
            .Select(c => new
            {
                c.Id, c.Name, c.CreatedByUserId,
                CreatedBy = c.CreatedBy.Username,
                Permission = c.Permissions.FirstOrDefault(p => p.UserId == userId),
                FileCount = c.Files.Count(cf => !cf.File.IsDeleted),
                MemberCount = c.Permissions.Count
            })
            .ToListAsync();
        return rows.Select(c =>
        {
            var creator = c.CreatedByUserId == userId;
            var view = creator || c.Permission?.CanViewDownload == true;
            return new CollectionSummary(c.Id, c.Name, creator, c.CreatedBy, view,
                creator || c.Permission?.CanAdd == true, creator || c.Permission?.CanRemove == true,
                view ? c.FileCount : null, creator ? c.MemberCount : 0);
        }).ToList();
    }

    public async Task<CollectionSummary?> GetAsync(int collectionId, int userId) =>
        (await ListAsync(userId)).FirstOrDefault(x => x.Id == collectionId);

    public async Task<Collection> CreateAsync(string name, int userId)
    {
        var collection = new Collection { Name = name, CreatedByUserId = userId };
        db.Collections.Add(collection);
        await db.SaveChangesAsync();
        return collection;
    }

    /// <summary>NotFound for collections the user does not know of, Forbidden for ones they do but did not create.</summary>
    private async Task<(CollectionOutcome, Collection?)> FindOwnAsync(int collectionId, int userId)
    {
        var collection = await db.Collections.Where(AccessRules.IsMember(userId))
            .FirstOrDefaultAsync(c => c.Id == collectionId);
        if (collection == null) return (CollectionOutcome.NotFound, null);
        return collection.CreatedByUserId == userId ? (CollectionOutcome.Ok, collection) : (CollectionOutcome.Forbidden, null);
    }

    public async Task<CollectionOutcome> RenameAsync(int collectionId, string name, int userId)
    {
        var (outcome, collection) = await FindOwnAsync(collectionId, userId);
        if (collection == null) return outcome;
        collection.Name = name;
        await db.SaveChangesAsync();
        return CollectionOutcome.Ok;
    }

    /// <summary>
    /// Deletes the collection. Every file in it is deleted globally, whoever uploaded it and whatever other
    /// collections hold it, so a non-empty collection needs <paramref name="confirmed"/>. A failure part way
    /// leaves the collection with the files not yet deleted; retrying finishes the job.
    /// </summary>
    public async Task<(CollectionOutcome Outcome, int FileCount)> DeleteAsync(int collectionId, int userId, bool confirmed)
    {
        var (outcome, collection) = await FindOwnAsync(collectionId, userId);
        if (collection == null) return (outcome, 0);
        var fileIds = await db.CollectionFiles.Where(x => x.CollectionId == collectionId)
            .Where(x => !x.File.IsDeleted).Select(x => x.FileId).ToListAsync();
        if (fileIds.Count > 0 && !confirmed) return (CollectionOutcome.ConfirmationRequired, fileIds.Count);

        foreach (var fileId in fileIds)
            await storage.SafeDeleteFile(fileId);

        // Remove dependents explicitly: not every provider cascades rows the context has not loaded.
        db.CollectionFiles.RemoveRange(await db.CollectionFiles.Where(x => x.CollectionId == collectionId).ToListAsync());
        db.CollectionPermissions.RemoveRange(await db.CollectionPermissions.Where(x => x.CollectionId == collectionId).ToListAsync());
        db.UploadSlotCollections.RemoveRange(await db.UploadSlotCollections.Where(x => x.CollectionId == collectionId).ToListAsync());
        db.Collections.Remove(collection);
        await db.SaveChangesAsync();
        return (CollectionOutcome.Ok, fileIds.Count);
    }

    /// <summary>Checks the add right on every collection. NotFound wins over Forbidden.</summary>
    public async Task<CollectionOutcome> CheckCanAddAsync(IReadOnlyCollection<int> collectionIds, int userId)
    {
        var ids = collectionIds.Distinct().ToList();
        if (ids.Count == 0) return CollectionOutcome.Ok;
        var known = await db.Collections.Where(AccessRules.IsMember(userId)).Where(c => ids.Contains(c.Id))
            .Select(c => c.Id).ToListAsync();
        if (known.Count != ids.Count) return CollectionOutcome.NotFound;
        var addable = await db.Collections.Where(AccessRules.CanAdd(userId)).CountAsync(c => ids.Contains(c.Id));
        return addable == ids.Count ? CollectionOutcome.Ok : CollectionOutcome.Forbidden;
    }

    /// <summary>Links files the user can see into the collection. Links that already exist are kept.</summary>
    public async Task<CollectionOutcome> AddFilesAsync(int collectionId, IReadOnlyCollection<int> fileIds, int userId)
    {
        var check = await CheckCanAddAsync([collectionId], userId);
        if (check != CollectionOutcome.Ok) return check;
        var ids = fileIds.Distinct().ToList();
        if (ids.Count == 0) return CollectionOutcome.Invalid;
        var visible = await db.Files.Where(AccessRules.IsLive).Where(AccessRules.CanView(userId))
            .Where(f => ids.Contains(f.Id)).Select(f => f.Id).ToListAsync();
        if (visible.Count != ids.Count) return CollectionOutcome.NotFound;

        var existing = await db.CollectionFiles.Where(x => x.CollectionId == collectionId && ids.Contains(x.FileId))
            .Select(x => x.FileId).ToListAsync();
        foreach (var fileId in ids.Except(existing))
            db.CollectionFiles.Add(new CollectionFile { CollectionId = collectionId, FileId = fileId, AddedByUserId = userId });
        await db.SaveChangesAsync();
        return CollectionOutcome.Ok;
    }

    /// <summary>
    /// Takes a file out of a collection; the file itself stays. Allowed with the remove right on a file the
    /// user can see, and always for the file's uploader, even without access to the collection.
    /// </summary>
    public async Task<CollectionOutcome> RemoveFileAsync(int collectionId, int fileId, int userId)
    {
        var link = await db.CollectionFiles.Include(x => x.File)
            .FirstOrDefaultAsync(x => x.CollectionId == collectionId && x.FileId == fileId);
        if (link == null || link.File.IsDeleted) return CollectionOutcome.NotFound;

        if (link.File.OwnerUserId != userId)
        {
            if (!await db.Files.Where(AccessRules.IsLive).Where(AccessRules.CanView(userId)).AnyAsync(f => f.Id == fileId)
                || !await db.Collections.Where(AccessRules.IsMember(userId)).AnyAsync(c => c.Id == collectionId))
                return CollectionOutcome.NotFound;
            if (!await db.Collections.Where(AccessRules.CanRemove(userId)).AnyAsync(c => c.Id == collectionId))
                return CollectionOutcome.Forbidden;
        }

        db.CollectionFiles.Remove(link);
        await db.SaveChangesAsync();
        return CollectionOutcome.Ok;
    }

    public async Task<(CollectionOutcome, List<CollectionMember>)> ListMembersAsync(int collectionId, int userId)
    {
        var (outcome, collection) = await FindOwnAsync(collectionId, userId);
        if (collection == null) return (outcome, []);
        var members = await db.CollectionPermissions.Where(x => x.CollectionId == collectionId)
            .OrderBy(x => x.User.Username)
            .Select(x => new CollectionMember(x.User.Username, x.CanViewDownload, x.CanAdd, x.CanRemove))
            .ToListAsync();
        return (CollectionOutcome.Ok, members);
    }

    /// <summary>
    /// Gives a registered user exactly these rights on the collection; no rights at all removes them. Takes
    /// effect at once and covers files added later too.
    /// </summary>
    public async Task<CollectionOutcome> SetMemberAsync(int collectionId, string username, bool canViewDownload,
        bool canAdd, bool canRemove, int userId)
    {
        var (outcome, collection) = await FindOwnAsync(collectionId, userId);
        if (collection == null) return outcome;
        var normalized = User.NormalizeUsername(username ?? "");
        var member = await db.Users.FirstOrDefaultAsync(x => x.NormalizedUsername == normalized);
        if (member == null) return CollectionOutcome.NotFound;
        if (member.Id == userId) return CollectionOutcome.Invalid;

        var permission = await db.CollectionPermissions
            .FirstOrDefaultAsync(x => x.CollectionId == collectionId && x.UserId == member.Id);
        if (!canViewDownload && !canAdd && !canRemove)
        {
            if (permission != null) db.CollectionPermissions.Remove(permission);
        }
        else
        {
            if (permission == null)
            {
                permission = new CollectionPermission { CollectionId = collectionId, UserId = member.Id };
                db.CollectionPermissions.Add(permission);
            }
            permission.CanViewDownload = canViewDownload;
            permission.CanAdd = canAdd;
            permission.CanRemove = canRemove;
        }
        await db.SaveChangesAsync();
        return CollectionOutcome.Ok;
    }

    /// <summary>
    /// What a global delete of the file would affect for other people, so the user can be warned first:
    /// collections other users can reach, and active public share links.
    /// </summary>
    public async Task<DeletionImpact> GetDeletionImpactAsync(int fileId, int userId)
    {
        // The uploader sees every collection their file is in; others only the collections they belong to.
        var isUploader = await db.Files.AnyAsync(f => f.Id == fileId && f.OwnerUserId == userId);
        var shared = await db.CollectionFiles.Where(x => x.FileId == fileId)
            .Select(x => x.Collection)
            .Where(c => c.CreatedByUserId != userId || c.Permissions.Any(p => p.UserId != userId))
            .Select(c => new { c.Name, Known = isUploader || c.CreatedByUserId == userId || c.Permissions.Any(p => p.UserId == userId) })
            .ToListAsync();
        var activeLinks = 0;
        if (sharing != null)
            activeLinks = (await sharing.GetAsync<FileLinkCount>($"internal/files/{fileId}/links")).Active;
        return new DeletionImpact(shared.Where(x => x.Known).Select(x => x.Name).Order().ToList(),
            shared.Count(x => !x.Known), activeLinks);
    }

    private sealed record FileLinkCount(int Active);
}
