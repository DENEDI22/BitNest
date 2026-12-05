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
    private readonly StorageLimits limits;

    public StorageController(StorageService storageService, StorageLimits? limits = null)
    {
        this.storageService = storageService;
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
    [HttpPost]
    public async Task<IActionResult> Upload([FromForm] IFormFile formFile)
    {
        var currentUserId = GetCurrentUserId();
        if (formFile is null)
            return BadRequest(new { code = "missing_file", message = "No file was sent." });
        if (limits.MaxUploadBytes is { } max && formFile.Length > max)
            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                new { code = "file_too_large", message = $"Files may be at most {max} bytes.", maxUploadBytes = max });

        string fileName;
        try
        {
            fileName = await storageService.UploadFile(formFile, formFile.FileName,
                Path.GetExtension(formFile.FileName), currentUserId, HttpContext.RequestAborted);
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
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return StatusCode(500, new { message = "Error uploading file" });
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

    [HttpGet("{pageNumber}")]
    public async Task<IActionResult> Files(int pageNumber = 1)
    {
        if (pageNumber < 1) return BadRequest();
        var currentUserId = GetCurrentUserId();
        return Ok(await storageService.GetFilesAsJsonAsync(pageNumber, currentUserId));
    }

    [HttpDelete("{fileId}")]
    public async Task<IActionResult> DeleteFile(int fileId)
    {
        var currentUserId = GetCurrentUserId();

        // Files the user cannot see at all stay indistinguishable from missing ones.
        if (!await storageService.CanAccessFileAsync(fileId, currentUserId))
            return NotFound();

        // Users with a grant may read a file, but only its owner may delete it.
        if (!await storageService.IsOwnerAsync(fileId, currentUserId))
            return StatusCode(StatusCodes.Status403Forbidden,
                new { code = "not_owner", message = "Only the owner can delete this file." });

        await storageService.SafeDeleteFile(fileId);
        return NoContent();
    }
}
