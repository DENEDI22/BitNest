using System.Security.Claims;
using BitNest.DTOs.Auth;
using BitNest.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace BitNest.Controllers;

[ApiController]
[Route("auth")]
public class AuthController : ControllerBase
{
    private readonly AuthService authService;
    private readonly IConfiguration configuration;

    public AuthController(AuthService authService, IConfiguration configuration)
    {
        this.authService = authService;
        this.configuration = configuration;
    }

    // Self-registration is off unless the operator enables it (ALLOW_SIGNUP / Auth:AllowSignup).
    private bool SignupEnabled => configuration.GetValue("Auth:AllowSignup", false);

    /// <summary>Public settings the sign-in page needs before anyone is authenticated.</summary>
    [HttpGet("config")]
    public IActionResult Config() => Ok(new { signupEnabled = SignupEnabled });

    [EnableRateLimiting(AuthRateLimiting.CredentialsPolicy)]
    [HttpPost("signup")]
    public async Task<IActionResult> Signup([FromBody] AuthCredentialRequestDto request)
    {
        if (!SignupEnabled)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new AuthErrorDto
            {
                Code = "signup_disabled",
                Message = "Sign-up is disabled. Ask an administrator for an account."
            });
        }

        var result = await authService.Signup(request);
        return ToActionResult(result);
    }

    [EnableRateLimiting(AuthRateLimiting.CredentialsPolicy)]
    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] AuthCredentialRequestDto request)
    {
        var result = await authService.Login(request);
        return ToActionResult(result);
    }

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequestDto request)
    {
        var result = await authService.Refresh(request);
        return ToActionResult(result);
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout([FromBody] LogoutRequestDto request)
    {
        var result = await authService.Logout(request);
        return ToActionResult(result);
    }

    [Authorize]
    [HttpGet("me")]
    public async Task<IActionResult> Me()
    {
        var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(userIdClaim, out var userId))
        {
            return Unauthorized(new AuthErrorDto
            {
                Code = "unauthorized",
                Message = "User session is invalid."
            });
        }

        var result = await authService.GetMe(userId);
        return ToActionResult(result);
    }

    private IActionResult ToActionResult<T>(AuthService.ServiceResult<T> result)
    {
        if (result.IsSuccess)
        {
            return Ok(result.Value);
        }

        return result.StatusCode switch
        {
            400 => BadRequest(result.Error),
            401 => Unauthorized(result.Error),
            409 => Conflict(result.Error),
            _ => StatusCode(result.StatusCode, result.Error)
        };
    }
}
