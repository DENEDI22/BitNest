using BitNest.DTOs.Admin;
using BitNest.Models;
using BitNest.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace BitNest.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AdminUsersController : ControllerBase
{
    private readonly AuthService authService;
    private readonly StorageService storageService;
    private readonly ILogger<AdminUsersController> logger;

    public AdminUsersController(AuthService authService, StorageService storageService,
        ILogger<AdminUsersController> logger)
    {
        this.authService = authService;
        this.storageService = storageService;
        this.logger = logger;
    }

    private static AdminUserListItemDto ToDto(User u, long usedBytes) => new()
    {
        Id = u.Id,
        Username = u.Username,
        IsAdmin = u.IsAdmin,
        IsActive = u.IsActive,
        LastSignInAt = u.LastSignInAt,
        CreatedAt = u.CreatedAt,
        StorageQuotaBytes = u.StorageQuotaBytes,
        UsedBytes = usedBytes
    };

    private bool IsAdmin()
    {
        var adminClaim = User.FindFirst("admin");
        return adminClaim?.Value == "true";
    }

    [HttpGet("/admin/users")]
    public async Task<IActionResult> ListUsers()
    {
        if (!IsAdmin())
        {
            return Forbid();
        }

        var users = await authService.GetAllUsersAsync();
        var usage = await storageService.GetUsedBytesByUserAsync();
        return Ok(users.Select(u => ToDto(u, usage.GetValueOrDefault(u.Id))).ToList());
    }

    [HttpPost("/admin/users")]
    public async Task<IActionResult> CreateUser([FromBody] AdminCreateUserRequestDto request)
    {
        if (!IsAdmin())
        {
            return Forbid();
        }

        var result = await authService.CreateUserAsAdminAsync(request.Username, request.Password, request.IsAdmin);
        if (!result.IsSuccess)
        {
            return StatusCode(result.StatusCode, new { code = result.ErrorCode, message = result.ErrorMessage });
        }

        return CreatedAtAction(nameof(ListUsers), ToDto(result.Data!, 0));
    }

    [HttpPut("/admin/users/{userId}/quota")]
    public async Task<IActionResult> SetQuota(int userId, [FromBody] AdminSetQuotaRequestDto request)
    {
        if (!IsAdmin())
        {
            return Forbid();
        }

        var result = await authService.SetStorageQuotaAsync(userId, request.StorageQuotaBytes);
        if (!result.IsSuccess)
        {
            return StatusCode(result.StatusCode, new { code = result.ErrorCode, message = result.ErrorMessage });
        }

        return Ok(ToDto(result.Data!, await storageService.GetUsedBytesAsync(userId)));
    }

    [HttpPost("/admin/users/{userId}/disable")]
    public async Task<IActionResult> DisableUser(int userId)
    {
        if (!IsAdmin())
        {
            return Forbid();
        }

        var result = await authService.DisableUserAsync(userId);
        if (!result.IsSuccess)
        {
            return StatusCode(result.StatusCode, new { code = result.ErrorCode, message = result.ErrorMessage });
        }

        var user = result.Data;
        var dto = new AdminDisableUserResponseDto
        {
            UserId = user.Id,
            Username = user.Username,
            IsActive = user.IsActive
        };

        return Ok(dto);
    }
}
