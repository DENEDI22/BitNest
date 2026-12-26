using System.Linq.Expressions;
using System.Text.Json;
using BitNest.Data;
using BitNest.DTOs;
using BitNest.Models;
using Blake3;
using Microsoft.EntityFrameworkCore;

namespace BitNest.Services;

public class StorageService
{
    private readonly ILogger<StorageService> logger;
    private readonly string                  filesPath;
    private readonly string                  temporaryPath;
    private readonly AppDbContext            ctx;
    private readonly SharingClient? sharingClient;

    public StorageService(AppDbContext ctx, string uploadsPath, ILogger<StorageService> logger, SharingClient? sharingClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadsPath);
        filesPath = Path.Combine(uploadsPath, "files");
        temporaryPath = Path.Combine(uploadsPath, "temporary");
        Directory.CreateDirectory(filesPath);
        Directory.CreateDirectory(temporaryPath);
        this.ctx    = ctx;
        this.logger = logger;
        this.sharingClient = sharingClient;
    }

    /// <param name="collectionIds">Collections to put the new file in. The caller has checked the add right;
    /// the links are created in the same transaction as the file.</param>
    public async Task<FileMetadata> UploadFile(
        IFormFile formFile,
        string fileName,
        string extension,
        int ownerUserId = 0,
        CancellationToken cancellationToken = default,
        Guid? incomingUploadId = null,
        string? expectedHash = null,
        IReadOnlyCollection<int>? collectionIds = null)
    {
        // Fail before streaming anything to disk when the size is already known to be over quota.
        await EnsureWithinQuotaAsync(ownerUserId, formFile.Length, cancellationToken);

        var temporaryFile = Path.Combine(temporaryPath, $"{Guid.NewGuid():N}.upload");
        try
        {
            using var hasher = Hasher.New();
            await using (var input = formFile.OpenReadStream())
            await using (var output = new FileStream(
                             temporaryFile,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             1024 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[1024 * 1024];
                int bytesRead;
                long totalRead = 0;
                while ((bytesRead = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hasher.Update(buffer.AsSpan(0, bytesRead));
                    await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    totalRead += bytesRead;
                    if (totalRead > formFile.Length)
                        throw new InvalidDataException("Received more bytes than expected.");
                }

                if (totalRead != formFile.Length)
                    throw new InvalidDataException($"Expected {formFile.Length} bytes but received {totalRead}.");

                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
            }

            var contentHash = hasher.Finalize().ToString();
            if (expectedHash != null && contentHash != expectedHash)
                throw new InvalidDataException("Incoming upload failed integrity verification.");
            var finalDirectory = Path.Combine(filesPath, contentHash[..2]);
            var finalPath = Path.Combine(finalDirectory, contentHash);
            Directory.CreateDirectory(finalDirectory);

            if (File.Exists(finalPath))
            {
                if (!await StoredObjectMatchesAsync(finalPath, contentHash, formFile.Length, cancellationToken))
                    throw new InvalidDataException($"Stored object {contentHash} failed integrity verification.");
                File.Delete(temporaryFile);
            }
            else
            {
                try
                {
                    File.Move(temporaryFile, finalPath);
                }
                catch (IOException) when (File.Exists(finalPath))
                {
                    if (!await StoredObjectMatchesAsync(finalPath, contentHash, formFile.Length, cancellationToken))
                        throw new InvalidDataException($"Stored object {contentHash} failed integrity verification.");
                    File.Delete(temporaryFile);
                }
            }

            // Re-check under a per-user row lock so parallel uploads cannot jointly overshoot the quota.
            await using var transaction = ctx.Database.IsRelational()
                ? await ctx.Database.BeginTransactionAsync(cancellationToken)
                : null;
            if (transaction != null)
                await ctx.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"Users\" WHERE \"Id\" = {ownerUserId} FOR UPDATE", cancellationToken);
            await EnsureWithinQuotaAsync(ownerUserId, formFile.Length, cancellationToken);

            var metadata = new FileMetadata
            {
                Name = fileName,
                Extention = extension,
                Size = formFile.Length,
                ContentHash = contentHash,
                IsUploaded = true,
                OwnerUserId = ownerUserId,
                IncomingUploadId = incomingUploadId,
                UploadedAt = DateTime.UtcNow
            };
            foreach (var collectionId in (collectionIds ?? []).Distinct())
                metadata.Collections.Add(new CollectionFile { CollectionId = collectionId, AddedByUserId = ownerUserId });
            ctx.Files.Add(metadata);
            await ctx.SaveChangesAsync(cancellationToken);
            if (transaction != null) await transaction.CommitAsync(cancellationToken);

            return metadata;
        }
        catch (StorageQuotaExceededException)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to store file {FileName}", fileName);
            throw;
        }
        finally
        {
            if (File.Exists(temporaryFile)) File.Delete(temporaryFile);
        }
    }

    /// <summary>Bytes counted against a user's quota: the logical size of every non-deleted file they own.</summary>
    public Task<long> GetUsedBytesAsync(int userId, CancellationToken cancellationToken = default) =>
        ctx.Files.Where(x => x.OwnerUserId == userId && !x.IsDeleted && x.IsUploaded)
            .SumAsync(x => x.Size, cancellationToken);

    public Task<Dictionary<int, long>> GetUsedBytesByUserAsync(CancellationToken cancellationToken = default) =>
        ctx.Files.Where(x => !x.IsDeleted && x.IsUploaded && x.OwnerUserId != null)
            .GroupBy(x => x.OwnerUserId!.Value)
            .Select(g => new { UserId = g.Key, Used = g.Sum(x => x.Size) })
            .ToDictionaryAsync(x => x.UserId, x => x.Used, cancellationToken);

    private async Task EnsureWithinQuotaAsync(int userId, long additionalBytes, CancellationToken cancellationToken)
    {
        var quota = await ctx.Users.Where(x => x.Id == userId)
            .Select(x => x.StorageQuotaBytes)
            .FirstOrDefaultAsync(cancellationToken);
        if (quota is null) return;

        var used = await GetUsedBytesAsync(userId, cancellationToken);
        if (used + additionalBytes > quota.Value)
            throw new StorageQuotaExceededException(used, quota.Value, additionalBytes);
    }

    public async Task<Stream> GetDownloadStreamAsync(int fileId)
    {
        var metadata = await GetMetadataByIdAsync(fileId);
        var path = GetObjectPath(metadata.ContentHash);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public async Task<FileMetadata> GetMetadataByIdAsync(int fileId)
    {
        return await ctx.Files.FirstAsync(x => x.Id == fileId && !x.IsDeleted && x.IsUploaded && x.ContentHash != "");
    }

    /// <summary>
    /// Deletes a file globally: public copies are revoked first (fail closed), then the file is hidden from
    /// everyone and taken out of every collection. The stored object stays; it may back other files.
    /// </summary>
    public async Task SafeDeleteFile(int fileId)
    {
        var metadata = await GetMetadataByIdAsync(fileId);
        if (sharingClient == null) throw new InvalidOperationException("Sharing must be configured before deleting files.");
        if (!await sharingClient.DeleteAsync($"internal/files/{fileId}"))
            throw new HttpRequestException("Sharing did not confirm file revocation.");
        metadata.IsDeleted = true;
        ctx.CollectionFiles.RemoveRange(await ctx.CollectionFiles.Where(x => x.FileId == fileId).ToListAsync());
        await ctx.SaveChangesAsync();
    }

    /// <summary>
    /// One page (50 files) of the files the user can see, optionally only those in one collection, or only the
    /// unsorted ones: the user's own files in no collection they can open. A file in a collection the user may
    /// only add to, or lost access to, is still theirs and stays reachable there.
    /// </summary>
    public async Task<List<FileMetadataDTO>> ListFilesAsync(int pageNumber, int currentUserId, int? collectionId = null,
        bool unsorted = false)
    {
        var query = ctx.Files.Where(AccessRules.IsLive).Where(AccessRules.CanView(currentUserId));
        if (collectionId is { } id) query = query.Where(x => x.Collections.Any(cf => cf.CollectionId == id));
        if (unsorted) query = query.Where(IsUnsorted(currentUserId));
        var page = await ProjectAsync(query, query.OrderBy(x => x.Id).Skip((pageNumber - 1) * 50).Take(50), currentUserId);
        return page.Select(x => new FileMetadataDTO
        {
            Id = x.Id,
            FileName = x.Name,
            Size = x.Size,
            IsOwner = x.IsOwner,
            CanDelete = x.CanDelete,
            Collections = x.Collections
        }).ToList();
    }

    /// <summary>The user's own files that are in no collection they can open: the main page without a search.</summary>
    private static Expression<Func<FileMetadata, bool>> IsUnsorted(int userId) =>
        x => x.OwnerUserId == userId && !x.Collections.Any(cf =>
            cf.Collection.CreatedByUserId == userId ||
            cf.Collection.Permissions.Any(p => p.UserId == userId && p.CanViewDownload));

    /// <summary>
    /// A page of GET /api/files (bitnest-files-api-v1-contract). Scope, search, filters, order and cursor all
    /// narrow one query that starts from what the user may view, so none of them can reach other files. The
    /// caller has checked that a requested collection exists and the user may open it.
    /// </summary>
    public async Task<FileListPageDto> SearchFilesAsync(FileListQuery request, int currentUserId)
    {
        var query = ctx.Files.Where(AccessRules.IsLive).Where(AccessRules.CanView(currentUserId));
        switch (request.Scope)
        {
            case FileListScope.Unsorted:
                query = query.Where(IsUnsorted(currentUserId));
                break;
            case FileListScope.Collection:
                var collectionId = request.CollectionId!.Value;
                query = query.Where(x => x.Collections.Any(cf => cf.CollectionId == collectionId));
                break;
        }
        foreach (var token in request.SearchTokens)
        {
            var pattern = "%" + EscapeLike(token) + "%";
            query = query.Where(x => EF.Functions.ILike(x.Name, pattern, "\\"));
        }
        if (request.Types.Count > 0) query = query.Where(FileTypes.IsAnyOf(request.Types));
        if (request.Extensions.Count > 0) query = query.Where(FileTypes.HasExtension(request.Extensions.ToArray()));
        // Files without an upload time never match a date filter.
        if (request.UploadedFrom is { } from) query = query.Where(x => x.UploadedAt >= from);
        if (request.UploadedTo is { } to) query = query.Where(x => x.UploadedAt < to);

        var page = request.After is { } after ? query.Where(FileListOrder.After(after)) : query;
        var rows = await ProjectAsync(query,
            FileListOrder.Apply(page, request.Sort, request.Descending).Take(request.Limit + 1), currentUserId);

        var hasMore = rows.Count > request.Limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        string? nextCursor = null;
        if (hasMore)
        {
            var last = rows[^1];
            nextCursor = new FileListCursor
            {
                Sort = request.Sort,
                Descending = request.Descending,
                Fingerprint = request.Fingerprint(),
                Id = last.Id,
                UploadedAtMicros = last.UploadedAt is { } uploadedAt ? FileListCursor.ToMicros(uploadedAt) : null,
                LowerName = last.LowerName,
                Size = last.Size,
                Rank = FileTypes.RankOf(last.ExtNorm),
                ExtNorm = last.ExtNorm
            }.Encode();
        }

        return new FileListPageDto(rows.Select(x => new FileListItemDto(x.Id, x.Name, x.ExtNorm,
                FileTypes.TypeOf(x.ExtNorm), x.Size, x.UploadedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
                x.IsOwner, x.CanDelete, x.Collections)).ToList(),
            nextCursor, hasMore);
    }

    /// <summary>Makes a search word match literally in ILIKE with \ as the escape character.</summary>
    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>One file of a listing with what the current user may do with it.</summary>
    private sealed record ListedFile(int Id, string Name, string LowerName, string ExtNorm, long Size,
        DateTime? UploadedAt, bool IsOwner, bool CanDelete, List<FileCollectionDTO> Collections);

    /// <summary>
    /// Loads the files of <paramref name="page"/> in its order, with the collections the user knows of and the
    /// flags of docs/collections.md. <paramref name="visible"/> is the query the page was taken from.
    /// </summary>
    private async Task<List<ListedFile>> ProjectAsync(IQueryable<FileMetadata> visible, IQueryable<FileMetadata> page,
        int currentUserId)
    {
        var rows = await page
            .Select(x => new
            {
                x.Id, x.Name, x.Size, x.OwnerUserId, x.UploadedAt,
                // The same expressions as FileTypes.ExtNorm and the sort keys, so cursors hold the database's values.
                LowerName = x.Name.ToLower(),
                ExtNorm = x.Extention.TrimStart('.').ToLower(),
                Collections = x.Collections
                    .Where(cf => x.OwnerUserId == currentUserId || cf.Collection.CreatedByUserId == currentUserId
                                 || cf.Collection.Permissions.Any(p => p.UserId == currentUserId))
                    .Select(cf => new
                    {
                        cf.CollectionId,
                        cf.Collection.Name,
                        IsCreator = cf.Collection.CreatedByUserId == currentUserId,
                        Permission = cf.Collection.Permissions.FirstOrDefault(p => p.UserId == currentUserId)
                    })
                    .ToList()
            })
            .ToListAsync();
        var pageIds = rows.Select(p => p.Id).ToList();
        var deletable = await visible.Where(AccessRules.CanDelete(currentUserId)).Where(x => pageIds.Contains(x.Id))
            .Select(x => x.Id).ToListAsync();

        return rows.Select(x => new ListedFile(x.Id, x.Name, x.LowerName, x.ExtNorm, x.Size, x.UploadedAt,
            x.OwnerUserId == currentUserId, deletable.Contains(x.Id),
            x.Collections.OrderBy(c => c.Name).ThenBy(c => c.CollectionId).Select(c => new FileCollectionDTO
            {
                Id = c.CollectionId,
                Name = c.Name,
                CanOpen = c.IsCreator || c.Permission?.CanViewDownload == true,
                // The uploader may always take their own file out of a collection, even one they cannot open.
                CanUnlink = c.IsCreator || c.Permission?.CanRemove == true || x.OwnerUserId == currentUserId
            }).ToList())).ToList();
    }

    public async Task<string> GetFilesAsJsonAsync(int pageNumber, int currentUserId, int? collectionId = null,
        bool unsorted = false) =>
        JsonSerializer.Serialize(await ListFilesAsync(pageNumber, currentUserId, collectionId, unsorted));

    public Task<bool> CanAccessFileAsync(int fileId, int currentUserId) =>
        ctx.Files.Where(AccessRules.IsLive).Where(AccessRules.CanView(currentUserId)).AnyAsync(x => x.Id == fileId);

    public Task<bool> CanDeleteFileAsync(int fileId, int currentUserId) =>
        ctx.Files.Where(AccessRules.IsLive).Where(AccessRules.CanDelete(currentUserId)).AnyAsync(x => x.Id == fileId);

    private string GetObjectPath(string contentHash)
    {
        if (contentHash.Length != 64 || contentHash.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("The stored content hash is invalid.");

        return Path.Combine(filesPath, contentHash[..2], contentHash);
    }

    private static async Task<bool> StoredObjectMatchesAsync(
        string path,
        string expectedHash,
        long expectedSize,
        CancellationToken cancellationToken)
    {
        if (new FileInfo(path).Length != expectedSize) return false;

        using var hasher = Hasher.New();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[1024 * 1024];
        int bytesRead;
        while ((bytesRead = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            hasher.Update(buffer.AsSpan(0, bytesRead));

        return string.Equals(hasher.Finalize().ToString(), expectedHash, StringComparison.Ordinal);
    }
}
