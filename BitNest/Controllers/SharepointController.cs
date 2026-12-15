using System.Security.Claims;
using BitNest.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BitNest.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public class SharepointController : ControllerBase
{
    private readonly SharepointLinkService linkService;
    private readonly CollectionService collections;

    public SharepointController(SharepointLinkService linkService, CollectionService collections)
    {
        this.linkService = linkService;
        this.collections = collections;
    }

    [HttpPost("links")]
    public async Task<IActionResult> CreateLink([FromBody] CreateLinkRequest request)
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

        if (request.ExpiresAt <= DateTime.UtcNow)
            return BadRequest(new { message = "Expiry date must be in the future." });

        try
        {
            var link = await linkService.CreateLinkAsync(request.FileId, userId, request.ExpiresAt);

            return CreatedAtAction(nameof(GetLinks), null, new
            {
                id = link.Id,
                url = link.ShareUrl,
                expiresAt = link.ExpiresAt
            });
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
    }

    /// <summary>A download link for the files in a collection, as they are now. Needs the view right on it.</summary>
    [HttpPost("collection-links")]
    public async Task<IActionResult> CreateCollectionLink([FromBody] CreateCollectionLinkRequest request)
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

        if (request.ExpiresAt <= DateTime.UtcNow)
            return BadRequest(new { message = "Expiry date must be in the future." });
        if (await collections.GetAsync(request.CollectionId, userId) is not { CanViewDownload: true } collection)
            return NotFound(new { message = "The collection does not exist." });

        var link = await linkService.CreateCollectionLinkAsync(collection.Id, collection.Name, userId, request.ExpiresAt);
        if (link == null)
            return BadRequest(new { code = "empty_collection", message = "The collection is empty: there is nothing to share." });

        return CreatedAtAction(nameof(GetLinks), null, new
        {
            id = link.Id,
            url = link.ShareUrl,
            expiresAt = link.ExpiresAt,
            fileCount = link.FileCount
        });
    }

    [HttpPost("slots")]
    public async Task<IActionResult> CreateUploadSlot([FromBody] CreateUploadSlotRequest request)
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

        if (request.ExpiresAt <= DateTime.UtcNow)
            return BadRequest(new { message = "Expiry date must be in the future." });

        if (request.MaxFileCount < 1)
            return BadRequest(new { message = "Max file count must be at least 1." });

        var collectionIds = request.CollectionIds ?? [];
        switch (await collections.CheckCanAddAsync(collectionIds, userId))
        {
            case CollectionOutcome.NotFound:
                return NotFound(new { message = "One of the collections does not exist." });
            case CollectionOutcome.Forbidden:
                return StatusCode(StatusCodes.Status403Forbidden,
                    new { message = "You cannot add files to one of the collections." });
        }

        var link = await linkService.CreateUploadSlotAsync(
            userId, request.ExpiresAt, request.Description, request.MaxFileCount, collectionIds);

        return CreatedAtAction(nameof(GetLinks), null, new
        {
            id = link.Id,
            url = link.ShareUrl,
            expiresAt = link.ExpiresAt
        });
    }

    [HttpGet("links")]
    public async Task<IActionResult> GetLinks()
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var links = await linkService.GetActiveLinksForUserAsync(userId);

        return Ok(links.Select(l => new
        {
            id = l.Id,
            fileId = l.FileId,
            fileName = l.FileName,
            shareUrl = l.ShareUrl,
            createdAt = l.CreatedAt,
            expiresAt = l.ExpiresAt,
            linkType = l.LinkType,
            description = l.Description,
            maxFileCount = l.MaxFileCount,
            uploadCount = l.UploadCount,
            fileCount = l.FileCount
        }));
    }

    [HttpDelete("links/{id}")]
    public async Task<IActionResult> RevokeLink(int id)
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var revoked = await linkService.RevokeLinkAsync(id, userId);

        return revoked ? NoContent() : NotFound();
    }
}

public record CreateLinkRequest(int FileId, DateTime ExpiresAt);
public record CreateCollectionLinkRequest(int CollectionId, DateTime ExpiresAt);
/// <param name="CollectionIds">Collections that files received through the slot are put into.</param>
public record CreateUploadSlotRequest(DateTime ExpiresAt, string? Description, int MaxFileCount, int[]? CollectionIds = null);
