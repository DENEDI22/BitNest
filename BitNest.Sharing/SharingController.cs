using System.Security.Cryptography;
using System.Text;
using BitNest.Sharing.Contracts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace BitNest.Sharing;

[ApiController]
public sealed class SharingController(SharingDbContext db, ObjectStore objects, SharingSettings settings) : ControllerBase
{
    private static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private const string CollectionLink = "collection";
    private const int MaxCollectionLinkFiles = 1000;

    private LinkResponse ToResponse(PublishedLink l, int? fileCount = null) => new(l.Id, l.FileId, l.UserId, l.FileName, l.ShareUrl,
        l.CreatedAt, l.ExpiresAt, l.LinkType, l.Description, l.MaxFileCount, l.UploadCount, fileCount);

    private async Task<IActionResult> Create(PublishedLink link, IReadOnlyList<PublishedLinkFile>? files = null)
    {
        if (link.ExpiresAt <= DateTime.UtcNow) return BadRequest();
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(64));
        link.TokenHash = HashToken(token);
        link.ShareUrl = $"{settings.PublicUrl}/{(link.LinkType == "upload" ? "upload" : "share")}.html?token={token}";
        db.Links.Add(link);
        await db.SaveChangesAsync(HttpContext.RequestAborted);
        if (files is { Count: > 0 })
        {
            foreach (var file in files) file.LinkId = link.Id;
            db.LinkFiles.AddRange(files);
            await db.SaveChangesAsync(HttpContext.RequestAborted);
        }
        return Ok(ToResponse(link, files?.Count));
    }

    [HttpPut("internal/objects/{hash}")]
    public async Task<IActionResult> PutObject(string hash)
    {
        objects.GetPath(hash);
        var stored = await objects.PutAsync(Request.Body, settings.MaxUploadBytes, HttpContext.RequestAborted);
        return stored.Hash == hash ? NoContent() : BadRequest(new { message = "Object hash mismatch." });
    }

    [HttpPost("internal/links")]
    public async Task<IActionResult> Publish(PublishRequest request)
    {
        var path = objects.GetPath(request.ContentHash);
        if (!System.IO.File.Exists(path) || new FileInfo(path).Length != request.FileSize) return BadRequest();
        await using var transaction = await db.Database.BeginTransactionAsync();
        // Serialize publication with permanent source-file revocation, including first publication.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({request.FileId})");
        if (await db.RevokedFiles.AnyAsync(x => x.FileId == request.FileId)) return Conflict();
        var result = await Create(new PublishedLink { FileId = request.FileId, UserId = request.UserId,
            FileName = request.FileName, ContentHash = request.ContentHash, FileSize = request.FileSize,
            ExpiresAt = request.ExpiresAt });
        await transaction.CommitAsync();
        return result;
    }

    /// <summary>
    /// A download link for a fixed list of files, a snapshot of a collection. Files deleted while the link is being
    /// made are left out; only when none remain is there nothing to publish.
    /// </summary>
    [HttpPost("internal/collection-links")]
    public async Task<IActionResult> PublishCollection(PublishCollectionRequest request)
    {
        var files = (request.Files ?? []).DistinctBy(x => x.FileId).ToList();
        if (files.Count == 0 || files.Count > MaxCollectionLinkFiles || string.IsNullOrWhiteSpace(request.Title)) return BadRequest();
        foreach (var file in files)
        {
            var path = objects.GetPath(file.ContentHash);
            if (!System.IO.File.Exists(path) || new FileInfo(path).Length != file.FileSize) return BadRequest();
        }
        await using var transaction = await db.Database.BeginTransactionAsync();
        // The same per-file locks as single-file publication and revocation, taken in order so that concurrent
        // publications cannot deadlock.
        foreach (var fileId in files.Select(x => x.FileId).Order())
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({fileId})");
        var ids = files.Select(x => x.FileId).ToList();
        var revoked = await db.RevokedFiles.Where(x => ids.Contains(x.FileId)).Select(x => x.FileId).ToListAsync();
        files = files.Where(x => !revoked.Contains(x.FileId)).ToList();
        if (files.Count == 0) return Conflict();
        var result = await Create(new PublishedLink { UserId = request.UserId, FileName = request.Title.Trim(),
                FileSize = files.Sum(x => x.FileSize), ExpiresAt = request.ExpiresAt, LinkType = CollectionLink },
            files.Select(x => new PublishedLinkFile { FileId = x.FileId, FileName = x.FileName,
                ContentHash = x.ContentHash, FileSize = x.FileSize }).ToList());
        await transaction.CommitAsync();
        return result;
    }

    [HttpPost("internal/slots")]
    public async Task<IActionResult> Slot(SlotRequest request)
    {
        if (request.MaxFileCount < 1 || request.OwnerSlotId < 1) return BadRequest();
        await using var transaction = await db.Database.BeginTransactionAsync();
        // A separate advisory-lock namespace keeps provisioning retries independent of file revocation.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(1, {request.OwnerSlotId})");
        var existing = await db.Links.SingleOrDefaultAsync(x => x.OwnerSlotId == request.OwnerSlotId);
        if (existing != null) return existing.UserId == request.UserId ? Ok(ToResponse(existing)) : Conflict();
        var result = await Create(new PublishedLink { OwnerSlotId = request.OwnerSlotId, UserId = request.UserId, OwnerUsername = request.OwnerUsername,
            ExpiresAt = request.ExpiresAt, Description = request.Description, MaxFileCount = request.MaxFileCount,
            LinkType = "upload" });
        await transaction.CommitAsync();
        return result;
    }

    [HttpGet("internal/links/{userId:int}")]
    public async Task<IActionResult> List(int userId)
    {
        var links = await db.Links.AsNoTracking()
            .Where(x => x.UserId == userId && x.RevokedAt == null && x.ExpiresAt > DateTime.UtcNow)
            .OrderByDescending(x => x.CreatedAt).ToListAsync();
        var collectionIds = links.Where(x => x.LinkType == CollectionLink).Select(x => x.Id).ToList();
        var counts = await db.LinkFiles.Where(x => collectionIds.Contains(x.LinkId))
            .GroupBy(x => x.LinkId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count);
        return Ok(links.Select(l => ToResponse(l, l.LinkType == CollectionLink ? counts.GetValueOrDefault(l.Id) : null)));
    }

    [HttpDelete("internal/links/{id:int}/{userId:int}")]
    public async Task<IActionResult> Revoke(int id, int userId)
    {
        var count = await db.Links.Where(x => x.Id == id && x.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTime.UtcNow));
        return count == 0 ? NotFound() : NoContent();
    }

    /// <summary>How many active download links publish the file, so the private API can warn before deleting it.</summary>
    [HttpGet("internal/files/{fileId:int}/links")]
    public async Task<IActionResult> FileLinks(int fileId) => Ok(new
    {
        active = await db.Links.CountAsync(x => (x.FileId == fileId || db.LinkFiles.Any(f => f.LinkId == x.Id && f.FileId == fileId))
            && x.RevokedAt == null && x.ExpiresAt > DateTime.UtcNow)
    });

    [HttpDelete("internal/files/{fileId:int}")]
    public async Task<IActionResult> RevokeFile(int fileId)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({fileId})");
        if (!await db.RevokedFiles.AnyAsync(x => x.FileId == fileId))
            db.RevokedFiles.Add(new RevokedFile { FileId = fileId });
        await db.Links.Where(x => x.FileId == fileId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTime.UtcNow));
        // The file leaves every collection link; a collection link left with no files is revoked. Locking those
        // links serializes concurrent deletions of their files, so the last one to go always sees the link empty.
        var collectionLinks = await db.LinkFiles.Where(x => x.FileId == fileId).Select(x => x.LinkId).Distinct().ToListAsync();
        if (collectionLinks.Count > 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM \"Links\" WHERE \"Id\" = ANY({collectionLinks.Order().ToArray()}) ORDER BY \"Id\" FOR UPDATE");
            await db.LinkFiles.Where(x => x.FileId == fileId).ExecuteDeleteAsync();
            await db.Links.Where(x => collectionLinks.Contains(x.Id) && x.RevokedAt == null && !db.LinkFiles.Any(f => f.LinkId == x.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTime.UtcNow));
        }
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return NoContent();
    }

    private Task<PublishedLink?> Resolve(string token) => db.Links.AsNoTracking()
        .FirstOrDefaultAsync(x => x.TokenHash == HashToken(token) && x.RevokedAt == null && x.ExpiresAt > DateTime.UtcNow);

    [HttpGet("api/share/{token}")]
    public async Task<IActionResult> Metadata(string token)
    {
        var link = await Resolve(token);
        if (link == null) return NotFound();
        if (link.LinkType == CollectionLink)
        {
            var files = await db.LinkFiles.AsNoTracking().Where(x => x.LinkId == link.Id)
                .OrderBy(x => x.FileName).ThenBy(x => x.Id)
                .Select(x => new { x.Id, x.FileName, x.FileSize }).ToListAsync();
            if (files.Count == 0) return NotFound();
            return Ok(new { link.LinkType, Title = link.FileName, link.ExpiresAt, Files = files });
        }
        return link.LinkType == "upload"
            ? Ok(new { link.LinkType, link.OwnerUsername, link.CreatedAt, link.ExpiresAt, link.Description, link.MaxFileCount, link.UploadCount })
            : Ok(new { link.LinkType, link.FileName, link.FileSize, link.ExpiresAt });
    }

    [HttpGet("api/share/{token}/download")]
    public async Task<IActionResult> Download(string token)
    {
        var link = await Resolve(token);
        if (link == null || link.LinkType != "download") return NotFound();
        return PhysicalFile(objects.GetPath(link.ContentHash!), "application/octet-stream", link.FileName, enableRangeProcessing: true);
    }

    /// <summary>One file of a collection link; fileId is the link's own file number, not the private file id.</summary>
    [HttpGet("api/share/{token}/files/{fileId:int}/download")]
    public async Task<IActionResult> DownloadFromCollection(string token, int fileId)
    {
        var link = await Resolve(token);
        if (link == null || link.LinkType != CollectionLink) return NotFound();
        var file = await db.LinkFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == fileId && x.LinkId == link.Id);
        if (file == null) return NotFound();
        return PhysicalFile(objects.GetPath(file.ContentHash), "application/octet-stream", file.FileName, enableRangeProcessing: true);
    }

    [HttpPost("api/share/{token}/upload")]
    public async Task<IActionResult> Upload(string token, [FromForm] IFormFile formFile)
    {
        var link = await Resolve(token);
        if (link == null || link.LinkType != "upload") return NotFound();
        if (link.UploadCount >= link.MaxFileCount) return Conflict(new { message = "This upload slot is full" });
        await using var stream = formFile.OpenReadStream();
        var stored = await objects.PutAsync(stream, settings.MaxUploadBytes, HttpContext.RequestAborted);
        // The count and durable inbox entry commit together. A crash cannot leak a reservation.
        await using var transaction = await db.Database.BeginTransactionAsync();
        var reserved = await db.Links.Where(x => x.Id == link.Id && x.RevokedAt == null
                && x.ExpiresAt > DateTime.UtcNow && x.UploadCount < x.MaxFileCount)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.UploadCount, x => x.UploadCount + 1));
        if (reserved == 0) return Conflict(new { message = "This upload slot is full or no longer valid" });
        var incoming = new IncomingUpload { LinkId = link.Id, OwnerSlotId = link.OwnerSlotId!.Value, FileName = Path.GetFileName(formFile.FileName),
            ContentHash = stored.Hash, FileSize = stored.Size };
        db.Incoming.Add(incoming);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return Ok(new { message = "File received", id = incoming.Id });
    }

    [HttpGet("internal/incoming")]
    public async Task<IActionResult> Incoming([FromQuery] int skip = 0) => Ok(await db.Incoming.AsNoTracking()
        .Where(x => x.ImportedAt == null).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Skip(Math.Max(0, skip)).Take(100)
        .Select(x => new IncomingResponse(x.Id, x.OwnerSlotId, x.FileName, x.ContentHash, x.FileSize)).ToListAsync());

    [HttpGet("internal/incoming/{id:guid}/content")]
    public async Task<IActionResult> IncomingContent(Guid id)
    {
        var upload = await db.Incoming.FindAsync(id);
        return upload == null ? NotFound() : PhysicalFile(objects.GetPath(upload.ContentHash), "application/octet-stream");
    }

    [HttpPost("internal/incoming/{id:guid}/ack")]
    public async Task<IActionResult> Acknowledge(Guid id)
    {
        var count = await db.Incoming.Where(x => x.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ImportedAt, DateTime.UtcNow));
        return count == 0 ? NotFound() : NoContent();
    }
}
