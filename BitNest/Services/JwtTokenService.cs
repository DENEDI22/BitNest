using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using BitNest.Models;
using Microsoft.IdentityModel.Tokens;

namespace BitNest.Services;

public class JwtTokenService
{
    private readonly IConfiguration configuration;

    public JwtTokenService(IConfiguration configuration)
    {
        this.configuration = configuration;
    }

    public string CreateAccessToken(User user)
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(
            issuer: GetIssuer(),
            audience: GetAudience(),
            claims:
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Name, user.NormalizedUsername),
                new Claim("admin", user.IsAdmin ? "true" : "false")
            ],
            notBefore: now,
            expires: now.AddMinutes(GetAccessTokenMinutes()),
            signingCredentials: new SigningCredentials(GetSigningKey(), SecurityAlgorithms.HmacSha256)
        );

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public string GenerateRefreshSecret()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
    }

    public string HashRefreshSecret(string refreshSecret)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(refreshSecret));
        return Convert.ToBase64String(bytes);
    }

    public string GetIssuer() => configuration.GetValue<string>("Auth:Issuer") ?? "bitnest";
    public string GetAudience() => configuration.GetValue<string>("Auth:Audience") ?? "bitnest-client";
    public int GetAccessTokenMinutes() => configuration.GetValue("Auth:AccessTokenMinutes", 15);

    public SymmetricSecurityKey GetSigningKey() => ReadSigningKey(configuration);

    public const int MinimumSigningKeyBytes = 32;

    // Values that were once committed to the repository or shipped as placeholders. A key anyone
    // can read lets anyone mint an admin token, so these are refused even when long enough.
    private static readonly string[] KnownPublicKeys =
    [
        "local-dev-signing-key-change-me-please-123456",
        "replace-with-a-random-private-signing-key-at-least-32-characters"
    ];

    /// <summary>
    /// Reads Auth:SigningKey and refuses to continue without a usable secret. There is deliberately
    /// no fallback: a missing key must stop the process rather than silently sign with a known value.
    /// </summary>
    public static SymmetricSecurityKey ReadSigningKey(IConfiguration configuration)
    {
        var key = configuration["Auth:SigningKey"];
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException(
                "Auth:SigningKey is not configured. Set AUTH_SIGNING_KEY (Auth__SigningKey) to a random secret.");
        if (Encoding.UTF8.GetByteCount(key) < MinimumSigningKeyBytes)
            throw new InvalidOperationException(
                $"Auth:SigningKey must contain at least {MinimumSigningKeyBytes} bytes.");
        if (KnownPublicKeys.Contains(key, StringComparer.Ordinal))
            throw new InvalidOperationException(
                "Auth:SigningKey uses a publicly known placeholder value. Generate a new random secret.");
        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key));
    }
}
