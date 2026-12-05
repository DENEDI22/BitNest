using System.Threading.RateLimiting;
using BitNest.DTOs.Auth;
using Microsoft.AspNetCore.RateLimiting;

namespace BitNest.Services;

public static class AuthRateLimiting
{
    /// <summary>Policy applied to endpoints that accept a username and password.</summary>
    public const string CredentialsPolicy = "auth-credentials";

    /// <summary>
    /// Limits credential attempts per client IP with a fixed window. The client IP comes from
    /// <c>HttpContext.Connection.RemoteIpAddress</c>, so behind a reverse proxy the forwarded-headers
    /// middleware must run first, or every client shares the proxy's single bucket.
    /// </summary>
    public static IServiceCollection AddAuthRateLimiter(this IServiceCollection services, IConfiguration configuration)
    {
        var permitLimit = configuration.GetValue("RateLimit:Auth:PermitLimit", 10);
        var windowSeconds = configuration.GetValue("RateLimit:Auth:WindowSeconds", 60);
        if (permitLimit < 1) throw new InvalidOperationException("RateLimit:Auth:PermitLimit must be at least 1.");
        if (windowSeconds < 1) throw new InvalidOperationException("RateLimit:Auth:WindowSeconds must be at least 1.");

        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellationToken) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                await context.HttpContext.Response.WriteAsJsonAsync(new AuthErrorDto
                {
                    Code = "rate_limited",
                    Message = "Too many attempts. Please wait and try again."
                }, cancellationToken);
            };
            options.AddPolicy(CredentialsPolicy, httpContext => RateLimitPartition.GetFixedWindowLimiter(
                httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = permitLimit,
                    Window = TimeSpan.FromSeconds(windowSeconds),
                    QueueLimit = 0
                }));
        });
    }
}
