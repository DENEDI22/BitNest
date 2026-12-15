using System.Security.Claims;
using BitNest.Models;
using BitNest.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BitNest.Controllers;

[Route("[controller]")]
[Authorize]
public class StorageController : ControllerBase
{
    private readonly StorageService storageService;
    private readonly CollectionService collections;
    private readonly StorageLimits limits;

    public StorageController(StorageService storageService, CollectionService collections, StorageLimits? limits = null)
    {
        this.storageService = storageService;
        this.collections = collections;
        this.limits = limits ?? StorageLimits.Unlimited;
    }

    private int GetCurrentUserId()
    {
        var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(userIdClaim, out var userId))
        {
            throw new UnauthorizedAccessException("User ID not found in token");
        }
        return userId;
    }

    // The request body limit is set globally on Kestrel from Storage:MaxUploadBytes (see Program.cs),
    // so an oversized body is cut off while streaming instead of being buffered first.
    /// <param name="collectionIds">Collections to put the new file in; the user needs the add right on each.</param>
    [HttpPost]
    public async Task<IActionResult> Upload([FromForm] IFormFile formFile, [FromForm] int[]? collectionIds = null)
    {
        var currentUserId = GetCurrentUserId();
        if (formFile is null)
            return BadRequest(new { code = "missing_file", message = "No file was sent." });
        if (limits.MaxUploadBytes is { } max && formFile.Length > max)
            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                new { code = "file_too_large", message = $"Files may be at most {max} bytes.", maxUploadBytes = max });
        // Checked before the upload so a refused collection costs no transfer. Losing the right during the
        // upload itself is a race this accepts.
        switch (await collections.CheckCanAddAsync(collectionIds ?? [], currentUserId))
        {
            case CollectionOutcome.NotFound:
                return NotFound(new { code = "unknown_collection", message = "One of the collections does not exist." });
            case CollectionOutcome.Forbidden:
                return StatusCode(StatusCodes.Status403Forbidden,
                    new { code = "forbidden", message = "You cannot add files to one of the collections." });
        }

        try
        {
            await storageService.UploadFile(formFile, formFile.FileName,
                Path.GetExtension(formFile.FileName), currentUserId, HttpContext.RequestAborted,
                collectionIds: collectionIds);
        }
        catch (StorageQuotaExceededException quota)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new
            {
                code = "quota_exceeded",
                message = "Not enough storage space left in your quota.",
                usedBytes = quota.UsedBytes,
                quotaBytes = quota.QuotaBytes
            });
        }
        return Ok();
    }

    [HttpGet("download/{fileId}")]
    public async Task<ActionResult> Download(int fileId)
    {
        var currentUserId = GetCurrentUserId();
        
        FileMetadata metadata;
        try
        {
            metadata = await storageService.GetMetadataByIdAsync(fileId);
        }
        catch (Exception)
        {
            return NotFound();
        }

        // Check authorization
        if (!await storageService.CanAccessFileAsync(fileId, currentUserId))
        {
            return NotFound();
        }

        var downloadStream = await storageService.GetDownloadStreamAsync(fileId);
        return File(downloadStream, "application/octet-stream", metadata.Name, enableRangeProcessing: true);
    }

    /// <summary>
    /// A page of the files the user can see. With collectionId, only those in that collection; with
    /// unsorted=true, only the user's own files that are in no collection they can open (the main page).
    /// </summary>
    [HttpGet("{pageNumber}")]
    public async Task<IActionResult> Files(int pageNumber = 1, [FromQuery] int? collectionId = null, [FromQuery] bool unsorted = false)
    {
        if (pageNumber < 1 || (unsorted && collectionId is not null)) return BadRequest();
        var currentUserId = GetCurrentUserId();
        if (collectionId is { } id && await collections.GetAsync(id, currentUserId) is not { CanViewDownload: true })
            return NotFound();
        return Ok(await storageService.GetFilesAsJsonAsync(pageNumber, currentUserId, collectionId, unsorted));
    }

    /// <summary>What deleting the file would affect for other people, so the client can warn first.</summary>
    [HttpGet("{fileId}/deletion-impact")]
    public async Task<IActionResult> DeletionImpact(int fileId)
    {
        var currentUserId = GetCurrentUserId();
        if (!await storageService.CanAccessFileAsync(fileId, currentUserId)) return NotFound();
        if (!await storageService.CanDeleteFileAsync(fileId, currentUserId)) return NotOwner();
        return Ok(await collections.GetDeletionImpactAsync(fileId, currentUserId));
    }

    private ObjectResult NotOwner() => StatusCode(StatusCodes.Status403Forbidden,
        new { code = "not_owner", message = "Only the uploader or someone allowed to remove files from its collection can delete this file." });

    [HttpDelete("{fileId}")]
    public async Task<IActionResult> DeleteFile(int fileId)
    {
        var currentUserId = GetCurrentUserId();

        // Files the user cannot see at all stay indistinguishable from missing ones.
        if (!await storageService.CanAccessFileAsync(fileId, currentUserId))
            return NotFound();

        // Seeing a file through a collection does not allow deleting it; that needs the remove right.
        if (!await storageService.CanDeleteFileAsync(fileId, currentUserId))
            return NotOwner();

        await storageService.SafeDeleteFile(fileId);
        return NoContent();
    }
}
