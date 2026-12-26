using System.Security.Claims;
using BitNest.DTOs;
using BitNest.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BitNest.Controllers;

/// <summary>
/// Listing, search, filters and sorting of the files a user can see (bitnest-files-api-v1-contract). The older
/// GET /Storage/{page} listing stays as it is.
/// </summary>
[Authorize]
[ApiController]
[Route("api/files")]
public class FilesController(StorageService storage, CollectionService collections) : ControllerBase
{
    private static readonly FileTypesDto TypeCatalog = new(FileTypes.Categories
        .Select(c => new FileTypeCategoryDto(c.Type, c.Extensions)).ToList());

    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    /// <summary>
    /// scope=unsorted (default) is the main page, scope=all every file the user can see, scope=collection
    /// one collection. A collection that is missing or that the user cannot open answers the same 404.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> List()
    {
        var request = FileListQuery.Parse(Request.Query, out var error);
        if (error != null) return BadRequest(new { code = error.Code, field = error.Field, message = error.Message });
        if (request.CollectionId is { } id && await collections.GetAsync(id, UserId) is not { CanViewDownload: true })
            return NotFound(new { code = "not_found", message = "The collection does not exist." });
        return Ok(await storage.SearchFilesAsync(request, UserId));
    }

    [HttpGet("types")]
    public IActionResult Types() => Ok(TypeCatalog);
}
