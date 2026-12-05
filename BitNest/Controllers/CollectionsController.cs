using System.Security.Claims;
using BitNest.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BitNest.Controllers;

/// <summary>
/// Collections (docs/collections.md). A collection the user has no part in answers 404, like a missing one;
/// one they belong to but lack the right for answers 403. The files in a collection are listed by
/// GET /Storage/{page}?collectionId={id}.
/// </summary>
[Authorize]
[ApiController]
[Route("api/collections")]
public class CollectionsController(CollectionService collections) : ControllerBase
{
    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private IActionResult Fail(CollectionOutcome outcome, string forbiddenMessage) => outcome switch
    {
        CollectionOutcome.NotFound => NotFound(),
        CollectionOutcome.Forbidden => StatusCode(StatusCodes.Status403Forbidden,
            new { code = "forbidden", message = forbiddenMessage }),
        _ => BadRequest(new { code = "invalid", message = "The request is not valid." })
    };

    private static IActionResult? InvalidName(string? name, out string validName)
    {
        validName = CollectionService.ValidateName(name) ?? "";
        return validName.Length == 0
            ? new BadRequestObjectResult(new { code = "invalid_name", message = "Give the collection a name of up to 200 characters." })
            : null;
    }

    [HttpGet]
    public async Task<IActionResult> List() => Ok(await collections.ListAsync(UserId));

    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(int id) =>
        await collections.GetAsync(id, UserId) is { } collection ? Ok(collection) : NotFound();

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CollectionNameRequest request)
    {
        if (InvalidName(request.Name, out var name) is { } invalid) return invalid;
        var collection = await collections.CreateAsync(name, UserId);
        return CreatedAtAction(nameof(Get), new { id = collection.Id }, await collections.GetAsync(collection.Id, UserId));
    }

    [HttpPatch("{id:int}")]
    public async Task<IActionResult> Rename(int id, [FromBody] CollectionNameRequest request)
    {
        if (InvalidName(request.Name, out var name) is { } invalid) return invalid;
        var outcome = await collections.RenameAsync(id, name, UserId);
        return outcome == CollectionOutcome.Ok ? NoContent() : Fail(outcome, "Only the creator can rename this collection.");
    }

    /// <summary>
    /// Deletes the collection and, with confirm=true, every file in it for everyone. Without confirmation a
    /// non-empty collection answers 409 with the number of files that would be deleted.
    /// </summary>
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, [FromQuery] bool confirm = false)
    {
        var (outcome, fileCount) = await collections.DeleteAsync(id, UserId, confirm);
        return outcome switch
        {
            CollectionOutcome.Ok => NoContent(),
            CollectionOutcome.ConfirmationRequired => Conflict(new
            {
                code = "confirmation_required",
                message = "Deleting this collection deletes every file in it for everyone.",
                fileCount
            }),
            _ => Fail(outcome, "Only the creator can delete this collection.")
        };
    }

    [HttpPost("{id:int}/files")]
    public async Task<IActionResult> AddFiles(int id, [FromBody] CollectionFilesRequest request)
    {
        var outcome = await collections.AddFilesAsync(id, request.FileIds ?? [], UserId);
        return outcome == CollectionOutcome.Ok ? NoContent() : Fail(outcome, "You cannot add files to this collection.");
    }

    [HttpDelete("{id:int}/files/{fileId:int}")]
    public async Task<IActionResult> RemoveFile(int id, int fileId)
    {
        var outcome = await collections.RemoveFileAsync(id, fileId, UserId);
        return outcome == CollectionOutcome.Ok ? NoContent() : Fail(outcome, "You cannot remove files from this collection.");
    }

    [HttpGet("{id:int}/members")]
    public async Task<IActionResult> Members(int id)
    {
        var (outcome, members) = await collections.ListMembersAsync(id, UserId);
        return outcome == CollectionOutcome.Ok ? Ok(members) : Fail(outcome, "Only the creator can manage members.");
    }

    /// <summary>Sets a user's rights; all three false removes the user from the collection.</summary>
    [HttpPut("{id:int}/members/{username}")]
    public async Task<IActionResult> SetMember(int id, string username, [FromBody] MemberRightsRequest request)
    {
        var outcome = await collections.SetMemberAsync(id, username, request.CanViewDownload, request.CanAdd,
            request.CanRemove, UserId);
        return outcome switch
        {
            CollectionOutcome.Ok => NoContent(),
            CollectionOutcome.Invalid => BadRequest(new { code = "creator", message = "The creator already has every right." }),
            CollectionOutcome.NotFound when await collections.GetAsync(id, UserId) is { IsCreator: true } =>
                NotFound(new { code = "unknown_user", message = $"There is no user named {username}." }),
            _ => Fail(outcome, "Only the creator can manage members.")
        };
    }

    [HttpDelete("{id:int}/members/{username}")]
    public Task<IActionResult> RemoveMember(int id, string username) =>
        SetMember(id, username, new MemberRightsRequest(false, false, false));
}

public record CollectionNameRequest(string? Name);
public record CollectionFilesRequest(int[]? FileIds);
public record MemberRightsRequest(bool CanViewDownload, bool CanAdd, bool CanRemove);
